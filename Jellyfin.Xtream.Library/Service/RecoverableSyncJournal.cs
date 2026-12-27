// Copyright (C) 2024  Roland Breitschaft

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Durable provider-scoped journal for recoverable STRM and sidecar application.
/// </summary>
public sealed class RecoverableSyncJournal
{
    private const int CurrentVersion = 1;
    private readonly string _root;
    private readonly string _journalPath;
    private readonly string _backupDirectory;
    private readonly Func<string, bool> _ownsFile;
    private readonly ILogger _logger;
    private JournalFile _journal;
    private bool _closed;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> JournalGates = new(StringComparer.OrdinalIgnoreCase);

    internal RecoverableSyncJournal(
        string dataPath,
        string providerId,
        long generation,
        IEnumerable<string> roots,
        Func<string, bool> ownsFile,
        ILogger logger)
    {
        if (!Guid.TryParse(providerId, out var id) || id == Guid.Empty)
        {
            throw new InvalidOperationException("A provider identity is required for recoverable synchronization.");
        }

        _root = Path.Combine(dataPath, "xtream-library", ".transactions");
        _journalPath = Path.Combine(_root, $"{id:N}-{generation.ToString(CultureInfo.InvariantCulture)}.json");
        _backupDirectory = _journalPath + ".backups";
        _ownsFile = ownsFile;
        _logger = logger;
        _journal = new JournalFile
        {
            Version = CurrentVersion,
            ProviderId = id.ToString("N"),
            Generation = generation,
            State = "Pending",
            Roots = roots.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            CompletedCategories = new HashSet<string>(),
            FailedCategories = new HashSet<string>(),
        };
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_backupDirectory);
        SetPrivateDirectoryPermissions(_root);
        SetPrivateDirectoryPermissions(_backupDirectory);
    }

    private SemaphoreSlim MutationGate => JournalGates.GetOrAdd(_journalPath, _ => new SemaphoreSlim(1, 1));

    internal string ProviderId => _journal.ProviderId;

    internal void MarkCategoryCompleted(string categoryKey)
    {
        if (!string.IsNullOrWhiteSpace(categoryKey))
        {
            var gate = MutationGate;
            gate.Wait();
            try
            {
                _journal.CompletedCategories.Add(categoryKey);
                PersistSyncCore();
            }
            finally
            {
                gate.Release();
            }
        }
    }

    internal void MarkCategoryFailed(string categoryKey)
    {
        if (!string.IsNullOrWhiteSpace(categoryKey))
        {
            var gate = MutationGate;
            gate.Wait();
            try
            {
                _journal.FailedCategories.Add(categoryKey);
                PersistSyncCore();
            }
            finally
            {
                gate.Release();
            }
        }
    }

    internal async Task StartAsync(CancellationToken cancellationToken)
    {
        var gate = MutationGate;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var captures = new Dictionary<string, CapturedFile>(StringComparer.OrdinalIgnoreCase);
            foreach (string root in _journal.Roots)
            {
                if (!Directory.Exists(root))
                {
                    continue;
                }

                foreach (string strm in Directory.EnumerateFiles(root, "*.strm", SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!_ownsFile(strm))
                    {
                        continue;
                    }

                    CaptureFile(captures, strm);
                    string? folder = Path.GetDirectoryName(strm);
                    if (string.IsNullOrEmpty(folder))
                    {
                        continue;
                    }

                    foreach (string sidecar in Directory.EnumerateFiles(folder, "*", SearchOption.TopDirectoryOnly))
                    {
                        if (string.Equals(sidecar, strm, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        CaptureFile(captures, sidecar);
                    }
                }
            }

            _journal.CapturedFiles = captures.Values.OrderBy(capture => capture.RelativePath, StringComparer.OrdinalIgnoreCase).ToList();
            await PersistAsyncCore(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task ReplaceTextAsync(
        string path,
        string content,
        CancellationToken cancellationToken,
        string? categoryKey = null,
        IEnumerable<string>? categoryKeys = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var gate = MutationGate;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(path)
                && _journal.Operations.Any(operation =>
                    string.Equals(operation.Destination, MakeRelative(path), StringComparison.OrdinalIgnoreCase)
                    && operation.Applied))
            {
                throw new InvalidOperationException("A destination cannot be replaced twice in one unresolved transaction.");
            }

            string relative = MakeRelative(path);
            string backup = relative.Length == 0 ? string.Empty : AddBackupPath(relative);
            if (File.Exists(path))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                CopyPreservingTimestamp(path, backup);
                SetPrivateFilePermissions(backup);
            }

            string? beforeHash = File.Exists(path) ? Hash(path) : null;
            var operation = new JournalOperation
            {
                Kind = "Replace",
                Destination = relative,
                CategoryKey = categoryKey,
                CategoryKeys = NormalizeCategoryKeys(categoryKey, categoryKeys),
                Phase = "Planned",
                Backup = File.Exists(backup) ? MakeRelativeBackup(backup) : null,
                BackupHash = File.Exists(backup) ? Hash(backup) : null,
                BeforeHash = beforeHash,
                Applied = false,
            };
            _journal.Operations.Add(operation);
            await PersistAsyncCore(cancellationToken).ConfigureAwait(false);

            operation.Phase = "Applying";
            await PersistAsyncCore(cancellationToken).ConfigureAwait(false);
            string temporary = path + ".part-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
            try
            {
                await File.WriteAllTextAsync(temporary, content, cancellationToken).ConfigureAwait(false);
                File.Move(temporary, path, overwrite: true);
            }
            catch
            {
                foreach (string failedKey in operation.CategoryKeys)
                {
                    _journal.FailedCategories.Add(failedKey);
                }

                operation.Phase = "NoMutation";
                await PersistAsyncCore(cancellationToken).ConfigureAwait(false);

                if (File.Exists(backup))
                {
                    CopyPreservingTimestamp(backup, path);
                    File.Delete(backup);
                }

                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }

                throw;
            }

            operation.Applied = true;
            operation.Phase = "Applied";
            operation.AfterHash = File.Exists(path) ? Hash(path) : null;
            await PersistAsyncCore(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    internal void Delete(
        string path,
        string? categoryKey = null,
        IEnumerable<string>? categoryKeys = null)
    {
        if (!File.Exists(path))
        {
            return;
        }

        var gate = MutationGate;
        gate.Wait();
        try
        {
            string relative = MakeRelative(path);
            string backup = AddBackupPath(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            string beforeHash = Hash(path);
            CopyPreservingTimestamp(path, backup);
            var operation = new JournalOperation
            {
                Kind = "Delete",
                Destination = relative,
                CategoryKey = categoryKey,
                CategoryKeys = NormalizeCategoryKeys(categoryKey, categoryKeys),
                Phase = "Planned",
                Backup = MakeRelativeBackup(backup),
                BackupHash = Hash(backup),
                BeforeHash = beforeHash,
                Applied = false,
            };
            _journal.Operations.Add(operation);
            PersistSyncCore();

            operation.Phase = "Applying";
            PersistSyncCore();
            File.Delete(path);
            SetPrivateFilePermissions(backup);
            operation.Applied = true;
            operation.Phase = "Applied";
            PersistSyncCore();
        }
        finally
        {
            gate.Release();
        }
    }

    internal bool Move(
        string from,
        string to,
        string? categoryKey = null,
        IEnumerable<string>? categoryKeys = null)
    {
        if (!File.Exists(from))
        {
            return false;
        }

        var gate = MutationGate;
        gate.Wait();
        try
        {
            string fromRelative = MakeRelative(from);
            string toRelative = MakeRelative(to);
            string fromBackup = AddBackupPath(fromRelative);
            string toBackup = AddBackupPath(toRelative);
            string beforeHash = Hash(from);
            CopyPreservingTimestamp(from, fromBackup);

            var operation = new JournalOperation
            {
                Kind = "Move",
                Source = fromRelative,
                Destination = toRelative,
                CategoryKey = categoryKey,
                CategoryKeys = NormalizeCategoryKeys(categoryKey, categoryKeys),
                Phase = "Planned",
                Backup = null,
                SourceBackup = MakeRelativeBackup(fromBackup),
                SourceBackupHash = Hash(fromBackup),
                BeforeHash = beforeHash,
                Applied = false,
            };
            _journal.Operations.Add(operation);
            PersistSyncCore();

            operation.Phase = "Applying";
            PersistSyncCore();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(fromBackup)!);
                if (File.Exists(to))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(toBackup)!);
                    CopyPreservingTimestamp(to, toBackup);
                    operation.Backup = MakeRelativeBackup(toBackup);
                    operation.BackupHash = Hash(toBackup);
                    PersistSyncCore();
                    File.Delete(to);
                    SetPrivateFilePermissions(toBackup);
                }

                File.Move(from, to, overwrite: true);
            }
            catch
            {
                foreach (string failedKey in operation.CategoryKeys)
                {
                    _journal.FailedCategories.Add(failedKey);
                }

                PersistSyncCore();

                if (File.Exists(to))
                {
                    File.Move(to, from, overwrite: true);
                }

                if (File.Exists(toBackup))
                {
                    if (!File.Exists(to))
                    {
                        CopyPreservingTimestamp(toBackup, to);
                    }

                    File.Delete(toBackup);
                }

                return false;
            }

            operation.Backup = File.Exists(toBackup) ? MakeRelativeBackup(toBackup) : null;
            operation.BackupHash = File.Exists(toBackup) ? Hash(toBackup) : null;
            operation.AfterHash = File.Exists(to) ? Hash(to) : null;
            operation.Applied = true;
            operation.Phase = "Applied";
            PersistSyncCore();
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task<bool> CommitAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var gate = MutationGate;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _journal.State = "Committing";
            await PersistAsyncCore(cancellationToken).ConfigureAwait(false);
            await FinalizeCommitAsync(cancellationToken).ConfigureAwait(false);
            return _journal.State == "Committed";
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task<bool> FinalizeCommitAsync(CancellationToken cancellationToken)
    {
        if (_journal.State == "Committed")
        {
            return true;
        }

        if (_journal.State is not ("Finalizing" or "Committing"))
        {
            return false;
        }

        _journal.State = "Finalizing";
        await PersistAsyncCore(cancellationToken).ConfigureAwait(false);
        if (Directory.Exists(_backupDirectory))
        {
            try
            {
                Directory.Delete(_backupDirectory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not finalize recovery backup cleanup for provider {ProviderId}", _journal.ProviderId);
                await PersistAsyncCore(cancellationToken).ConfigureAwait(false);
                return false;
            }
        }

        _journal.State = "Committed";
        await PersistAsyncCore(cancellationToken).ConfigureAwait(false);
        _closed = true;
        return true;
    }

    internal async Task LeavePartialAsync(CancellationToken cancellationToken)
    {
        if (_closed)
        {
            return;
        }

        var gate = MutationGate;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _journal.State = "Partial";
            await PersistAsyncCore(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task RollbackAsync(CancellationToken cancellationToken)
    {
        if (_closed || _journal.State is "ManualRecoveryRequired")
        {
            return;
        }

        var gate = MutationGate;
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            bool isPartialRecovery = _journal.State == "Partial";
            _journal.State = "RollingBack";
            await PersistAsyncCore(cancellationToken).ConfigureAwait(false);
            foreach (var operation in _journal.Operations.AsEnumerable().Reverse())
            {
            cancellationToken.ThrowIfCancellationRequested();
            if (!operation.Applied)
            {
                if (!ReconcileCrashOperation(operation))
                {
                    continue;
                }
            }

            if (isPartialRecovery)
            {
                var operationKeys = operation.CategoryKeys.Count > 0
                    ? operation.CategoryKeys
                    : (!string.IsNullOrEmpty(operation.CategoryKey)
                        ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) { operation.CategoryKey }
                        : new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                bool completedCategory = operationKeys.Count > 0
                    && operationKeys.All(key => _journal.CompletedCategories.Contains(key));
                bool failedCategory = operationKeys.Count > 0
                    && operationKeys.Any(key => _journal.FailedCategories.Contains(key));
                bool overlappingCategories = operationKeys.Count > 0
                    && operationKeys.Any(key => _journal.CompletedCategories.Contains(key))
                    && operationKeys.Any(key => _journal.FailedCategories.Contains(key));

                if (overlappingCategories)
                {
                    _journal.State = "ManualRecoveryRequired";
                    continue;
                }

                if (completedCategory)
                {
                    continue;
                }

                if (operationKeys.Count == 0)
                {
                    _journal.State = "ManualRecoveryRequired";
                    continue;
                }
            }

            if (!operation.Applied)
            {
                continue;
            }

            string destination = ResolveRelative(operation.Destination);
            try
            {
                if (operation.Kind == "Replace")
                {
                    if (!string.IsNullOrEmpty(operation.Backup))
                    {
                        string backup = ResolveBackup(operation.Backup);
                        if (!File.Exists(backup))
                        {
                            _journal.State = "ManualRecoveryRequired";
                            continue;
                        }

                        if (!ValidateBackupHash(backup, operation.BackupHash))
                        {
                            _journal.State = "ManualRecoveryRequired";
                            continue;
                        }

                        if (File.Exists(destination))
                        {
                            if (operation.AfterHash is null || !string.Equals(Hash(destination), operation.AfterHash, StringComparison.OrdinalIgnoreCase))
                            {
                                _journal.State = "ManualRecoveryRequired";
                                continue;
                            }
                        }

                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        CopyPreservingTimestamp(backup, destination);
                        File.Delete(backup);
                    }
                    else if (File.Exists(destination))
                    {
                        if (operation.AfterHash is null || !string.Equals(Hash(destination), operation.AfterHash, StringComparison.OrdinalIgnoreCase))
                        {
                            _journal.State = "ManualRecoveryRequired";
                            continue;
                        }

                        File.Delete(destination);
                    }
                }
                else if (operation.Kind == "Delete")
                {
                    if (string.IsNullOrEmpty(operation.Backup))
                    {
                        _journal.State = "ManualRecoveryRequired";
                        continue;
                    }

                    string backup = ResolveBackup(operation.Backup);
                    if (!File.Exists(backup) || !ValidateBackupHash(backup, operation.BackupHash))
                    {
                        _journal.State = "ManualRecoveryRequired";
                        continue;
                    }

                    if (File.Exists(destination))
                    {
                        _journal.State = "ManualRecoveryRequired";
                        continue;
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    CopyPreservingTimestamp(backup, destination);
                    File.Delete(backup);
                }
                else if (operation.Kind == "Move")
                {
                    string source = ResolveRelative(operation.Source);
                    if (File.Exists(destination))
                    {
                        if (operation.AfterHash is null || !string.Equals(Hash(destination), operation.AfterHash, StringComparison.OrdinalIgnoreCase))
                        {
                            _journal.State = "ManualRecoveryRequired";
                            continue;
                        }

                        File.Move(destination, source, overwrite: true);
                    }
                    else
                    {
                        if (string.IsNullOrEmpty(operation.SourceBackup))
                        {
                            _journal.State = "ManualRecoveryRequired";
                            continue;
                        }

                        string sourceBackup = ResolveBackup(operation.SourceBackup);
                        if (!File.Exists(sourceBackup) || !ValidateBackupHash(sourceBackup, operation.SourceBackupHash))
                        {
                            _journal.State = "ManualRecoveryRequired";
                            continue;
                        }

                        if (File.Exists(source))
                        {
                            if (operation.BeforeHash is null || !string.Equals(Hash(source), operation.BeforeHash, StringComparison.OrdinalIgnoreCase))
                            {
                                _journal.State = "ManualRecoveryRequired";
                                continue;
                            }
                        }
                        else
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
                            CopyPreservingTimestamp(sourceBackup, source);
                            File.Delete(sourceBackup);
                        }
                    }

                    if (!string.IsNullOrEmpty(operation.Backup))
                    {
                        string backup = ResolveBackup(operation.Backup);
                        if (!File.Exists(backup) || !ValidateBackupHash(backup, operation.BackupHash))
                        {
                            _journal.State = "ManualRecoveryRequired";
                            continue;
                        }

                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        CopyPreservingTimestamp(backup, destination);
                        File.Delete(backup);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not reverse a recoverable sync operation for provider {ProviderId}", _journal.ProviderId);
                _journal.State = "ManualRecoveryRequired";
            }
            }

            if (!isPartialRecovery)
            {
                await RestoreCapturedFilesAsync(cancellationToken).ConfigureAwait(false);
                RestoreCapturedDirectories();
            }

            if (_journal.State != "ManualRecoveryRequired")
            {
                _journal.State = "Recovered";
            }

            await PersistAsyncCore(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    internal static async Task<bool> RecoverIncompleteAsync(
        string dataPath,
        ILogger logger,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>>? knownProviderRoots = null)
        => (await AssessAndRecoverAsync(
            dataPath,
            logger,
            cancellationToken,
            knownProviderRoots).ConfigureAwait(false)).RequiresManualRecovery;

    internal static async Task<RecoveryAssessment> AssessAndRecoverAsync(
        string dataPath,
        ILogger logger,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>>? knownProviderRoots = null)
    {
        string root = Path.Combine(dataPath, "xtream-library", ".transactions");
        var assessment = new RecoveryAssessment();
        if (!Directory.Exists(root))
        {
            return assessment;
        }

        foreach (string path in Directory.EnumerateFiles(root, "*.json", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            JournalFile? journal;
            try
            {
                journal = JsonConvert.DeserializeObject<JournalFile>(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                logger.LogWarning(ex, "A recoverable sync journal could not be read; automatic recovery was refused for {Journal}", Path.GetFileName(path));
                await WriteManualRecoveryMarkerAsync(
                    path,
                    "Automatic recovery refused: invalid journal.",
                    logger,
                    cancellationToken).ConfigureAwait(false);
                assessment.SetGlobalBlock($"Corrupt or unreadable journal: {Path.GetFileName(path)}");
                continue;
            }

            if (journal is null)
            {
                await WriteManualRecoveryMarkerAsync(
                    path,
                    "Automatic recovery refused: invalid journal.",
                    logger,
                    cancellationToken).ConfigureAwait(false);
                assessment.SetGlobalBlock($"Corrupt or unreadable journal: {Path.GetFileName(path)}");
                continue;
            }

            bool validProviderId = Guid.TryParse(journal.ProviderId, out var providerId) && providerId != Guid.Empty;
            string providerDiagnostic = validProviderId
                ? $"provider {providerId:N}"
                : "provider identity unavailable";

            if (journal.Version != CurrentVersion)
            {
                await WriteManualRecoveryMarkerAsync(
                    path,
                    $"Automatic recovery refused: unsupported journal version {journal.Version}; supported version is {CurrentVersion}. Affected {providerDiagnostic}.",
                    logger,
                    cancellationToken).ConfigureAwait(false);
                BlockJournalScope(assessment, knownProviderRoots, journal, $"Unsupported journal version {journal.Version}");
                continue;
            }

            if (!validProviderId)
            {
                await WriteManualRecoveryMarkerAsync(
                    path,
                    $"Automatic recovery refused: invalid ProviderId '{journal.ProviderId}'. Affected provider identity unavailable.",
                    logger,
                    cancellationToken).ConfigureAwait(false);
                BlockJournalScope(assessment, knownProviderRoots, journal, "Invalid provider identity");
                continue;
            }

            if (journal.Generation <= 0)
            {
                await WriteManualRecoveryMarkerAsync(
                    path,
                    $"Automatic recovery refused: invalid generation {journal.Generation}. Affected provider {providerId:N}.",
                    logger,
                    cancellationToken).ConfigureAwait(false);
                BlockJournalScope(assessment, knownProviderRoots, journal, $"Invalid journal generation {journal.Generation}");
                continue;
            }

            if (!ValidateJournal(journal))
            {
                await WriteManualRecoveryMarkerAsync(
                    path,
                    $"Automatic recovery refused: structurally invalid journal metadata. Affected provider {providerId:N}.",
                    logger,
                    cancellationToken).ConfigureAwait(false);
                BlockJournalScope(assessment, knownProviderRoots, journal, "Structurally invalid journal metadata");
                continue;
            }

            if (journal.State is "Committed" or "Recovered")
            {
                continue;
            }

            if (journal.State == "ManualRecoveryRequired")
            {
                BlockJournalScope(assessment, knownProviderRoots, journal, "Manual recovery is already required");
                continue;
            }

            if (knownProviderRoots is not null)
            {
                if (!knownProviderRoots.TryGetValue(journal.ProviderId, out var expectedRoots))
                {
                    journal.State = "ManualRecoveryRequired";
                    await File.WriteAllTextAsync(path, JsonConvert.SerializeObject(journal, Formatting.Indented), cancellationToken).ConfigureAwait(false);
                    logger.LogError("A provider recovery journal has no current provider configuration; manual intervention is required");
                    BlockJournalScope(assessment, knownProviderRoots, journal, "Journal provider has no current provider configuration");
                    continue;
                }

                var actualRoots = expectedRoots.Select(root => Path.GetFullPath(root)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var journalRoots = journal.Roots.ToHashSet(StringComparer.OrdinalIgnoreCase);
                if (!journalRoots.SetEquals(actualRoots))
                {
                    journal.State = "ManualRecoveryRequired";
                    await File.WriteAllTextAsync(path, JsonConvert.SerializeObject(journal, Formatting.Indented), cancellationToken).ConfigureAwait(false);
                    logger.LogError("Provider library roots changed before recovery; manual intervention is required");
                    BlockJournalScope(assessment, knownProviderRoots, journal, "Journal provider library roots changed");
                    continue;
                }
            }

            if (journal.State is "Committing" or "Finalizing")
            {
                var finalizer = new RecoverableSyncJournal(dataPath, journal.ProviderId, journal.Generation, journal.Roots, _ => true, logger)
                {
                    _journal = journal,
                };

                bool finalized = await finalizer.FinalizeCommitAsync(cancellationToken).ConfigureAwait(false);
                if (!finalized)
                {
                    BlockJournalScope(assessment, knownProviderRoots, journal, "Recovery commit finalization remains unresolved");
                    await File.WriteAllTextAsync(path, JsonConvert.SerializeObject(finalizer._journal, Formatting.Indented), cancellationToken).ConfigureAwait(false);
                }

                continue;
            }

            var recovery = new RecoverableSyncJournal(dataPath, journal.ProviderId, journal.Generation, journal.Roots, _ => true, logger)
            {
                _journal = journal,
            };
            await recovery.RollbackAsync(cancellationToken).ConfigureAwait(false);
            if (recovery._journal.State == "ManualRecoveryRequired")
            {
                BlockJournalScope(assessment, knownProviderRoots, journal, "Automatic rollback requires manual recovery");
                await File.WriteAllTextAsync(path, JsonConvert.SerializeObject(recovery._journal, Formatting.Indented), cancellationToken).ConfigureAwait(false);
            }

            logger.LogWarning("Recovered incomplete provider synchronization for provider {ProviderId}", journal.ProviderId);
        }

        return assessment;
    }

    private static void BlockJournalScope(
        RecoveryAssessment assessment,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>>? knownProviderRoots,
        JournalFile journal,
        string reason)
    {
        bool validProviderId = Guid.TryParse(journal.ProviderId, out var providerId) && providerId != Guid.Empty;
        if (knownProviderRoots is not null
            && validProviderId
            && knownProviderRoots.TryGetValue(journal.ProviderId, out _))
        {
            assessment.AddProviderBlock(journal.ProviderId, reason);
        }

        if (knownProviderRoots is not null)
        {
            var overlapping = GetOverlappingProviderIds(knownProviderRoots, journal.Roots);
            if (overlapping.Count > 0)
            {
                foreach (string providerIdValue in overlapping)
                {
                    assessment.AddProviderBlock(providerIdValue, reason);
                }

                return;
            }
        }

        if (knownProviderRoots is not null
            && validProviderId
            && knownProviderRoots.ContainsKey(journal.ProviderId))
        {
            return;
        }

        assessment.SetGlobalBlock(reason);
    }

    private static IReadOnlyCollection<string> GetOverlappingProviderIds(
        IReadOnlyDictionary<string, IReadOnlyCollection<string>> knownProviderRoots,
        IEnumerable<string>? journalRoots)
    {
        if (journalRoots is null)
        {
            return Array.Empty<string>();
        }

        var roots = journalRoots.Select(NormalizeRoot).Where(root => root.Length > 0).ToArray();
        var overlapping = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (providerId, providerRoots) in knownProviderRoots)
        {
            foreach (string providerRoot in providerRoots)
            {
                string normalizedProviderRoot = NormalizeRoot(providerRoot);
                if (normalizedProviderRoot.Length == 0)
                {
                    continue;
                }

                foreach (string journalRoot in roots)
                {
                    if (RootsOverlap(normalizedProviderRoot, journalRoot))
                    {
                        overlapping.Add(providerId);
                        break;
                    }
                }
            }
        }

        return overlapping;
    }

    private static string NormalizeRoot(string? root)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return string.Empty;
        }

        try
        {
            string full = Path.GetFullPath(root);
            if (OperatingSystem.IsWindows())
            {
                return full.TrimEnd('\\', '/');
            }

            return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return string.Empty;
        }
    }

    private static bool RootsOverlap(string first, string second)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (string.Equals(first, second, comparison))
        {
            return true;
        }

        char separator = Path.DirectorySeparatorChar;
        string firstPrefix = first + separator;
        string secondPrefix = second + separator;
        return first.StartsWith(secondPrefix, comparison) || second.StartsWith(firstPrefix, comparison);
    }

    private static async Task WriteManualRecoveryMarkerAsync(
        string journalPath,
        string diagnostic,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            await File.WriteAllTextAsync(
                journalPath + ".manual-recovery",
                diagnostic,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogError(
                ex,
                "Could not write the manual recovery marker for {Journal}; the journal remains unresolved and synchronization is blocked",
                Path.GetFileName(journalPath));
        }
    }

    private bool ReconcileCrashOperation(JournalOperation operation)
    {
        try
        {
            if (operation.Kind == "Replace")
            {
                string destination = ResolveRelative(operation.Destination);
                if (File.Exists(destination))
                {
                    string currentHash = Hash(destination);
                    if (operation.AfterHash is not null
                        && string.Equals(currentHash, operation.AfterHash, StringComparison.OrdinalIgnoreCase))
                    {
                        operation.Applied = true;
                        operation.Phase = "Applied";
                        return true;
                    }

                    if (operation.BeforeHash is not null
                        && string.Equals(currentHash, operation.BeforeHash, StringComparison.OrdinalIgnoreCase))
                    {
                        operation.Phase = "NoMutation";
                        return false;
                    }

                    _journal.State = "ManualRecoveryRequired";
                    return false;
                }

                operation.Phase = "NoMutation";
                return false;
            }

            if (operation.Kind == "Delete")
            {
                string destination = ResolveRelative(operation.Destination);
                if (!File.Exists(destination))
                {
                    if (!string.IsNullOrEmpty(operation.Backup))
                    {
                        string backup = ResolveBackup(operation.Backup);
                        if (File.Exists(backup) && ValidateBackupHash(backup, operation.BackupHash))
                        {
                            operation.Applied = true;
                            operation.Phase = "Applied";
                            return true;
                        }
                    }

                    _journal.State = "ManualRecoveryRequired";
                    return false;
                }

                if (operation.BeforeHash is not null
                    && string.Equals(Hash(destination), operation.BeforeHash, StringComparison.OrdinalIgnoreCase))
                {
                    operation.Phase = "NoMutation";
                    return false;
                }

                _journal.State = "ManualRecoveryRequired";
                return false;
            }

            if (operation.Kind == "Move")
            {
                string source = ResolveRelative(operation.Source);
                string destination = ResolveRelative(operation.Destination);
                if (File.Exists(destination))
                {
                    string destinationHash = Hash(destination);
                    if ((operation.AfterHash is not null
                            && string.Equals(destinationHash, operation.AfterHash, StringComparison.OrdinalIgnoreCase))
                        || (operation.BeforeHash is not null
                            && !File.Exists(source)
                            && string.Equals(destinationHash, operation.BeforeHash, StringComparison.OrdinalIgnoreCase)))
                    {
                        operation.Applied = true;
                        operation.Phase = "Applied";
                        return true;
                    }

                    if (operation.BackupHash is not null
                        && string.Equals(destinationHash, operation.BackupHash, StringComparison.OrdinalIgnoreCase)
                        && File.Exists(source))
                    {
                        operation.Phase = "NoMutation";
                        return false;
                    }

                    _journal.State = "ManualRecoveryRequired";
                    return false;
                }

                if (File.Exists(source)
                    && operation.BeforeHash is not null
                    && string.Equals(Hash(source), operation.BeforeHash, StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrEmpty(operation.Backup))
                    {
                        string destinationBackup = ResolveBackup(operation.Backup);
                        if (File.Exists(destinationBackup) && ValidateBackupHash(destinationBackup, operation.BackupHash))
                        {
                            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                            CopyPreservingTimestamp(destinationBackup, destination);
                        }
                        else
                        {
                            _journal.State = "ManualRecoveryRequired";
                            return false;
                        }
                    }

                    operation.Phase = "NoMutation";
                    return false;
                }

                _journal.State = "ManualRecoveryRequired";
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal.State = "ManualRecoveryRequired";
        }

        return false;
    }

    private async Task RestoreCapturedFilesAsync(CancellationToken cancellationToken)
    {
        foreach (CapturedFile capture in _journal.CapturedFiles.OrderByDescending(capture => capture.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string destination = !string.IsNullOrEmpty(capture.AbsolutePath)
                ? capture.AbsolutePath
                : ResolveRelative(capture.RelativePath);
            string backup = ResolveBackup(capture.Backup);
            bool hadOperation = _journal.Operations.Any(operation =>
                string.Equals(operation.Destination, capture.RelativePath, StringComparison.OrdinalIgnoreCase)
                || string.Equals(operation.Source, capture.RelativePath, StringComparison.OrdinalIgnoreCase));

            if (!capture.ExistedBefore)
            {
                if (File.Exists(destination))
                {
                    if (!hadOperation)
                    {
                        _journal.State = "ManualRecoveryRequired";
                    }
                }

                continue;
            }

            if (!File.Exists(backup))
            {
                _journal.State = "ManualRecoveryRequired";
                continue;
            }

            if (!ValidateBackupHash(backup, capture.Hash))
            {
                _journal.State = "ManualRecoveryRequired";
                continue;
            }

            if (File.Exists(destination))
            {
                if (!hadOperation && string.Equals(Hash(destination), capture.Hash, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (hadOperation)
                {
                    continue;
                }

                _journal.State = "ManualRecoveryRequired";
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            CopyPreservingTimestamp(backup, destination);
            SetPrivateFilePermissions(destination);
        }
    }

    private void RestoreCapturedDirectories()
    {
        foreach (CapturedDirectory manifest in _journal.CapturedDirectories)
        {
            if (!Directory.Exists(manifest.DirectoryPath))
            {
                continue;
            }

            foreach (CapturedFile capture in manifest.Files)
            {
                string destination = Path.Combine(manifest.DirectoryPath, Path.GetFileName(capture.RelativePath));
                string backup = ResolveBackup(capture.Backup);
                if (!File.Exists(destination))
                {
                    if (File.Exists(backup) && ValidateBackupHash(backup, capture.Hash))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                        CopyPreservingTimestamp(backup, destination);
                    }
                    else
                    {
                        _journal.State = "ManualRecoveryRequired";
                    }
                }
                else if (!string.Equals(Hash(destination), capture.Hash, StringComparison.OrdinalIgnoreCase))
                {
                    _journal.State = "ManualRecoveryRequired";
                }
            }
        }
    }

    private void CaptureFile(Dictionary<string, CapturedFile> captures, string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        string relative = MakeRelative(path);
        string backup = AddCaptureBackupPath(relative);
        Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
        CopyPreservingTimestamp(path, backup);
        if (File.Exists(path))
        {
            try
            {
                File.SetLastWriteTimeUtc(backup, File.GetLastWriteTimeUtc(path));
            }
            catch (IOException)
            {
            }
        }

        SetPrivateFilePermissions(backup);
        captures[relative] = new CapturedFile
        {
            AbsolutePath = Path.GetFullPath(path),
            RelativePath = relative,
            Backup = MakeRelativeBackup(backup),
            Hash = Hash(path),
            ExistedBefore = true,
        };
    }

    internal void CaptureExistingFile(string path)
    {
        CaptureExistingFile(path, CancellationToken.None);
    }

    internal void CaptureExistingFile(string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var gate = MutationGate;
        gate.Wait(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!File.Exists(path))
            {
                string relative = MakeRelative(path);
                _journal.CapturedFiles.Add(new CapturedFile
                {
                    AbsolutePath = Path.GetFullPath(path),
                    RelativePath = relative,
                    Backup = string.Empty,
                    Hash = string.Empty,
                    ExistedBefore = false,
                });
                PersistSyncCore();
                return;
            }

            var captures = new Dictionary<string, CapturedFile>(StringComparer.OrdinalIgnoreCase);
            CaptureFile(captures, path);
            foreach (var capture in captures.Values)
            {
                cancellationToken.ThrowIfCancellationRequested();
                _journal.CapturedFiles.RemoveAll(item => string.Equals(item.RelativePath, capture.RelativePath, StringComparison.OrdinalIgnoreCase));
                _journal.CapturedFiles.Add(capture);
            }

            PersistSyncCore();
        }
        finally
        {
            gate.Release();
        }
    }

    internal void CaptureExistingDirectory(string directory, string pattern)
    {
        CaptureExistingDirectory(directory, pattern, CancellationToken.None);
    }

    internal void CaptureExistingDirectory(string directory, string pattern, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var gate = MutationGate;
        gate.Wait(cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Directory.Exists(directory))
            {
                return;
            }

            var manifest = new CapturedDirectory
            {
                DirectoryPath = Path.GetFullPath(directory),
                Pattern = pattern,
                Files = new List<CapturedFile>(),
            };

            foreach (string path in Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string relative = MakeRelative(path);
                string backup = AddCaptureBackupPath(relative);
                Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
                CopyPreservingTimestamp(path, backup);
                SetPrivateFilePermissions(backup);
                var capture = new CapturedFile
                {
                    RelativePath = relative,
                    Backup = MakeRelativeBackup(backup),
                    Hash = Hash(path),
                    ExistedBefore = true,
                };
                manifest.Files.Add(capture);
            }

            _journal.CapturedDirectories.RemoveAll(item =>
                string.Equals(item.DirectoryPath, manifest.DirectoryPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.Pattern, manifest.Pattern, StringComparison.Ordinal));
            _journal.CapturedDirectories.Add(manifest);
            PersistSyncCore();
        }
        finally
        {
            gate.Release();
        }
    }

    private string MakeRelative(string path)
    {
        for (int i = 0; i < _journal.Roots.Length; i++)
        {
            string root = _journal.Roots[i];
            string fullRoot = Path.GetFullPath(root);
            string fullPath = Path.GetFullPath(path);
            if (fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return i.ToString(CultureInfo.InvariantCulture) + "/" + fullPath[(fullRoot.Length + 1)..].Replace('\\', '/');
            }
        }

        return "external/" + Path.GetFileName(path);
    }

    private string ResolveRelative(string? relative)
    {
        if (string.IsNullOrEmpty(relative))
        {
            throw new InvalidOperationException("A journal operation has no destination.");
        }

        string[] parts = relative.Split('/', 2);
        if (parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int index)
            && index >= 0
            && index < _journal.Roots.Length)
        {
            return Path.Combine(_journal.Roots[index], parts[1].Replace('/', Path.DirectorySeparatorChar));
        }

        if (relative.StartsWith("external/", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("A journal operation targeted a path outside provider roots.");
        }

        return Path.Combine(_journal.Roots.First(), relative.Replace('/', Path.DirectorySeparatorChar));
    }

    private static bool MakeRootRelativeCandidate(string root, string relative)
        => !string.IsNullOrEmpty(relative) && !Path.IsPathRooted(relative);

    private string AddBackupPath(string relative)
    {
        string safe = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(relative))).ToLowerInvariant();
        return Path.Combine(_backupDirectory, safe);
    }

    private string AddCaptureBackupPath(string relative)
    {
        string safe = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(relative))).ToLowerInvariant();
        return Path.Combine(_backupDirectory, "captures", safe);
    }

    private string MakeRelativeBackup(string backup)
        => Path.GetRelativePath(_backupDirectory, backup).Replace('\\', '/');

    private string ResolveBackup(string relative)
        => Path.Combine(_backupDirectory, relative.Replace('/', Path.DirectorySeparatorChar));

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static bool ValidateBackupHash(string backupPath, string? expectedHash)
        => !string.IsNullOrEmpty(expectedHash)
            && expectedHash.Length == 64
            && expectedHash.All(Uri.IsHexDigit)
            && string.Equals(Hash(backupPath), expectedHash, StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> NormalizeCategoryKeys(
        string? categoryKey,
        IEnumerable<string>? categoryKeys)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(categoryKey))
        {
            keys.Add(categoryKey);
        }

        if (categoryKeys is not null)
        {
            foreach (string key in categoryKeys)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    keys.Add(key);
                }
            }
        }

        return keys;
    }

    private static bool ValidateJournal(JournalFile journal)
    {
        if (journal.Version != CurrentVersion
            || !Guid.TryParse(journal.ProviderId, out var providerId)
            || providerId == Guid.Empty
            || journal.Generation <= 0
            || journal.State is not ("Pending" or "Applying" or "Partial" or "Committing" or "Finalizing" or "RollingBack" or "Recovered" or "Committed" or "ManualRecoveryRequired")
            || journal.Roots is null
            || journal.Roots.Length == 0
            || journal.CapturedFiles is null
            || journal.CapturedDirectories is null
            || journal.Operations is null)
        {
            return false;
        }

        foreach (string root in journal.Roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            {
                return false;
            }
        }

        foreach (CapturedFile capture in journal.CapturedFiles)
        {
            if (!IsSafeRelative(capture.RelativePath)
                || (capture.ExistedBefore
                    && (string.IsNullOrEmpty(capture.Backup)
                        || !IsSafeRelative(capture.Backup)
                        || !IsHash(capture.Hash))))
            {
                return false;
            }
        }

        foreach (CapturedDirectory manifest in journal.CapturedDirectories)
        {
            if (string.IsNullOrWhiteSpace(manifest.DirectoryPath)
                || !Path.IsPathFullyQualified(manifest.DirectoryPath)
                || string.IsNullOrWhiteSpace(manifest.Pattern)
                || manifest.Files is null)
            {
                return false;
            }

            foreach (CapturedFile capture in manifest.Files)
            {
                if (string.IsNullOrEmpty(capture.Backup)
                    || !IsSafeRelative(capture.Backup)
                    || !IsHash(capture.Hash))
                {
                    return false;
                }
            }
        }

        foreach (JournalOperation operation in journal.Operations)
        {
            if (operation.Kind is not ("Replace" or "Delete" or "Move")
                || operation.Phase is not ("Planned" or "Applying" or "Applied" or "NoMutation")
                || !IsSafeRelative(operation.Destination)
                || (operation.Source is not null && !IsSafeRelative(operation.Source))
                || (operation.Backup is not null && !IsSafeRelative(operation.Backup))
                || (operation.SourceBackup is not null && !IsSafeRelative(operation.SourceBackup)))
            {
                return false;
            }

            if ((operation.Backup is not null && !IsHash(operation.BackupHash))
                || (operation.SourceBackup is not null && !IsHash(operation.SourceBackupHash))
                || (operation.BeforeHash is not null && !IsHash(operation.BeforeHash))
                || (operation.AfterHash is not null && !IsHash(operation.AfterHash)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSafeRelative(string? relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative))
        {
            return false;
        }

        string[] parts = relative.Replace('\\', '/').Split('/');
        return parts.All(part =>
            !string.IsNullOrEmpty(part)
            && !part.Equals(".", StringComparison.Ordinal)
            && !part.Equals("..", StringComparison.Ordinal));
    }

    private static bool IsHash(string? hash)
        => hash is not null
            && hash.Length == 64
            && hash.All(Uri.IsHexDigit);

    private static void CopyPreservingTimestamp(string source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, overwrite: true);
        try
        {
            File.SetLastWriteTimeUtc(destination, File.GetLastWriteTimeUtc(source));
        }
        catch (IOException)
        {
        }
    }

    private async Task PersistAsyncCore(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string temporary = _journalPath + ".tmp-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        try
        {
            await File.WriteAllTextAsync(
                temporary,
                JsonConvert.SerializeObject(_journal, Formatting.Indented),
                cancellationToken).ConfigureAwait(false);
            File.Move(temporary, _journalPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }

        SetPrivateFilePermissions(_journalPath);
    }

    private void PersistSyncCore()
    {
        string temporary = _journalPath + ".tmp-" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        try
        {
            File.WriteAllText(temporary, JsonConvert.SerializeObject(_journal, Formatting.Indented));
            File.Move(temporary, _journalPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                File.Delete(temporary);
            }
        }

        SetPrivateFilePermissions(_journalPath);
    }

    private static void SetPrivateDirectoryPermissions(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "chmod",
                    ArgumentList = { "700", path },
                    UseShellExecute = false,
                    CreateNoWindow = true,
                })?.WaitForExit();
            }
            catch
            {
            }
        }
    }

    private static void SetPrivateFilePermissions(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "chmod",
                    ArgumentList = { "600", path },
                    UseShellExecute = false,
                    CreateNoWindow = true,
                })?.WaitForExit();
            }
            catch
            {
            }
        }
    }

    internal sealed class RecoveryAssessment
    {
        private readonly Dictionary<string, string> _providerReasons =
            new(StringComparer.OrdinalIgnoreCase);

        internal string? GlobalBlockReason { get; private set; }

        internal IReadOnlyDictionary<string, string> ProviderReasons => _providerReasons;

        internal IReadOnlyCollection<string> BlockedProviderIds =>
            _providerReasons.Keys.ToArray();

        internal bool RequiresManualRecovery =>
            !string.IsNullOrEmpty(GlobalBlockReason) || _providerReasons.Count > 0;

        internal void SetGlobalBlock(string reason)
        {
            if (string.IsNullOrEmpty(GlobalBlockReason))
            {
                GlobalBlockReason = reason;
            }
        }

        internal void AddProviderBlock(string providerId, string reason)
        {
            if (_providerReasons.TryGetValue(providerId, out var existing))
            {
                _providerReasons[providerId] = string.IsNullOrEmpty(existing)
                    ? reason
                    : existing + "; " + reason;
            }
            else
            {
                _providerReasons.Add(providerId, reason);
            }
        }

        internal bool IsProviderBlocked(string providerId)
            => _providerReasons.ContainsKey(providerId);
    }

    private sealed class JournalFile
    {
        [JsonProperty(Required = Required.Always)]
        public int Version { get; set; }

        [JsonProperty(Required = Required.Always)]
        public string ProviderId { get; set; } = string.Empty;

        [JsonProperty(Required = Required.Always)]
        public long Generation { get; set; }

        [JsonProperty(Required = Required.Always)]
        public string State { get; set; } = "Pending";

        [JsonProperty(Required = Required.Always)]
        public string[] Roots { get; set; } = [];

        [JsonProperty(Required = Required.Always)]
        public List<CapturedFile> CapturedFiles { get; set; } = new();

        [JsonProperty(Required = Required.Always)]
        public List<CapturedDirectory> CapturedDirectories { get; set; } = new();

        [JsonProperty(Required = Required.Always)]
        public List<JournalOperation> Operations { get; set; } = new();

        [JsonProperty(Required = Required.Always)]
        public HashSet<string> CompletedCategories { get; set; } = new();

        [JsonProperty(Required = Required.Always)]
        public HashSet<string> FailedCategories { get; set; } = new();

        [JsonExtensionData]
        public IDictionary<string, JToken>? ExtensionData { get; set; }
    }

    private sealed class CapturedFile
    {
        public string? AbsolutePath { get; set; }

        [JsonProperty(Required = Required.Always)]
        public string RelativePath { get; set; } = string.Empty;

        [JsonProperty(Required = Required.Always)]
        public string Backup { get; set; } = string.Empty;

        [JsonProperty(Required = Required.Always)]
        public string Hash { get; set; } = string.Empty;

        [JsonProperty(Required = Required.Always)]
        public bool ExistedBefore { get; set; } = true;
    }

    private sealed class CapturedDirectory
    {
        [JsonProperty(Required = Required.Always)]
        public string DirectoryPath { get; set; } = string.Empty;

        [JsonProperty(Required = Required.Always)]
        public string Pattern { get; set; } = string.Empty;

        [JsonProperty(Required = Required.Always)]
        public List<CapturedFile> Files { get; set; } = new();
    }

    private sealed class JournalOperation
    {
        [JsonProperty(Required = Required.Always)]
        public string Kind { get; set; } = string.Empty;

        public string? Source { get; set; }

        [JsonProperty(Required = Required.Always)]
        public string Destination { get; set; } = string.Empty;

        public string? Backup { get; set; }

        public string? BackupHash { get; set; }

        public string? SourceBackup { get; set; }

        public string? SourceBackupHash { get; set; }

        public string? BeforeHash { get; set; }

        public string? AfterHash { get; set; }

        public string? CategoryKey { get; set; }

        public HashSet<string> CategoryKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        [JsonProperty(Required = Required.Always)]
        public string Phase { get; set; } = "Planned";

        [JsonProperty(Required = Required.Always)]
        public bool Applied { get; set; }
    }
}
