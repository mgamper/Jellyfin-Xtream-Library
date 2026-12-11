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

using LiveChannelLanguage = Jellyfin.Xtream.Library.Service.Models.LiveChannelClassification.LiveChannelLanguage;

namespace Jellyfin.Xtream.Library.Service.Models;

/// <summary>
/// The visibility decision produced by a Live TV rule policy.
/// </summary>
internal enum LiveChannelRuleDecision
{
    Keep,
    Exclude,
}

/// <summary>
/// The rule that produced a Live TV visibility decision.
/// </summary>
internal enum LiveChannelRuleReason
{
    FeatureDisabled,
    AdultBlocked,
    PreferredLanguage,
    SportLanguageException,
    UnknownAllowed,
    UnknownExcluded,
    LanguageNotAllowed,
}

/// <summary>
/// Immutable result of a pure Live TV channel rule evaluation.
/// </summary>
internal sealed record LiveChannelRuleResult(
    LiveChannelRuleDecision Decision,
    LiveChannelRuleReason Reason,
    bool HasLanguageConflict,
    LiveChannelLanguage Language,
    bool IsSport,
    bool HasAdultEvidence);
