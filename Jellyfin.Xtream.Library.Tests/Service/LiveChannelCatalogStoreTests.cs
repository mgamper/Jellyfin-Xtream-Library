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
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service;
using Jellyfin.Xtream.Library.Service.Models;
using MediaBrowser.Controller;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public sealed class LiveChannelCatalogStoreTests : IDisposable
{
    private const string ProviderA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string ProviderB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "live-tv-catalog-store-" + Guid.NewGuid().ToString("N"));
    private readonly LiveChannelCatalogStore _store;

    public LiveChannelCatalogStoreTests()
    {
        var appPaths = new Mock<IServerApplicationPaths>();
        appPaths.Setup(paths => paths.DataPath).Returns(_root);
        _store = new LiveChannelCatalogStore(appPaths.Object, NullLogger<LiveChannelCatalogStore>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task SaveAndLoad_RoundTripPreservesRawListingFields()
    {
        var snapshot = CreateCatalog(ProviderA);

        await _store.SaveAsync(snapshot, CancellationToken.None);
        var loaded = await _store.LoadAsync(ProviderA, CancellationToken.None);

        loaded.Should().NotBeNull();
        loaded!.Version.Should().Be(LiveChannelCatalogSnapshot.CurrentVersion);
        loaded.ProviderKey.Should().Be(ProviderA);
        loaded.CreatedAt.Should().Be(snapshot.CreatedAt);
        loaded.Categories[10].CategoryName.Should().Be("Sports");
        loaded.Categories[10].ParentId.Should().Be(2);
        loaded.Categories[20].ParentId.Should().BeNull();
        var channel = loaded.Channels[100];
        channel.Name.Should().Be("Example One");
        channel.Num.Should().Be(7);
        channel.StreamType.Should().Be("live");
        channel.StreamIcon.Should().Be("https://images.example.test/logo.png");
        channel.EpgChannelId.Should().Be("example.one");
        channel.Added.Should().Be("1716372000");
        channel.CategoryId.Should().Be(10);
        channel.CategoryIds.Should().BeEquivalentTo(new[] { 10, 20 });
        channel.CustomSid.Should().Be("sid-123");
        channel.TvArchive.Should().BeTrue();
        channel.TvArchiveDuration.Should().Be(5);
        channel.DirectSource.Should().Be("https://streams.example.test/live/100");
        channel.IsAdult.Should().BeTrue();
        channel.StreamStats!.VideoCodec.Should().Be("h264");
    }

    [Fact]
    public async Task LoadAsync_WhenFileDoesNotExist_ReturnsNull()
    {
        (await _store.LoadAsync(ProviderA, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task LoadAsync_InvalidJson_ReturnsNull()
    {
        var path = _store.GetPath(ProviderA);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "{ invalid");

        (await _store.LoadAsync(ProviderA, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task LoadAsync_UnsupportedVersion_ReturnsNull()
    {
        var path = _store.GetPath(ProviderA);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var unsupported = CreateCatalog(ProviderA);
        unsupported.Version = 99;
        await File.WriteAllTextAsync(path, JsonConvert.SerializeObject(unsupported));

        (await _store.LoadAsync(ProviderA, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task SaveAsync_SecondSnapshotAtomicallyReplacesFirst()
    {
        var first = CreateCatalog(ProviderA);
        await _store.SaveAsync(first, CancellationToken.None);
        var second = CreateCatalog(ProviderA);
        second.Channels[100].Name = "Replacement";
        second.Channels[456] = new LiveChannelCatalogEntry { StreamId = 456, Name = "Added" };

        await _store.SaveAsync(second, CancellationToken.None);

        var loaded = await _store.LoadAsync(ProviderA, CancellationToken.None);
        loaded.Should().NotBeNull();
        loaded!.Channels.Should().HaveCount(2);
        loaded.Channels[100].Name.Should().Be("Replacement");
        loaded.Channels.Should().ContainKey(456);
        Directory.GetFiles(Path.GetDirectoryName(_store.GetPath(ProviderA))!).Should().ContainSingle();
    }

    [Fact]
    public async Task SameStreamAndCategoryIds_AreIsolatedByProviderKey()
    {
        var providerACatalog = CreateCatalog(ProviderA);
        var providerBCatalog = CreateCatalog(ProviderB);
        providerACatalog.Categories[10].CategoryName = "Provider A";
        providerBCatalog.Categories[10].CategoryName = "Provider B";
        providerBCatalog.Channels[100].Name = "Provider B channel";

        await _store.SaveAsync(providerACatalog, CancellationToken.None);
        await _store.SaveAsync(providerBCatalog, CancellationToken.None);

        (await _store.LoadAsync(ProviderA, CancellationToken.None))!.Categories[10].CategoryName.Should().Be("Provider A");
        (await _store.LoadAsync(ProviderB, CancellationToken.None))!.Categories[10].CategoryName.Should().Be("Provider B");
        (await _store.LoadAsync(ProviderA, CancellationToken.None))!.Channels[100].Name.Should().Be("Example One");
        (await _store.LoadAsync(ProviderB, CancellationToken.None))!.Channels[100].Name.Should().Be("Provider B channel");
        _store.GetPath(ProviderA).Should().NotBe(_store.GetPath(ProviderB));
    }

    [Fact]
    public async Task CatalogJsonAndPath_DoNotExposeCredentials()
    {
        const string username = "fake-user-90210";
        const string password = "fake-pass-12345";
        var snapshot = LiveChannelCatalogSnapshot.FromListings(
            ProviderA,
            Array.Empty<Category>(),
            new[]
            {
                new LiveStreamInfo
                {
                    StreamId = 1,
                    Name = "Safe channel",
                    StreamIcon = $"https://icons.example.test/logo.png?username={username}&password={password}",
                    DirectSource = $"https://{username}:{password}@stream.example.test/live/1",
                },
            },
            username,
            password);
        var path = _store.GetPath(ProviderA);
        await _store.SaveAsync(snapshot, CancellationToken.None);
        var json = await File.ReadAllTextAsync(path);

        path.Should().NotContain(username).And.NotContain(password);
        json.Should().NotContain(username).And.NotContain(password);
        json.Should().NotContain("username=").And.NotContain("password=");
        snapshot.Channels[1].StreamIcon.Should().BeEmpty();
        snapshot.Channels[1].DirectSource.Should().BeEmpty();
    }

    [Fact]
    public void FromListings_SanitizesCredentialQueryKeysButKeepsHarmlessQueryKeys()
    {
        const string username = "catalog-user-xyz";
        const string password = "catalog-password-xyz";
        var snapshot = LiveChannelCatalogSnapshot.FromListings(
            ProviderA,
            Array.Empty<Category>(),
            new[]
            {
                new LiveStreamInfo
                {
                    StreamId = 1,
                    StreamIcon = "https://cdn.example.test/logo.png?size=64&monkey=banana&keyboard=black&turnkey=manual&hockey=ice",
                    DirectSource = "https://streams.example.test/live/100?quality=hd",
                },
                new LiveStreamInfo { StreamId = 2, StreamIcon = "https://cdn.example.test/logo.png?username=other" },
                new LiveStreamInfo { StreamId = 3, DirectSource = "https://streams.example.test/live/100?password=other" },
                new LiveStreamInfo { StreamId = 4, StreamIcon = "https://other:secret@cdn.example.test/logo.png" },
                new LiveStreamInfo { StreamId = 5, DirectSource = $"https://streams.example.test/live/100?sig={Uri.EscapeDataString(password)}" },
                new LiveStreamInfo { StreamId = 6, StreamIcon = "https://cdn.example.test/logo.png?token=opaque" },
                new LiveStreamInfo { StreamId = 7, DirectSource = "https://streams.example.test/live/100?auth=opaque" },
                new LiveStreamInfo { StreamId = 8, StreamIcon = "https://cdn.example.test/logo.png?key=opaque" },
                new LiveStreamInfo { StreamId = 9, DirectSource = "https://streams.example.test/live/100?monkey=banana&keyboard=black&turnkey=manual&hockey=ice" },
                new LiveStreamInfo { StreamId = 10, StreamIcon = "https://cdn.example.test/logo.png?apikey=opaque" },
            },
            username,
            password);

        snapshot.Channels[1].StreamIcon.Should().Contain("monkey=banana").And.Contain("keyboard=black");
        snapshot.Channels[1].StreamIcon.Should().Contain("turnkey=manual").And.Contain("hockey=ice");
        snapshot.Channels[1].DirectSource.Should().Contain("quality=hd");
        snapshot.Channels[2].StreamIcon.Should().BeEmpty();
        snapshot.Channels[3].DirectSource.Should().BeEmpty();
        snapshot.Channels[4].StreamIcon.Should().BeEmpty();
        snapshot.Channels[5].DirectSource.Should().BeEmpty();
        snapshot.Channels[6].StreamIcon.Should().BeEmpty();
        snapshot.Channels[7].DirectSource.Should().BeEmpty();
        snapshot.Channels[8].StreamIcon.Should().BeEmpty();
        snapshot.Channels[9].DirectSource.Should().Contain("monkey=banana").And.Contain("keyboard=black");
        snapshot.Channels[9].DirectSource.Should().Contain("turnkey=manual").And.Contain("hockey=ice");
        snapshot.Channels[10].StreamIcon.Should().BeEmpty();
    }

    [Fact]
    public void StreamStats_AreCopiedIntoAndOutOfTheRawCatalog()
    {
        var sourceStats = new StreamStatsInfo
        {
            VideoCodec = "h264",
            AudioChannelsRaw = Newtonsoft.Json.Linq.JToken.Parse("2"),
        };
        var snapshot = LiveChannelCatalogSnapshot.FromListings(
            ProviderA,
            Array.Empty<Category>(),
            new[] { new LiveStreamInfo { StreamId = 1, StreamStats = sourceStats } },
            "user",
            "password");

        sourceStats.VideoCodec = "hevc";
        ((Newtonsoft.Json.Linq.JValue)sourceStats.AudioChannelsRaw!).Value = 6;

        snapshot.Channels[1].StreamStats!.VideoCodec.Should().Be("h264");
        snapshot.Channels[1].StreamStats!.AudioChannels.Should().Be(2);

        var projection = snapshot.Channels[1].ToLiveStreamInfo();
        projection.StreamStats!.VideoCodec = "av1";
        ((Newtonsoft.Json.Linq.JValue)projection.StreamStats.AudioChannelsRaw!).Value = 8;

        snapshot.Channels[1].StreamStats!.VideoCodec.Should().Be("h264");
        snapshot.Channels[1].StreamStats!.AudioChannels.Should().Be(2);
    }

    [Fact]
    public async Task SaveAndLoad_CancellationIsPropagated()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.SaveAsync(CreateCatalog(ProviderA), cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.LoadAsync(ProviderA, cancellation.Token));
        Directory.Exists(_root).Should().BeFalse();
    }

    [Fact]
    public async Task ConcurrentSavesAndLoads_LeaveAValidCatalog()
    {
        var writes = Enumerable.Range(0, 8)
            .Select(index =>
            {
                var snapshot = CreateCatalog(ProviderA);
                snapshot.Channels[100].Name = "Writer " + index;
                return _store.SaveAsync(snapshot, CancellationToken.None);
            });

        await Task.WhenAll(writes);
        var loaded = await _store.LoadAsync(ProviderA, CancellationToken.None);

        loaded.Should().NotBeNull();
        loaded!.Channels.Should().ContainKey(100);
        loaded.Channels[100].Name.Should().StartWith("Writer ");
    }

    [Fact]
    public void ProviderKey_IsStableAcrossReorderingAndDoesNotContainCredentials()
    {
        const string username = "fake-provider-user";
        const string password = "fake-provider-password";
        var provider = new ProviderConfig
        {
            BaseUrl = "https://provider.example.test",
            Username = username,
            Password = password,
        };
        var reorderedEquivalent = new ProviderConfig
        {
            BaseUrl = provider.BaseUrl,
            Username = provider.Username,
            Password = "rotated-fake-password",
        };

        var key = LiveTvService.BuildLiveChannelCatalogProviderKey(provider);

        key.Should().Be(LiveTvService.BuildLiveChannelCatalogProviderKey(reorderedEquivalent));
        key.Should().NotContain(username).And.NotContain(password);
        key.Should().MatchRegex("^[0-9a-f]{64}$");

        var differentBaseUrl = new ProviderConfig
        {
            BaseUrl = "https://another-provider.example.test",
            Username = username,
            Password = password,
        };
        var differentUsername = new ProviderConfig
        {
            BaseUrl = provider.BaseUrl,
            Username = "another-fake-user",
            Password = password,
        };
        key.Should().NotBe(LiveTvService.BuildLiveChannelCatalogProviderKey(differentBaseUrl));
        key.Should().NotBe(LiveTvService.BuildLiveChannelCatalogProviderKey(differentUsername));
        var path = _store.GetPath(key);
        path.Should().NotContain(provider.BaseUrl).And.NotContain(username).And.NotContain(password);
    }

    [Fact]
    public void PluginServiceRegistrator_RegistersCatalogStoreAsSingleton()
    {
        var appPaths = new Mock<IServerApplicationPaths>();
        appPaths.Setup(paths => paths.DataPath).Returns(_root);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(appPaths.Object);
        new PluginServiceRegistrator().RegisterServices(services, new Mock<IServerApplicationHost>().Object);

        using var serviceProvider = services.BuildServiceProvider();
        var concrete = serviceProvider.GetRequiredService<LiveChannelCatalogStore>();

        serviceProvider.GetRequiredService<ILiveChannelCatalogStore>().Should().BeSameAs(concrete);
        serviceProvider.GetRequiredService<LiveChannelCatalogStore>().Should().BeSameAs(concrete);
    }

    private static LiveChannelCatalogSnapshot CreateCatalog(string providerKey)
    {
        var snapshot = LiveChannelCatalogSnapshot.FromListings(
            providerKey,
            new[]
            {
                new Category { CategoryId = 10, CategoryName = "Sports", ParentId = 2 },
                new Category { CategoryId = 20, CategoryName = "News", ParentId = 0 },
            },
            new[]
            {
                new LiveStreamInfo
                {
                    StreamId = 100,
                    Name = "Example One",
                    Num = 7,
                    StreamType = "live",
                    StreamIcon = "https://images.example.test/logo.png",
                    EpgChannelId = "example.one",
                    Added = "1716372000",
                    CategoryId = 10,
                    CategoryIds = [10, 20, 20],
                    CustomSid = "sid-123",
                    TvArchive = true,
                    TvArchiveDuration = 5,
                    DirectSource = "https://streams.example.test/live/100",
                    IsAdult = true,
                    StreamStats = new StreamStatsInfo { VideoCodec = "h264", AudioCodec = "aac" },
                },
            },
            "test-user",
            "test-password");
        snapshot.CreatedAt = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        return snapshot;
    }
}
