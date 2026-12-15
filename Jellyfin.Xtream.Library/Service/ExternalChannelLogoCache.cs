// Copyright (C) 2024  Roland Breitschaft
// SPDX-License-Identifier: GPL-3.0-or-later

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>A validated, persistent cache of external channel logos.</summary>
public sealed class ExternalChannelLogoCache : IDisposable
{
    private const int MaxBytes = 1024 * 1024;
    private const int MaxUrls = 12000;
    private const int MaxImages = 20000;
    private const long MaxDiskBytes = 512L * 1024 * 1024;
    private const int RecordSize = 72;
    private const int MaxRedirects = 5;
    private const int MaxPreservedStagesPerDirectory = 128;
    private static readonly TimeSpan FailureRetryDelay = TimeSpan.FromMinutes(5);
    private static readonly SemaphoreSlim Downloads = new(8, 8);
    private static readonly SemaphoreSlim Decoders = new(8, 8);
    private static readonly object RegistryLock = new();
    private static readonly object StorageLock = new();
    private static readonly Dictionary<string, StorageState> States = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, KeyState> ActiveKeys = new(StringComparer.Ordinal);
    private readonly string _rootPath;
    private readonly ILogger<ExternalChannelLogoCache> _logger;
    private readonly HttpClient _client;
    private readonly StorageState _state;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly int _imageLimit;
    private readonly int _urlLimit;
    private int _disposed;

    /// <summary>Initializes a new instance of the <see cref="ExternalChannelLogoCache"/> class.</summary>
    /// <param name="rootPath">An application-owned cache directory.</param>
    /// <param name="logger">The logger.</param>
    public ExternalChannelLogoCache(string rootPath, ILogger<ExternalChannelLogoCache> logger)
        : this(rootPath, logger, CreateHandler())
    {
    }

    internal ExternalChannelLogoCache(string rootPath, ILogger<ExternalChannelLogoCache> logger, HttpMessageHandler handler, Func<DateTimeOffset>? utcNow = null, int imageLimit = MaxImages, int urlLimit = MaxUrls)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(imageLimit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(imageLimit, MaxImages);
        ArgumentOutOfRangeException.ThrowIfLessThan(urlLimit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(urlLimit, MaxUrls);
        _rootPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        _logger = logger;
        _client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _imageLimit = imageLimit;
        _urlLimit = urlLimit;
        lock (RegistryLock)
        {
            if (!States.TryGetValue(_rootPath, out var state))
            {
                state = new StorageState(_rootPath);
                States.Add(_rootPath, state);
            }

            state.Owners++;
            _state = state;
        }
    }

    /// <summary>Refreshes a URL if due, retaining the last valid image on failure.</summary>
    /// <param name="url">HTTP or HTTPS image URL without user information.</param>
    /// <param name="interval">Minimum interval since the last successful refresh.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The current validated logo, if any.</returns>
    public Task<ExternalChannelLogo?> RefreshAsync(string url, TimeSpan interval, CancellationToken ct)
        => RefreshAsync(url, interval, null, ct);

    internal async Task<ExternalChannelLogo?> RefreshAsync(string url, TimeSpan interval, ArtworkHostBreaker? hostBreaker, CancellationToken ct)
        => await RefreshCoreAsync(url, interval, hostBreaker, null, ct).ConfigureAwait(false);

    internal Task<ExternalChannelLogo?> RefreshAsync(string url, TimeSpan interval, ArtworkHostBreaker? hostBreaker, ExternalLogoOwner owner, CancellationToken ct)
        => RefreshCoreAsync(url, interval, hostBreaker, owner, ct);

    private async Task<ExternalChannelLogo?> RefreshCoreAsync(string url, TimeSpan interval, ArtworkHostBreaker? hostBreaker, ExternalLogoOwner? owner, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!TryUrl(url, out var uri) || uri == null)
        {
            _logger.LogWarning("External logo refresh rejected: invalid URL");
            return null;
        }

        var key = Hash(Encoding.UTF8.GetBytes(url));
        string? ownerKey;
        try
        {
            ownerKey = owner == null ? null : OwnerKey(owner);
        }
        catch (ArgumentException)
        {
            _logger.LogWarning("External logo refresh rejected: invalid owner");
            return null;
        }

        long epoch;
        lock (StorageLock)
        {
            epoch = _state.Epoch;
        }

        var activeKey = _rootPath + "\n" + key;
        KeyState keyState;
        long observedGeneration;
        lock (RegistryLock)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            _state.Owners++;
            if (!ActiveKeys.TryGetValue(activeKey, out keyState!))
            {
                keyState = new KeyState();
                ActiveKeys.Add(activeKey, keyState);
            }

            keyState.Users++;
            observedGeneration = keyState.ReadGeneration();
        }

        var acquired = false;
        try
        {
            await keyState.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            acquired = true;
            var path = UrlPath(key);
            (DateTimeOffset Time, string Id)? entry;
            ExternalChannelLogo? urlLogo;
            ExternalChannelLogo? ownerFallback = null;
            lock (StorageLock)
            {
                EnsureSafeStorage();
                _state.Initialize(ct);
                LoadLedger();
                entry = ReadRecord(path);
                if (entry != null)
                {
                    TouchUrl(path, key);
                }

                if (ownerKey != null)
                {
                    var fallbackId = GetOwnerId(ownerKey);
                    ownerFallback = fallbackId == null ? null : GetById(fallbackId);
                }
                else
                {
                    if (!RegisterUse(null, epoch, key, entry, null, ct))
                    {
                        return null;
                    }
                }

                urlLogo = entry == null ? null : GetById(entry.Value.Id);
                if (ownerKey != null && ownerFallback == null && urlLogo != null
                    && !RegisterUse(ownerKey, epoch, key, entry, urlLogo, ct))
                {
                    urlLogo = null;
                }
            }

            var previous = ownerFallback ?? urlLogo;

            var now = _utcNow();
            if (keyState.ReadGeneration() != observedGeneration)
            {
                return RegisterUse(ownerKey, epoch, key, entry, urlLogo, ct) ? urlLogo ?? previous : ownerFallback;
            }

            if (urlLogo != null && entry!.Value.Time <= now
                && now - entry.Value.Time < interval)
            {
                return RegisterUse(ownerKey, epoch, key, entry, urlLogo, ct) ? urlLogo : ownerFallback;
            }

            if (IsRetryDeferred(key, now))
            {
                _logger.LogWarning("External logo refresh deferred: retry backoff");
                return previous;
            }

            if (hostBreaker?.IsSkipped(uri.Authority) == true)
            {
                RecordFailure(key);
                RecordOwnerFailure(ownerKey, epoch, key, ct);
                return previous;
            }

            try
            {
                await Downloads.WaitAsync(ct).ConfigureAwait(false);
                ExternalChannelLogo logo;
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    using var response = await FetchAsync(uri, timeout.Token).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode)
                    {
                        if ((int)response.StatusCode >= 500)
                        {
                            NoteHostFailure(hostBreaker, uri);
                        }
                        else
                        {
                            hostBreaker?.RecordAnswer(uri.Authority);
                        }

                        throw new InvalidDataException("HTTP status");
                    }

                    if (response.Content.Headers.ContentLength > MaxBytes)
                    {
                        throw new InvalidDataException("Image size");
                    }

                    var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                    await using var configuredStream = stream.ConfigureAwait(false);
                    using var buffer = new MemoryStream();
                    var chunk = new byte[8192];
                    int count;
                    while ((count = await stream.ReadAsync(chunk.AsMemory(), timeout.Token).ConfigureAwait(false)) != 0)
                    {
                        if (buffer.Length + count > MaxBytes)
                        {
                            throw new InvalidDataException("Image size");
                        }

                        await buffer.WriteAsync(chunk.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
                    }

                    logo = Validate(buffer.ToArray()) ?? throw new InvalidDataException("Image validation");
                    hostBreaker?.RecordAnswer(uri.Authority);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or SocketException or OperationCanceledException)
                {
                    NoteHostFailure(hostBreaker, uri);
                    throw;
                }
                finally
                {
                    Downloads.Release();
                }

                ct.ThrowIfCancellationRequested();
                if (!Store(path, key, logo, entry?.Id, ownerKey, epoch, ct))
                {
                    _logger.LogWarning("External logo refresh failed: cache capacity or storage");
                    RecordFailure(key);
                    RecordOwnerFailure(ownerKey, epoch, key, ct);
                    return previous;
                }

                ClearFailure(key);
                return logo;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is InvalidDataException or HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException or SocketException)
            {
                _logger.LogWarning("External logo refresh failed: {Category}", ex is InvalidDataException ? "invalid response" : "transport or storage");
                RecordFailure(key);
                RecordOwnerFailure(ownerKey, epoch, key, ct);
                return previous;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("External logo cache unavailable: storage");
            return null;
        }
        finally
        {
            if (acquired)
            {
                if (!ct.IsCancellationRequested)
                {
                    keyState.AdvanceGeneration();
                }

                keyState.Semaphore.Release();
            }

            lock (RegistryLock)
            {
                if (--keyState.Users == 0)
                {
                    ActiveKeys.Remove(activeKey);
                }

                if (--_state.Owners == 0 && States.TryGetValue(_rootPath, out var state) && ReferenceEquals(state, _state))
                {
                    States.Remove(_rootPath);
                }
            }
        }
    }

    internal DateTimeOffset NextRefreshUtc(string url, TimeSpan interval)
    {
        var key = Hash(Encoding.UTF8.GetBytes(url));
        var now = _utcNow();
        lock (StorageLock)
        {
            if (_state.Failures.TryGetValue(key, out var retryAt) && retryAt > now)
            {
                return DateTimeOffset.MaxValue;
            }
        }

        var record = ReadRecord(UrlPath(key));
        if (record == null || record.Value.Time > now)
        {
            return now;
        }

        return record.Value.Time > DateTimeOffset.MaxValue - interval
            ? DateTimeOffset.MaxValue
            : record.Value.Time + interval;
    }

    /// <summary>Finds a validated cached logo by its lowercase SHA-256 digest; never fetches remotely.</summary>
    /// <param name="id">The image digest.</param>
    /// <returns>The logo, or null if not found.</returns>
    public ExternalChannelLogo? GetById(string id)
    {
        if (!IsDigest(id))
        {
            return null;
        }

        byte[] bytes;
        try
        {
            lock (StorageLock)
            {
                EnsureSafeStorage();
                var path = ImagePath(id);
                EnsureRegularFile(path);
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (file.Length <= 0 || file.Length > MaxBytes)
                {
                    return null;
                }

                bytes = new byte[(int)file.Length];
                file.ReadExactly(bytes);
                _state.Access[id] = _utcNow();
                try
                {
                    File.SetLastWriteTimeUtc(path, _utcNow().UtcDateTime);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning("External logo access timestamp could not be saved");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (!string.Equals(Hash(bytes), id, StringComparison.Ordinal))
        {
            _logger.LogWarning("External logo cache entry rejected: checksum");
            return null;
        }

        return Validate(bytes);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _client.Dispose();
        lock (RegistryLock)
        {
            if (--_state.Owners == 0)
            {
                States.Remove(_rootPath);
            }
        }
    }

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        var b = address.GetAddressBytes();
        if (b.Length == 4)
        {
            return b[0] != 0 && b[0] != 10 && b[0] != 127 && b[0] < 224
                && !(b[0] == 100 && b[1] >= 64 && b[1] <= 127)
                && !(b[0] == 169 && b[1] == 254)
                && !(b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                && !(b[0] == 192 && (b[1] == 0 || b[1] == 168 || (b[1] == 88 && b[2] == 99)))
                && !(b[0] == 198 && (b[1] == 18 || b[1] == 19 || (b[1] == 51 && b[2] == 100)))
                && !(b[0] == 203 && b[1] == 0 && b[2] == 113);
        }

        return b.Length == 16 && (b[0] & 0xe0) == 0x20
            && !(b[0] == 0x20 && b[1] == 0x01 && b[2] <= 1)
            && !(b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8)
            && !(b[0] == 0x20 && b[1] == 0x02)
            && !(b[0] == 0x3f && b[1] == 0xff && (b[2] & 0xf0) == 0);
    }

    private void NoteHostFailure(ArtworkHostBreaker? hostBreaker, Uri uri)
    {
        if (hostBreaker?.RecordFailure(uri.Authority) == true)
        {
            _logger.LogWarning("Skipping external channel logo host after repeated download failures during this guide refresh");
        }
    }

    private static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectCallback = ConnectPublicAsync,
    };

    private static async ValueTask<Stream> ConnectPublicAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct).ConfigureAwait(false);
        foreach (var address in addresses)
        {
            if (!IsPublicAddress(address))
            {
                continue;
            }

            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, context.DnsEndPoint.Port), ct).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException)
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw new HttpRequestException("No permitted reachable address.");
    }

    private static bool TryUrl(string? value, out Uri? uri)
    {
        uri = null;
        return value != null && value.Length <= 8192
            && Uri.TryCreate(value, UriKind.Absolute, out uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && string.IsNullOrEmpty(uri.UserInfo)
            && !string.IsNullOrEmpty(uri.Host);
    }

    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private static string OwnerKey(ExternalLogoOwner owner)
    {
        ArgumentNullException.ThrowIfNull(owner);
        if (string.IsNullOrWhiteSpace(owner.SourceId) || string.IsNullOrWhiteSpace(owner.ProviderId)
            || string.IsNullOrWhiteSpace(owner.ExternalChannelId)
            || owner.SourceId.Length > 8192 || owner.ProviderId.Length > 8192 || owner.ExternalChannelId.Length > 8192)
        {
            throw new ArgumentException("Invalid external logo owner.", nameof(owner));
        }

        return Hash(Encoding.UTF8.GetBytes(owner.SourceId)) + ":"
            + Hash(Encoding.UTF8.GetBytes(owner.ProviderId)) + ":"
            + owner.StreamId.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":"
            + Hash(Encoding.UTF8.GetBytes(owner.ExternalChannelId));
    }

    private bool Admitted(string owner, long epoch)
        => epoch == _state.Epoch && (_state.Configured == null || _state.Configured.Contains(owner));

    private string? GetOwnerId(string owner)
        => _state.Ledger != null && _state.Ledger.References.TryGetValue(owner, out var reference) ? reference.Image : null;

    private bool RegisterUse(string? owner, long epoch, string url, (DateTimeOffset Time, string Id)? entry, ExternalChannelLogo? logo, CancellationToken ct)
    {
        lock (StorageLock)
        {
            if (_state.LedgerWriteFailed)
            {
                return entry != null && logo != null;
            }

            if (_state.Ledger == null || entry == null)
            {
                return true;
            }

            if (owner == null)
            {
                var changed = _state.Ledger.Urls.Remove(url) | _state.Ledger.Images.Remove(entry.Value.Id);
                if (changed)
                {
                    return SaveLedger(ct);
                }
            }
            else if (Admitted(owner, epoch) && logo?.Id == entry.Value.Id)
            {
                var reference = NewReference(url, logo.Id, entry.Value.Time);
                if (_state.Ledger.References.TryGetValue(owner, out var existing) && existing == reference)
                {
                    return true;
                }

                _state.Ledger.References[owner] = reference;
                return SaveLedger(ct);
            }

            return true;
        }
    }

    private static LogoReference NewReference(string url, string image, DateTimeOffset verified)
        => new(url, image, verified.ToUnixTimeMilliseconds(), "active", url, verified.ToUnixTimeMilliseconds());

    private void RecordOwnerFailure(string? owner, long epoch, string attemptedUrl, CancellationToken ct)
    {
        lock (StorageLock)
        {
            if (owner != null && Admitted(owner, epoch) && _state.Ledger != null
                && _state.Ledger.References.TryGetValue(owner, out var reference))
            {
                _state.Ledger.References[owner] = reference with
                {
                    Status = "last-known-good",
                    LastAttemptUrl = attemptedUrl,
                    LastAttemptAt = _utcNow().ToUnixTimeMilliseconds(),
                };
                SaveLedger(ct);
            }
        }
    }

    internal void Reconcile(IReadOnlyCollection<ExternalLogoOwner> configuredOwners, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(configuredOwners);
        ct.ThrowIfCancellationRequested();
        HashSet<string> configured;
        try
        {
            configured = configuredOwners.Select(OwnerKey).ToHashSet(StringComparer.Ordinal);
        }
        catch (ArgumentException)
        {
            _logger.LogWarning("External logo reconciliation skipped: invalid owner");
            return;
        }

        lock (RegistryLock)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            _state.Owners++;
        }

        try
        {
            lock (StorageLock)
            {
                // Advance even if storage is unavailable, so a stale download cannot recreate an owner.
                _state.Epoch++;
                _state.Configured = configured;
                try
                {
                    EnsureSafeStorage();
                    _state.Initialize(ct);
                    LoadLedger();
                    if (_state.Ledger == null)
                    {
                        return;
                    }

                    if (!LedgerUnchanged())
                    {
                        _state.Ledger = null;
                        _state.LedgerWriteFailed = true;
                        _logger.LogWarning("External logo ownership ledger changed; cleanup disabled");
                        return;
                    }

                    var stages = CleanupStages(ct);
                    var retired = _state.Ledger.References.Keys.Where(key => !configured.Contains(key)).ToArray();
                    foreach (var owner in retired)
                    {
                        _state.Ledger.References.Remove(owner);
                    }

                    if ((retired.Length != 0 || _state.LedgerFileDigest == null) && !SaveLedger(ct))
                    {
                        return;
                    }

                    var cleanup = Cleanup(ct);
                    var ledger = _state.Ledger;
                    if (ledger == null)
                    {
                        return;
                    }

                    var shared = ledger.References.Values
                        .GroupBy(reference => reference.Image, StringComparer.Ordinal)
                        .Count(group => group.Skip(1).Any());
                    _logger.LogInformation(
                        "External logo cleanup: {Active} active records, {Retired} retired records, {Shared} shared blobs, {Removed} orphan files and {Stages} staging files removed, {Bytes} bytes reclaimed, {Unknown} unowned entries observed, {Failures} failures",
                        ledger.References.Count,
                        retired.Length,
                        shared,
                        cleanup.Removed,
                        stages.Removed,
                        cleanup.Bytes + stages.Bytes,
                        cleanup.Unknown + stages.Unknown,
                        cleanup.Failures + stages.Failures);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    _logger.LogWarning("External logo reconciliation skipped: storage");
                }
            }
        }
        finally
        {
            lock (RegistryLock)
            {
                if (--_state.Owners == 0 && States.TryGetValue(_rootPath, out var state) && ReferenceEquals(state, _state))
                {
                    States.Remove(_rootPath);
                }
            }
        }
    }

    private void EnsureSafeStorage()
    {
        EnsureDirectory(_rootPath);
        EnsureDirectory(Path.Combine(_rootPath, "urls"));
        EnsureDirectory(Path.Combine(_rootPath, "images"));
    }

    private static void EnsureDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        if (!Directory.Exists(full))
        {
            // Attributes also exposes dangling links on supported platforms.
            try
            {
                if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException("Cache directory is a link.");
                }
            }
            catch (FileNotFoundException)
            {
                Directory.CreateDirectory(full);
            }
            catch (DirectoryNotFoundException)
            {
                Directory.CreateDirectory(full);
            }
        }

        var attributes = File.GetAttributes(full);
        if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
        {
            throw new IOException("Unsafe cache directory.");
        }
    }

    private static void EnsureRegularFile(string path)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
        {
            throw new IOException("Unsafe cache file.");
        }
    }

    private static bool ExistsWithoutLink(string path)
    {
        try
        {
            EnsureRegularFile(path);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
    }

    private string LedgerPath() => Path.Combine(_rootPath, "ownership.json");

    private void LoadLedger()
    {
        if (_state.LedgerLoaded)
        {
            return;
        }

        _state.LedgerLoaded = true;
        try
        {
            if (!ExistsWithoutLink(LedgerPath()))
            {
                _state.Ledger = new LogoLedger();
                return;
            }

            EnsureRegularFile(LedgerPath());
            var file = new FileInfo(LedgerPath());
            if (file.Length > 16 * 1024 * 1024 || file.Length == 0)
            {
                throw new InvalidDataException("Invalid ledger size.");
            }

            var ledgerBytes = File.ReadAllBytes(LedgerPath());
            var envelope = JsonSerializer.Deserialize<LedgerEnvelope>(ledgerBytes);
            if (envelope?.Payload == null || !IsDigest(envelope.Checksum)
                || !string.Equals(Hash(Encoding.UTF8.GetBytes(envelope.Payload)), envelope.Checksum, StringComparison.Ordinal))
            {
                throw new InvalidDataException("Invalid ledger checksum.");
            }

            var ledger = JsonSerializer.Deserialize<LogoLedger>(envelope.Payload);
            if (ledger == null || ledger.Version != 1 || ledger.References == null || ledger.Images == null || ledger.Urls == null
                || ledger.References.Count > MaxUrls || ledger.Images.Count > MaxImages || ledger.Urls.Count > MaxUrls
                || ledger.Images.Any(id => !IsDigest(id))
                || ledger.Urls.Any(pair => !IsDigest(pair.Key) || !IsDigest(pair.Value))
                || ledger.References.Any(pair => !ValidOwnerKey(pair.Key) || pair.Value == null
                    || !IsDigest(pair.Value.Url) || !IsDigest(pair.Value.Image) || pair.Value.VerifiedAt <= 0
                    || (pair.Value.Status != "active" && pair.Value.Status != "last-known-good")
                    || !IsDigest(pair.Value.LastAttemptUrl) || pair.Value.LastAttemptAt <= 0))
            {
                throw new InvalidDataException("Invalid ledger entries.");
            }

            _state.Ledger = ledger;
            _state.LedgerFileDigest = Hash(ledgerBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            _state.Ledger = null;
            _logger.LogWarning("External logo ownership ledger unavailable; cleanup disabled");
        }
    }

    private static bool ValidOwnerKey(string key)
    {
        var parts = key.Split(':');
        return parts.Length == 4 && IsDigest(parts[0]) && IsDigest(parts[1])
            && int.TryParse(parts[2], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _)
            && IsDigest(parts[3]);
    }

    private bool SaveLedger(CancellationToken ct)
    {
        try
        {
            if (!LedgerUnchanged())
            {
                throw new IOException("Ownership ledger changed externally.");
            }

            var payload = JsonSerializer.Serialize(_state.Ledger);
            var envelope = new LedgerEnvelope(payload, Hash(Encoding.UTF8.GetBytes(payload)));
            var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope);
            if (bytes.Length > 16 * 1024 * 1024)
            {
                throw new IOException("Ownership ledger capacity reached.");
            }

            WriteAtomic(LedgerPath(), bytes, ct);
            _state.LedgerFileDigest = Hash(bytes);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _state.Ledger = null;
            _state.LedgerWriteFailed = true;
            _logger.LogWarning("External logo ownership ledger could not be saved; cleanup disabled");
            return false;
        }
    }

    private bool LedgerUnchanged()
    {
        var exists = ExistsWithoutLink(LedgerPath());
        return exists == (_state.LedgerFileDigest != null)
            && (!exists || (new FileInfo(LedgerPath()).Length <= 16 * 1024 * 1024
                && string.Equals(Hash(File.ReadAllBytes(LedgerPath())), _state.LedgerFileDigest, StringComparison.Ordinal)));
    }

    private CleanupResult Cleanup(CancellationToken ct)
    {
        var ledger = _state.Ledger!;
        var liveUrls = ledger.References.Values.Select(value => value.Url).ToHashSet(StringComparer.Ordinal);
        var liveImages = ledger.References.Values.Select(value => value.Image).ToHashSet(StringComparer.Ordinal);
        var unknown = 0;

        // Unknown URL records can reference an otherwise owned blob. An unreadable record is ambiguous.
        foreach (var path in Directory.EnumerateFiles(Path.Combine(_rootPath, "urls"), "*.url"))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileNameWithoutExtension(path);
            if (IsDigest(name) && ledger.Urls.TryGetValue(name, out var expected))
            {
                try
                {
                    EnsureRegularFile(path);
                    if (new FileInfo(path).Length == RecordSize
                        && string.Equals(Hash(File.ReadAllBytes(path)), expected, StringComparison.Ordinal))
                    {
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning("External logo cleanup skipped: ambiguous URL record");
                    return new CleanupResult(0, 0, unknown + 1, 1);
                }
            }

            unknown++;
            var record = ReadRecord(path);
            if (record == null)
            {
                _logger.LogWarning("External logo cleanup skipped: ambiguous URL record");
                return new CleanupResult(0, 0, unknown, 1);
            }

            liveImages.Add(record.Value.Id);
        }

        var deadUrls = ledger.Urls.Where(pair => !liveUrls.Contains(pair.Key)).ToArray();
        var deadImages = ledger.Images.Where(id => !liveImages.Contains(id)).ToArray();
        foreach (var pair in deadUrls)
        {
            ledger.Urls.Remove(pair.Key);
        }

        foreach (var id in deadImages)
        {
            ledger.Images.Remove(id);
        }

        // Forget provenance before unlinking: a crash can leak a file, but cannot later delete a replacement.
        if ((deadUrls.Length != 0 || deadImages.Length != 0) && !SaveLedger(ct))
        {
            return new CleanupResult(0, 0, unknown, 1);
        }

        var failures = 0;
        var removed = 0;
        long bytes = 0;
        foreach (var pair in deadUrls)
        {
            ct.ThrowIfCancellationRequested();
            if (DeleteOwned(UrlPath(pair.Key), pair.Value, RecordSize))
            {
                _state.UrlCount--;
                removed++;
                bytes += RecordSize;
            }
            else
            {
                failures++;
            }
        }

        foreach (var id in deadImages)
        {
            ct.ThrowIfCancellationRequested();
            var path = ImagePath(id);
            long length = 0;
            try
            {
                EnsureRegularFile(path);
                length = new FileInfo(path).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures++;
                continue;
            }

            if (DeleteOwned(path, id, MaxBytes))
            {
                _state.ImageCount--;
                _state.ImageBytes -= length;
                removed++;
                bytes += length;
            }
            else
            {
                failures++;
            }
        }

        if (failures != 0)
        {
            _logger.LogWarning("External logo cleanup could not remove {Count} files", failures);
        }

        return new CleanupResult(removed, bytes, unknown, failures);
    }

    private CleanupResult CleanupStages(CancellationToken ct)
    {
        var failures = 0;
        var removed = 0;
        var unknown = 0;
        long bytes = 0;
        foreach (var directory in new[] { _rootPath, Path.Combine(_rootPath, "urls"), Path.Combine(_rootPath, "images") })
        {
            foreach (var path in Directory.EnumerateFiles(directory, ".stage-*").Take(MaxPreservedStagesPerDirectory))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                if (name.Length != 39 || !Guid.TryParseExact(name.AsSpan(7), "N", out var stageId)
                    || !name.AsSpan(7).SequenceEqual(stageId.ToString("N")))
                {
                    unknown++;
                    continue;
                }

                try
                {
                    EnsureRegularFile(path);
                    var length = new FileInfo(path).Length;
                    if (DeleteOwned(path, null, 0))
                    {
                        removed++;
                        bytes += length;
                    }
                    else
                    {
                        failures++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failures++;
                }
            }
        }

        if (failures != 0)
        {
            _logger.LogWarning("External logo cleanup could not remove {Count} staging files", failures);
        }

        return new CleanupResult(removed, bytes, unknown, failures);
    }

    private bool DeleteOwned(string path, string? digest, int maxLength)
    {
        try
        {
            EnsureSafeStorage();
            var full = Path.GetFullPath(path);
            var parent = Path.GetDirectoryName(full);
            if (!string.Equals(parent, _rootPath, StringComparison.Ordinal)
                && !string.Equals(parent, Path.Combine(_rootPath, "urls"), StringComparison.Ordinal)
                && !string.Equals(parent, Path.Combine(_rootPath, "images"), StringComparison.Ordinal))
            {
                return false;
            }

            EnsureRegularFile(full);
            if (digest != null)
            {
                var info = new FileInfo(full);
                if (info.Length <= 0 || info.Length > maxLength
                    || !string.Equals(Hash(File.ReadAllBytes(full)), digest, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            File.Delete(full);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsDigest(string? id)
    {
        if (id == null || id.Length != 64)
        {
            return false;
        }

        foreach (var c in id)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    private static ExternalChannelLogo? Validate(byte[] bytes)
    {
        Decoders.Wait();
        try
        {
            return ValidateCore(bytes);
        }
        finally
        {
            Decoders.Release();
        }
    }

    private static ExternalChannelLogo? ValidateCore(byte[] bytes)
    {
        if (bytes.Length == 0 || bytes.Length > MaxBytes)
        {
            return null;
        }

        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data);
        if (codec == null || codec.Info.Width <= 0 || codec.Info.Height <= 0
            || codec.Info.Width > 2048 || codec.Info.Height > 2048
            || (long)codec.Info.Width * codec.Info.Height > 4_000_000)
        {
            return null;
        }

        var contentType = codec.EncodedFormat switch
        {
            SKEncodedImageFormat.Png => "image/png",
            SKEncodedImageFormat.Jpeg => "image/jpeg",
            SKEncodedImageFormat.Webp => "image/webp",
            SKEncodedImageFormat.Gif => "image/gif",
            _ => null,
        };
        if (contentType == null)
        {
            return null;
        }

        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(info);
        return codec.GetPixels(info, bitmap.GetPixels()) == SKCodecResult.Success
            ? new ExternalChannelLogo(Hash(bytes), bytes, contentType)
            : null;
    }

    private string UrlPath(string id) => Path.Combine(_rootPath, "urls", id + ".url");

    private string ImagePath(string id) => Path.Combine(_rootPath, "images", id + ".img");

    private void TouchUrl(string path, string key)
    {
        lock (StorageLock)
        {
            if (!File.Exists(path))
            {
                return;
            }

            var now = _utcNow();
            _state.UrlAccess[key] = now;
            try
            {
                EnsureRegularFile(path);
                File.SetLastWriteTimeUtc(path, now.UtcDateTime);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning("External logo URL activity timestamp could not be saved");
            }
        }
    }

    private bool IsRetryDeferred(string key, DateTimeOffset now)
    {
        lock (StorageLock)
        {
            if (!_state.Failures.TryGetValue(key, out var retryAt))
            {
                return false;
            }

            if (now < retryAt)
            {
                return true;
            }

            _state.Failures.Remove(key);
            return false;
        }
    }

    private void RecordFailure(string key)
    {
        lock (StorageLock)
        {
            if (!_state.Failures.ContainsKey(key) && _state.Failures.Count >= MaxUrls)
            {
                var oldest = _state.Failures.OrderBy(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal).First().Key;
                _state.Failures.Remove(oldest);
            }

            _state.Failures[key] = _utcNow().Add(FailureRetryDelay);
        }
    }

    private void ClearFailure(string key)
    {
        lock (StorageLock)
        {
            _state.Failures.Remove(key);
        }
    }

    private (DateTimeOffset Time, string Id)? ReadRecord(string path)
    {
        try
        {
            lock (StorageLock)
            {
                EnsureSafeStorage();
                EnsureRegularFile(path);
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (file.Length != RecordSize)
                {
                    return null;
                }

                var record = new byte[RecordSize];
                file.ReadExactly(record);
                if (!CryptographicOperations.FixedTimeEquals(record.AsSpan(40), SHA256.HashData(record.AsSpan(0, 40))))
                {
                    return null;
                }

                return (DateTimeOffset.FromUnixTimeMilliseconds(BitConverter.ToInt64(record)), Convert.ToHexStringLower(record.AsSpan(8, 32)));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private bool Store(string urlPath, string key, ExternalChannelLogo logo, string? oldId, string? ownerKey, long epoch, CancellationToken ct)
    {
        lock (StorageLock)
        {
            EnsureSafeStorage();
            _state.Initialize(ct);
            LoadLedger();
            if (_state.LedgerWriteFailed)
            {
                return false;
            }

            if (ownerKey != null && !Admitted(ownerKey, epoch))
            {
                return false;
            }

            if (ownerKey != null && _state.Ledger != null && !_state.Ledger.References.ContainsKey(ownerKey)
                && _state.Ledger.References.Count >= MaxUrls)
            {
                return false;
            }

            var imageCreated = !ExistsWithoutLink(ImagePath(logo.Id));
            var urlCreated = !ExistsWithoutLink(urlPath);
            if (!TryStore(urlPath, logo, oldId, ct))
            {
                return false;
            }

            if (_state.Ledger != null)
            {
                if (ownerKey == null)
                {
                    _state.Ledger.Images.Remove(logo.Id);
                    if (oldId != null)
                    {
                        _state.Ledger.Images.Remove(oldId);
                    }

                    _state.Ledger.Urls.Remove(key);
                }
                else
                {
                    if (imageCreated)
                    {
                        _state.Ledger.Images.Add(logo.Id);
                    }

                    if (urlCreated || _state.Ledger.Urls.ContainsKey(key))
                    {
                        _state.Ledger.Urls[key] = Hash(File.ReadAllBytes(urlPath));
                    }

                    _state.Ledger.References[ownerKey] = NewReference(key, logo.Id, _utcNow());
                }

                if (!SaveLedger(ct))
                {
                    return false;
                }
            }

            return true;
        }
    }

    private bool TryStore(string urlPath, ExternalChannelLogo logo, string? oldId, CancellationToken ct)
    {
        lock (StorageLock)
        {
            var imagePath = ImagePath(logo.Id);
            var existing = ExistsWithoutLink(imagePath);
            if (existing)
            {
                EnsureRegularFile(imagePath);
            }

            var urlExists = ExistsWithoutLink(urlPath);
            if (urlExists)
            {
                EnsureRegularFile(urlPath);
                if (ReadRecord(urlPath) == null)
                {
                    return false;
                }
            }

            var oldSize = existing ? new FileInfo(imagePath).Length : 0;
            var needsImage = !existing || oldSize != logo.Bytes.Length
                || !string.Equals(Hash(File.ReadAllBytes(imagePath)), logo.Id, StringComparison.Ordinal);
            if (existing && needsImage)
            {
                return false;
            }

            var newUrl = !urlExists;
            if ((newUrl && _state.UrlCount >= _urlLimit)
                || (!existing && _state.ImageCount >= _imageLimit)
                || (needsImage && _state.ImageBytes - oldSize + logo.Bytes.Length > MaxDiskBytes))
            {
                return false;
            }

            ct.ThrowIfCancellationRequested();
            if (oldId != null && File.Exists(ImagePath(oldId)))
            {
                EnsureRegularFile(ImagePath(oldId));
                File.SetLastWriteTimeUtc(ImagePath(oldId), _utcNow().UtcDateTime);
            }

            if (needsImage)
            {
                WriteAtomic(imagePath, logo.Bytes, ct);
                _state.ImageBytes += logo.Bytes.Length - oldSize;
                if (!existing)
                {
                    _state.ImageCount++;
                }
            }

            File.SetLastWriteTimeUtc(imagePath, _utcNow().UtcDateTime);
            var record = new byte[RecordSize];
            BitConverter.GetBytes(_utcNow().ToUnixTimeMilliseconds()).CopyTo(record, 0);
            Convert.FromHexString(logo.Id).CopyTo(record, 8);
            SHA256.HashData(record.AsSpan(0, 40)).CopyTo(record, 40);
            WriteAtomic(urlPath, record, ct, _utcNow().UtcDateTime);
            if (newUrl)
            {
                _state.UrlCount++;
            }

            _state.Generation++;
            return true;
        }
    }

    private static void WriteAtomic(string path, byte[] bytes, CancellationToken ct, DateTime? lastWriteTime = null)
    {
        var directory = Path.GetDirectoryName(path)!;
        // Preserve unverified stages and cap further writes instead of deleting unknown files.
        if (Directory.EnumerateFiles(directory, ".stage-*").Take(MaxPreservedStagesPerDirectory).Count() >= MaxPreservedStagesPerDirectory)
        {
            throw new IOException("External logo staging capacity reached.");
        }

        var stage = Path.Combine(directory, ".stage-" + Guid.NewGuid().ToString("N"));
        using (var file = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            file.Write(bytes);
        }

        if (lastWriteTime.HasValue)
        {
            File.SetLastWriteTimeUtc(stage, lastWriteTime.Value);
        }

        ct.ThrowIfCancellationRequested();
        File.Move(stage, path, true);
    }

    private async Task<HttpResponseMessage> FetchAsync(Uri uri, CancellationToken ct)
    {
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
            {
                return response;
            }

            var location = response.Headers.Location;
            response.Dispose();
            if (hop == MaxRedirects || location == null || !Uri.TryCreate(uri, location, out var target)
                || !TryUrl(target.AbsoluteUri, out var validated)
                || (uri.Scheme == Uri.UriSchemeHttps && validated!.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidDataException("Redirect");
            }

            uri = validated!;
        }

        throw new InvalidDataException("Redirect limit");
    }

    private sealed class LogoLedger
    {
        [JsonRequired]
        public int Version { get; set; } = 1;

        [JsonRequired]
        public Dictionary<string, LogoReference> References { get; set; } = new(StringComparer.Ordinal);

        [JsonRequired]
        public HashSet<string> Images { get; set; } = new(StringComparer.Ordinal);

        [JsonRequired]
        public Dictionary<string, string> Urls { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class StorageState
    {
        private readonly string _root;
        private readonly object _initialization = new();
        private bool _initialized;

        internal StorageState(string root) => _root = root;

        internal int Owners { get; set; }

        internal Dictionary<string, DateTimeOffset> Access { get; } = new(StringComparer.Ordinal);

        internal Dictionary<string, DateTimeOffset> UrlAccess { get; } = new(StringComparer.Ordinal);

        internal Dictionary<string, DateTimeOffset> Failures { get; } = new(StringComparer.Ordinal);

        internal int UrlCount { get; set; }

        internal int ImageCount { get; set; }

        internal long ImageBytes { get; set; }

        internal long Generation { get; set; }

        internal long Epoch { get; set; }

        internal HashSet<string>? Configured { get; set; }

        internal bool LedgerLoaded { get; set; }

        internal LogoLedger? Ledger { get; set; }

        internal string? LedgerFileDigest { get; set; }

        internal bool LedgerWriteFailed { get; set; }

        internal void Initialize(CancellationToken ct)
        {
            lock (_initialization)
            {
                if (_initialized)
                {
                    return;
                }

                var urls = Path.Combine(_root, "urls");
                var images = Path.Combine(_root, "images");
                Directory.CreateDirectory(urls);
                Directory.CreateDirectory(images);
                var urlCount = 0;
                foreach (var file in Directory.EnumerateFiles(urls, "*.url"))
                {
                    ct.ThrowIfCancellationRequested();
                    urlCount++;
                }

                var imageCount = 0;
                long imageBytes = 0;
                foreach (var file in Directory.EnumerateFiles(images, "*.img"))
                {
                    ct.ThrowIfCancellationRequested();
                    imageCount++;
                    if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    {
                        imageBytes = MaxDiskBytes;
                    }
                    else
                    {
                        imageBytes += new FileInfo(file).Length;
                    }
                }

                lock (StorageLock)
                {
                    UrlCount = urlCount;
                    ImageCount = imageCount;
                    ImageBytes = imageBytes;
                    _initialized = true;
                }
            }
        }
    }

    private sealed class KeyState
    {
        private long _generation;

        internal SemaphoreSlim Semaphore { get; } = new(1, 1);

        internal int Users { get; set; }

        internal long ReadGeneration() => Interlocked.Read(ref _generation);

        internal void AdvanceGeneration() => Interlocked.Increment(ref _generation);
    }

    private sealed record CleanupResult(int Removed, long Bytes, int Unknown, int Failures);

    private sealed record LogoReference(string Url, string Image, long VerifiedAt, string Status, string LastAttemptUrl, long LastAttemptAt);

    private sealed record LedgerEnvelope(string Payload, string Checksum);
}

/// <summary>A validated image identified by the digest of its bytes.</summary>
/// <param name="Id">Lowercase SHA-256 digest.</param>
/// <param name="Bytes">Encoded image bytes.</param>
/// <param name="ContentType">Validated raster image content type.</param>
public sealed record ExternalChannelLogo(string Id, byte[] Bytes, string ContentType);

internal sealed record ExternalLogoOwner(string SourceId, string ProviderId, int StreamId, string ExternalChannelId);
