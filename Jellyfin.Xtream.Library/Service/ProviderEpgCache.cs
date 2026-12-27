// Copyright (C) 2024  Roland Breitschaft
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>Stores provider guide data independently of the rendered guide.</summary>
internal sealed class ProviderEpgCache : IDisposable
{
    private const long MaxFallbackCacheBytes = 512L * 1024 * 1024;
    private const int MaxFallbackEntries = 100_000;
    private static readonly long MaxXmltvUnixSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();
    private readonly IXtreamClient _client;
    private readonly string _root;
    private readonly ILogger _logger;
    private readonly ExternalXmltvCacheStore _xmlStore;
    private readonly ConcurrentDictionary<string, DateTime> _attempts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _xmlRefreshLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> _xmlRefreshVersions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, FallbackEntry> _fallbackEntries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _fallbackWriteLock = new(1, 1);
    private long _fallbackBytes = -1;
    private int _fallbackCount;

    internal ProviderEpgCache(IXtreamClient client, string root, ILogger logger)
    {
        _client = client;
        _root = root;
        _logger = logger;
        _xmlStore = new ExternalXmltvCacheStore(
            Path.Combine(root, "xmltv"),
            NullLogger<ExternalXmltvCacheStore>.Instance,
            preserveExistingEntries: true);
    }

    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    internal async Task<string?> GetXmltvAsync(
        ConnectionInfo connection,
        TimeSpan refreshInterval,
        bool force,
        CancellationToken cancellationToken)
        => (await GetXmltvResultAsync(connection, refreshInterval, force, true, cancellationToken).ConfigureAwait(false)).Xml;

    internal async Task<string?> ReadXmltvAsync(
        ConnectionInfo connection,
        TimeSpan refreshInterval,
        bool force,
        CancellationToken cancellationToken)
        => (await GetXmltvResultAsync(connection, refreshInterval, force, false, cancellationToken).ConfigureAwait(false)).Xml;

    internal async Task<bool> RefreshXmltvIfDueAsync(
        ConnectionInfo connection,
        TimeSpan refreshInterval,
        CancellationToken cancellationToken)
        => (await GetXmltvResultAsync(connection, refreshInterval, false, true, cancellationToken).ConfigureAwait(false)).Successful;

    private async Task<(string? Xml, bool Successful)> GetXmltvResultAsync(
        ConnectionInfo connection,
        TimeSpan refreshInterval,
        bool force,
        bool refreshDue,
        CancellationToken cancellationToken)
    {
        var key = GetProviderKey(connection);
        var refreshLock = _xmlRefreshLocks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        var attemptPath = GetPath(key, "xmltv-attempt.txt");
        var observedVersion = _xmlRefreshVersions.GetValueOrDefault(key);
        await refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var currentVersion = _xmlRefreshVersions.GetValueOrDefault(key);
            return await GetXmltvCoreAsync(
                connection, refreshInterval, force && currentVersion == observedVersion, refreshDue, key, attemptPath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            refreshLock.Release();
        }
    }

    private async Task<(string? Xml, bool Successful)> GetXmltvCoreAsync(
        ConnectionInfo connection,
        TimeSpan refreshInterval,
        bool force,
        bool refreshDue,
        string key,
        string attemptPath,
        CancellationToken cancellationToken)
    {
        var source = new ExternalXmltvSource { SourceId = key, SourceUrl = "provider-xmltv-v1" };
        ExternalXmltvCacheEntry? entry = null;
        string? previous = null;
        try
        {
            entry = await _xmlStore.FindAsync(source, cancellationToken).ConfigureAwait(false);
            if (entry != null)
            {
                previous = await File.ReadAllTextAsync(entry.Path, cancellationToken).ConfigureAwait(false);
                if (!TryGetCoverage(previous, UtcNow(), cancellationToken, out _))
                {
                    _logger.LogWarning("Ignoring invalid cached provider XMLTV data");
                    previous = null;
                    entry = null;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Unable to read provider XMLTV cache");
        }

        var now = UtcNow();
        var lastAttempt = await ReadAttemptAsync(attemptPath, cancellationToken).ConfigureAwait(false);
        if (entry != null && entry.ValidatedUtc <= now
            && (lastAttempt > now || entry.ValidatedUtc > lastAttempt))
        {
            lastAttempt = entry.ValidatedUtc;
        }

        var successIsDue = entry == null || IsDue(entry.ValidatedUtc, now, refreshInterval);
        if (!force && ((!refreshDue && previous != null) || !IsDue(lastAttempt, now, refreshInterval)))
        {
            return (previous, !successIsDue);
        }

        string? fetched;
        try
        {
            fetched = await _client.GetXmltvAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException)
        {
            _logger.LogWarning("Provider XMLTV refresh failed; retaining the last known good data");
            fetched = null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        bool successful = false;
        if (fetched != null && TryGetCoverage(fetched, UtcNow(), cancellationToken, out var nextCoverage)
            && (previous == null || !TryGetCoverage(previous, UtcNow(), cancellationToken, out var oldCoverage)
                || CoversPrevious(oldCoverage, nextCoverage, UtcNow())))
        {
            ExternalXmltvStagingLease? lease = null;
            bool promoted = false;
            try
            {
                lease = await _xmlStore.CreateStagingFileAsync(cancellationToken).ConfigureAwait(false);
                await File.WriteAllTextAsync(lease.Path, fetched, cancellationToken).ConfigureAwait(false);
                await _xmlStore.PromoteAsync(source, lease.Path, cancellationToken).ConfigureAwait(false);
                promoted = true;
                previous = fetched;
                successful = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Unable to persist provider XMLTV data; keeping the last known good data");
                previous ??= fetched;
            }
            finally
            {
                if (lease != null)
                {
                    if (promoted)
                    {
                        _xmlStore.ReleaseStagingLease(lease);
                    }
                    else
                    {
                        _xmlStore.DeleteStagingFile(lease);
                    }
                }
            }
        }
        else
        {
            _logger.LogWarning("Provider XMLTV response was unavailable, invalid, empty, or incomplete; retaining the last known good data");
        }

        await WriteAttemptAsync(attemptPath, UtcNow(), cancellationToken).ConfigureAwait(false);
        _xmlRefreshVersions.AddOrUpdate(key, 1, static (_, version) => version + 1);
        return (previous, successful);
    }

    internal async Task<EpgListings?> GetFallbackAsync(
        ConnectionInfo connection,
        int streamId,
        TimeSpan refreshInterval,
        bool force,
        CancellationToken cancellationToken)
        => (await GetFallbackCoreAsync(connection, streamId, refreshInterval, force, true, cancellationToken).ConfigureAwait(false)).Listings;

    internal async Task<EpgListings?> ReadFallbackAsync(
        ConnectionInfo connection,
        int streamId,
        TimeSpan refreshInterval,
        bool force,
        CancellationToken cancellationToken)
        => (await GetFallbackCoreAsync(connection, streamId, refreshInterval, force, false, cancellationToken).ConfigureAwait(false)).Listings;

    internal async Task<(EpgListings? Listings, bool Successful)> RefreshFallbackIfDueAsync(
        ConnectionInfo connection,
        int streamId,
        TimeSpan refreshInterval,
        CancellationToken cancellationToken)
        => await GetFallbackCoreAsync(connection, streamId, refreshInterval, false, true, cancellationToken).ConfigureAwait(false);

    private async Task<(EpgListings? Listings, bool Successful)> GetFallbackCoreAsync(
        ConnectionInfo connection,
        int streamId,
        TimeSpan refreshInterval,
        bool force,
        bool refreshDue,
        CancellationToken cancellationToken)
    {
        var path = GetPath(GetProviderKey(connection), "fallback-" + streamId.ToString(CultureInfo.InvariantCulture) + ".json");
        _fallbackEntries.TryGetValue(path, out var entry);
        try
        {
            if (entry == null && File.Exists(path))
            {
                entry = JsonConvert.DeserializeObject<FallbackEntry>(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Unable to read provider JSON EPG cache for stream {StreamId}", streamId);
        }

        entry ??= new FallbackEntry();
        if (entry.Listings != null)
        {
            var usable = GetUsableFallbackListings(entry.Listings);
            entry = new FallbackEntry
            {
                LastAttemptUtc = entry.LastAttemptUtc,
                LastSuccessUtc = usable == null ? DateTime.MinValue : entry.LastSuccessUtc,
                Listings = usable,
            };
        }

        _fallbackEntries[path] = entry;
        if (!force && ((!refreshDue && entry.Listings != null) || !IsDue(entry.LastAttemptUtc, UtcNow(), refreshInterval)))
        {
            return (entry.Listings, entry.LastSuccessUtc != DateTime.MinValue && !IsDue(entry.LastSuccessUtc, UtcNow(), refreshInterval));
        }

        EpgListings? fetched;
        try
        {
            fetched = await _client.GetSimpleDataTableAsync(connection, streamId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or OperationCanceledException)
        {
            _logger.LogWarning("Provider JSON EPG refresh failed for stream {StreamId}; retaining the last known good data", streamId);
            fetched = null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var nextListings = entry.Listings;
        var successful = false;
        var usableFetched = GetUsableFallbackListings(fetched);
        if (usableFetched != null
            && PreservesFallbackCoverage(entry.Listings, usableFetched, UtcNow()))
        {
            nextListings = usableFetched;
            successful = true;
        }
        else
        {
            _logger.LogWarning("Provider JSON EPG response for stream {StreamId} was unavailable, empty, invalid, or incomplete", streamId);
        }

        var updated = new FallbackEntry
        {
            LastAttemptUtc = UtcNow(),
            LastSuccessUtc = successful ? UtcNow() : entry.LastSuccessUtc,
            Listings = nextListings,
        };
        try
        {
            await WriteFallbackAsync(path, JsonConvert.SerializeObject(updated), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Unable to persist provider JSON EPG cache for stream {StreamId}", streamId);
            successful = false;
            updated.LastSuccessUtc = entry.LastSuccessUtc;
        }

        cancellationToken.ThrowIfCancellationRequested();
        _fallbackEntries[path] = updated;
        return (updated.Listings, successful);
    }

    public void Dispose()
    {
        foreach (var refreshLock in _xmlRefreshLocks.Values)
        {
            refreshLock.Dispose();
        }

        _fallbackWriteLock.Dispose();
        _xmlStore.Dispose();
    }

    internal static bool IsValidProgram(EpgProgram program)
        => program != null
            && program.StartTimestamp > 0
            && program.StartTimestamp <= MaxXmltvUnixSeconds
            && program.StopTimestamp > program.StartTimestamp
            && program.StopTimestamp <= MaxXmltvUnixSeconds
            && !string.IsNullOrWhiteSpace(XmlText.RemoveInvalidChars(LiveTvService.DecodeBase64(program.Title)));

    private static EpgListings? GetUsableFallbackListings(EpgListings? listings)
    {
        if (listings?.Listings == null)
        {
            return null;
        }

        var usable = listings.Listings.Where(IsValidProgram).ToList();
        return usable.Count == 0 ? null : new EpgListings { Listings = usable };
    }

    private static bool PreservesFallbackCoverage(EpgListings? previous, EpgListings next, DateTime now)
    {
        if (previous?.Listings == null)
        {
            return true;
        }

        var nowSeconds = new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var old = previous.Listings.Where(p => IsValidProgram(p) && p.StopTimestamp > nowSeconds)
            .Select(p => (p.StartTimestamp, p.StopTimestamp)).ToList();
        var current = next.Listings.Where(IsValidProgram)
            .Select(p => (p.StartTimestamp, p.StopTimestamp)).ToList();
        return CoversIntervals(old, current, nowSeconds);
    }

    private static bool IsDue(DateTime lastAttempt, DateTime now, TimeSpan interval)
        => lastAttempt == DateTime.MinValue || lastAttempt > now || now - lastAttempt >= interval;

    private static string GetProviderKey(ConnectionInfo connection)
    {
        var identity = connection.RequestPolicy?.ProviderKey
            ?? throw new InvalidOperationException("Provider EPG requires a credential-qualified provider identity.");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
    }

    private string GetPath(string key, string name) => Path.Combine(_root, key, name);

    private async Task<DateTime> ReadAttemptAsync(string path, CancellationToken cancellationToken)
    {
        if (_attempts.TryGetValue(path, out var cached))
        {
            return cached;
        }

        try
        {
            if (File.Exists(path)
                && long.TryParse(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                && ticks >= DateTime.MinValue.Ticks && ticks <= DateTime.MaxValue.Ticks)
            {
                var result = new DateTime(ticks, DateTimeKind.Utc);
                _attempts[path] = result;
                return result;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Unable to read provider EPG refresh state");
        }

        return DateTime.MinValue;
    }

    private async Task WriteAttemptAsync(string path, DateTime time, CancellationToken cancellationToken)
    {
        _attempts[path] = time;
        try
        {
            await WriteAtomicAsync(path, time.Ticks.ToString(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Unable to persist provider EPG refresh state");
        }
    }

    private async Task WriteFallbackAsync(string path, string content, CancellationToken cancellationToken)
    {
        await _fallbackWriteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_fallbackBytes < 0)
            {
                var existing = Directory.Exists(_root)
                    ? Directory.EnumerateFiles(_root, "fallback-*.json", SearchOption.AllDirectories)
                        .Select(file => new FileInfo(file)).ToList()
                    : new List<FileInfo>();
                _fallbackBytes = existing.Sum(file => file.Length);
                _fallbackCount = existing.Count;
            }

            var oldSize = File.Exists(path) ? new FileInfo(path).Length : 0;
            var newSize = Encoding.UTF8.GetByteCount(content);
            if (_fallbackBytes - oldSize + newSize > MaxFallbackCacheBytes
                || (oldSize == 0 && _fallbackCount >= MaxFallbackEntries))
            {
                throw new IOException("The provider JSON EPG cache is full.");
            }

            await WriteAtomicAsync(path, content, cancellationToken).ConfigureAwait(false);
            _fallbackBytes = _fallbackBytes - oldSize + newSize;
            if (oldSize == 0)
            {
                _fallbackCount++;
            }
        }
        finally
        {
            _fallbackWriteLock.Release();
        }
    }

    private static async Task WriteAtomicAsync(string path, string content, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("Invalid provider EPG cache path.");
        Directory.CreateDirectory(directory);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(staging, content, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(staging, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(staging))
            {
                File.Delete(staging);
            }
        }
    }

    private static bool TryGetCoverage(
        string xml,
        DateTime now,
        CancellationToken cancellationToken,
        out Dictionary<string, List<(long Start, long Stop)>> coverage)
    {
        coverage = new Dictionary<string, List<(long Start, long Stop)>>(StringComparer.OrdinalIgnoreCase);
        var nowSeconds = new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var found = false;
        try
        {
            using var text = new StringReader(xml);
            using var reader = XmlReader.Create(text, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                XmlResolver = null,
                MaxCharactersInDocument = ExternalXmltvParser.MaxXmltvCharacters,
                IgnoreComments = true,
                IgnoreWhitespace = true,
            });
            if (reader.MoveToContent() != XmlNodeType.Element || reader.Name != "tv")
            {
                return false;
            }

            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reader.Depth > ExternalXmltvParser.MaxXmltvDepth)
                {
                    return false;
                }

                if (reader.NodeType != XmlNodeType.Element || reader.Name != "programme")
                {
                    continue;
                }

                var channel = reader.GetAttribute("channel");
                if (string.IsNullOrWhiteSpace(channel)
                    || !LiveTvService.TryParseXmltvTime(reader.GetAttribute("start"), out var start)
                    || !LiveTvService.TryParseXmltvTime(reader.GetAttribute("stop"), out var stop)
                    || stop <= start
                    || !HasProgrammeTitle(reader, cancellationToken))
                {
                    continue;
                }

                found = true;
                if (stop > nowSeconds)
                {
                    if (!coverage.TryGetValue(channel, out var intervals))
                    {
                        intervals = new List<(long Start, long Stop)>();
                        coverage.Add(channel, intervals);
                    }

                    intervals.Add((start, stop));
                }
            }

            return found;
        }
        catch (XmlException)
        {
            return false;
        }
    }

    private static bool HasProgrammeTitle(XmlReader reader, CancellationToken cancellationToken)
    {
        if (reader.IsEmptyElement)
        {
            return false;
        }

        bool insideTitle = false;
        bool hasTitle = false;
        using var programme = reader.ReadSubtree();
        while (programme.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (programme.Depth > ExternalXmltvParser.MaxXmltvDepth)
            {
                throw new XmlException("XMLTV nesting depth exceeds the configured limit.");
            }

            if (programme.NodeType == XmlNodeType.Element && programme.Depth == 1 && programme.Name == "title")
            {
                insideTitle = !programme.IsEmptyElement;
            }
            else if (programme.NodeType == XmlNodeType.EndElement && programme.Depth == 1 && programme.Name == "title")
            {
                insideTitle = false;
            }
            else if (insideTitle && programme.NodeType is XmlNodeType.Text or XmlNodeType.CDATA
                && !string.IsNullOrWhiteSpace(programme.Value))
            {
                hasTitle = true;
            }
        }

        return hasTitle;
    }

    private static bool CoversPrevious(
        Dictionary<string, List<(long Start, long Stop)>> previous,
        Dictionary<string, List<(long Start, long Stop)>> next,
        DateTime now)
    {
        var nowSeconds = new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Utc)).ToUnixTimeSeconds();
        return previous.All(pair => next.TryGetValue(pair.Key, out var intervals)
            && CoversIntervals(pair.Value, intervals, nowSeconds));
    }

    private static bool CoversIntervals(
        List<(long Start, long Stop)> previous,
        List<(long Start, long Stop)> next,
        long nowSeconds)
    {
        var ordered = new List<(long Start, long Stop)>();
        foreach (var interval in next.OrderBy(value => value.Start))
        {
            if (ordered.Count > 0 && interval.Start <= ordered[^1].Stop)
            {
                var previousInterval = ordered[^1];
                ordered[^1] = (previousInterval.Start, Math.Max(previousInterval.Stop, interval.Stop));
            }
            else
            {
                ordered.Add(interval);
            }
        }

        int firstPossible = 0;
        foreach (var old in previous.OrderBy(interval => interval.Start))
        {
            long cursor = Math.Max(old.Start, nowSeconds);
            while (firstPossible < ordered.Count && ordered[firstPossible].Stop <= cursor)
            {
                firstPossible++;
            }

            for (int i = firstPossible; i < ordered.Count; i++)
            {
                var current = ordered[i];
                if (current.Stop <= cursor)
                {
                    continue;
                }

                if (current.Start > cursor)
                {
                    return false;
                }

                cursor = Math.Max(cursor, current.Stop);
                if (cursor >= old.Stop)
                {
                    break;
                }
            }

            if (cursor < old.Stop)
            {
                return false;
            }
        }

        return true;
    }

    private sealed class FallbackEntry
    {
        public DateTime LastAttemptUtc { get; set; }

        public DateTime LastSuccessUtc { get; set; }

        public EpgListings? Listings { get; set; }
    }
}
