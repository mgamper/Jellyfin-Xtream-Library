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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Aggregates external XMLTV sources and injects programmes into the main EPG generation.
/// </summary>
public sealed class ExternalXmltvAggregator : IDisposable
{
    /// <summary>
    /// Maximum amount of programme XML characters appended from external sources per EPG build.
    /// </summary>
    public const int MaxAggregatedProgrammeCharacters = 64 * 1024 * 1024;
    private const int MaxProgrammeTextCharacters = 64 * 1024;
    private const int MaxProgrammeAttributeCharacters = 4096;

    private readonly ExternalXmltvFetcher _fetcher;
    private readonly ExternalXmltvParser _parser;
    private readonly ExternalXmltvCacheStore _cacheStore;
    private readonly ILogger<ExternalXmltvAggregator> _logger;
    private readonly SemaphoreSlim _processLock = new(1, 1);
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="ExternalXmltvAggregator"/> class.
    /// </summary>
    /// <param name="fetcher">The XMLTV fetcher service.</param>
    /// <param name="parser">The XMLTV parser service.</param>
    /// <param name="cacheStore">The persistent XMLTV cache store.</param>
    /// <param name="logger">The logger instance.</param>
    public ExternalXmltvAggregator(
        ExternalXmltvFetcher fetcher,
        ExternalXmltvParser parser,
        ExternalXmltvCacheStore cacheStore,
        ILogger<ExternalXmltvAggregator> logger)
    {
        _fetcher = fetcher;
        _parser = parser;
        _cacheStore = cacheStore;
        _logger = logger;
    }

    /// <summary>
    /// Fetches, validates, and returns file-backed external XMLTV sources.
    /// </summary>
    /// <param name="sources">The external XMLTV sources to process.</param>
    /// <param name="channels">The Xtream Live TV channels for matching.</param>
    /// <param name="providerConfigs">Active provider configurations, indexed by ProviderIndex.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Validated file-backed sources.</returns>
    public async Task<List<ExternalXmltvSourceDocument>> ProcessExternalSourcesAsync(
        List<ExternalXmltvSource> sources,
        List<LiveStreamInfo> channels,
        List<ProviderConfig> providerConfigs,
        CancellationToken cancellationToken)
    {
        var results = new List<ExternalXmltvSourceDocument>();
        bool ownershipTransferred = false;
        await _processLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var enabledSources = sources.Where(source => source.Enabled).ToList();
            await _cacheStore.PruneAsync(enabledSources, cancellationToken).ConfigureAwait(false);

            foreach (var source in enabledSources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ExternalXmltvCacheEntry? cachedEntry = null;
                List<XmltvChannel>? cachedChannels = null;

                try
                {
                    cachedEntry = await _cacheStore.FindAsync(source, cancellationToken).ConfigureAwait(false);
                    if (cachedEntry != null)
                    {
                        cachedChannels = ParseFile(cachedEntry.Path, source, cancellationToken);
                        if (cachedChannels.Count == 0 || !string.IsNullOrEmpty(source.LastParseError))
                        {
                            _logger.LogWarning("Rejected invalid cached XMLTV data for source {SourceId}", source.SourceId);
                            _cacheStore.DeleteOwnedEntry(cachedEntry.Path);
                            cachedEntry = null;
                            cachedChannels = null;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    _logger.LogWarning("Could not read persistent XMLTV cache for source {SourceId}", source.SourceId);
                    cachedEntry = null;
                    cachedChannels = null;
                }

                var now = DateTime.UtcNow;
                bool refreshDue = cachedEntry == null || cachedEntry.ValidatedUtc > now
                    || now - cachedEntry.ValidatedUtc >= source.GetRefreshInterval(_logger);
                if (!refreshDue && cachedEntry != null && cachedChannels != null)
                {
                    _logger.LogDebug("Skipping external XMLTV source {SourceId}: validated disk cache is fresh", source.SourceId);
                    TryMatchChannels(source, cachedChannels, channels, providerConfigs);
                    results.Add(new ExternalXmltvSourceDocument(source, cachedEntry, cachedChannels));
                    continue;
                }

                string? stagingPath = null;
                ExternalXmltvStagingLease? stagingLease = null;
                bool retainStagingFile = false;
                try
                {
                    stagingLease = await _cacheStore.CreateStagingFileAsync(cancellationToken).ConfigureAwait(false);
                    stagingPath = stagingLease.Path;
                    bool fetched;
                    var stagingStream = new FileStream(
                        stagingPath,
                        FileMode.Open,
                        FileAccess.Write,
                        FileShare.None,
                        81920,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await using (stagingStream.ConfigureAwait(false))
                    {
                        fetched = await _fetcher.FetchXmltvToStreamAsync(source, stagingStream, cancellationToken).ConfigureAwait(false);
                        if (fetched)
                        {
                            await stagingStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                        }
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (!fetched)
                    {
                        _logger.LogWarning("Failed to fetch external XMLTV source {SourceId}", source.SourceId);
                        AddCachedDocumentOrWarn(results, source, cachedEntry, cachedChannels, channels, providerConfigs, "fetch failed");
                        continue;
                    }

                    source.LastParseError = null;
                    List<XmltvChannel> parsedChannels;
                    var validationStream = new FileStream(
                        stagingPath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.Read,
                        81920,
                        FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await using (validationStream.ConfigureAwait(false))
                    {
                        parsedChannels = _parser.ParseXmltvChannels(validationStream, source, cancellationToken);
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                    if (parsedChannels.Count == 0 || !string.IsNullOrEmpty(source.LastParseError))
                    {
                        _logger.LogWarning("Rejected invalid or empty XMLTV data from source {SourceId}", source.SourceId);
                        AddCachedDocumentOrWarn(results, source, cachedEntry, cachedChannels, channels, providerConfigs, "new data was invalid");
                        continue;
                    }

                    TryMatchChannels(source, parsedChannels, channels, providerConfigs);
                    long stagingLength = new FileInfo(stagingPath).Length;
                    ExternalXmltvCacheEntry promoted;
                    try
                    {
                        promoted = await _cacheStore.PromoteAsync(source, stagingPath, cancellationToken).ConfigureAwait(false);
                        stagingPath = null;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogWarning(
                            "Could not persist validated XMLTV data for source {SourceId}; using it for this EPG build only",
                            source.SourceId);
                        promoted = new ExternalXmltvCacheEntry(
                            stagingPath ?? throw new InvalidOperationException("The staging path is unavailable."),
                            stagingLength,
                            DateTime.UtcNow,
                            StagingLease: stagingLease ?? throw new InvalidOperationException("The staging lease is unavailable."));
                        retainStagingFile = true;
                    }

                    results.Add(new ExternalXmltvSourceDocument(source, promoted, parsedChannels));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning("Could not stage external XMLTV data for source {SourceId}", source.SourceId);
                    AddCachedDocumentOrWarn(results, source, cachedEntry, cachedChannels, channels, providerConfigs, "staging or cache I/O failed");
                }
                finally
                {
                    if (!retainStagingFile && stagingLease != null)
                    {
                        if (stagingPath != null)
                        {
                            _cacheStore.DeleteStagingFile(stagingLease);
                        }
                        else
                        {
                            _cacheStore.ReleaseStagingLease(stagingLease);
                        }
                    }
                }
            }

            ownershipTransferred = true;
            return results;
        }
        finally
        {
            if (!ownershipTransferred)
            {
                CleanupTemporaryDocuments(results);
            }

            _processLock.Release();
        }
    }

    /// <summary>
    /// Removes temporary staging files after a file-backed source has been consumed.
    /// </summary>
    /// <param name="documents">The processed sources.</param>
    public void CleanupTemporaryDocuments(IEnumerable<ExternalXmltvSourceDocument> documents)
    {
        foreach (var document in documents)
        {
            if (document.CacheEntry.IsTemporary)
            {
                _cacheStore.DeleteStagingFile(document.CacheEntry.StagingLease!);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _processLock.Dispose();
        }
    }

    private void AddCachedDocumentOrWarn(
        List<ExternalXmltvSourceDocument> results,
        ExternalXmltvSource source,
        ExternalXmltvCacheEntry? cachedEntry,
        List<XmltvChannel>? cachedChannels,
        List<LiveStreamInfo> channels,
        List<ProviderConfig> providerConfigs,
        string failureReason)
    {
        if (cachedEntry == null || cachedChannels == null)
        {
            _logger.LogWarning(
                "Skipping external XMLTV source {SourceId}: {FailureReason} and no validated cache is available",
                source.SourceId,
                failureReason);
            return;
        }

        _logger.LogWarning(
            "Using last validated XMLTV data for source {SourceId}: refresh {FailureReason}",
            source.SourceId,
            failureReason);
        TryMatchChannels(source, cachedChannels, channels, providerConfigs);
        results.Add(new ExternalXmltvSourceDocument(source, cachedEntry, cachedChannels));
    }

    private void TryMatchChannels(
        ExternalXmltvSource source,
        List<XmltvChannel> xmltvChannels,
        List<LiveStreamInfo> channels,
        List<ProviderConfig> providerConfigs)
    {
        Plugin.WithExternalXmltvConfigurationLock(() => TryMatchChannelsLocked(source, xmltvChannels, channels, providerConfigs));
    }

    private void TryMatchChannelsLocked(
        ExternalXmltvSource source,
        List<XmltvChannel> xmltvChannels,
        List<LiveStreamInfo> channels,
        List<ProviderConfig> providerConfigs)
    {
        if (!source.EnableAutoMatch && !source.ChannelMappings.Any(mapping => !mapping.IsManual))
        {
            return;
        }

        var duplicateProviderIds = providerConfigs
            .Where(provider => !string.IsNullOrWhiteSpace(provider.ProviderId))
            .GroupBy(provider => provider.ProviderId, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        if (duplicateProviderIds.Count > 0)
        {
            _logger.LogWarning(
                "Excluded {DuplicateProviderCount} duplicate provider identities from XMLTV auto-matching for source {SourceId}",
                duplicateProviderIds.Count,
                source.SourceId);
        }

        var validChannels = new List<LiveStreamInfo>(channels.Count);
        int invalidProviderIndexes = 0;
        foreach (var channel in channels)
        {
            if ((uint)channel.ProviderIndex >= (uint)providerConfigs.Count)
            {
                invalidProviderIndexes++;
                continue;
            }

            var providerId = providerConfigs[channel.ProviderIndex].ProviderId;
            if (!string.IsNullOrWhiteSpace(providerId) && !duplicateProviderIds.Contains(providerId))
            {
                validChannels.Add(channel);
            }
        }

        if (invalidProviderIndexes > 0)
        {
            _logger.LogWarning(
                "Excluded {InvalidChannelCount} channels with invalid provider indices from XMLTV auto-matching for source {SourceId}",
                invalidProviderIndexes,
                source.SourceId);
        }

        if (validChannels.Count == 0)
        {
            _logger.LogWarning("XMLTV auto-matching has no channels with unique provider identities for source {SourceId}", source.SourceId);
            return;
        }

        _parser.MatchChannels(xmltvChannels, validChannels, source, providerConfigs);
    }

    private List<XmltvChannel> ParseFile(string path, ExternalXmltvSource source, CancellationToken cancellationToken)
    {
        source.LastParseError = null;
        using var stream = _cacheStore.OpenRead(new ExternalXmltvCacheEntry(path, new FileInfo(path).Length, DateTime.UtcNow));
        return _parser.ParseXmltvChannels(stream, source, cancellationToken);
    }

    /// <summary>
    /// Appends external XMLTV programmes from a validated cache file.
    /// </summary>
    /// <param name="builder">The main XMLTV document builder.</param>
    /// <param name="cacheEntry">The validated source file.</param>
    /// <param name="source">The source settings and channel mappings.</param>
    /// <param name="channels">Current provider-qualified channels.</param>
    /// <param name="providerConfigs">Current provider configurations.</param>
    /// <param name="window">The EPG time window in Unix seconds.</param>
    /// <param name="maxOutputCharacters">Remaining external output budget.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of characters appended.</returns>
    public int AppendExternalProgrammesFromFile(
        StringBuilder builder,
        ExternalXmltvCacheEntry cacheEntry,
        ExternalXmltvSource source,
        List<LiveStreamInfo> channels,
        List<ProviderConfig> providerConfigs,
        (long Start, long End) window,
        int maxOutputCharacters,
        CancellationToken cancellationToken)
    {
        using var stream = _cacheStore.OpenRead(cacheEntry);
        return AppendExternalProgrammesFromStream(
            builder,
            stream,
            source,
            channels,
            providerConfigs,
            window,
            maxOutputCharacters,
            cancellationToken);
    }

    /// <summary>
    /// Appends external XMLTV programmes from a streaming document.
    /// </summary>
    /// <param name="builder">The main XMLTV document builder.</param>
    /// <param name="xmlStream">The XMLTV document stream. The stream remains open.</param>
    /// <param name="source">The source settings and channel mappings.</param>
    /// <param name="channels">Current provider-qualified channels.</param>
    /// <param name="providerConfigs">Current provider configurations.</param>
    /// <param name="window">The EPG time window in Unix seconds.</param>
    /// <param name="maxOutputCharacters">Remaining external output budget.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of characters appended.</returns>
    public int AppendExternalProgrammesFromStream(
        StringBuilder builder,
        Stream xmlStream,
        ExternalXmltvSource source,
        List<LiveStreamInfo> channels,
        List<ProviderConfig> providerConfigs,
        (long Start, long End) window,
        int maxOutputCharacters,
        CancellationToken cancellationToken)
    {
        var providerIdMap = BuildProviderIdMap(channels, providerConfigs, source.SourceId);
        var channelIdMap = new Dictionary<string, string>(StringComparer.Ordinal);
        int staleMappings = 0;
        foreach (var mapping in source.ChannelMappings)
        {
            if (!providerIdMap.TryGetValue(mapping.ProviderId, out var providerData))
            {
                _logger.LogWarning(
                    "Stale XMLTV mapping for source {SourceId}, external channel {ExternalChannelId}: provider identity is missing or ambiguous",
                    source.SourceId,
                    mapping.ExternalChannelId);
                staleMappings++;
                continue;
            }

            if (!providerData.Channels.Any(channel => channel.StreamId == mapping.StreamId))
            {
                _logger.LogWarning(
                    "Stale XMLTV mapping for source {SourceId}, external channel {ExternalChannelId}: provider stream is missing",
                    source.SourceId,
                    mapping.ExternalChannelId);
                staleMappings++;
                continue;
            }

            channelIdMap[mapping.ExternalChannelId] =
                XtreamTunerHost.BuildChannelId(providerData.ProviderIndex, mapping.StreamId);
        }

        if (staleMappings > 0)
        {
            _logger.LogInformation(
                "Skipped {StaleMappingCount} stale mappings in external XMLTV source {SourceId}",
                staleMappings,
                source.SourceId);
        }

        var fragment = new StringBuilder();
        int processedCount = 0;
        int appendedCount = 0;
        bool outputLimitReached = false;
        try
        {
            using var reader = XmlReader.Create(xmlStream, ExternalXmltvParser.CreateSettings());
            if (reader.MoveToContent() != XmlNodeType.Element
                || reader.LocalName != "tv"
                || reader.NamespaceURI.Length != 0)
            {
                _logger.LogWarning("Invalid XMLTV root for aggregation from source {SourceId}", source.SourceId);
                return 0;
            }

            while (reader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (reader.Depth > ExternalXmltvParser.MaxXmltvDepth)
                {
                    throw new XmlException("XMLTV nesting depth exceeds the configured limit.");
                }

                if (reader.NodeType != XmlNodeType.Element
                    || reader.LocalName != "programme"
                    || reader.NamespaceURI.Length != 0)
                {
                    continue;
                }

                processedCount++;
                var channelAttr = ExternalXmltvParser.ReadBoundedAttribute(reader, "channel", MaxProgrammeAttributeCharacters);
                var startAttr = ExternalXmltvParser.ReadBoundedAttribute(reader, "start", MaxProgrammeAttributeCharacters);
                var stopAttr = ExternalXmltvParser.ReadBoundedAttribute(reader, "stop", MaxProgrammeAttributeCharacters);
                if (string.IsNullOrEmpty(channelAttr)
                    || !channelIdMap.TryGetValue(channelAttr, out var tunerChannelId)
                    || !TryParseXmltvTimestamp(startAttr, out var startUtc)
                    || !TryParseXmltvTimestamp(stopAttr, out var stopUtc)
                    || stopUtc <= startUtc)
                {
                    ConsumeSubtree(reader, cancellationToken);
                    continue;
                }

                var startUnix = startUtc.ToUnixTimeSeconds();
                var stopUnix = stopUtc.ToUnixTimeSeconds();
                if (stopUnix <= window.Start || startUnix >= window.End)
                {
                    ConsumeSubtree(reader, cancellationToken);
                    continue;
                }

                var programme = ReadProgramme(reader, cancellationToken);
                var programmeXml = FormatProgramme(tunerChannelId, startUtc, stopUtc, programme);
                if (programmeXml.Length > maxOutputCharacters - fragment.Length)
                {
                    outputLimitReached = true;
                    break;
                }

                fragment.Append(programmeXml);
                appendedCount++;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (XmlException)
        {
            _logger.LogWarning("Invalid XMLTV programme data for source {SourceId}; source output was discarded", source.SourceId);
            return 0;
        }
        catch (IOException)
        {
            _logger.LogWarning("Could not read XMLTV data for source {SourceId}; source output was discarded", source.SourceId);
            return 0;
        }
        catch (Exception)
        {
            _logger.LogError("Failed to aggregate XMLTV programmes for source {SourceId}", source.SourceId);
            return 0;
        }

        if (outputLimitReached)
        {
            _logger.LogWarning(
                "External XMLTV output budget reached for source {SourceId}; additional programmes were omitted",
                source.SourceId);
        }

        builder.Append(fragment);
        _logger.LogInformation(
            "Aggregated {AppendedCount} programmes from external source {SourceId} ({ProcessedCount} programmes read)",
            appendedCount,
            source.SourceId,
            processedCount);
        return fragment.Length;
    }

    /// <summary>
    /// Compatibility overload for callers that already have XML in memory.
    /// Production aggregation uses the file-backed overload.
    /// </summary>
    /// <param name="builder">The main XMLTV document builder.</param>
    /// <param name="externalXmlContent">The external XMLTV document.</param>
    /// <param name="source">The source settings and channel mappings.</param>
    /// <param name="channels">Current provider-qualified channels.</param>
    /// <param name="providerConfigs">Current provider configurations.</param>
    /// <param name="window">The EPG time window in Unix seconds.</param>
    public void AppendExternalProgrammes(
        StringBuilder builder,
        string externalXmlContent,
        ExternalXmltvSource source,
        List<LiveStreamInfo> channels,
        List<ProviderConfig> providerConfigs,
        (long Start, long End) window)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(externalXmlContent));
        _ = AppendExternalProgrammesFromStream(
            builder,
            stream,
            source,
            channels,
            providerConfigs,
            window,
            MaxAggregatedProgrammeCharacters,
            CancellationToken.None);
    }

    private static void ConsumeSubtree(XmlReader reader, CancellationToken cancellationToken)
    {
        using var subtree = reader.ReadSubtree();
        while (subtree.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    private static ProgrammeFields ReadProgramme(XmlReader reader, CancellationToken cancellationToken)
    {
        string? title = null;
        string? description = null;
        string? category = null;
        string? ratingValue = null;
        using var subtree = reader.ReadSubtree();
        while (subtree.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (subtree.Depth != 1
                || subtree.NodeType != XmlNodeType.Element
                || subtree.NamespaceURI.Length != 0)
            {
                continue;
            }

            switch (subtree.LocalName)
            {
                case "title" when title == null:
                    title = ExternalXmltvParser.ReadBoundedElementText(subtree, MaxProgrammeTextCharacters);
                    break;
                case "desc" when description == null:
                    description = ExternalXmltvParser.ReadBoundedElementText(subtree, MaxProgrammeTextCharacters);
                    break;
                case "category" when category == null:
                    category = ExternalXmltvParser.ReadBoundedElementText(subtree, MaxProgrammeTextCharacters);
                    break;
                case "rating" when ratingValue == null:
                    ratingValue = ReadRatingValue(subtree, cancellationToken);
                    break;
            }
        }

        return new ProgrammeFields(title ?? "Untitled", description, category, ratingValue);
    }

    private static string? ReadRatingValue(XmlReader reader, CancellationToken cancellationToken)
    {
        using var subtree = reader.ReadSubtree();
        while (subtree.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (subtree.NodeType == XmlNodeType.Element
                && subtree.LocalName == "value"
                && subtree.NamespaceURI.Length == 0)
            {
                return ExternalXmltvParser.ReadBoundedElementText(subtree, MaxProgrammeTextCharacters);
            }
        }

        return null;
    }

    private static string FormatProgramme(
        string channelId,
        DateTimeOffset startUtc,
        DateTimeOffset stopUtc,
        ProgrammeFields fields)
    {
        var programme = new StringBuilder();
        programme.Append(CultureInfo.InvariantCulture, $"  <programme start=\"{FormatXmltvTimestamp(startUtc)}\" stop=\"{FormatXmltvTimestamp(stopUtc)}\" channel=\"{EscapeXml(channelId)}\">\n");
        programme.Append(CultureInfo.InvariantCulture, $"    <title>{EscapeXml(fields.Title)}</title>\n");
        if (!string.IsNullOrEmpty(fields.Description))
        {
            programme.Append(CultureInfo.InvariantCulture, $"    <desc>{EscapeXml(fields.Description)}</desc>\n");
        }

        if (!string.IsNullOrEmpty(fields.Category))
        {
            programme.Append(CultureInfo.InvariantCulture, $"    <category>{EscapeXml(fields.Category)}</category>\n");
        }

        if (!string.IsNullOrEmpty(fields.Rating))
        {
            programme.Append(CultureInfo.InvariantCulture, $"    <rating><value>{EscapeXml(fields.Rating)}</value></rating>\n");
        }

        programme.AppendLine("  </programme>");
        return programme.ToString();
    }

    private static bool TryParseXmltvTimestamp(string? timestamp, out DateTimeOffset result)
    {
        result = DateTimeOffset.MinValue;
        if (string.IsNullOrWhiteSpace(timestamp))
        {
            return false;
        }

        timestamp = timestamp.Trim();
        try
        {
            const int dateTimeLength = 14;
            if (timestamp.Length < dateTimeLength)
            {
                return false;
            }

            var dateTimePart = timestamp.Substring(0, dateTimeLength);
            if (!DateTime.TryParseExact(
                    dateTimePart,
                    "yyyyMMddHHmmss",
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.None,
                    out var dateTime))
            {
                return false;
            }

            var offsetPart = timestamp.Substring(dateTimeLength).Trim();
            TimeSpan offset = TimeSpan.Zero;
            if (!string.IsNullOrEmpty(offsetPart))
            {
                if (offsetPart.Length != 5
                    || (offsetPart[0] != '+' && offsetPart[0] != '-')
                    || !int.TryParse(offsetPart.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
                    || !int.TryParse(offsetPart.AsSpan(3, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
                    || hours > 14
                    || minutes > 59
                    || (hours == 14 && minutes != 0))
                {
                    return false;
                }

                offset = new TimeSpan(hours, minutes, 0);
                if (offsetPart[0] == '-')
                {
                    offset = offset.Negate();
                }
            }

            result = new DateTimeOffset(dateTime, offset);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static string FormatXmltvTimestamp(DateTimeOffset value)
    {
        var dateTime = value.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var offsetMinutes = (int)value.Offset.TotalMinutes;
        var offset = string.Create(
            CultureInfo.InvariantCulture,
            $"{(offsetMinutes < 0 ? "-" : "+")}{Math.Abs(offsetMinutes) / 60:D2}{Math.Abs(offsetMinutes) % 60:D2}");
        return $"{dateTime} {offset}";
    }

    private static string EscapeXml(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text;
        }

        return text
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&apos;", StringComparison.Ordinal);
    }

    private Dictionary<string, (int ProviderIndex, List<LiveStreamInfo> Channels)> BuildProviderIdMap(
        List<LiveStreamInfo> channels,
        List<ProviderConfig> providerConfigs,
        string sourceId)
    {
        var duplicateProviderIds = providerConfigs
            .Where(provider => !string.IsNullOrWhiteSpace(provider.ProviderId))
            .GroupBy(provider => provider.ProviderId, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        if (duplicateProviderIds.Count > 0)
        {
            _logger.LogWarning(
                "Ignoring {DuplicateProviderCount} duplicate provider identities while aggregating XMLTV source {SourceId}",
                duplicateProviderIds.Count,
                sourceId);
        }

        var providerMap = new Dictionary<string, (int ProviderIndex, List<LiveStreamInfo> Channels)>(StringComparer.Ordinal);
        int invalidProviderIndexes = 0;
        foreach (var channel in channels)
        {
            if ((uint)channel.ProviderIndex >= (uint)providerConfigs.Count)
            {
                invalidProviderIndexes++;
                continue;
            }

            var providerId = providerConfigs[channel.ProviderIndex].ProviderId;
            if (string.IsNullOrWhiteSpace(providerId) || duplicateProviderIds.Contains(providerId))
            {
                continue;
            }

            if (!providerMap.TryGetValue(providerId, out var existing))
            {
                providerMap[providerId] = (channel.ProviderIndex, new List<LiveStreamInfo> { channel });
            }
            else if (existing.ProviderIndex == channel.ProviderIndex)
            {
                existing.Channels.Add(channel);
            }
        }

        if (invalidProviderIndexes > 0)
        {
            _logger.LogWarning(
                "Ignored {InvalidChannelCount} channels with negative or out-of-range provider indices for source {SourceId}",
                invalidProviderIndexes,
                sourceId);
        }

        return providerMap;
    }

    private sealed record ProgrammeFields(string Title, string? Description, string? Category, string? Rating);
}
