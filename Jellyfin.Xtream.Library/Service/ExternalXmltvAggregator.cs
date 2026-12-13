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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Aggregates external XMLTV sources and injects programmes into the main EPG generation.
/// </summary>
public class ExternalXmltvAggregator
{
    private readonly ExternalXmltvFetcher _fetcher;
    private readonly ExternalXmltvParser _parser;
    private readonly ILogger<ExternalXmltvAggregator> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ExternalXmltvAggregator"/> class.
    /// </summary>
    /// <param name="fetcher">The XMLTV fetcher service.</param>
    /// <param name="parser">The XMLTV parser service.</param>
    /// <param name="logger">The logger instance.</param>
    public ExternalXmltvAggregator(
        ExternalXmltvFetcher fetcher,
        ExternalXmltvParser parser,
        ILogger<ExternalXmltvAggregator> logger)
    {
        _fetcher = fetcher;
        _parser = parser;
        _logger = logger;
    }

    /// <summary>
    /// Fetches and parses external XMLTV sources as needed.
    /// Automatically matches channels if enable and no prior mappings exist.
    /// Returns both the source configuration and the fetched XML content.
    /// </summary>
    /// <param name="sources">The external XMLTV sources to process.</param>
    /// <param name="channels">The Xtream Live TV channels for matching.</param>
    /// <param name="providerConfigs">List of active provider configurations, indexed by ProviderIndex.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A list of (source, xmlContent) tuples for sources that were successfully fetched and parsed.</returns>
    public async Task<List<(ExternalXmltvSource Source, string XmlContent)>> ProcessExternalSourcesAsync(
        List<ExternalXmltvSource> sources,
        List<LiveStreamInfo> channels,
        List<ProviderConfig> providerConfigs,
        CancellationToken cancellationToken)
    {
        var results = new List<(ExternalXmltvSource, string)>();

        foreach (var source in sources.Where(s => s.Enabled))
        {
            if (source.LastFetchUtc == DateTime.MinValue || DateTime.UtcNow - source.LastFetchUtc >= TimeSpan.FromHours(source.RefreshIntervalHours))
            {
                var xmlContent = await _fetcher.FetchXmltvAsync(source, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrEmpty(xmlContent))
                {
                    continue;
                }

                var parsedChannels = _parser.ParseXmltvChannels(xmlContent, source);
                if (parsedChannels.Count == 0)
                {
                    continue;
                }

                if (source.EnableAutoMatch && source.ChannelMappings.Count == 0 && source.AmbiguousMappings.Count == 0)
                {
                    _parser.MatchChannels(parsedChannels, channels, source, providerConfigs);
                }

                results.Add((source, xmlContent));
            }
            else
            {
                _logger.LogDebug("Skipping external XMLTV source {SourceId}: cache still valid", source.SourceId);
            }
        }

        return results;
    }

    /// <summary>
    /// Appends external XMLTV programmes to the main EPG output.
    /// Only programmes mapped to Xtream channels are included.
    /// Validates that mapped provider IDs still exist in the channel list to ensure identity correctness.
    /// </summary>
    /// <param name="builder">The XML string builder for the XMLTV document.</param>
    /// <param name="externalXmlContent">The raw external XMLTV XML string.</param>
    /// <param name="source">The source configuration containing channel mappings.</param>
    /// <param name="channels">The Xtream channels for ID resolution.</param>
    /// <param name="providerConfigs">List of active provider configurations, indexed by ProviderIndex.</param>
    /// <param name="window">The EPG time window (Unix seconds).</param>
    public void AppendExternalProgrammes(
        System.Text.StringBuilder builder,
        string externalXmlContent,
        ExternalXmltvSource source,
        List<LiveStreamInfo> channels,
        List<ProviderConfig> providerConfigs,
        (long Start, long End) window)
    {
        try
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 100 * 1024 * 1024,
                IgnoreWhitespace = true,
                IgnoreComments = true,
                ConformanceLevel = ConformanceLevel.Document
            };

            using var reader = new System.IO.StringReader(externalXmlContent);
            using var xmlReader = XmlReader.Create(reader, settings);
            var doc = XDocument.Load(xmlReader);
            var root = doc.Root;

            if (root == null || root.Name.LocalName != "tv")
            {
                _logger.LogWarning("Invalid XMLTV root for aggregation from source {SourceId}", source.SourceId);
                return;
            }

            int processedCount = 0;
            int appendedCount = 0;

            // Build provider ID → (ProviderIndex, channels) map to validate identity and resolve mappings.
            var providerIdMap = BuildProviderIdMap(channels, providerConfigs);

            var channelIdMap = new Dictionary<string, string>(StringComparer.Ordinal);
            int staleMappings = 0;

            foreach (var mapping in source.ChannelMappings)
            {
                // Validate that the provider ID still exists and resolve to current index.
                if (!providerIdMap.TryGetValue(mapping.ProviderId, out var providerData))
                {
                    // Provider no longer exists; mark mapping as stale.
                    _logger.LogWarning(
                        "Stale mapping for XMLTV channel {ExternalChannelId}: provider '{ProviderId}' no longer exists",
                        mapping.ExternalChannelId,
                        mapping.ProviderId);
                    staleMappings++;
                    continue;
                }

                var providerIndex = providerData.ProviderIndex;
                var providerChannels = providerData.Channels;

                // Verify stream still exists in the mapped provider.
                if (!providerChannels.Any(c => c.StreamId == mapping.StreamId))
                {
                    _logger.LogWarning(
                        "Stale mapping for XMLTV channel {ExternalChannelId}: stream {StreamId} no longer exists in provider '{ProviderId}'",
                        mapping.ExternalChannelId,
                        mapping.StreamId,
                        mapping.ProviderId);
                    staleMappings++;
                    continue;
                }

                var tunerChannelId = XtreamTunerHost.BuildChannelId(providerIndex, mapping.StreamId);
                channelIdMap[mapping.ExternalChannelId] = tunerChannelId;
            }

            if (staleMappings > 0)
            {
                _logger.LogInformation(
                    "Skipped {StaleMappingCount} stale mappings in source {SourceId} due to provider/stream changes",
                    staleMappings,
                    source.SourceId);
            }

            foreach (var programme in root.Elements(XName.Get("programme")))
            {
                try
                {
                    processedCount++;

                    var channelAttr = programme.Attribute("channel")?.Value;
                    if (string.IsNullOrEmpty(channelAttr) || !channelIdMap.TryGetValue(channelAttr, out var tunerChannelId))
                    {
                        continue;
                    }

                    var startAttr = programme.Attribute("start")?.Value;
                    var stopAttr = programme.Attribute("stop")?.Value;

                    if (!TryParseXmltvTimestamp(startAttr, out var startUtc) || !TryParseXmltvTimestamp(stopAttr, out var stopUtc))
                    {
                        continue;
                    }

                    var startUnix = (long)startUtc.ToUnixTimeSeconds();
                    var stopUnix = (long)stopUtc.ToUnixTimeSeconds();

                    if (stopUnix <= window.Start || startUnix >= window.End)
                    {
                        continue;
                    }

                    var title = programme.Element(XName.Get("title"))?.Value ?? "Untitled";
                    var desc = programme.Element(XName.Get("desc"))?.Value;

                    builder.Append(CultureInfo.InvariantCulture, $"  <programme start=\"{FormatXmltvTimestamp(startUtc)}\" stop=\"{FormatXmltvTimestamp(stopUtc)}\" channel=\"{EscapeXml(tunerChannelId)}\">\n");
                    builder.Append(CultureInfo.InvariantCulture, $"    <title>{EscapeXml(title)}</title>\n");

                    if (!string.IsNullOrEmpty(desc))
                    {
                        builder.Append(CultureInfo.InvariantCulture, $"    <desc>{EscapeXml(desc)}</desc>\n");
                    }

                    var category = programme.Element(XName.Get("category"))?.Value;
                    if (!string.IsNullOrEmpty(category))
                    {
                        builder.Append(CultureInfo.InvariantCulture, $"    <category>{EscapeXml(category)}</category>\n");
                    }

                    var rating = programme.Element(XName.Get("rating"));
                    if (rating != null)
                    {
                        var ratingValue = rating.Element(XName.Get("value"))?.Value;
                        if (!string.IsNullOrEmpty(ratingValue))
                        {
                            builder.Append(CultureInfo.InvariantCulture, $"    <rating><value>{EscapeXml(ratingValue)}</value></rating>\n");
                        }
                    }

                    builder.AppendLine("  </programme>");
                    appendedCount++;
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to process XMLTV programme from source {SourceId}", source.SourceId);
                }
            }

            _logger.LogInformation("Aggregated {AppendedCount} programmes from external source {SourceId} ({ProcessedCount} total read)", appendedCount, source.SourceId, processedCount);
        }
        catch (XmlException ex) when (ex.Message.Contains("DOCTYPE", StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(ex, "DTD attack detected in external XMLTV content from source {SourceId}", source.SourceId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to append external programmes from source {SourceId}", source.SourceId);
        }
    }

    /// <summary>
    /// Parses XMLTV timestamp format (e.g., "20261213101606 +0100") to DateTimeOffset.
    /// </summary>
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
            const int expectedLength = 13;
            if (timestamp.Length < expectedLength)
            {
                return false;
            }

            var dateTimePart = timestamp.Substring(0, expectedLength);
            if (!long.TryParse(dateTimePart, out var dateTimeLong))
            {
                return false;
            }

            var year = (int)(dateTimeLong / 10000000000);
            var month = (int)((dateTimeLong / 100000000) % 100);
            var day = (int)((dateTimeLong / 1000000) % 100);
            var hour = (int)((dateTimeLong / 10000) % 100);
            var minute = (int)((dateTimeLong / 100) % 100);
            var second = (int)(dateTimeLong % 100);

            try
            {
                var dt = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified);

                var tzPart = timestamp.Substring(expectedLength).Trim();
                TimeSpan offset = TimeSpan.Zero;

                if (!string.IsNullOrEmpty(tzPart))
                {
                    tzPart = tzPart.Replace(" ", string.Empty, StringComparison.Ordinal);
                    if (tzPart.Length == 5 && (tzPart[0] == '+' || tzPart[0] == '-'))
                    {
                        if (int.TryParse(tzPart.AsSpan(1, 2), out var tzHours) && int.TryParse(tzPart.AsSpan(3, 2), out var tzMinutes))
                        {
                            offset = new TimeSpan(tzHours, tzMinutes, 0);
                            if (tzPart[0] == '-')
                            {
                                offset = offset.Negate();
                            }
                        }
                    }
                }

                result = new DateTimeOffset(dt, offset);
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Formats a DateTimeOffset to XMLTV timestamp format (e.g., "20261213101606 +0100").
    /// </summary>
    private static string FormatXmltvTimestamp(DateTimeOffset dt)
    {
        var utcDt = dt.UtcDateTime;
        var dateTimeStr = utcDt.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var offset = dt.Offset;
        var offsetStr = $"{(offset < TimeSpan.Zero ? "-" : "+")}{Math.Abs(offset.Hours):D2}{Math.Abs(offset.Minutes):D2}";
        return $"{dateTimeStr} {offsetStr}";
    }

    /// <summary>
    /// Escapes XML special characters.
    /// </summary>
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

    /// <summary>
    /// Builds a map of provider IDs to their current index and channels.
    /// Used to validate that mapped provider IDs still exist and resolve to current indices.
    /// </summary>
    /// <param name="channels">The current list of Xtream channels grouped by provider.</param>
    /// <param name="providerConfigs">List of active provider configurations, indexed by ProviderIndex.</param>
    /// <returns>A dictionary mapping provider ID to (ProviderIndex, List&lt;LiveStreamInfo&gt;).</returns>
    private static Dictionary<string, (int ProviderIndex, List<LiveStreamInfo> Channels)> BuildProviderIdMap(
        List<LiveStreamInfo> channels,
        List<ProviderConfig> providerConfigs)
    {
        var providerMap = new Dictionary<string, (int ProviderIndex, List<LiveStreamInfo> Channels)>(StringComparer.Ordinal);

        foreach (var channel in channels)
        {
            if (channel.ProviderIndex >= providerConfigs.Count)
            {
                continue; // Provider no longer exists (edge case during reorder/deletion)
            }

            var providerConfig = providerConfigs[channel.ProviderIndex];
            var providerId = providerConfig.ProviderId;

            if (!providerMap.TryGetValue(providerId, out var existing))
            {
                providerMap[providerId] = (channel.ProviderIndex, new List<LiveStreamInfo> { channel });
            }
            else
            {
                existing.Channels.Add(channel);
            }
        }

        return providerMap;
    }
}
