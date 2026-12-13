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

namespace Jellyfin.Xtream.Library.Configuration;

/// <summary>
/// Configuration for a single external XMLTV EPG source.
/// </summary>
public class ExternalXmltvSource
{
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
    public int RefreshIntervalHours { get; set; } = 24;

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
    /// Gets or sets the channel ID mappings (external channel ID -> (ProviderIndex, StreamId)).
    /// Persisted successful matches and administrator confirmations.
    /// </summary>
    public List<ExternalChannelMapping> ChannelMappings { get; set; } = new();

    /// <summary>
    /// Gets or sets ambiguous channel mappings pending manual resolution.
    /// Format: external channel ID -> list of potential Xtream (ProviderIndex, StreamId) candidates.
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
}

/// <summary>
/// XML-serializable representation of a channel mapping.
/// </summary>
public class ExternalChannelMapping
{
    /// <summary>
    /// Gets or sets the external XMLTV channel ID.
    /// </summary>
    public string ExternalChannelId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the provider index.
    /// </summary>
    public int ProviderIndex { get; set; }

    /// <summary>
    /// Gets or sets the stream ID.
    /// </summary>
    public int StreamId { get; set; }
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
