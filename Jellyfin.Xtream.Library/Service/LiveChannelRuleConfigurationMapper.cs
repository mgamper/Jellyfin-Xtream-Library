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
using Jellyfin.Xtream.Library.Configuration;
using Jellyfin.Xtream.Library.Service.Models;
using InternalLiveChannelLanguage = Jellyfin.Xtream.Library.Service.Models.LiveChannelClassification.LiveChannelLanguage;
using InternalUnknownBehavior = Jellyfin.Xtream.Library.Service.Models.LiveChannelRulePolicyConfig.UnknownLanguageBehavior;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Maps persisted Live TV rule settings to the effective pure policy configuration.
/// </summary>
internal static class LiveChannelRuleConfigurationMapper
{
    /// <summary>
    /// Creates an effective rule configuration without mutating persisted settings.
    /// </summary>
    /// <param name="configuration">The persisted plugin configuration.</param>
    /// <returns>The effective rule configuration.</returns>
    internal static LiveChannelRulePolicyConfig Map(PluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return new LiveChannelRulePolicyConfig(
            configuration.EnableLiveChannelRules,
            configuration.IncludeAdultChannels,
            MapLanguages(
                configuration.PreferredLiveLanguages,
                [LiveChannelLanguagePreference.DE]),
            MapLanguages(
                configuration.SportExceptionLanguages,
                [
                    LiveChannelLanguagePreference.DE,
                    LiveChannelLanguagePreference.EN,
                    LiveChannelLanguagePreference.FR,
                    LiveChannelLanguagePreference.IT,
                ]),
            MapUnknownBehavior(configuration.UnknownLiveChannelBehavior));
    }

    private static InternalLiveChannelLanguage[] MapLanguages(
        IEnumerable<LiveChannelLanguagePreference>? languages,
        IEnumerable<LiveChannelLanguagePreference> nullFallback)
    {
        if (languages is null)
        {
            languages = nullFallback;
        }

        var mapped = new List<InternalLiveChannelLanguage>();
        foreach (var language in languages)
        {
            switch (language)
            {
                case LiveChannelLanguagePreference.DE:
                    mapped.Add(InternalLiveChannelLanguage.DE);
                    break;
                case LiveChannelLanguagePreference.EN:
                    mapped.Add(InternalLiveChannelLanguage.EN);
                    break;
                case LiveChannelLanguagePreference.FR:
                    mapped.Add(InternalLiveChannelLanguage.FR);
                    break;
                case LiveChannelLanguagePreference.IT:
                    mapped.Add(InternalLiveChannelLanguage.IT);
                    break;
                default:
                    break;
            }
        }

        return mapped.ToArray();
    }

    private static InternalUnknownBehavior MapUnknownBehavior(
        LiveChannelUnknownBehavior behavior)
        => behavior switch
        {
            LiveChannelUnknownBehavior.Keep => InternalUnknownBehavior.Keep,
            LiveChannelUnknownBehavior.Exclude => InternalUnknownBehavior.Exclude,
            _ => InternalUnknownBehavior.Keep,
        };
}
