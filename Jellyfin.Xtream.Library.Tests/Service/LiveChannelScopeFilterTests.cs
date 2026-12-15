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

using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Configuration;
using Jellyfin.Xtream.Library.Service;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public class LiveChannelScopeFilterTests
{
    [Fact]
    public void Apply_CustomMatchesPrimaryOrSecondaryCategory_AndAppliesOtherFilters()
    {
        var channels = new List<LiveStreamInfo>
        {
            new() { StreamId = 1, CategoryId = 10 },
            new() { StreamId = 2, CategoryId = 20, CategoryIds = new[] { 20, 10 } },
            new() { StreamId = 3, CategoryId = 10, IsAdult = true },
            new() { StreamId = 4, CategoryId = 10 },
            new() { StreamId = 5, CategoryId = 20 },
        };

        var result = LiveChannelScopeFilter.Apply(
            channels,
            LiveChannelSelectionMode.Custom,
            new[] { 10 },
            new[] { 4 },
            includeAdultChannels: false);

        result.Select(channel => channel.StreamId).Should().Equal(1, 2);
        channels.Should().HaveCount(5);
    }

    [Fact]
    public void Apply_IncludeAllIgnoresCategoryAndStreamExclusions()
    {
        var channels = new List<LiveStreamInfo>
        {
            new() { StreamId = 1, CategoryId = 10 },
            new() { StreamId = 2, CategoryId = 20 },
            new() { StreamId = 3, CategoryId = 10, IsAdult = true },
        };

        var result = LiveChannelScopeFilter.Apply(
            channels,
            LiveChannelSelectionMode.IncludeAll,
            new[] { 10 },
            new[] { 1, 2 },
            includeAdultChannels: false);

        result.Select(channel => channel.StreamId).Should().Equal(1, 2);
    }

    [Fact]
    public void Apply_ExcludeSelectedKeepsUncategorizedChannels()
    {
        var channels = new List<LiveStreamInfo>
        {
            new() { StreamId = 1, CategoryId = 10 },
            new() { StreamId = 2, CategoryId = 20, CategoryIds = new[] { 20, 10 } },
            new() { StreamId = 3, CategoryId = 20 },
            new() { StreamId = 4 },
        };

        var result = LiveChannelScopeFilter.Apply(
            channels,
            LiveChannelSelectionMode.ExcludeSelected,
            new[] { 10 },
            null,
            includeAdultChannels: true);

        result.Select(channel => channel.StreamId).Should().Equal(3, 4);
    }

    [Fact]
    public void Apply_CustomWithNoSelectedCategoriesReturnsNoChannels()
    {
        var channels = new[] { new LiveStreamInfo { StreamId = 1, CategoryId = 10 } };

        LiveChannelScopeFilter.Apply(
            channels,
            LiveChannelSelectionMode.Custom,
            null,
            null,
            includeAdultChannels: true).Should().BeEmpty();
    }

    [Fact]
    public void SnapshotSignature_NormalizesSelectionsAndChangesWithScope()
    {
        var config = new PluginConfiguration
        {
            LiveChannelMode = LiveChannelSelectionMode.Custom,
            SelectedLiveCategoryIds = new[] { 20, 10, 10 },
            IncludeAdultChannels = true,
        };

        var signature = LiveChannelScopeSignature.CreateSnapshotSignature(config);
        config.SelectedLiveCategoryIds = new[] { 10, 20 };

        LiveChannelScopeSignature.CreateSnapshotSignature(config).Should().Be(signature);

        config.SelectedLiveCategoryIds = new[] { 20 };
        LiveChannelScopeSignature.CreateSnapshotSignature(config).Should().NotBe(signature);

        config.SelectedLiveCategoryIds = new[] { 10, 20 };
        config.IncludeAdultChannels = false;
        LiveChannelScopeSignature.CreateSnapshotSignature(config).Should().NotBe(signature);
    }

    [Fact]
    public void M3USignatureChangesWhenOutputFormatChanges()
    {
        var config = new PluginConfiguration { LiveTvOutputFormat = "ts" };
        var signature = LiveChannelScopeSignature.CreateM3UCacheSignature(config);

        config.LiveTvOutputFormat = "m3u8";

        LiveChannelScopeSignature.CreateM3UCacheSignature(config).Should().NotBe(signature);
    }

    [Fact]
    public void EpgSignatureChangesWhenChannelOverridesChange()
    {
        var config = new PluginConfiguration { ChannelOverrides = string.Empty };
        var signature = LiveChannelScopeSignature.CreateEpgCacheSignature(config);

        config.ChannelOverrides = "11=Updated Name";

        LiveChannelScopeSignature.CreateEpgCacheSignature(config).Should().NotBe(signature);
    }

    [Fact]
    public void EpgSignatureTracksExternalSourceAndMappingChangesWithoutChangingChannelScope()
    {
        var source = new ExternalXmltvSource
        {
            SourceId = "source",
            SourceUrl = "https://example.test/guide.xml",
            ChannelMappings =
            [
                new ExternalChannelMapping { ExternalChannelId = "channel", ProviderId = "provider", StreamId = 1 },
            ],
        };
        var config = new PluginConfiguration { ExternalXmltvSources = [source] };
        var scope = LiveChannelScopeSignature.CreateSnapshotSignature(config);
        var disabled = LiveChannelScopeSignature.CreateEpgCacheSignature(config);

        config.EnableExternalXmltvSources = true;
        var enabled = LiveChannelScopeSignature.CreateEpgCacheSignature(config);
        enabled.Should().NotBe(disabled);
        source.ChannelMappings[0].StreamId = 2;
        var remapped = LiveChannelScopeSignature.CreateEpgCacheSignature(config);
        remapped.Should().NotBe(enabled);
        source.SourceUrl = "https://example.test/another.xml";
        LiveChannelScopeSignature.CreateEpgCacheSignature(config).Should().NotBe(remapped);
        LiveChannelScopeSignature.CreateSnapshotSignature(config).Should().Be(scope);
    }

    [Fact]
    public void OutputSignatures_ChangeWithEveryEffectiveRuleSetting()
    {
        var config = new PluginConfiguration();
        var signatures = GetOutputSignatures(config);

        config.EnableLiveChannelRules = true;
        signatures = AssertOutputSignaturesChanged(signatures, config);

        config.PreferredLiveLanguages = [LiveChannelLanguagePreference.EN];
        signatures = AssertOutputSignaturesChanged(signatures, config);

        config.SportExceptionLanguages = [LiveChannelLanguagePreference.FR];
        signatures = AssertOutputSignaturesChanged(signatures, config);

        config.UnknownLiveChannelBehavior = LiveChannelUnknownBehavior.Exclude;
        signatures = AssertOutputSignaturesChanged(signatures, config);

        config.IncludeAdultChannels = true;
        AssertOutputSignaturesChanged(signatures, config);
    }

    [Fact]
    public void OutputSignatures_CanonicalizeEquivalentLanguageSets()
    {
        var config = new PluginConfiguration
        {
            EnableLiveChannelRules = true,
            PreferredLiveLanguages = [LiveChannelLanguagePreference.DE, LiveChannelLanguagePreference.EN],
            SportExceptionLanguages = [LiveChannelLanguagePreference.FR],
        };
        var signatures = GetOutputSignatures(config);

        config.PreferredLiveLanguages =
        [
            LiveChannelLanguagePreference.EN,
            LiveChannelLanguagePreference.DE,
            LiveChannelLanguagePreference.DE,
        ];

        GetOutputSignatures(config).Should().Equal(signatures);
    }

    [Fact]
    public void OutputSignatures_IncludeProviderIdentity()
    {
        var config = new PluginConfiguration { EnableLiveChannelRules = true };
        var signatures = GetOutputSignatures(config);

        config.Providers.Add(new ProviderConfig
        {
            IsEnabled = true,
            BaseUrl = "https://provider.example.test",
            Username = "user",
            Password = "password",
        });

        AssertOutputSignaturesChanged(signatures, config);
    }

    [Fact]
    public void SnapshotSignature_DoesNotMatchLegacyScopeV1Snapshot()
    {
        var config = new PluginConfiguration();
        var snapshot = new Jellyfin.Xtream.Library.Service.Models.LiveChannelSnapshot
        {
            ScopeSignature = "c31384886f2800985a6f8c3984bb89f78eea13f6365f90be9d7b6f60fc47d051",
        };

        snapshot.MatchesScope(LiveChannelScopeSignature.CreateSnapshotSignature(config)).Should().BeFalse();
    }

    private static string[] GetOutputSignatures(PluginConfiguration config)
    {
        return
        [
            LiveChannelScopeSignature.CreateSnapshotSignature(config),
            LiveChannelScopeSignature.CreateM3UCacheSignature(config),
            LiveChannelScopeSignature.CreateEpgCacheSignature(config),
            LiveChannelScopeSignature.CreateTunerCacheSignature(config),
        ];
    }

    private static string[] AssertOutputSignaturesChanged(
        IReadOnlyList<string> previous,
        PluginConfiguration config)
    {
        var current = GetOutputSignatures(config);

        current.Should().HaveCount(previous.Count);
        for (var index = 0; index < previous.Count; index++)
        {
            current[index].Should().NotBe(previous[index]);
        }

        return current;
    }
}
