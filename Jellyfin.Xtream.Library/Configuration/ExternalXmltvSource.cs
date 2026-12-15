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
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Library.Configuration;

/// <summary>
/// Configuration for a single external XMLTV EPG source.
/// </summary>
public class ExternalXmltvSource
{
    /// <summary>Minimum supported source refresh interval in hours.</summary>
    public const int MinRefreshIntervalHours = 1;

    /// <summary>Maximum supported source refresh interval in hours (one year).</summary>
    public const int MaxRefreshIntervalHours = 8760;

    /// <summary>Default source refresh interval in hours.</summary>
    public const int DefaultRefreshIntervalHours = 24;

    /// <summary>
    /// Gets or sets a unique identifier for this source (URL hash or UUID).
    /// Used to track mappings and cache validity.
    /// </summary>
    public string SourceId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the XMLTV source URL (http/https, may be gzip-compressed).
    /// </summary>
    public string SourceUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a user-friendly display name for this source.
    /// </summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether this source is enabled.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets or sets the refresh interval in hours (default 24).
    /// How often the source is re-downloaded and re-parsed.
    /// </summary>
    public int RefreshIntervalHours { get; set; } = DefaultRefreshIntervalHours;

    /// <summary>
    /// Gets or sets the timestamp (UTC) of the last successful fetch.
    /// Used to decide whether a refresh is needed.
    /// </summary>
    public DateTime LastFetchUtc { get; set; } = DateTime.MinValue;

    /// <summary>
    /// Gets or sets the timestamp (UTC) of the last successful parse.
    /// </summary>
    public DateTime LastParseUtc { get; set; } = DateTime.MinValue;

    /// <summary>
    /// Gets or sets a value indicating whether automatic channel matching is enabled for this source.
    /// </summary>
    public bool EnableAutoMatch { get; set; } = true;

    /// <summary>
    /// Gets or sets the channel ID mappings (external channel ID -> (ProviderName, StreamId)).
    /// Uses stable provider name to survive reordering.
    /// Persisted successful matches and administrator confirmations.
    /// </summary>
    public List<ExternalChannelMapping> ChannelMappings { get; set; } = new();

    /// <summary>
    /// Gets or sets ambiguous channel mappings pending manual resolution.
    /// Format: external channel ID -> list of potential Xtream (ProviderName, StreamId) candidates.
    /// </summary>
    public List<ExternalAmbiguousMapping> AmbiguousMappings { get; set; } = new();

    /// <summary>
    /// Gets or sets unmapped external channels (no suitable Xtream channel found).
    /// </summary>
    public List<string> UnmappedChannelIds { get; set; } = new();

    /// <summary>
    /// Gets or sets the fetch error message, if the last fetch failed.
    /// </summary>
    public string? LastFetchError { get; set; }

    /// <summary>
    /// Gets or sets the parse error message, if the last parse failed.
    /// </summary>
    public string? LastParseError { get; set; }

    /// <summary>Clamps an interval to the supported range.</summary>
    /// <param name="hours">The configured interval in hours.</param>
    /// <returns>The supported interval in hours.</returns>
    public static int NormalizeRefreshIntervalHours(int hours)
        => Math.Clamp(hours, MinRefreshIntervalHours, MaxRefreshIntervalHours);

    internal TimeSpan GetRefreshInterval(ILogger logger)
    {
        var configured = RefreshIntervalHours;
        var normalized = NormalizeRefreshIntervalHours(configured);
        if (configured != normalized)
        {
            logger.LogWarning(
                "External XMLTV refresh interval {ConfiguredHours} hours is outside the supported range; using {EffectiveHours} hours",
                configured,
                normalized);
        }

        return TimeSpan.FromHours(normalized);
    }
}

/// <summary>
/// XML-serializable representation of a channel mapping.
/// Uses stable provider identity (ProviderId - a GUID) + provider-local StreamId to survive:
/// - provider list reordering
/// - provider name changes
/// - configuration edits.
/// </summary>
public class ExternalChannelMapping
{
    /// <summary>
    /// Gets or sets the external XMLTV channel ID.
    /// </summary>
    public string ExternalChannelId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the stable provider ID (GUID).
    /// Used to maintain identity across provider list reordering and name changes.
    /// This corresponds to ProviderConfig.ProviderId.
    /// </summary>
    public string ProviderId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the stream ID (provider-local).
    /// </summary>
    public int StreamId { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this mapping was manually set by an administrator.
    /// Manual mappings are not updated during automatic re-matching.
    /// </summary>
    public bool IsManual { get; set; }

    /// <summary>
    /// Gets or sets the matching method used (ExactProviderId, ManualMapping, PersistedAutomatic, ExactAlias, ConservativeMatch, AmbiguousReview).
    /// </summary>
    public string MatchMethod { get; set; } = "ConservativeMatch";

    /// <summary>
    /// Gets or sets the numeric confidence score (0-100) for automatic matches.
    /// Manual or provider-ID matches are always 100.
    /// </summary>
    public int Confidence { get; set; } = 50;

    /// <summary>
    /// Gets or sets the timestamp (UTC) when this mapping was last verified to be valid.
    /// Used to detect stale mappings when provider configuration changes.
    /// </summary>
    public DateTime LastVerifiedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// XML-serializable representation of an ambiguous channel mapping (candidates).
/// </summary>
public class ExternalAmbiguousMapping
{
    /// <summary>
    /// Gets or sets the external XMLTV channel ID.
    /// </summary>
    public string ExternalChannelId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the list of candidate mappings.
    /// </summary>
    public List<ExternalChannelMapping> Candidates { get; set; } = new();
}
