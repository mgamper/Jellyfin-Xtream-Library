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

using System.Collections.Generic;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Represents the result of attempting to match an XMLTV channel to Xtream channels.
/// </summary>
public class MatchResult
{
    /// <summary>
    /// Gets or sets the confidence score for this match (0-100).
    /// </summary>
    public int Confidence { get; set; }

    /// <summary>
    /// Gets or sets the method name that produced this match (from MatchConfidence enum).
    /// </summary>
    public string Method { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the provider-local stream ID of the matched channel.
    /// </summary>
    public int StreamId { get; set; }

    /// <summary>
    /// Gets or sets the zero-based index into the ProviderConfigs array.
    /// </summary>
    public int ProviderIndex { get; set; }

    /// <summary>
    /// Gets or sets an optional explanation of why this match was selected.
    /// </summary>
    public string? Rationale { get; set; }

    /// <summary>
    /// Gets or sets candidate results for ambiguous or review-needed matches.
    /// </summary>
    public List<MatchResult> Candidates { get; set; } = new();
}
