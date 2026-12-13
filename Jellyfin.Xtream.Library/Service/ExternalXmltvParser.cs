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
    /// Scores and returns the best match for an XMLTV channel using a cascade of matching strategies.
    /// Tries each method in order until one succeeds, returning the first match found.
    /// </summary>
    /// <param name="xmltvChannel">The XMLTV channel to match.</param>
    /// <param name="xtreamChannels">The Xtream Live TV channels to match against.</param>
    /// <param name="source">The source configuration containing cached mappings.</param>
    /// <param name="providerConfigs">List of active ProviderConfigs, indexed by ProviderIndex.</param>
    /// <returns>A MatchResult if a match is found, or null if no match succeeds.</returns>
    private MatchResult? ScoreMatch(
        XmltvChannel xmltvChannel,
        List<LiveStreamInfo> xtreamChannels,
        ExternalXmltvSource source,
        List<ProviderConfig> providerConfigs)
    {
        // Try matching methods in priority order, return first success
        var result = TryManualMapping(xmltvChannel, source);
        if (result != null)
        {
            return result;
        }

        result = TryPersistedAutomatic(xmltvChannel, source, xtreamChannels, providerConfigs);
        if (result != null)
        {
            return result;
        }

        result = TryExactProviderId(xmltvChannel, xtreamChannels, source, providerConfigs);
        if (result != null)
        {
            return result;
        }

        result = TryExactAlias(xmltvChannel);
        if (result != null)
        {
            return result;
        }

        result = TryConservativeMatch(xmltvChannel, xtreamChannels);
        if (result != null)
        {
            return result;
        }

        // If no confident match found, check for ambiguous candidates
        var candidates = FindCandidateMatches(xmltvChannel, xtreamChannels);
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
    /// Checks if the XMLTV channel has a manually-set mapping in the cache.
    /// Manual mappings have highest priority and are never updated automatically.
    /// </summary>
    /// <param name="xmltvChannel">The XMLTV channel to check.</param>
    /// <param name="source">The source configuration containing cached mappings.</param>
    /// <returns>A MatchResult if a manual mapping is found, or null otherwise.</returns>
    private MatchResult? TryManualMapping(
        XmltvChannel xmltvChannel,
        ExternalXmltvSource source)
    {
        var existingMapping = source.ChannelMappings.FirstOrDefault(
            m => m.ExternalChannelId == xmltvChannel.ChannelId && m.IsManual);

        if (existingMapping != null)
        {
            return new MatchResult
            {
                Confidence = (int)MatchConfidence.ManualMapping,
                Method = nameof(MatchConfidence.ManualMapping),
                StreamId = existingMapping.StreamId,
                ProviderIndex = 0, // Will be resolved from ProviderId in Part 2
                Rationale = "User-set manual mapping from cache"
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
    /// Checks if a previous automatic match exists for this XMLTV channel in the cache.
    /// Reuses existing mappings if the provider still exists.
    /// </summary>
    /// <param name="xmltvChannel">The XMLTV channel to check.</param>
    /// <param name="source">The source configuration containing cached mappings.</param>
    /// <param name="xtreamChannels">The Xtream Live TV channels (used only for validation).</param>
    /// <param name="providerConfigs">List of active ProviderConfigs, indexed by ProviderIndex.</param>
    /// <returns>A MatchResult if a persisted automatic mapping is found and valid, or null otherwise.</returns>
    private MatchResult? TryPersistedAutomatic(
        XmltvChannel xmltvChannel,
        ExternalXmltvSource source,
        List<LiveStreamInfo> xtreamChannels,
        List<ProviderConfig> providerConfigs)
    {
        var existingMapping = source.ChannelMappings.FirstOrDefault(
            m => m.ExternalChannelId == xmltvChannel.ChannelId && !m.IsManual);

        if (existingMapping != null)
        {
            // Verify that the provider still exists
            var providerExists = providerConfigs.Any(pc => pc.ProviderId == existingMapping.ProviderId);

            if (!providerExists)
            {
                return null; // Provider deleted, force re-match
            }

            // Find the provider index
            var providerIndex = providerConfigs.FindIndex(pc => pc.ProviderId == existingMapping.ProviderId);
            if (providerIndex < 0)
            {
                return null; // Should not happen, but safety check
            }

            // Update verification timestamp
            existingMapping.LastVerifiedUtc = DateTime.UtcNow;

            // Return with existing confidence (which could be 50 or 75)
            var confidenceLevel = existingMapping.Confidence == 75 ? "PersistedAutomatic75" : "PersistedAutomatic50";

            return new MatchResult
            {
                Confidence = existingMapping.Confidence,
                Method = confidenceLevel,
                StreamId = existingMapping.StreamId,
                ProviderIndex = providerIndex,
                Rationale = "Reused from previous automatic match"
            };
        }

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
    /// Uses FindCandidateMatches() to get potential matches and validates confidence gap.
    /// </summary>
    /// <param name="xmltvChannel">The XMLTV channel to match.</param>
    /// <param name="xtreamChannels">The Xtream Live TV channels to match against.</param>
    /// <returns>A MatchResult with confidence=50 if single candidate found, or null if ambiguous or no match.</returns>
    private MatchResult? TryConservativeMatch(
        XmltvChannel xmltvChannel,
        List<LiveStreamInfo> xtreamChannels)
    {
        var candidates = FindCandidateMatches(xmltvChannel, xtreamChannels);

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

            var scoreResult = ScoreMatch(xmltvChannel, xtreamChannels, source, providerConfigs);

            if (scoreResult != null)
            {
                if (scoreResult.Confidence > 0)
                {
                    var providerId = scoreResult.ProviderIndex < providerConfigs.Count
                        ? providerConfigs[scoreResult.ProviderIndex].ProviderId
                        : string.Empty;

                    source.ChannelMappings.Add(new ExternalChannelMapping
                    {
                        ExternalChannelId = xmltvChannel.ChannelId,
                        ProviderId = providerId,
                        StreamId = scoreResult.StreamId,
                        IsManual = scoreResult.Method == nameof(MatchConfidence.ManualMapping),
                        MatchMethod = scoreResult.Method,
                        Confidence = scoreResult.Confidence,
                        LastVerifiedUtc = DateTime.UtcNow,
                    });
                    _logger.LogDebug("Matched XMLTV channel {XmltvChannelId} to Xtream channel (method={Method}, confidence={Confidence}, providerId={ProviderId}, stream={StreamId})", xmltvChannel.ChannelId, scoreResult.Method, scoreResult.Confidence, providerId, scoreResult.StreamId);
                }
                else if (scoreResult.Confidence == 0 && scoreResult.Method == nameof(MatchConfidence.AmbiguousReview))
                {
                    var candidates = FindCandidateMatches(xmltvChannel, xtreamChannels);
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
