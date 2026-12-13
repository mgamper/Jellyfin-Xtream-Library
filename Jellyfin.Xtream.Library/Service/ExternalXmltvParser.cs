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
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Parses external XMLTV sources and matches channels to Xtream Live TV channels.
/// </summary>
public class ExternalXmltvParser
{
    private readonly ILogger<ExternalXmltvParser> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ExternalXmltvParser"/> class.
    /// </summary>
    /// <param name="logger">The logger instance.</param>
    public ExternalXmltvParser(ILogger<ExternalXmltvParser> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// Parses XMLTV content and extracts channel information.
    /// </summary>
    /// <param name="xmlContent">The XMLTV XML content as a string.</param>
    /// <param name="source">The source configuration to store parse errors in.</param>
    /// <returns>A list of extracted channels, or empty if parse fails.</returns>
    public List<XmltvChannel> ParseXmltvChannels(string xmlContent, ExternalXmltvSource source)
    {
        var channels = new List<XmltvChannel>();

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

            using var reader = new StringReader(xmlContent);
            using var xmlReader = XmlReader.Create(reader, settings);
            var doc = XDocument.Load(xmlReader);
            var root = doc.Root;

            if (root == null || root.Name.LocalName != "tv")
            {
                source.LastParseError = "Root element is not <tv>";
                _logger.LogWarning("Invalid XMLTV root element for source {SourceId}", source.SourceId);
                return channels;
            }

            foreach (var channelElement in root.Elements(XName.Get("channel")))
            {
                try
                {
                    var channelId = channelElement.Attribute("id")?.Value;
                    if (string.IsNullOrWhiteSpace(channelId))
                    {
                        continue;
                    }

                    var channel = new XmltvChannel { ChannelId = channelId };

                    var displayNames = channelElement
                        .Elements(XName.Get("display-name"))
                        .Select(e => e.Value)
                        .Where(v => !string.IsNullOrWhiteSpace(v))
                        .ToList();

                    channel.DisplayNames.AddRange(displayNames);

                    var icon = channelElement.Element(XName.Get("icon"));
                    if (icon != null)
                    {
                        channel.IconUrl = icon.Attribute("src")?.Value;
                    }

                    if (channel.DisplayNames.Count > 0 || !string.IsNullOrWhiteSpace(channel.IconUrl))
                    {
                        channels.Add(channel);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to parse XMLTV channel element for source {SourceId}", source.SourceId);
                }
            }

            source.LastParseUtc = DateTime.UtcNow;
            source.LastParseError = null;
            _logger.LogInformation("Parsed {ChannelCount} channels from XMLTV source {SourceId}", channels.Count, source.SourceId);

            return channels;
        }
        catch (XmlException ex) when (ex.Message.Contains("DOCTYPE", StringComparison.OrdinalIgnoreCase))
        {
            source.LastParseError = "DTD attack detected: DOCTYPE not allowed";
            _logger.LogWarning(ex, "DTD attack detected in XMLTV content for source {SourceId}", source.SourceId);
            return channels;
        }
        catch (Exception ex)
        {
            source.LastParseError = $"Parse error: {ex.Message}";
            _logger.LogError(ex, "Failed to parse XMLTV content for source {SourceId}", source.SourceId);
            return channels;
        }
    }

    /// <summary>
    /// Matches external XMLTV channels to Xtream Live TV channels using fuzzy name matching.
    /// Updates the source's mapping lists with results.
    /// </summary>
    /// <param name="xmltvChannels">The XMLTV channels to match.</param>
    /// <param name="xtreamChannels">The Xtream Live TV channels to match against.</param>
    /// <param name="source">The source configuration (mappings are stored here).</param>
    /// <param name="providerConfigs">List of active ProviderConfigs, indexed by ProviderIndex.</param>
    public void MatchChannels(
        List<XmltvChannel> xmltvChannels,
        List<LiveStreamInfo> xtreamChannels,
        ExternalXmltvSource source,
        List<ProviderConfig> providerConfigs)
    {
        source.AmbiguousMappings.Clear();
        source.UnmappedChannelIds.Clear();

        if (xmltvChannels.Count == 0 || xtreamChannels.Count == 0)
        {
            _logger.LogWarning("Cannot match channels: {XmltvCount} XMLTV channels, {XtreamCount} Xtream channels", xmltvChannels.Count, xtreamChannels.Count);
            return;
        }

        foreach (var xmltvChannel in xmltvChannels)
        {
            if (source.ChannelMappings.Any(m => m.ExternalChannelId == xmltvChannel.ChannelId))
            {
                continue;
            }

            var candidates = FindCandidateMatches(xmltvChannel, xtreamChannels);

            if (candidates.Count == 1)
            {
                var (providerIndex, streamId) = candidates[0];
                var providerId = providerIndex < providerConfigs.Count ? providerConfigs[providerIndex].ProviderId : string.Empty;

                source.ChannelMappings.Add(new ExternalChannelMapping
                {
                    ExternalChannelId = xmltvChannel.ChannelId,
                    ProviderId = providerId,
                    StreamId = streamId,
                    MatchMethod = "ConservativeMatch",
                    Confidence = 50,
                    LastVerifiedUtc = DateTime.UtcNow,
                });
                _logger.LogDebug("Matched XMLTV channel {XmltvChannelId} to Xtream channel (providerId={ProviderId}, stream={StreamId})", xmltvChannel.ChannelId, providerId, streamId);
            }
            else if (candidates.Count > 1)
            {
                var mappings = candidates.Select(c =>
                {
                    var providerId = c.ProviderIndex < providerConfigs.Count ? providerConfigs[c.ProviderIndex].ProviderId : string.Empty;
                    return new ExternalChannelMapping
                    {
                        ExternalChannelId = xmltvChannel.ChannelId,
                        ProviderId = providerId,
                        StreamId = c.StreamId,
                    };
                }).ToList();

                source.AmbiguousMappings.Add(new ExternalAmbiguousMapping
                {
                    ExternalChannelId = xmltvChannel.ChannelId,
                    Candidates = mappings,
                });
                _logger.LogDebug("Ambiguous match for XMLTV channel {XmltvChannelId}: {CandidateCount} candidates", xmltvChannel.ChannelId, candidates.Count);
            }
            else
            {
                source.UnmappedChannelIds.Add(xmltvChannel.ChannelId);
                _logger.LogDebug("No match found for XMLTV channel {XmltvChannelId}", xmltvChannel.ChannelId);
            }
        }

        _logger.LogInformation(
            "Channel matching complete for source {SourceId}: {MappedCount} mapped, {AmbiguousCount} ambiguous, {UnmappedCount} unmapped",
            source.SourceId,
            source.ChannelMappings.Count,
            source.AmbiguousMappings.Count,
            source.UnmappedChannelIds.Count);
    }

    /// <summary>
    /// Finds candidate Xtream channels that might match an XMLTV channel.
    /// Uses fuzzy name matching on display names.
    /// </summary>
    /// <param name="xmltvChannel">The XMLTV channel to match.</param>
    /// <param name="xtreamChannels">The Xtream channels to search.</param>
    /// <returns>A list of (ProviderIndex, StreamId) candidates.</returns>
    private static List<(int ProviderIndex, int StreamId)> FindCandidateMatches(
        XmltvChannel xmltvChannel,
        List<LiveStreamInfo> xtreamChannels)
    {
        var candidates = new List<(int, int)>();
        var nameVariants = GetNameVariants(xmltvChannel.DisplayNames);

        foreach (var xtreamChannel in xtreamChannels)
        {
            var xtreamNameVariants = GetNameVariants([xtreamChannel.Name]);

            foreach (var xmlName in nameVariants)
            {
                foreach (var xtreamName in xtreamNameVariants)
                {
                    if (IsNameMatch(xmlName, xtreamName))
                    {
                        candidates.Add((xtreamChannel.ProviderIndex, xtreamChannel.StreamId));
                        goto NextXtreamChannel;
                    }
                }
            }

            NextXtreamChannel:
            {
            }
        }

        return candidates.Distinct().ToList();
    }

    /// <summary>
    /// Generates name variants for matching (lowercase, normalized whitespace, etc.).
    /// </summary>
    private static List<string> GetNameVariants(List<string> displayNames)
    {
        var variants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in displayNames)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var normalized = NormalizeName(name);
            if (!string.IsNullOrEmpty(normalized))
            {
                variants.Add(normalized);
            }
        }

        return variants.ToList();
    }

    /// <summary>
    /// Normalizes a channel name for comparison:
    /// - Converts to lowercase
    /// - Removes leading/trailing whitespace
    /// - Collapses internal whitespace
    /// - Removes special unicode characters used as decoration (ᴿᴬᵂ, etc.)
    /// </summary>
    private static string NormalizeName(string name)
    {
        var sb = new StringBuilder();
        var lower = name.ToLowerInvariant().Trim();

        foreach (var c in lower)
        {
            if (char.IsWhiteSpace(c))
            {
                if (sb.Length > 0 && !char.IsWhiteSpace(sb[sb.Length - 1]))
                {
                    sb.Append(' ');
                }
            }
            else if (!char.IsSymbol(c) || char.IsLetterOrDigit(c) || c == '-' || c == '&')
            {
                sb.Append(c);
            }
        }

        return sb.ToString().Trim();
    }

    /// <summary>
    /// Determines if two normalized names match.
    /// Uses exact match, starts-with, or fuzzy similarity heuristics.
    /// </summary>
    private static bool IsNameMatch(string name1, string name2)
    {
        if (string.Equals(name1, name2, StringComparison.Ordinal))
        {
            return true;
        }

        if (name1.StartsWith(name2, StringComparison.Ordinal) || name2.StartsWith(name1, StringComparison.Ordinal))
        {
            return true;
        }

        var commonTokens = GetCommonTokens(name1, name2);
        if (commonTokens >= Math.Min(CountTokens(name1), CountTokens(name2)) * 0.75)
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// Counts matching tokens between two space-separated strings.
    /// </summary>
    private static int GetCommonTokens(string name1, string name2)
    {
        var tokens1 = new HashSet<string>(name1.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var tokens2 = name2.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        return tokens2.Count(t => tokens1.Contains(t));
    }

    /// <summary>
    /// Counts space-separated tokens in a string.
    /// </summary>
    private static int CountTokens(string name)
    {
        return name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
    }
}
