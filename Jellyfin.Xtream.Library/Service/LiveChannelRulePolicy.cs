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
using Jellyfin.Xtream.Library.Service.Models;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Pure Phase 3B-1 policy for Live TV channel metadata.
/// </summary>
internal static class LiveChannelRulePolicy
{
    /// <summary>
    /// Evaluates one classified raw channel against an effective rule policy.
    /// </summary>
    /// <param name="classification">The channel classification.</param>
    /// <param name="config">The effective policy configuration.</param>
    /// <returns>An immutable keep/exclude result.</returns>
    internal static LiveChannelRuleResult Evaluate(
        LiveChannelClassification classification,
        LiveChannelRulePolicyConfig config)
    {
        ArgumentNullException.ThrowIfNull(classification);
        ArgumentNullException.ThrowIfNull(config);

        if (!config.Enabled)
        {
            return CreateResult(
                LiveChannelRuleDecision.Keep,
                LiveChannelRuleReason.FeatureDisabled,
                classification);
        }

        if (classification.HasAdultEvidence && !config.IncludeAdultChannels)
        {
            return CreateResult(
                LiveChannelRuleDecision.Exclude,
                LiveChannelRuleReason.AdultBlocked,
                classification);
        }

        if (IsPermittedLanguage(classification.Language)
            && Contains(config.PreferredLanguages, classification.Language))
        {
            return CreateResult(
                LiveChannelRuleDecision.Keep,
                LiveChannelRuleReason.PreferredLanguage,
                classification);
        }

        if (classification.IsSport
            && IsPermittedLanguage(classification.Language)
            && Contains(config.SportExceptionLanguages, classification.Language))
        {
            return CreateResult(
                LiveChannelRuleDecision.Keep,
                LiveChannelRuleReason.SportLanguageException,
                classification);
        }

        if (classification.Language == LiveChannelClassification.LiveChannelLanguage.Unknown)
        {
            return config.UnknownBehavior == LiveChannelRulePolicyConfig.UnknownLanguageBehavior.Keep
                ? CreateResult(
                    LiveChannelRuleDecision.Keep,
                    LiveChannelRuleReason.UnknownAllowed,
                    classification)
                : CreateResult(
                    LiveChannelRuleDecision.Exclude,
                    LiveChannelRuleReason.UnknownExcluded,
                    classification);
        }

        return CreateResult(
            LiveChannelRuleDecision.Exclude,
            LiveChannelRuleReason.LanguageNotAllowed,
            classification);
    }

    private static LiveChannelRuleResult CreateResult(
        LiveChannelRuleDecision decision,
        LiveChannelRuleReason reason,
        LiveChannelClassification classification)
        => new(
            decision,
            reason,
            classification.HasLanguageConflict,
            classification.Language,
            classification.IsSport,
            classification.HasAdultEvidence);

    private static bool IsPermittedLanguage(
        LiveChannelClassification.LiveChannelLanguage language)
        => language is LiveChannelClassification.LiveChannelLanguage.DE
            or LiveChannelClassification.LiveChannelLanguage.EN
            or LiveChannelClassification.LiveChannelLanguage.FR
            or LiveChannelClassification.LiveChannelLanguage.IT;

    private static bool Contains(
        System.Collections.Generic.IReadOnlyList<LiveChannelClassification.LiveChannelLanguage> languages,
        LiveChannelClassification.LiveChannelLanguage language)
    {
        foreach (var candidate in languages)
        {
            if (candidate == language)
            {
                return true;
            }
        }

        return false;
    }
}
