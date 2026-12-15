// Copyright (C) 2024  Roland Breitschaft

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License
// as published by the Free Software Foundation, either version 3 of the License,
// or (at your option) any later version.

// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.

// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Jellyfin.Xtream.Library.Service;

internal static class LiveChannelScopeSignature
{
    internal static string CreateSnapshotSignature(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var parts = CreateScopeParts(config);
        parts.Add(config.ChannelOverrides ?? string.Empty);
        return Hash(parts);
    }

    internal static string CreateM3UCacheSignature(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var parts = CreateScopeParts(config);
        parts.Add(config.LiveTvOutputFormat ?? string.Empty);
        parts.Add(config.LiveTvNumberByCategory.ToString(CultureInfo.InvariantCulture));
        parts.Add(config.ChannelOverrides ?? string.Empty);
        parts.Add(config.EnableChannelNameCleaning.ToString(CultureInfo.InvariantCulture));
        parts.Add(config.ChannelRemoveTerms ?? string.Empty);
        parts.Add(config.EnableCatchup.ToString(CultureInfo.InvariantCulture));
        parts.Add(config.CatchupDays.ToString(CultureInfo.InvariantCulture));
        parts.Add(config.EmitCredentialedCatchupSource.ToString(CultureInfo.InvariantCulture));
        AddDispatcharrSettings(parts, config);
        return Hash(parts);
    }

    internal static string CreateEpgCacheSignature(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var parts = CreateScopeParts(config);
        parts.Add(config.EnableEpg.ToString(CultureInfo.InvariantCulture));
        parts.Add(config.EpgDaysToFetch.ToString(CultureInfo.InvariantCulture));
        parts.Add(config.IncludeProgramImages.ToString(CultureInfo.InvariantCulture));
        parts.Add(config.PreferPortraitProgramImages.ToString(CultureInfo.InvariantCulture));
        parts.Add(config.LiveTvNumberByCategory.ToString(CultureInfo.InvariantCulture));
        parts.Add(config.ChannelOverrides ?? string.Empty);
        parts.Add(config.EnableChannelNameCleaning.ToString(CultureInfo.InvariantCulture));
        parts.Add(config.ChannelRemoveTerms ?? string.Empty);
        parts.Add(config.EnableExternalXmltvSources.ToString(CultureInfo.InvariantCulture));
        if (config.EnableExternalXmltvSources)
        {
            parts.Add(config.Providers.Count.ToString(CultureInfo.InvariantCulture));
            foreach (var provider in config.Providers)
            {
                parts.Add(provider.ProviderId ?? string.Empty);
            }

            parts.Add(config.ExternalXmltvSources.Count.ToString(CultureInfo.InvariantCulture));
            foreach (var source in config.ExternalXmltvSources)
            {
                parts.Add(source.SourceId ?? string.Empty);
                parts.Add(source.SourceUrl ?? string.Empty);
                parts.Add(source.Enabled.ToString(CultureInfo.InvariantCulture));
                parts.Add(source.RefreshIntervalHours.ToString(CultureInfo.InvariantCulture));
                parts.Add(source.EnableAutoMatch.ToString(CultureInfo.InvariantCulture));
                parts.Add(source.ChannelMappings.Count.ToString(CultureInfo.InvariantCulture));
                foreach (var mapping in source.ChannelMappings)
                {
                    parts.Add(mapping.ExternalChannelId ?? string.Empty);
                    parts.Add(mapping.ProviderId ?? string.Empty);
                    parts.Add(mapping.StreamId.ToString(CultureInfo.InvariantCulture));
                }
            }
        }

        return Hash(parts);
    }

    internal static string CreateTunerCacheSignature(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var parts = CreateScopeParts(config);
        parts.Add(config.LiveTvOutputFormat ?? string.Empty);
        parts.Add(config.LiveTvNumberByCategory.ToString(CultureInfo.InvariantCulture));
        parts.Add(config.LiveTvCategoryAsTag.ToString(CultureInfo.InvariantCulture));
        parts.Add(config.ChannelOverrides ?? string.Empty);
        parts.Add(config.EnableChannelNameCleaning.ToString(CultureInfo.InvariantCulture));
        parts.Add(config.ChannelRemoveTerms ?? string.Empty);
        AddDispatcharrSettings(parts, config);
        return Hash(parts);
    }

    private static List<string> CreateScopeParts(PluginConfiguration config)
    {
        var ruleConfiguration = LiveChannelRuleConfigurationMapper.Map(config);
        var parts = new List<string>
        {
            "live-tv-scope-v2",
            config.LiveChannelMode.ToString(),
            NormalizeIds(config.SelectedLiveCategoryIds),
            NormalizeIds(config.ExcludedLiveStreamIds),
            config.IncludeAdultChannels.ToString(CultureInfo.InvariantCulture),
            ruleConfiguration.Enabled.ToString(CultureInfo.InvariantCulture),
            string.Join(",", ruleConfiguration.PreferredLanguages.Select(language => language.ToString())),
            string.Join(",", ruleConfiguration.SportExceptionLanguages.Select(language => language.ToString())),
            ruleConfiguration.UnknownBehavior.ToString(),
        };

        foreach (var (index, provider) in LiveTvService.ResolveLiveTvProviders(config))
        {
            parts.Add(index.ToString(CultureInfo.InvariantCulture));
            parts.Add(provider.BaseUrl ?? string.Empty);
            parts.Add(provider.Username ?? string.Empty);
            parts.Add(provider.Password ?? string.Empty);
        }

        return parts;
    }

    private static void AddDispatcharrSettings(List<string> parts, PluginConfiguration config)
    {
        foreach (var (_, provider) in LiveTvService.ResolveLiveTvProviders(config))
        {
            parts.Add(LiveTvService.UsesDispatcharrUrls(provider).ToString(CultureInfo.InvariantCulture));
            parts.Add(provider.EffectiveDispatcharrBaseUrl ?? string.Empty);
            parts.Add(provider.DispatcharrApiUser ?? string.Empty);
            parts.Add(provider.DispatcharrApiPass ?? string.Empty);
        }
    }

    private static string NormalizeIds(IEnumerable<int>? ids)
        => string.Join(",", (ids ?? Array.Empty<int>()).Distinct().OrderBy(id => id).Select(id => id.ToString(CultureInfo.InvariantCulture)));

    private static string Hash(IEnumerable<string> parts)
    {
        var canonical = new StringBuilder();
        foreach (var part in parts)
        {
            canonical.Append(part.Length.ToString(CultureInfo.InvariantCulture));
            canonical.Append(':');
            canonical.Append(part);
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()))).ToLowerInvariant();
    }
}
