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

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Confidence levels for channel matching, from most to least certain.
/// </summary>
public enum MatchConfidence
{
    /// <summary>
    /// No match found (lowest confidence).
    /// </summary>
    Rejected = 0,

    /// <summary>
    /// Fuzzy name matching using conservative heuristics.
    /// Current default for automatic matching.
    /// </summary>
    ConservativeMatch = 50,

    /// <summary>
    /// Medium-confidence cached match from previous automatic matching.
    /// </summary>
    PersistedAutomatic50 = 50,

    /// <summary>
    /// High-confidence cached match from previous automatic matching.
    /// </summary>
    PersistedAutomatic75 = 75,

    /// <summary>
    /// Exact alias registry match (not yet implemented - future feature).
    /// </summary>
    ExactAlias = 75,

    /// <summary>
    /// User-set manual mapping (highest priority for cached matches).
    /// </summary>
    ManualMapping = 100,

    /// <summary>
    /// Exact provider ID match from XMLTV metadata (not yet implemented - future feature).
    /// </summary>
    ExactProviderId = 100,

    /// <summary>
    /// Multiple equal candidates found, requiring manual review.
    /// Used as a marker to indicate ambiguity; actual confidence score is 0.
    /// </summary>
    AmbiguousReview = 101,
}
