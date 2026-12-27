// Copyright (C) 2024  Roland Breitschaft

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.

// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Configuration;
using MediaBrowser.Controller;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Persistent, bounded storage for validated external XMLTV documents.
/// </summary>
public sealed partial class ExternalXmltvCacheStore : IDisposable
{
    /// <summary>
    /// Maximum compressed XMLTV document size stored for one source.
    /// </summary>
    public const long MaxDocumentBytes = 256L * 1024 * 1024;

    private const long MaxCacheBytes = 512L * 1024 * 1024;
    private const long MaxStagingBytes = MaxDocumentBytes;
    private const int MaxCacheEntries = 128;
    private const int KeyBytes = 32;
    private const string KeyFileName = "cache-key.bin";
    private static readonly SemaphoreSlim KeyLock = new(1, 1);
    private static readonly SemaphoreSlim StagingQuotaLock = new(1, 1);
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    private readonly string _rootPath;
    private readonly ILogger<ExternalXmltvCacheStore> _logger;
    private readonly bool _preserveExistingEntries;
    private readonly SemaphoreSlim _fileLock = new(1, 1);
    private byte[]? _fingerprintKey;
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="ExternalXmltvCacheStore"/> class.
    /// </summary>
    /// <param name="appPaths">Jellyfin application paths.</param>
    /// <param name="logger">Logger.</param>
    public ExternalXmltvCacheStore(IServerApplicationPaths appPaths, ILogger<ExternalXmltvCacheStore> logger)
        : this(Path.Combine(appPaths.DataPath, "xtream-library", "external-xmltv-cache"), logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ExternalXmltvCacheStore"/> class with an explicit root directory.
    /// </summary>
    /// <param name="rootPath">The plugin-owned cache directory.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="preserveExistingEntries">Fail on quota exhaustion rather than evict another source.</param>
    public ExternalXmltvCacheStore(string rootPath, ILogger<ExternalXmltvCacheStore> logger, bool preserveExistingEntries = false)
    {
        _rootPath = Path.GetFullPath(rootPath);
        _logger = logger;
        _preserveExistingEntries = preserveExistingEntries;
    }

    /// <summary>
    /// Gets the owned cache directory.
    /// </summary>
    public string RootPath => _rootPath;

    /// <summary>
    /// Creates a unique staging file inside the owned cache directory.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The staging path.</returns>
    public async Task<ExternalXmltvStagingLease> CreateStagingFileAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        EnsureDirectory();
        await StagingQuotaLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var quotaLock = (await AcquireStagingQuotaFileLockAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
            long stagingBytesReserved = await RemoveInactiveStagingFilesAsync(cancellationToken).ConfigureAwait(false);
            if (stagingBytesReserved > MaxStagingBytes - MaxDocumentBytes)
            {
                throw new IOException("The external XMLTV staging quota is full.");
            }

            var fileId = Guid.NewGuid().ToString("N");
            var path = Path.Combine(_rootPath, ".stage-" + fileId + ".tmp");
            var lockPath = Path.Combine(_rootPath, ".stage-" + fileId + ".lock");
            var lockOptions = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough,
            };
            if (!OperatingSystem.IsWindows())
            {
                lockOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            var stageLock = new FileStream(lockPath, lockOptions);
            try
            {
                var stageOptions = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                };
                if (!OperatingSystem.IsWindows())
                {
                    stageOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                var stageStream = new FileStream(path, stageOptions);
                await using (stageStream.ConfigureAwait(false))
                {
                    await stageStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                return new ExternalXmltvStagingLease(path, lockPath, _rootPath, stageLock);
            }
            catch
            {
                await stageLock.DisposeAsync().ConfigureAwait(false);
                TryDeleteOwnedFile(path);
                TryDeleteOwnedFile(lockPath);
                throw;
            }
        }
        finally
        {
            StagingQuotaLock.Release();
        }
    }

    /// <summary>
    /// Finds and verifies the most recently validated document for a source and exact URL.
    /// </summary>
    /// <param name="source">The configured source.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The cache entry, or null if no usable entry exists.</returns>
    public async Task<ExternalXmltvCacheEntry?> FindAsync(
        ExternalXmltvSource source,
        CancellationToken cancellationToken)
    {
        EnsureDirectory();
        var prefix = await GetSourcePrefixAsync(source, cancellationToken).ConfigureAwait(false);
        var candidates = Directory.EnumerateFiles(_rootPath, prefix + "*.xmltv")
            .Select(path => new FileInfo(path))
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ToList();

        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!CacheFileNameRegex().IsMatch(candidate.Name))
            {
                continue;
            }

            if (!TryGetContentHash(candidate.Name, prefix, out var expectedHash)
                || candidate.Length <= 0
                || candidate.Length > MaxDocumentBytes)
            {
                TryDeleteOwnedFile(candidate.FullName);
                continue;
            }

            var actualHash = await ComputeFileHashAsync(candidate.FullName, cancellationToken).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(
                    Convert.FromHexString(expectedHash),
                    Convert.FromHexString(actualHash)))
            {
                _logger.LogWarning("Discarding corrupted external XMLTV cache entry for source {SourceId}", source.SourceId);
                TryDeleteOwnedFile(candidate.FullName);
                continue;
            }

            return new ExternalXmltvCacheEntry(
                candidate.FullName,
                candidate.Length,
                candidate.LastWriteTimeUtc);
        }

        return null;
    }

    /// <summary>
    /// Atomically promotes a fully fetched and validated staging document.
    /// </summary>
    /// <param name="source">The configured source.</param>
    /// <param name="stagingPath">The validated staging file.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The promoted cache entry.</returns>
    public async Task<ExternalXmltvCacheEntry> PromoteAsync(
        ExternalXmltvSource source,
        string stagingPath,
        CancellationToken cancellationToken)
    {
        var fullStagingPath = Path.GetFullPath(stagingPath);
        if (!string.Equals(Path.GetDirectoryName(fullStagingPath), _rootPath, PathComparison)
            || !Path.GetFileName(fullStagingPath).StartsWith(".stage-", StringComparison.Ordinal)
            || !File.Exists(fullStagingPath))
        {
            throw new InvalidOperationException("The XMLTV staging file is not owned by the cache store.");
        }

        var fileInfo = new FileInfo(fullStagingPath);
        if (fileInfo.Length <= 0 || fileInfo.Length > MaxDocumentBytes)
        {
            throw new InvalidDataException("The XMLTV document exceeds the persistent cache size limit.");
        }

        var contentHash = await ComputeFileHashAsync(fullStagingPath, cancellationToken).ConfigureAwait(false);
        var prefix = await GetSourcePrefixAsync(source, cancellationToken).ConfigureAwait(false);
        var finalPath = Path.Combine(_rootPath, prefix + contentHash + ".xmltv");

        await _fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool finalEntryExists = File.Exists(finalPath);
            await MakeRoomAsync(
                finalEntryExists ? 0 : fileInfo.Length,
                finalEntryExists ? 0 : 1,
                prefix,
                cancellationToken).ConfigureAwait(false);
            File.SetLastWriteTimeUtc(fullStagingPath, DateTime.UtcNow);

            if (File.Exists(finalPath))
            {
                File.SetLastWriteTimeUtc(finalPath, DateTime.UtcNow);
                File.Delete(fullStagingPath);
            }
            else
            {
                File.Move(fullStagingPath, finalPath);
            }

            var sourceKeyPrefix = prefix[..65];
            try
            {
                foreach (var oldEntry in Directory.EnumerateFiles(_rootPath, sourceKeyPrefix + "*.xmltv"))
                {
                    if (!string.Equals(oldEntry, finalPath, PathComparison)
                        && CacheFileNameRegex().IsMatch(Path.GetFileName(oldEntry)))
                    {
                        TryDeleteOwnedFile(oldEntry);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("Could not prune old external XMLTV cache entries");
            }

            return new ExternalXmltvCacheEntry(finalPath, fileInfo.Length, DateTime.UtcNow);
        }
        finally
        {
            _fileLock.Release();
        }
    }

    /// <summary>
    /// Deletes validated cache files for sources no longer enabled.
    /// </summary>
    /// <param name="sources">The currently enabled sources.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task PruneAsync(
        IEnumerable<ExternalXmltvSource> sources,
        CancellationToken cancellationToken)
    {
        EnsureDirectory();
        var activeKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            activeKeys.Add(await GetSourceKeyAsync(source.SourceId, cancellationToken).ConfigureAwait(false));
        }

        await StagingQuotaLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var quotaLock = await AcquireStagingQuotaFileLockAsync(cancellationToken).ConfigureAwait(false);
            await using (quotaLock.ConfigureAwait(false))
            {
                _ = await RemoveInactiveStagingFilesAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            StagingQuotaLock.Release();
        }

        await _fileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var file in Directory.EnumerateFiles(_rootPath))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(file);
                if (!CacheFileNameRegex().IsMatch(name))
                {
                    continue;
                }

                var sourceKey = name[..64];
                if (!activeKeys.Contains(sourceKey))
                {
                    TryDeleteOwnedFile(file);
                }
            }
        }
        finally
        {
            _fileLock.Release();
        }
    }

    /// <summary>
    /// Deletes an invalid entry if it belongs to this cache.
    /// </summary>
    /// <param name="path">The cache path.</param>
    public void DeleteOwnedEntry(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (string.Equals(Path.GetDirectoryName(fullPath), _rootPath, PathComparison)
            && CacheFileNameRegex().IsMatch(Path.GetFileName(fullPath)))
        {
            TryDeleteOwnedFile(fullPath);
        }
    }

    /// <summary>
    /// Deletes an owned temporary staging file and releases its active-file lease.
    /// </summary>
    /// <param name="lease">The staging-file lease.</param>
    public void DeleteStagingFile(ExternalXmltvStagingLease lease)
    {
        if (!lease.BelongsTo(_rootPath))
        {
            return;
        }

        TryDeleteOwnedFile(lease.Path);
        ReleaseStagingLease(lease);
    }

    /// <summary>
    /// Releases the active-file lease after its staging file has been promoted.
    /// </summary>
    /// <param name="lease">The staging-file lease.</param>
    public void ReleaseStagingLease(ExternalXmltvStagingLease lease)
    {
        if (!lease.BelongsTo(_rootPath))
        {
            return;
        }

        lease.Dispose();
        TryDeleteOwnedFile(lease.LockPath);
    }

    /// <summary>
    /// Opens a validated cache entry for sequential reading.
    /// </summary>
    /// <param name="entry">The cache entry.</param>
    /// <returns>A readable stream.</returns>
    public FileStream OpenRead(ExternalXmltvCacheEntry entry)
    {
        return new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _fileLock.Dispose();
            if (_fingerprintKey != null)
            {
                CryptographicOperations.ZeroMemory(_fingerprintKey);
                _fingerprintKey = null;
            }
        }
    }

    private void EnsureDirectory()
    {
        Directory.CreateDirectory(_rootPath);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_rootPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private async Task<FileStream> AcquireStagingQuotaFileLockAsync(CancellationToken cancellationToken)
    {
        var path = Path.Combine(_rootPath, ".staging-quota.lock");
        for (int attempt = 0; attempt < 100; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < 99)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
            }
        }

        throw new IOException("Could not acquire the external XMLTV staging quota lock.");
    }

    private async Task<long> RemoveInactiveStagingFilesAsync(CancellationToken cancellationToken)
    {
        long activeStagingBytesReserved = 0;
        foreach (var stagingPath in Directory.EnumerateFiles(_rootPath, ".stage-*.tmp"))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(stagingPath);
            if (name.StartsWith(".stage-key-", StringComparison.Ordinal))
            {
                continue;
            }

            var lockPath = Path.ChangeExtension(stagingPath, ".lock");
            FileStream? stagingLock = null;
            try
            {
                stagingLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                activeStagingBytesReserved = Math.Min(
                    MaxStagingBytes,
                    activeStagingBytesReserved + MaxDocumentBytes);
                continue;
            }
            finally
            {
                if (stagingLock != null)
                {
                    await stagingLock.DisposeAsync().ConfigureAwait(false);
                }
            }

            if (!TryDeleteOwnedFile(stagingPath) || !TryDeleteOwnedFile(lockPath))
            {
                activeStagingBytesReserved = Math.Min(
                    MaxStagingBytes,
                    activeStagingBytesReserved + MaxDocumentBytes);
            }
        }

        return activeStagingBytesReserved;
    }

    private Task MakeRoomAsync(
        long incomingBytes,
        int incomingEntries,
        string currentSourcePrefix,
        CancellationToken cancellationToken)
    {
        var entries = Directory.EnumerateFiles(_rootPath, "*.xmltv")
            .Where(path => CacheFileNameRegex().IsMatch(Path.GetFileName(path)))
            .Select(path => new FileInfo(path))
            .OrderBy(file => file.LastWriteTimeUtc)
            .ToList();
        long totalBytes = entries.Sum(file => file.Length);
        int totalEntries = entries.Count;

        if (_preserveExistingEntries && incomingEntries > 0)
        {
            var sourceKeyPrefix = currentSourcePrefix[..65];
            foreach (var existing in entries.Where(file => file.Name.StartsWith(sourceKeyPrefix, PathComparison)))
            {
                totalBytes -= existing.Length;
                totalEntries--;
            }
        }

        foreach (var entry in entries)
        {
            if (totalBytes + incomingBytes <= MaxCacheBytes
                && totalEntries + incomingEntries <= MaxCacheEntries)
            {
                break;
            }

            if (_preserveExistingEntries)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (entry.Name.StartsWith(currentSourcePrefix, PathComparison))
            {
                continue;
            }

            if (TryDeleteOwnedFile(entry.FullName))
            {
                totalBytes -= entry.Length;
                totalEntries--;
            }
        }

        if (totalBytes + incomingBytes > MaxCacheBytes
            || totalEntries + incomingEntries > MaxCacheEntries)
        {
            throw new IOException("The external XMLTV disk cache is full.");
        }

        return Task.CompletedTask;
    }

    private async Task<string> GetSourcePrefixAsync(ExternalXmltvSource source, CancellationToken cancellationToken)
    {
        var sourceKey = await GetSourceKeyAsync(source.SourceId, cancellationToken).ConfigureAwait(false);
        var key = await GetFingerprintKeyAsync(cancellationToken).ConfigureAwait(false);
        var urlBytes = Encoding.UTF8.GetBytes(source.SourceUrl ?? string.Empty);
        using var hmac = new HMACSHA256(key);
        var urlFingerprint = Convert.ToHexString(hmac.ComputeHash(urlBytes)).ToLowerInvariant();
        CryptographicOperations.ZeroMemory(urlBytes);
        return sourceKey + "_" + urlFingerprint + "_";
    }

    private Task<string> GetSourceKeyAsync(string sourceId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceId))).ToLowerInvariant());
    }

    private async Task<byte[]> GetFingerprintKeyAsync(CancellationToken cancellationToken)
    {
        if (_fingerprintKey != null)
        {
            return _fingerprintKey;
        }

        await KeyLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_fingerprintKey != null)
            {
                return _fingerprintKey;
            }

            EnsureDirectory();
            var keyPath = Path.Combine(_rootPath, KeyFileName);
            if (File.Exists(keyPath))
            {
                var key = await File.ReadAllBytesAsync(keyPath, cancellationToken).ConfigureAwait(false);
                if (key.Length == KeyBytes)
                {
                    _fingerprintKey = key;
                    return key;
                }

                _logger.LogWarning("Replacing invalid external XMLTV cache key");
                foreach (var file in Directory.EnumerateFiles(_rootPath)
                             .Where(path => CacheFileNameRegex().IsMatch(Path.GetFileName(path))))
                {
                    TryDeleteOwnedFile(file);
                }

                TryDeleteOwnedFile(keyPath);
            }
            else
            {
                foreach (var file in Directory.EnumerateFiles(_rootPath)
                             .Where(path => CacheFileNameRegex().IsMatch(Path.GetFileName(path))))
                {
                    TryDeleteOwnedFile(file);
                }
            }

            var newKey = RandomNumberGenerator.GetBytes(KeyBytes);
            var tempPath = Path.Combine(_rootPath, ".stage-key-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.Asynchronous | FileOptions.WriteThrough,
                };
                if (!OperatingSystem.IsWindows())
                {
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                var stream = new FileStream(tempPath, options);
                await using (stream.ConfigureAwait(false))
                {
                    await stream.WriteAsync(newKey, cancellationToken).ConfigureAwait(false);
                    await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                }

                File.Move(tempPath, keyPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    TryDeleteOwnedFile(tempPath);
                }
            }

            _fingerprintKey = newKey;
            return newKey;
        }
        finally
        {
            KeyLock.Release();
        }
    }

    private static async Task<string> ComputeFileHashAsync(string path, CancellationToken cancellationToken)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using (stream.ConfigureAwait(false))
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                hash.AppendData(buffer, 0, read);
            }

            return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        }
    }

    private static bool TryGetContentHash(string fileName, string prefix, out string hash)
    {
        hash = string.Empty;
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal)
            || !fileName.EndsWith(".xmltv", StringComparison.Ordinal))
        {
            return false;
        }

        var suffix = fileName.AsSpan(prefix.Length, fileName.Length - prefix.Length - ".xmltv".Length);
        if (suffix.Length != 64 || !IsLowerHex(suffix))
        {
            return false;
        }

        hash = suffix.ToString();
        return true;
    }

    private static bool IsLowerHex(ReadOnlySpan<char> value)
    {
        foreach (var character in value)
        {
            if (!((character >= '0' && character <= '9') || (character >= 'a' && character <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    private bool TryDeleteOwnedFile(string path)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            if (string.Equals(Path.GetDirectoryName(fullPath), _rootPath, PathComparison))
            {
                File.Delete(fullPath);
                return true;
            }

            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not remove an owned external XMLTV cache file");
            return false;
        }
    }

    [GeneratedRegex("^[0-9a-f]{64}_[0-9a-f]{64}_[0-9a-f]{64}\\.xmltv$", RegexOptions.CultureInvariant)]
    private static partial Regex CacheFileNameRegex();
}

/// <summary>
/// A persistent XMLTV file that has been hash-verified by the cache store.
/// </summary>
/// <param name="Path">The file path.</param>
/// <param name="Length">The XML document length in bytes.</param>
/// <param name="ValidatedUtc">The last successful validation time.</param>
/// <param name="StagingLease">The active staging lease, if the file is temporary.</param>
public sealed record ExternalXmltvCacheEntry(
    string Path,
    long Length,
    DateTime ValidatedUtc,
    ExternalXmltvStagingLease? StagingLease = null)
{
    /// <summary>
    /// Gets a value indicating whether this document is a temporary staging file.
    /// </summary>
    public bool IsTemporary => StagingLease != null;
}

/// <summary>
/// Holds an exclusive cross-process lease on an XMLTV staging file.
/// </summary>
public sealed class ExternalXmltvStagingLease : IDisposable
{
    private FileStream? _lockStream;

    internal ExternalXmltvStagingLease(string path, string lockPath, string rootPath, FileStream lockStream)
    {
        Path = path;
        LockPath = lockPath;
        _lockStream = lockStream;
        RootPath = rootPath;
    }

    /// <summary>
    /// Gets the staging document path.
    /// </summary>
    public string Path { get; }

    /// <summary>
    /// Gets the owned lock-file path.
    /// </summary>
    internal string LockPath { get; }

    private string RootPath { get; }

    internal bool BelongsTo(string rootPath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(RootPath, rootPath, comparison)
            && string.Equals(System.IO.Path.GetDirectoryName(Path), rootPath, comparison)
            && _lockStream != null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Interlocked.Exchange(ref _lockStream, null)?.Dispose();
    }
}

/// <summary>
/// An enabled source backed by a validated file and its extracted channel metadata.
/// </summary>
/// <param name="Source">The source settings.</param>
/// <param name="CacheEntry">The validated file.</param>
/// <param name="Channels">The extracted external channel metadata.</param>
public sealed record ExternalXmltvSourceDocument(
    ExternalXmltvSource Source,
    ExternalXmltvCacheEntry CacheEntry,
    IReadOnlyList<XmltvChannel> Channels);
