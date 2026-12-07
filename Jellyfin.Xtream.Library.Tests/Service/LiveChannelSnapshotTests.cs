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
using System.Linq;
using FluentAssertions;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service.Models;
using Newtonsoft.Json;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public class LiveChannelSnapshotTests
{
    private static LiveStreamInfo MakeChannel(int streamId, string name, string epg = "", string icon = "", int num = 0)
    {
        return new LiveStreamInfo
        {
            StreamId = streamId,
            Name = name,
            EpgChannelId = epg,
            StreamIcon = icon,
            Num = num,
        };
    }

    [Fact]
    public void ComputeDelta_NullPrevious_AllAdded()
    {
        var channels = new[]
        {
            MakeChannel(1, "BBC One"),
            MakeChannel(2, "ITV"),
            MakeChannel(3, "Channel 4"),
        };

        var delta = LiveChannelSnapshot.ComputeDelta(previous: null, current: channels);

        delta.AddedCount.Should().Be(3);
        delta.UpdatedCount.Should().Be(0);
        delta.RemovedCount.Should().Be(0);
        delta.UnchangedCount.Should().Be(0);
        delta.TotalChannels.Should().Be(3);
        delta.AddedStreamIds.Should().BeEquivalentTo(new[] { 1, 2, 3 });
    }

    [Fact]
    public void ComputeDelta_SameChannels_AllSkipped()
    {
        var channels = new[]
        {
            MakeChannel(1, "BBC One"),
            MakeChannel(2, "ITV"),
        };
        var previous = LiveChannelSnapshot.FromChannels(channels);

        var delta = LiveChannelSnapshot.ComputeDelta(previous, channels);

        delta.AddedCount.Should().Be(0);
        delta.UpdatedCount.Should().Be(0);
        delta.RemovedCount.Should().Be(0);
        delta.UnchangedCount.Should().Be(2);
        delta.TotalChannels.Should().Be(2);
    }

    [Fact]
    public void ComputeDelta_ChannelRemoved_CountedAsRemoved()
    {
        var previous = LiveChannelSnapshot.FromChannels(new[]
        {
            MakeChannel(1, "BBC One"),
            MakeChannel(2, "ITV"),
            MakeChannel(3, "Channel 4"),
        });

        var current = new[]
        {
            MakeChannel(1, "BBC One"),
            MakeChannel(2, "ITV"),
        };

        var delta = LiveChannelSnapshot.ComputeDelta(previous, current);

        delta.AddedCount.Should().Be(0);
        delta.UnchangedCount.Should().Be(2);
        delta.RemovedCount.Should().Be(1);
        delta.RemovedStreamIds.Should().Contain(3);
    }

    [Theory]
    [InlineData("BBC One HD", "BBC One")] // name changed
    [InlineData("BBC One", "BBC One")] // unchanged for the EPG test below
    public void ComputeDelta_NameChange_DetectedAsUpdate(string oldName, string newName)
    {
        var previous = LiveChannelSnapshot.FromChannels(new[] { MakeChannel(1, oldName) });
        var current = new[] { MakeChannel(1, newName) };

        var delta = LiveChannelSnapshot.ComputeDelta(previous, current);

        if (oldName != newName)
        {
            delta.UpdatedCount.Should().Be(1);
            delta.UnchangedCount.Should().Be(0);
            delta.UpdatedStreamIds.Should().Contain(1);
        }
        else
        {
            delta.UpdatedCount.Should().Be(0);
            delta.UnchangedCount.Should().Be(1);
        }
    }

    [Fact]
    public void ComputeDelta_EpgChange_DetectedAsUpdate()
    {
        var previous = LiveChannelSnapshot.FromChannels(new[] { MakeChannel(1, "BBC One", epg: "bbc1.uk") });
        var current = new[] { MakeChannel(1, "BBC One", epg: "bbc1.bbc.co.uk") };

        var delta = LiveChannelSnapshot.ComputeDelta(previous, current);

        delta.UpdatedCount.Should().Be(1);
    }

    [Fact]
    public void ComputeDelta_IconChange_DetectedAsUpdate()
    {
        var previous = LiveChannelSnapshot.FromChannels(new[] { MakeChannel(1, "BBC One", icon: "https://example/bbc.png") });
        var current = new[] { MakeChannel(1, "BBC One", icon: "https://example/bbc-2024.png") };

        var delta = LiveChannelSnapshot.ComputeDelta(previous, current);

        delta.UpdatedCount.Should().Be(1);
    }

    [Fact]
    public void ComputeDelta_NumberChange_DetectedAsUpdate()
    {
        var previous = LiveChannelSnapshot.FromChannels(new[] { MakeChannel(1, "BBC One", num: 101) });
        var current = new[] { MakeChannel(1, "BBC One", num: 1) };

        var delta = LiveChannelSnapshot.ComputeDelta(previous, current);

        delta.UpdatedCount.Should().Be(1);
    }

    [Fact]
    public void ComputeDelta_MixedChanges_CountsCorrectly()
    {
        var previous = LiveChannelSnapshot.FromChannels(new[]
        {
            MakeChannel(1, "BBC One"),         // will be removed
            MakeChannel(2, "ITV"),              // will stay unchanged
            MakeChannel(3, "Channel 4"),        // will be updated (name)
        });

        var current = new[]
        {
            MakeChannel(2, "ITV"),
            MakeChannel(3, "Channel Four"),
            MakeChannel(4, "Channel 5"),
        };

        var delta = LiveChannelSnapshot.ComputeDelta(previous, current);

        delta.AddedCount.Should().Be(1);
        delta.AddedStreamIds.Should().Contain(4);
        delta.UpdatedCount.Should().Be(1);
        delta.UpdatedStreamIds.Should().Contain(3);
        delta.RemovedCount.Should().Be(1);
        delta.RemovedStreamIds.Should().Contain(1);
        delta.UnchangedCount.Should().Be(1);
        delta.UnchangedStreamIds.Should().Contain(2);
        delta.TotalChannels.Should().Be(3);
    }

    [Fact]
    public void ComputeDelta_DuplicateStreamIdInCurrent_CountsOnce()
    {
        var previous = LiveChannelSnapshot.FromChannels(new[] { MakeChannel(1, "BBC One") });
        var current = new[]
        {
            MakeChannel(1, "BBC One"),
            MakeChannel(1, "BBC One"), // duplicate from a different category
        };

        var delta = LiveChannelSnapshot.ComputeDelta(previous, current);

        delta.UnchangedCount.Should().Be(1);
        delta.AddedCount.Should().Be(0);
        delta.RemovedCount.Should().Be(0);
        delta.TotalChannels.Should().Be(1);
    }

    [Fact]
    public void Snapshot_JsonRoundtrip_PreservesData()
    {
        var original = LiveChannelSnapshot.FromChannels(new[]
        {
            MakeChannel(101, "BBC One", epg: "bbc1.uk", icon: "https://example/bbc.png", num: 1),
            MakeChannel(202, "ITV", epg: "itv.uk", num: 3),
        }, scopeSignature: "scope-a");

        var json = JsonConvert.SerializeObject(original);
        var restored = JsonConvert.DeserializeObject<LiveChannelSnapshot>(json);

        restored.Should().NotBeNull();
        restored!.Channels.Should().HaveCount(2);
        restored.Channels[LiveChannelSnapshot.ChannelKey(0, 101)].Name.Should().Be("BBC One");
        restored.Channels[LiveChannelSnapshot.ChannelKey(0, 101)].EpgChannelId.Should().Be("bbc1.uk");
        restored.Channels[LiveChannelSnapshot.ChannelKey(0, 101)].StreamIcon.Should().Be("https://example/bbc.png");
        restored.Channels[LiveChannelSnapshot.ChannelKey(0, 101)].Num.Should().Be(1);
        restored.Channels[LiveChannelSnapshot.ChannelKey(0, 101)].Checksum.Should().Be(original.Channels[LiveChannelSnapshot.ChannelKey(0, 101)].Checksum);
        restored.ScopeSignature.Should().Be("scope-a");
    }

    [Fact]
    public void ComputeChecksum_StableForSameInput()
    {
        var ch = MakeChannel(1, "BBC One", epg: "bbc1.uk", icon: "https://example/bbc.png", num: 101);
        var a = LiveChannelSnapshotEntry.ComputeChecksum(ch);
        var b = LiveChannelSnapshotEntry.ComputeChecksum(ch);
        a.Should().Be(b);
        a.Length.Should().Be(32); // MD5 hex
    }

    [Fact]
    public void FromChannels_LastWriteWinsOnDuplicateStreamId()
    {
        // Mirrors GetFilteredChannelsAsync's de-dup-on-StreamId behavior. We don't fail loudly,
        // we just keep the last entry.
        var channels = new List<LiveStreamInfo>
        {
            MakeChannel(1, "BBC One", num: 101),
            MakeChannel(1, "BBC One HD", num: 1101),
        };

        var snapshot = LiveChannelSnapshot.FromChannels(channels);

        snapshot.Channels.Should().HaveCount(1);
        snapshot.Channels[LiveChannelSnapshot.ChannelKey(0, 1)].Name.Should().Be("BBC One HD");
        snapshot.Channels[LiveChannelSnapshot.ChannelKey(0, 1)].Num.Should().Be(1101);
    }

    // Rebuilding the M3U from the persisted snapshot is what removes the cold-cache stall:
    // Jellyfin gives its own M3U fetch 100 seconds, which a full upstream catalog fetch can
    // blow through on a large provider. Rendering needs the fields M3U generation reads, and
    // v1 snapshots do not carry them.

    private static LiveStreamInfo MakeRichChannel(int streamId) => new()
    {
        StreamId = streamId,
        Name = "Sky Sports",
        EpgChannelId = "sky.sports",
        StreamIcon = "http://logos.example.com/sky.png",
        Num = 101,
        CategoryId = 42,
        TvArchive = true,
        TvArchiveDuration = 5,
        ProviderIndex = 3,
        Tags = new[] { "sport" },
    };

    [Fact]
    public void FromChannels_StampsFormatVersion3()
    {
        LiveChannelSnapshot.FromChannels(new[] { MakeChannel(1, "BBC One") }).Version.Should().Be(3);
    }

    [Fact]
    public void MatchesScope_RequiresTheStoredSignatureToMatch()
    {
        var snapshot = LiveChannelSnapshot.FromChannels(
            new[] { MakeChannel(1, "BBC One") },
            scopeSignature: "scope-a");

        snapshot.MatchesScope("scope-a").Should().BeTrue();
        snapshot.MatchesScope("scope-b").Should().BeFalse();
        LiveChannelSnapshot.FromChannels(new[] { MakeChannel(1, "BBC One") })
            .MatchesScope("scope-a").Should().BeFalse();
    }

    [Fact]
    public void FromChannels_PersistsTheFieldsM3UGenerationNeeds()
    {
        // MakeRichChannel sits on provider 3, so the key carries that index.
        var entry = LiveChannelSnapshot.FromChannels(new[] { MakeRichChannel(7) }).Channels[LiveChannelSnapshot.ChannelKey(3, 7)];

        entry.CategoryId.Should().Be(42);
        entry.TvArchive.Should().BeTrue();
        entry.TvArchiveDuration.Should().Be(5);
        entry.ProviderIndex.Should().Be(3);
    }

    [Fact]
    public void FromChannels_StoresCategoryNamesForGroupTitles()
    {
        var categoryNames = new Dictionary<int, string> { [42] = "Sports" };

        var snapshot = LiveChannelSnapshot.FromChannels(new[] { MakeRichChannel(7) }, categoryNames);

        snapshot.Categories.Should().ContainKey(42).WhoseValue.Should().Be("Sports");
    }

    [Fact]
    public void ComputeChecksum_UnaffectedByTheNewlyPersistedFields()
    {
        // The checksum drives the add/update/remove delta. If persisting extra fields fed into
        // it, the first refresh after upgrading would report every channel as updated.
        var bare = MakeChannel(7, "Sky Sports", epg: "sky.sports", icon: "http://logos.example.com/sky.png", num: 101);
        var rich = MakeRichChannel(7);
        rich.Tags = null;

        LiveChannelSnapshotEntry.ComputeChecksum(rich)
            .Should().Be(LiveChannelSnapshotEntry.ComputeChecksum(bare));
    }

    [Fact]
    public void ToChannels_RoundTripsEverythingRenderingReads()
    {
        var snapshot = LiveChannelSnapshot.FromChannels(new[] { MakeRichChannel(7) });

        var restored = snapshot.ToChannels();

        restored.Should().NotBeNull();
        var channel = restored!.Single();
        channel.StreamId.Should().Be(7);
        channel.Name.Should().Be("Sky Sports");
        channel.EpgChannelId.Should().Be("sky.sports");
        channel.StreamIcon.Should().Be("http://logos.example.com/sky.png");
        channel.Num.Should().Be(101);
        channel.CategoryId.Should().Be(42);
        channel.TvArchive.Should().BeTrue();
        channel.TvArchiveDuration.Should().Be(5);
        channel.ProviderIndex.Should().Be(3);
        channel.Tags.Should().BeEquivalentTo(new[] { "sport" });
    }

    [Fact]
    public void FromChannels_SameStreamIdAcrossProviders_KeepsBoth()
    {
        // GetFilteredChannelsAsync de-dupes by StreamId *within* a provider and deliberately
        // allows the same id across providers (LiveTvService.cs:563). Keying the snapshot on
        // StreamId alone silently drops one of them, so a cold-cache M3U would be missing
        // channels a live fetch returns.
        var channels = new List<LiveStreamInfo>
        {
            new() { StreamId = 100, Name = "Provider A Channel", Num = 1, ProviderIndex = 0 },
            new() { StreamId = 100, Name = "Provider B Channel", Num = 2, ProviderIndex = 1 },
        };

        var snapshot = LiveChannelSnapshot.FromChannels(channels);

        snapshot.Channels.Should().HaveCount(2);
        var restored = snapshot.ToChannels();
        restored.Should().NotBeNull();
        restored!.Should().HaveCount(2);
        restored!.Select(c => c.Name).Should().BeEquivalentTo(new[] { "Provider A Channel", "Provider B Channel" });
    }

    [Fact]
    public void ComputeDelta_SameStreamIdAcrossProviders_CountsBoth()
    {
        var channels = new List<LiveStreamInfo>
        {
            new() { StreamId = 100, Name = "Provider A Channel", Num = 1, ProviderIndex = 0 },
            new() { StreamId = 100, Name = "Provider B Channel", Num = 2, ProviderIndex = 1 },
        };

        var delta = LiveChannelSnapshot.ComputeDelta(previous: null, current: channels);

        delta.AddedCount.Should().Be(2);
        delta.TotalChannels.Should().Be(2);
    }

    // ProviderIndex is positional. If the user reorders or replaces providers, a stored index
    // resolves against a different provider and stream URLs get built with the wrong
    // credentials. The snapshot therefore records who each index was.

    [Fact]
    public void MatchesProviders_UnchangedProviders_True()
    {
        var snapshot = LiveChannelSnapshot.FromChannels(
            new[] { MakeRichChannel(7) },
            providerFingerprints: new Dictionary<int, string> { [3] = "fp-provider-a" });

        snapshot.MatchesProviders(new Dictionary<int, string> { [3] = "fp-provider-a" })
            .Should().BeTrue();
    }

    [Fact]
    public void MatchesProviders_ReferencedProviderReplaced_False()
    {
        var snapshot = LiveChannelSnapshot.FromChannels(
            new[] { MakeRichChannel(7) },
            providerFingerprints: new Dictionary<int, string> { [3] = "fp-provider-a" });

        snapshot.MatchesProviders(new Dictionary<int, string> { [3] = "fp-provider-b" })
            .Should().BeFalse();
    }

    [Fact]
    public void MatchesProviders_ReferencedProviderGone_False()
    {
        var snapshot = LiveChannelSnapshot.FromChannels(
            new[] { MakeRichChannel(7) },
            providerFingerprints: new Dictionary<int, string> { [3] = "fp-provider-a" });

        snapshot.MatchesProviders(new Dictionary<int, string> { [0] = "fp-provider-a" })
            .Should().BeFalse();
    }

    [Fact]
    public void MatchesProviders_UnreferencedProviderChanged_True()
    {
        // Only the providers the stored channels actually point at matter.
        var snapshot = LiveChannelSnapshot.FromChannels(
            new[] { MakeRichChannel(7) },
            providerFingerprints: new Dictionary<int, string> { [3] = "fp-a", [9] = "fp-unused" });

        snapshot.MatchesProviders(new Dictionary<int, string> { [3] = "fp-a", [9] = "fp-changed" })
            .Should().BeTrue();
    }

    [Fact]
    public void MatchesProviders_NoFingerprintsStored_False()
    {
        // Cannot prove the indices still mean what they did, so refuse rather than guess.
        var snapshot = LiveChannelSnapshot.FromChannels(new[] { MakeRichChannel(7) });

        snapshot.MatchesProviders(new Dictionary<int, string> { [3] = "fp-a" }).Should().BeFalse();
    }

    [Fact]
    public void FromChannels_PersistsIsAdult_SoTheFilterCanBeReappliedOnRender()
    {
        var channel = MakeRichChannel(7);
        channel.IsAdult = true;

        var snapshot = LiveChannelSnapshot.FromChannels(new[] { channel });

        snapshot.Channels[LiveChannelSnapshot.ChannelKey(3, 7)].IsAdult.Should().BeTrue();
        snapshot.ToChannels()!.Single().IsAdult.Should().BeTrue();
    }

    [Fact]
    public void ToChannels_Version1Snapshot_RefusesToRender()
    {
        // A v1 file predates CategoryId/TvArchive/ProviderIndex. Rendering from it would invent
        // data, and on a multi-provider setup a defaulted ProviderIndex means stream URLs built
        // with the wrong provider's credentials. Refuse instead of guessing.
        var snapshot = LiveChannelSnapshot.FromChannels(new[] { MakeRichChannel(7) });
        snapshot.Version = 1;

        snapshot.ToChannels().Should().BeNull();
    }

    [Fact]
    public void ToChannels_Version2SnapshotWithoutScopeSignature_RefusesToRender()
    {
        var snapshot = LiveChannelSnapshot.FromChannels(new[] { MakeRichChannel(7) }, scopeSignature: "scope-a");
        snapshot.Version = 2;
        snapshot.ScopeSignature = string.Empty;

        snapshot.ToChannels().Should().BeNull();
        snapshot.MatchesScope("scope-a").Should().BeFalse();
    }
}
