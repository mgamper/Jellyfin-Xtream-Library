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
using System.Threading;
using System.Xml;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Parses external XMLTV sources and matches channels to Xtream Live TV channels.
/// </summary>
public class ExternalXmltvParser
{
    /// <summary>
    /// Maximum number of XML characters accepted while parsing an XMLTV document.
    /// </summary>
    public const long MaxXmltvCharacters = 256L * 1024 * 1024;
    internal const int MaxXmltvDepth = 64;
    private const int MaxChannelCount = 100_000;
    private const int MaxChannelMetadataCharacters = 32 * 1024 * 1024;
    private const int MaxChannelIdCharacters = 1024;
    private const int MaxDisplayNamesPerChannel = 8;
    private const int MaxDisplayNameCharacters = 512;
    private const int MaxIconUrlCharacters = 4096;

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
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xmlContent));
        return ParseXmltvChannels(stream, source, CancellationToken.None);
    }

    /// <summary>
    /// Streams an XMLTV document and extracts bounded channel metadata while validating the full document.
    /// </summary>
    /// <param name="stream">The XMLTV document stream. The stream remains open.</param>
    /// <param name="source">The source configuration to store parse errors in.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Extracted channel metadata, or an empty list if parsing fails.</returns>
    public List<XmltvChannel> ParseXmltvChannels(
        Stream stream,
        ExternalXmltvSource source,
        CancellationToken cancellationToken)
    {
        var channels = new List<XmltvChannel>();

        try
        {
            using var xmlReader = XmlReader.Create(stream, CreateSettings());
            var root = xmlReader.MoveToContent();
            if (root != XmlNodeType.Element || xmlReader.LocalName != "tv" || xmlReader.NamespaceURI.Length != 0)
            {
                source.LastParseError = "Root element is not <tv>";
                _logger.LogWarning("Invalid XMLTV root element for source {SourceId}", source.SourceId);
                return channels;
            }

            int rootDepth = xmlReader.Depth;
            int metadataCharacters = 0;
            while (xmlReader.Read())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (xmlReader.Depth > MaxXmltvDepth)
                {
                    throw new XmlException("XMLTV nesting depth exceeds the configured limit.");
                }

                if (xmlReader.NodeType != XmlNodeType.Element
                    || xmlReader.Depth != rootDepth + 1
                    || xmlReader.NamespaceURI.Length != 0
                    || xmlReader.LocalName != "channel")
                {
                    continue;
                }

                var channel = ReadChannel(xmlReader, ref metadataCharacters, cancellationToken);
                if (channel != null)
                {
                    if (channels.Count >= MaxChannelCount)
                    {
                        throw new XmlException("XMLTV channel count exceeds the configured limit.");
                    }

                    channels.Add(channel);
                }
            }

            source.LastParseUtc = DateTime.UtcNow;
            source.LastParseError = null;
            _logger.LogInformation("Parsed {ChannelCount} channels from XMLTV source {SourceId}", channels.Count, source.SourceId);

            return channels;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (XmlException ex) when (
            ex.Message.Contains("DTD", StringComparison.OrdinalIgnoreCase)
            || ex.Message.Contains("DOCTYPE", StringComparison.OrdinalIgnoreCase))
        {
            source.LastParseError = "DTD attack detected: DOCTYPE not allowed";
            _logger.LogWarning("DTD attack detected in XMLTV content for source {SourceId}", source.SourceId);
            return channels;
        }
        catch (Exception)
        {
            source.LastParseError = "Invalid or oversized XMLTV content";
            _logger.LogError("Failed to parse XMLTV content for source {SourceId}", source.SourceId);
            return channels;
        }
    }

    internal static XmlReaderSettings CreateSettings()
    {
        return new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxXmltvCharacters,
            MaxCharactersFromEntities = 0,
            IgnoreWhitespace = true,
            IgnoreComments = true,
            ConformanceLevel = ConformanceLevel.Document,
            CloseInput = false
        };
    }

    private static XmltvChannel? ReadChannel(
        XmlReader reader,
        ref int metadataCharacters,
        CancellationToken cancellationToken)
    {
        var channelId = ReadBoundedAttribute(reader, "id", MaxChannelIdCharacters);
        if (string.IsNullOrWhiteSpace(channelId))
        {
            return null;
        }

        metadataCharacters = checked(metadataCharacters + channelId.Length);
        if (metadataCharacters > MaxChannelMetadataCharacters)
        {
            throw new XmlException("XMLTV channel metadata exceeds the configured limit.");
        }

        var channel = new XmltvChannel { ChannelId = channelId };
        using var channelReader = reader.ReadSubtree();
        while (channelReader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (channelReader.Depth > MaxXmltvDepth)
            {
                throw new XmlException("XMLTV nesting depth exceeds the configured limit.");
            }

            if (channelReader.NodeType != XmlNodeType.Element || channelReader.NamespaceURI.Length != 0)
            {
                continue;
            }

            if (channelReader.LocalName == "display-name")
            {
                var name = ReadBoundedElementText(channelReader, MaxDisplayNameCharacters);
                if (!string.IsNullOrWhiteSpace(name))
                {
                    metadataCharacters = checked(metadataCharacters + name.Length);
                    if (channel.DisplayNames.Count < MaxDisplayNamesPerChannel)
                    {
                        channel.DisplayNames.Add(name);
                    }
                    else
                    {
                        channel.HasTruncatedDisplayNames = true;
                    }
                }
            }
            else if (channelReader.LocalName == "icon" && string.IsNullOrEmpty(channel.IconUrl))
            {
                var iconUrl = ReadBoundedAttribute(channelReader, "src", MaxIconUrlCharacters);
                if (!string.IsNullOrWhiteSpace(iconUrl))
                {
                    metadataCharacters = checked(metadataCharacters + iconUrl.Length);
                    channel.IconUrl = iconUrl;
                }
            }

            if (metadataCharacters > MaxChannelMetadataCharacters)
            {
                throw new XmlException("XMLTV channel metadata exceeds the configured limit.");
            }
        }

        return channel.DisplayNames.Count > 0 || !string.IsNullOrWhiteSpace(channel.IconUrl) ? channel : null;
    }

    internal static string? ReadBoundedAttribute(XmlReader reader, string attributeName, int maximumCharacters)
    {
        if (!reader.MoveToAttribute(attributeName))
        {
            return null;
        }

        try
        {
            var value = new StringBuilder(Math.Min(maximumCharacters, 256));
            var buffer = new char[256];
            int read;
            while ((read = reader.ReadValueChunk(buffer, 0, buffer.Length)) > 0)
            {
                if (value.Length > maximumCharacters - read)
                {
                    throw new XmlException("XMLTV attribute exceeds the configured limit.");
                }

                value.Append(buffer, 0, read);
            }

            return value.ToString();
        }
        finally
        {
            reader.MoveToElement();
        }
    }

    internal static string ReadBoundedElementText(XmlReader reader, int maximumCharacters)
    {
        if (reader.IsEmptyElement)
        {
            return string.Empty;
        }

        int elementDepth = reader.Depth;
        var value = new StringBuilder(Math.Min(maximumCharacters, 256));
        var buffer = new char[256];
        while (reader.Read())
        {
            if (reader.Depth > MaxXmltvDepth)
            {
                throw new XmlException("XMLTV nesting depth exceeds the configured limit.");
            }

            if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == elementDepth)
            {
                break;
            }

            if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace)
            {
                int read;
                while ((read = reader.ReadValueChunk(buffer, 0, buffer.Length)) > 0)
                {
                    if (value.Length > maximumCharacters - read)
                    {
                        throw new XmlException("XMLTV text exceeds the configured limit.");
                    }

                    value.Append(buffer, 0, read);
                }
            }
        }

        return value.ToString();
    }

    /// <summary>
    /// Scores and returns the best match for an XMLTV channel using a cascade of matching strategies.
    /// Tries each method in order until one succeeds, returning the first match found.
    /// </summary>
    /// <param name="xmltvChannel">The XMLTV channel to match.</param>
    /// <param name="xtreamChannels">The Xtream Live TV channels to match against.</param>
    /// <param name="source">The source configuration containing cached mappings.</param>
    /// <param name="providerConfigs">List of active ProviderConfigs, indexed by ProviderIndex.</param>
    /// <param name="nameIndex">Normalized names indexed to Xtream channel positions.</param>
    /// <param name="candidates">Name candidates, retained for ambiguity reporting.</param>
    /// <returns>A MatchResult if a match is found, or null if no match succeeds.</returns>
    private MatchResult? ScoreMatch(
        XmltvChannel xmltvChannel,
        List<LiveStreamInfo> xtreamChannels,
        ExternalXmltvSource source,
        List<ProviderConfig> providerConfigs,
        Dictionary<string, List<int>> nameIndex,
        out List<(int ProviderIndex, int StreamId)> candidates)
    {
        candidates = new List<(int, int)>();
        if (xmltvChannel.HasTruncatedDisplayNames || HasConflictingAliases(xmltvChannel.DisplayNames))
        {
            candidates = FindCandidateMatches(xmltvChannel, xtreamChannels, nameIndex);
            return new MatchResult
            {
                Confidence = 0,
                Method = nameof(MatchConfidence.AmbiguousReview),
                StreamId = 0,
                ProviderIndex = 0,
                Rationale = "Incomplete or conflicting XMLTV display names require manual review"
            };
        }

        var result = TryExactProviderId(xmltvChannel, xtreamChannels, source, providerConfigs);
        if (result != null)
        {
            return result;
        }

        result = TryExactAlias(xmltvChannel);
        if (result != null)
        {
            return result;
        }

        candidates = FindCandidateMatches(xmltvChannel, xtreamChannels, nameIndex);
        result = TryConservativeMatch(candidates);
        if (result != null)
        {
            return result;
        }

        // If no confident match found, check for ambiguous candidates
        if (IdentifyAmbiguous(candidates))
        {
            return new MatchResult
            {
                Confidence = 0,
                Method = nameof(MatchConfidence.AmbiguousReview),
                StreamId = 0,
                ProviderIndex = 0,
                Rationale = $"Ambiguous: {candidates.Count} equal candidates require manual review"
            };
        }

        return null;
    }

    /// <summary>
    /// Checks if the XMLTV channel has an exact provider ID match.
    /// This is a placeholder for a future feature where XMLTV metadata contains provider identifiers.
    /// </summary>
    /// <param name="xmltvChannel">The XMLTV channel to check.</param>
    /// <param name="xtreamChannels">The Xtream Live TV channels to match against.</param>
    /// <param name="source">The source configuration.</param>
    /// <param name="providerConfigs">List of active ProviderConfigs.</param>
    /// <returns>Always returns null (not yet implemented).</returns>
    private MatchResult? TryExactProviderId(
        XmltvChannel xmltvChannel,
        List<LiveStreamInfo> xtreamChannels,
        ExternalXmltvSource source,
        List<ProviderConfig> providerConfigs)
    {
        // Not yet implemented - future feature for XMLTV metadata with provider ID info
        return null;
    }

    /// <summary>
    /// Checks if an exact alias match exists for this XMLTV channel.
    /// This is a placeholder for a future feature with an alias registry.
    /// </summary>
    /// <param name="xmltvChannel">The XMLTV channel to check.</param>
    /// <returns>Always returns null (not yet implemented).</returns>
    private MatchResult? TryExactAlias(XmltvChannel xmltvChannel)
    {
        // TODO Phase 4D: Implement exact alias matching from registry
        return null;
    }

    /// <summary>
    /// Attempts to find a conservative fuzzy match for the XMLTV channel.
    /// Validates the confidence gap between name candidates.
    /// </summary>
    /// <param name="candidates">Provider-qualified name candidates.</param>
    /// <returns>A MatchResult with confidence=50 if single candidate found, or null if ambiguous or no match.</returns>
    private MatchResult? TryConservativeMatch(List<(int ProviderIndex, int StreamId)> candidates)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        if (candidates.Count == 1)
        {
            var (providerIndex, streamId) = candidates[0];
            return new MatchResult
            {
                Confidence = (int)MatchConfidence.ConservativeMatch,
                Method = nameof(MatchConfidence.ConservativeMatch),
                StreamId = streamId,
                ProviderIndex = providerIndex,
                Rationale = "Single fuzzy name match candidate"
            };
        }

        // Multiple candidates - validate confidence gap
        if (ValidateConfidenceGap(candidates))
        {
            var (providerIndex, streamId) = candidates[0];
            return new MatchResult
            {
                Confidence = (int)MatchConfidence.ConservativeMatch,
                Method = nameof(MatchConfidence.ConservativeMatch),
                StreamId = streamId,
                ProviderIndex = providerIndex,
                Rationale = "Top fuzzy match with sufficient confidence gap"
            };
        }

        // Gap too small, candidates are ambiguous
        return null;
    }

    /// <summary>
    /// Validates that candidates have sufficient confidence gap to avoid ambiguity.
    /// For fuzzy matches where all candidates have equal confidence, this checks for ambiguity.
    /// </summary>
    /// <param name="candidates">List of candidate (ProviderIndex, StreamId) tuples.</param>
    /// <returns>True if candidates have sufficient gap (>= 25 points) or single candidate, false if ambiguous.</returns>
    private bool ValidateConfidenceGap(List<(int ProviderIndex, int StreamId)> candidates)
    {
        if (candidates.Count <= 1)
        {
            return true;
        }

        // For now, all fuzzy matches have the same confidence (50), so multiple candidates are ambiguous
        // Log warning when ambiguity is detected
        _logger.LogWarning("Confidence gap too small ({Count} equal candidates), marking as ambiguous for review", candidates.Count);

        return false;
    }

    /// <summary>
    /// Checks if multiple candidate matches exist that require manual disambiguation.
    /// </summary>
    /// <param name="candidates">List of candidate (ProviderIndex, StreamId) tuples.</param>
    /// <returns>True if multiple candidates exist (ambiguous), false otherwise.</returns>
    private bool IdentifyAmbiguous(List<(int ProviderIndex, int StreamId)> candidates)
    {
        return candidates.Count > 1;
    }

    /// <summary>
    /// Matches external XMLTV channels to Xtream Live TV channels using unified scoring-driven matching.
    /// Replaces three separate code paths with ScoreMatch() as the single point of scoring.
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
        foreach (var channel in xtreamChannels)
        {
            if (channel.ProviderIndex < 0
                || channel.ProviderIndex >= providerConfigs.Count
                || string.IsNullOrWhiteSpace(providerConfigs[channel.ProviderIndex].ProviderId))
            {
                throw new ArgumentException("Each Xtream channel must have a valid provider identity.", nameof(xtreamChannels));
            }
        }

        if (xmltvChannels.Count == 0 || xtreamChannels.Count == 0)
        {
            _logger.LogWarning("Cannot match channels: {XmltvCount} XMLTV channels, {XtreamCount} Xtream channels", xmltvChannels.Count, xtreamChannels.Count);
            return;
        }

        var channelGroups = xmltvChannels.GroupBy(c => c.ChannelId, StringComparer.Ordinal).ToList();
        var currentIds = new HashSet<string>(channelGroups.Select(g => g.Key), StringComparer.Ordinal);
        var previousAutomatic = source.ChannelMappings
            .Where(m => !m.IsManual && currentIds.Contains(m.ExternalChannelId))
            .GroupBy(m => m.ExternalChannelId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        source.ChannelMappings.RemoveAll(m => !m.IsManual && currentIds.Contains(m.ExternalChannelId));

        if (source.EnableAutoMatch)
        {
            source.AmbiguousMappings.Clear();
            source.UnmappedChannelIds.Clear();
        }
        else
        {
            source.AmbiguousMappings.RemoveAll(m => previousAutomatic.ContainsKey(m.ExternalChannelId));
            source.UnmappedChannelIds.RemoveAll(id => previousAutomatic.ContainsKey(id));
        }

        var nameIndex = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < xtreamChannels.Count; i++)
        {
            foreach (var name in GetNameVariants([xtreamChannels[i].Name]))
            {
                if (!nameIndex.TryGetValue(name, out var positions))
                {
                    positions = new List<int>();
                    nameIndex.Add(name, positions);
                }

                positions.Add(i);
            }
        }

        var mappedIds = new HashSet<string>(source.ChannelMappings.Select(m => m.ExternalChannelId), StringComparer.Ordinal);
        var proposedAutomatic = new List<ExternalChannelMapping>();

        foreach (var group in channelGroups)
        {
            if (!source.EnableAutoMatch && !previousAutomatic.ContainsKey(group.Key))
            {
                continue;
            }

            var xmltvChannel = new XmltvChannel
            {
                ChannelId = group.Key,
                DisplayNames = group.SelectMany(c => c.DisplayNames).ToList(),
                HasTruncatedDisplayNames = group.Any(c => c.HasTruncatedDisplayNames),
            };

            if (mappedIds.Contains(xmltvChannel.ChannelId))
            {
                continue;
            }

            if (xmltvChannel.ChannelId.TrimStart().StartsWith("dummy-", StringComparison.OrdinalIgnoreCase))
            {
                source.UnmappedChannelIds.Add(xmltvChannel.ChannelId);
                continue;
            }

            var scoreResult = ScoreMatch(xmltvChannel, xtreamChannels, source, providerConfigs, nameIndex, out var candidates);

            if (scoreResult != null)
            {
                if (scoreResult.Confidence > 0)
                {
                    var providerId = providerConfigs[scoreResult.ProviderIndex].ProviderId;

                    if (!source.EnableAutoMatch)
                    {
                        var previous = previousAutomatic[group.Key].FirstOrDefault(m =>
                            m.ProviderId == providerId && m.StreamId == scoreResult.StreamId);
                        if (previous != null)
                        {
                            proposedAutomatic.Add(previous);
                            mappedIds.Add(group.Key);
                            continue;
                        }

                        source.AmbiguousMappings.Add(new ExternalAmbiguousMapping
                        {
                            ExternalChannelId = group.Key,
                            Candidates = candidates.Select(c => new ExternalChannelMapping
                            {
                                ExternalChannelId = group.Key,
                                ProviderId = providerConfigs[c.ProviderIndex].ProviderId,
                                StreamId = c.StreamId,
                            }).ToList(),
                        });
                        continue;
                    }

                    proposedAutomatic.Add(new ExternalChannelMapping
                    {
                        ExternalChannelId = xmltvChannel.ChannelId,
                        ProviderId = providerId,
                        StreamId = scoreResult.StreamId,
                        IsManual = scoreResult.Method == nameof(MatchConfidence.ManualMapping),
                        MatchMethod = scoreResult.Method,
                        Confidence = scoreResult.Confidence,
                        LastVerifiedUtc = DateTime.UtcNow,
                    });
                    mappedIds.Add(xmltvChannel.ChannelId);
                }
                else if (scoreResult.Confidence == 0 && scoreResult.Method == nameof(MatchConfidence.AmbiguousReview))
                {
                    var mappings = candidates.Select(c =>
                    {
                        var providerId = providerConfigs[c.ProviderIndex].ProviderId;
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
            }
            else
            {
                source.UnmappedChannelIds.Add(xmltvChannel.ChannelId);
                _logger.LogDebug("No match found for XMLTV channel {XmltvChannelId}", xmltvChannel.ChannelId);
            }
        }

        var occupiedTargets = source.ChannelMappings
            .Select(m => (m.ProviderId, m.StreamId))
            .ToHashSet();
        var proposedTargetCounts = proposedAutomatic
            .GroupBy(m => (m.ProviderId, m.StreamId))
            .ToDictionary(g => g.Key, g => g.Count());
        foreach (var mapping in proposedAutomatic)
        {
            var target = (mapping.ProviderId, mapping.StreamId);
            if (occupiedTargets.Contains(target) || proposedTargetCounts[target] > 1)
            {
                source.AmbiguousMappings.Add(new ExternalAmbiguousMapping
                {
                    ExternalChannelId = mapping.ExternalChannelId,
                    Candidates = new List<ExternalChannelMapping>
                    {
                        new()
                        {
                            ExternalChannelId = mapping.ExternalChannelId,
                            ProviderId = mapping.ProviderId,
                            StreamId = mapping.StreamId,
                        },
                    },
                });
            }
            else
            {
                source.ChannelMappings.Add(mapping);
                _logger.LogDebug("Matched XMLTV channel {XmltvChannelId} to Xtream channel (method={Method}, confidence={Confidence}, providerId={ProviderId}, stream={StreamId})", mapping.ExternalChannelId, mapping.MatchMethod, mapping.Confidence, mapping.ProviderId, mapping.StreamId);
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
    /// Uses conservative name matching on display names.
    /// </summary>
    /// <param name="xmltvChannel">The XMLTV channel to match.</param>
    /// <param name="xtreamChannels">Xtream channels in input order.</param>
    /// <param name="nameIndex">Normalized names indexed to Xtream channel positions.</param>
    /// <returns>A list of (ProviderIndex, StreamId) candidates.</returns>
    private static List<(int ProviderIndex, int StreamId)> FindCandidateMatches(
        XmltvChannel xmltvChannel,
        List<LiveStreamInfo> xtreamChannels,
        Dictionary<string, List<int>> nameIndex)
    {
        var candidates = new List<(int, int)>();
        var positions = new SortedSet<int>();

        foreach (var xmlName in GetNameVariants(xmltvChannel.DisplayNames))
        {
            if (nameIndex.TryGetValue(xmlName, out var matches))
            {
                positions.UnionWith(matches);
            }
        }

        var seen = new HashSet<(int ProviderIndex, int StreamId)>();
        foreach (var position in positions)
        {
            var channel = xtreamChannels[position];
            var candidate = (channel.ProviderIndex, channel.StreamId);
            if (seen.Add(candidate))
            {
                candidates.Add(candidate);
            }
        }

        return candidates;
    }

    private static bool HasConflictingAliases(List<string> displayNames)
    {
        string? identity = null;
        foreach (var name in displayNames)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var normalized = NormalizeName(name);
            var withoutQuality = RemoveQualityLabels(normalized);
            var key = withoutQuality.Length > 0 ? withoutQuality : normalized;
            var prefix = string.Empty;

            if (key.Length > 2
                && key[0] is >= 'a' and <= 'z'
                && key[1] is >= 'a' and <= 'z')
            {
                var separator = 2;
                while (separator < key.Length && key[separator] == ' ')
                {
                    separator++;
                }

                if (separator < key.Length && key[separator] is ':' or '-')
                {
                    var remainder = key[(separator + 1)..].TrimStart();
                    if (remainder.Length > 0)
                    {
                        prefix = key[..2] + ":";
                        key = remainder;
                    }
                }
            }

            if (string.Equals(key, "sky sports formula 1", StringComparison.Ordinal))
            {
                key = "sky sports f1";
            }

            key = prefix + key;
            if (identity != null && !string.Equals(identity, key, StringComparison.Ordinal))
            {
                return true;
            }

            identity = key;
        }

        return false;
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
                var withoutQuality = RemoveQualityLabels(normalized);
                if (!string.IsNullOrEmpty(withoutQuality))
                {
                    variants.Add(withoutQuality);
                }
            }
        }

        return variants.ToList();
    }

    /// <summary>
    /// Normalizes a channel name for comparison:
    /// - Converts to lowercase
    /// - Removes leading/trailing whitespace
    /// - Collapses internal whitespace.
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
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString().Trim();
    }

    /// <summary>
    /// Removes standalone quality labels, without discarding channel numbers or regions.
    /// </summary>
    private static string RemoveQualityLabels(string name)
    {
        return string.Join(' ', name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(token => token is not ("hd" or "fhd" or "uhd")));
    }
}
