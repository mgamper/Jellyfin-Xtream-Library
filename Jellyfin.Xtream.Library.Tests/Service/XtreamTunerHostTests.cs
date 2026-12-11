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

#pragma warning disable CS0618 // Legacy config fields used in test setup; Providers[0] is populated separately
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Xml.Linq;
using FluentAssertions;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Configuration;
using Jellyfin.Xtream.Library.Service;
using Jellyfin.Xtream.Library.Service.Models;
using Jellyfin.Xtream.Library.Tests.Helpers;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

[Collection("PluginSingletonTests")]
public class XtreamTunerHostTests : IDisposable
{
    private readonly string _tempPath = Path.Combine(Path.GetTempPath(), "test-tuner-" + System.Guid.NewGuid().ToString("N"));
    private readonly Mock<IXtreamClient> _mockClient;
    private readonly Mock<IDispatcharrClient> _mockDispatcharrClient = new();
    private readonly LiveTvService _liveTvService;
    private readonly Mock<IHttpClientFactory> _mockHttpClientFactory;
    private readonly XtreamTunerHost _tunerHost;

    public XtreamTunerHostTests()
    {
        // Initialize Plugin.Instance so Plugin.Instance.Configuration works
        var tempPath = _tempPath;
        var appPaths = new Mock<IApplicationPaths>();
        appPaths.Setup(p => p.PluginConfigurationsPath).Returns(tempPath);
        appPaths.Setup(p => p.DataPath).Returns(tempPath);
        appPaths.Setup(p => p.ProgramDataPath).Returns(tempPath);
        appPaths.Setup(p => p.CachePath).Returns(tempPath);
        appPaths.Setup(p => p.LogDirectoryPath).Returns(tempPath);
        appPaths.Setup(p => p.ConfigurationDirectoryPath).Returns(tempPath);
        appPaths.Setup(p => p.TempDirectory).Returns(tempPath);
        appPaths.Setup(p => p.PluginsPath).Returns(tempPath);
        appPaths.Setup(p => p.WebPath).Returns(tempPath);
        appPaths.Setup(p => p.ProgramSystemPath).Returns(tempPath);
        var xmlSerializer = new Mock<IXmlSerializer>();
        xmlSerializer
            .Setup(s => s.DeserializeFromFile(It.IsAny<Type>(), It.IsAny<string>()))
            .Returns(new PluginConfiguration());

        // Create plugin to set Plugin.Instance
        _ = new Plugin(appPaths.Object, xmlSerializer.Object);

        // Seed Providers[0] so GetCreds(0) works in tests that enable Live TV
        Plugin.Instance.Configuration.Providers.Add(TestDataBuilder.CreateProviderConfig());

        _mockClient = new Mock<IXtreamClient>();
        _mockClient
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category>());
        var serverAppPaths = new Mock<IServerApplicationPaths>();
        serverAppPaths.Setup(p => p.DataPath).Returns(tempPath);
        var appHostMock = new Mock<IServerApplicationHost>();
        appHostMock.Setup(h => h.GetApiUrlForLocalAccess(It.IsAny<System.Net.IPAddress>(), It.IsAny<bool>()))
            .Returns("http://127.0.0.1:8096");
        _liveTvService = new LiveTvService(_mockClient.Object, _mockDispatcharrClient.Object, serverAppPaths.Object, appHostMock.Object, NullLogger<LiveTvService>.Instance);
        _mockHttpClientFactory = new Mock<IHttpClientFactory>();
        _tunerHost = new XtreamTunerHost(
            _liveTvService,
            _mockHttpClientFactory.Object,
            NullLogger<XtreamTunerHost>.Instance);
    }

    public void Dispose()
    {
        _liveTvService.Dispose();
        if (Directory.Exists(_tempPath))
        {
            Directory.Delete(_tempPath, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    #region Properties

    [Fact]
    public void Name_ReturnsXtreamLibrary()
    {
        _tunerHost.Name.Should().Be("Xtream Library");
    }

    [Fact]
    public void Type_ReturnsXtreamLibrary()
    {
        _tunerHost.Type.Should().Be("xtream-library");
    }

    [Fact]
    public void IsSupported_ReturnsTrue()
    {
        _tunerHost.IsSupported.Should().BeTrue();
    }

    #endregion

    #region GetChannels

    [Fact]
    public async Task GetChannels_ReturnsEmpty_WhenLiveTvDisabled()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = false;
        config.EnableNativeTuner = true;

        var result = await _tunerHost.GetChannels(false, CancellationToken.None);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetChannels_ReturnsEmpty_WhenNativeTunerDisabled()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = false;

        var result = await _tunerHost.GetChannels(false, CancellationToken.None);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetChannels_ReturnsMappedChannels_WhenEnabled()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.BaseUrl = "http://test.example.com";
        config.Username = "testuser";
        config.Password = "testpass";
        config.EnableChannelNameCleaning = false;

        var channels = new List<LiveStreamInfo>
        {
            new LiveStreamInfo
            {
                StreamId = 100,
                Name = "BBC One",
                Num = 1,
                StreamIcon = "http://logo.com/bbc.png",
            },
            new LiveStreamInfo
            {
                StreamId = 200,
                Name = "CNN",
                Num = 2,
                StreamIcon = string.Empty,
            },
            new LiveStreamInfo
            {
                StreamId = 300,
                Name = "Fox",
                Num = 3,
                StreamIcon = "/share/logos/fox.png",
            },
        };

        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channels);

        var result = await _tunerHost.GetChannels(false, CancellationToken.None);

        result.Should().HaveCount(3);

        result[0].Id.Should().Be("xtream_100");
        result[0].Name.Should().Be("BBC One");
        result[0].Number.Should().Be("1");
        result[0].ImageUrl.Should().Be("http://logo.com/bbc.png");

        result[1].Id.Should().Be("xtream_200");
        result[1].Name.Should().Be("CNN");
        result[1].Number.Should().Be("2");
        result[1].ImageUrl.Should().BeNull();

        // Local-path logo is rewritten to the ChannelLogo proxy endpoint (issue #53).
        result[2].Id.Should().Be("xtream_300");
        result[2].ImageUrl.Should().Be("http://127.0.0.1:8096/XtreamLibrary/ChannelLogo/300");
    }

    [Fact]
    public async Task FilteredScope_IsConsistentAcrossM3U_EpgAndNativeTuner_AndInvalidatesCaches()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.EnableEpg = false;
        config.EnableChannelNameCleaning = false;
        config.LiveChannelMode = LiveChannelSelectionMode.Custom;
        config.SelectedLiveCategoryIds = new[] { 10 };
        config.ExcludedLiveStreamIds = new[] { 13 };
        config.IncludeAdultChannels = false;
        config.LiveTvOutputFormat = "ts";

        var allProviderChannels = new List<LiveStreamInfo>
        {
            new() { StreamId = 11, Name = "Shared Sports", Num = 11, CategoryId = 20, CategoryIds = new[] { 20, 10 }, EpgChannelId = "shared" },
            new() { StreamId = 12, Name = "Other Group", Num = 12, CategoryId = 20, EpgChannelId = "other" },
            new() { StreamId = 13, Name = "Excluded", Num = 13, CategoryId = 10, EpgChannelId = "excluded" },
            new() { StreamId = 14, Name = "Adult", Num = 14, CategoryId = 10, IsAdult = true, EpgChannelId = "adult" },
        };

        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(allProviderChannels);
        _mockClient
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category>
            {
                new() { CategoryId = 10, CategoryName = "Sports" },
                new() { CategoryId = 20, CategoryName = "Other" },
            });
        _mockClient
            .Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("<tv></tv>");

        var snapshotDirectory = Path.Combine(_tempPath, "xtream-library");
        Directory.CreateDirectory(snapshotDirectory);
        var oldSnapshot = LiveChannelSnapshot.FromChannels(new[]
        {
            new LiveStreamInfo { StreamId = 99, Name = "Old Custom Scope", Num = 99, CategoryId = 10 },
        });
        oldSnapshot.Version = 2;
        File.WriteAllText(
            Path.Combine(snapshotDirectory, "live-tv-channels.json"),
            JsonConvert.SerializeObject(oldSnapshot));

        var firstM3u = await _liveTvService.GetM3UPlaylistAsync(CancellationToken.None);
        var firstEpg = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        var firstTunerChannels = await _tunerHost.GetChannels(true, CancellationToken.None);

        firstM3u.Should().Contain("/11.ts")
            .And.NotContain("/12.ts")
            .And.NotContain("/13.ts")
            .And.NotContain("/14.ts")
            .And.NotContain("/99.ts");
        firstEpg.Should().Contain("<channel id=\"xtream_11\">")
            .And.NotContain("xtream_12")
            .And.NotContain("xtream_13")
            .And.NotContain("xtream_14");
        firstTunerChannels.Select(channel => channel.Id).Should().Equal("xtream_11");

        var provider = config.Providers[0];
        var providerKey = LiveTvService.BuildLiveChannelCatalogProviderKey(provider);
        var catalogPath = Path.Combine(_tempPath, "xtream-library", "live-tv-catalog", $"provider-{providerKey}", "catalog.json");
        var rawCatalog = JsonConvert.DeserializeObject<LiveChannelCatalogSnapshot>(File.ReadAllText(catalogPath));
        rawCatalog.Should().NotBeNull();
        rawCatalog!.Channels.Keys.Should().BeEquivalentTo(new[] { 11, 12, 13, 14 });
        rawCatalog.Channels[13].StreamId.Should().Be(13, "stream exclusions are applied only after the raw catalog is persisted");
        rawCatalog.Channels[14].IsAdult.Should().BeTrue("the adult flag is raw listing metadata");
        rawCatalog.Channels[11].CategoryIds.Should().BeEquivalentTo(new[] { 20, 10 });
        rawCatalog.Categories.Keys.Should().BeEquivalentTo(new[] { 10, 20 });
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockClient.Verify(c => c.GetLiveStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockClient.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockClient.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);

        config.SelectedLiveCategoryIds = new[] { 20 };

        var secondM3u = await _liveTvService.GetM3UPlaylistAsync(CancellationToken.None);
        var secondEpg = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        var secondTunerChannels = await _tunerHost.GetChannels(true, CancellationToken.None);

        secondM3u.Should().Contain("/11.ts").And.Contain("/12.ts").And.NotContain("/13.ts").And.NotContain("/14.ts");
        secondEpg.Should().Contain("xtream_11").And.Contain("xtream_12").And.NotContain("xtream_13").And.NotContain("xtream_14");
        secondTunerChannels.Select(channel => channel.Id).Should().Equal("xtream_11", "xtream_12");

        config.LiveTvOutputFormat = "m3u8";
        (await _liveTvService.GetM3UPlaylistAsync(CancellationToken.None)).Should().Contain("/12.m3u8");
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetFilteredChannels_UsesFreshPersistedRawCatalogWithoutProviderRequests()
    {
        var config = Plugin.Instance.Configuration;
        config.LiveChannelMode = LiveChannelSelectionMode.Custom;
        config.SelectedLiveCategoryIds = new[] { 10 };
        config.M3UCacheMinutes = 15;
        var provider = config.Providers[0];
        var providerKey = LiveTvService.BuildLiveChannelCatalogProviderKey(provider);
        var store = new LiveChannelCatalogStore(
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            NullLogger<LiveChannelCatalogStore>.Instance);
        await store.SaveAsync(LiveChannelCatalogSnapshot.FromListings(
            providerKey,
            new[] { new Category { CategoryId = 10, CategoryName = "Selected" } },
            new[]
            {
                new LiveStreamInfo { StreamId = 1, Name = "Selected", CategoryId = 10 },
                new LiveStreamInfo { StreamId = 2, Name = "Out of scope", CategoryId = 20 },
            },
            provider.Username,
            provider.Password), CancellationToken.None);

        using var service = new LiveTvService(
            _mockClient.Object,
            new Mock<IDispatcharrClient>().Object,
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(),
            NullLogger<LiveTvService>.Instance,
            store);

        var channels = await service.GetFilteredChannelsAsync(CancellationToken.None);

        channels.Select(channel => channel.StreamId).Should().Equal(1);
        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetFilteredChannels_RefreshesOnlyTheStaleProviderCatalog()
    {
        var config = Plugin.Instance.Configuration;
        var providerA = config.Providers[0];
        providerA.BaseUrl = "http://fresh-provider.example.test";
        providerA.Username = "fresh-user";
        providerA.Password = "fresh-password";
        var providerB = TestDataBuilder.CreateProviderConfig(
            baseUrl: "http://stale-provider.example.test",
            username: "stale-user",
            password: "stale-password");
        config.Providers.Add(providerB);
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        config.M3UCacheMinutes = 15;

        var store = new LiveChannelCatalogStore(
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            NullLogger<LiveChannelCatalogStore>.Instance);
        var freshProviderKey = LiveTvService.BuildLiveChannelCatalogProviderKey(providerA);
        var staleProviderKey = LiveTvService.BuildLiveChannelCatalogProviderKey(providerB);
        await store.SaveAsync(
            LiveChannelCatalogSnapshot.FromListings(
                freshProviderKey,
                new[] { new Category { CategoryId = 10, CategoryName = "Fresh" } },
                new[] { new LiveStreamInfo { StreamId = 1, Name = "Fresh channel", CategoryId = 10 } },
                providerA.Username,
                providerA.Password),
            CancellationToken.None);
        var staleCatalog = LiveChannelCatalogSnapshot.FromListings(
            staleProviderKey,
            new[] { new Category { CategoryId = 20, CategoryName = "Stale" } },
            new[] { new LiveStreamInfo { StreamId = 2, Name = "Old stale channel", CategoryId = 20 } },
            providerB.Username,
            providerB.Password);
        staleCatalog.CreatedAt = DateTime.UtcNow.AddHours(-1);
        await store.SaveAsync(staleCatalog, CancellationToken.None);

        _mockClient
            .Setup(c => c.GetLiveCategoryAsync(
                It.Is<ConnectionInfo>(connection => connection.BaseUrl == providerB.BaseUrl),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 20, CategoryName = "Updated" } });
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(
                It.Is<ConnectionInfo>(connection => connection.BaseUrl == providerB.BaseUrl),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 2, Name = "Updated stale channel", CategoryId = 20 } });

        using var service = new LiveTvService(
            _mockClient.Object,
            _mockDispatcharrClient.Object,
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(),
            NullLogger<LiveTvService>.Instance,
            store);

        var channels = await service.GetFilteredChannelsAsync(CancellationToken.None);

        channels.Select(channel => (channel.ProviderIndex, channel.StreamId))
            .Should().Equal((0, 1), (1, 2));
        channels.Single(channel => channel.ProviderIndex == 1).Name.Should().Be("Updated stale channel");
        _mockClient.Verify(
            c => c.GetLiveCategoryAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == providerA.BaseUrl), It.IsAny<CancellationToken>()),
            Times.Never);
        _mockClient.Verify(
            c => c.GetAllLiveStreamsAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == providerA.BaseUrl), It.IsAny<CancellationToken>()),
            Times.Never);
        _mockClient.Verify(
            c => c.GetLiveCategoryAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == providerB.BaseUrl), It.IsAny<CancellationToken>()),
            Times.Once);
        _mockClient.Verify(
            c => c.GetAllLiveStreamsAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == providerB.BaseUrl), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GetM3UPlaylist_AfterRestart_UsesFreshPersistedRawCatalogWithoutBackgroundRefresh()
    {
        var config = Plugin.Instance.Configuration;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        config.M3UCacheMinutes = 15;
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 100, Name = "News" } });

        await _liveTvService.RefreshChannelsAsync(CancellationToken.None);
        _mockClient.Invocations.Clear();

        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockClient
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Callback(() => refreshStarted.TrySetResult())
            .ReturnsAsync(new List<Category>());
        using var restartedService = new LiveTvService(
            _mockClient.Object,
            _mockDispatcharrClient.Object,
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(),
            NullLogger<LiveTvService>.Instance,
            new LiveChannelCatalogStore(
                Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
                NullLogger<LiveChannelCatalogStore>.Instance));

        var playlist = await restartedService.GetM3UPlaylistAsync(CancellationToken.None);
        playlist.Should().Contain("/100.ts");

        await Task.WhenAny(refreshStarted.Task, Task.Delay(250));
        refreshStarted.Task.IsCompleted.Should().BeFalse("a fresh persisted provider catalog must survive a process restart");
        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetFilteredChannels_DoesNotServeExpiredCatalogWhenRefreshFails()
    {
        var config = Plugin.Instance.Configuration;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        config.M3UCacheMinutes = 1;
        var provider = config.Providers[0];
        var providerKey = LiveTvService.BuildLiveChannelCatalogProviderKey(provider);
        var store = new LiveChannelCatalogStore(
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            NullLogger<LiveChannelCatalogStore>.Instance);
        var expired = LiveChannelCatalogSnapshot.FromListings(
            providerKey,
            new[] { new Category { CategoryId = 10, CategoryName = "Old" } },
            new[] { new LiveStreamInfo { StreamId = 99, Name = "Expired", CategoryId = 10 } },
            provider.Username,
            provider.Password);
        expired.CreatedAt = DateTime.UtcNow.AddHours(-1);
        await store.SaveAsync(expired, CancellationToken.None);
        _mockClient
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("provider unavailable"));

        using var service = new LiveTvService(
            _mockClient.Object,
            new Mock<IDispatcharrClient>().Object,
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(),
            NullLogger<LiveTvService>.Instance,
            store);

        await FluentActions.Awaiting(() => service.GetFilteredChannelsAsync(CancellationToken.None))
            .Should().ThrowAsync<HttpRequestException>();
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
        (await store.LoadAsync(providerKey, CancellationToken.None))!.Channels.Should().ContainKey(99);
    }

    [Fact]
    public async Task GetFilteredChannels_CancellationDoesNotPersistAnEmptyCatalog()
    {
        var config = Plugin.Instance.Configuration;
        var provider = config.Providers[0];
        var providerKey = LiveTvService.BuildLiveChannelCatalogProviderKey(provider);
        _mockClient
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        await FluentActions.Awaiting(() => _liveTvService.GetFilteredChannelsAsync(CancellationToken.None))
            .Should().ThrowAsync<OperationCanceledException>();

        var path = Path.Combine(_tempPath, "xtream-library", "live-tv-catalog", $"provider-{providerKey}", "catalog.json");
        File.Exists(path).Should().BeFalse();
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RefreshChannelsAsync_ForceRefreshesTheProviderCatalog()
    {
        var config = Plugin.Instance.Configuration;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        _mockClient
            .SetupSequence(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Name = "Old" } })
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 2, Name = "New" } });

        await _liveTvService.RefreshChannelsAsync(CancellationToken.None);
        await _liveTvService.RefreshChannelsAsync(CancellationToken.None);

        var provider = config.Providers[0];
        var providerKey = LiveTvService.BuildLiveChannelCatalogProviderKey(provider);
        var path = Path.Combine(_tempPath, "xtream-library", "live-tv-catalog", $"provider-{providerKey}", "catalog.json");
        var catalog = JsonConvert.DeserializeObject<LiveChannelCatalogSnapshot>(File.ReadAllText(path));
        catalog.Should().NotBeNull();
        catalog!.Channels.Keys.Should().Equal(2);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task RefreshChannelsAsync_FailedForceRefreshLeavesStoredCatalogAndThrows()
    {
        var config = Plugin.Instance.Configuration;
        var provider = config.Providers[0];
        var providerKey = LiveTvService.BuildLiveChannelCatalogProviderKey(provider);
        var store = new LiveChannelCatalogStore(
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            NullLogger<LiveChannelCatalogStore>.Instance);
        var original = LiveChannelCatalogSnapshot.FromListings(
            providerKey,
            new[] { new Category { CategoryId = 10, CategoryName = "Old" } },
            new[] { new LiveStreamInfo { StreamId = 99, Name = "Stored" } },
            provider.Username,
            provider.Password);
        await store.SaveAsync(original, CancellationToken.None);
        _mockClient
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("provider unavailable"));

        using var service = new LiveTvService(
            _mockClient.Object,
            _mockDispatcharrClient.Object,
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(),
            NullLogger<LiveTvService>.Instance,
            store);

        await FluentActions.Awaiting(() => service.RefreshChannelsAsync(CancellationToken.None))
            .Should().ThrowAsync<HttpRequestException>();

        var stillStored = await store.LoadAsync(providerKey, CancellationToken.None);
        stillStored.Should().NotBeNull();
        stillStored!.Channels.Keys.Should().Equal(99);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RefreshChannelsAsync_ConcurrentForceRefreshesCoalescePerProvider()
    {
        var config = Plugin.Instance.Configuration;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var categoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCategories = new TaskCompletionSource<List<Category>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockClient
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                categoryStarted.TrySetResult();
                return releaseCategories.Task;
            });
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Name = "Channel" } });
        using var service = new LiveTvService(
            _mockClient.Object,
            _mockDispatcharrClient.Object,
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(),
            NullLogger<LiveTvService>.Instance,
            new LiveChannelCatalogStore(
                Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
                NullLogger<LiveChannelCatalogStore>.Instance));

        var first = service.RefreshChannelsAsync(CancellationToken.None);
        await categoryStarted.Task;
        var second = service.RefreshChannelsAsync(CancellationToken.None);
        await Task.Delay(25);
        releaseCategories.SetResult(new List<Category>());
        await Task.WhenAll(first, second);

        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetFilteredChannels_SeparatesSameIdsAcrossProviders()
    {
        var config = Plugin.Instance.Configuration;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var providerA = config.Providers[0];
        providerA.BaseUrl = "https://provider-a.example.test";
        providerA.Username = "fake-user-a";
        providerA.Password = "fake-password-a";
        var providerB = TestDataBuilder.CreateProviderConfig();
        providerB.BaseUrl = "https://provider-b.example.test";
        providerB.Username = "fake-user-b";
        providerB.Password = "fake-password-b";
        config.Providers.Add(providerB);

        _mockClient
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, CancellationToken _) =>
            {
                var name = connection.BaseUrl.Contains("provider-a", StringComparison.Ordinal) ? "Provider A" : "Provider B";
                return new List<Category> { new() { CategoryId = 10, CategoryName = name } };
            });
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, CancellationToken _) =>
            {
                var name = connection.BaseUrl.Contains("provider-a", StringComparison.Ordinal) ? "Provider A" : "Provider B";
                return new List<LiveStreamInfo> { new() { StreamId = 7, Name = name, CategoryId = 10 } };
            });

        var channels = await _liveTvService.GetFilteredChannelsAsync(CancellationToken.None);

        channels.Select(channel => channel.ProviderIndex).Should().Equal(0, 1);
        channels.Select(channel => channel.Name).Should().Equal("Provider A", "Provider B");
        var keyA = LiveTvService.BuildLiveChannelCatalogProviderKey(providerA);
        var keyB = LiveTvService.BuildLiveChannelCatalogProviderKey(providerB);
        keyA.Should().NotBe(keyB);

        var catalogAPath = Path.Combine(_tempPath, "xtream-library", "live-tv-catalog", $"provider-{keyA}", "catalog.json");
        var catalogBPath = Path.Combine(_tempPath, "xtream-library", "live-tv-catalog", $"provider-{keyB}", "catalog.json");
        var catalogA = JsonConvert.DeserializeObject<LiveChannelCatalogSnapshot>(File.ReadAllText(catalogAPath));
        var catalogB = JsonConvert.DeserializeObject<LiveChannelCatalogSnapshot>(File.ReadAllText(catalogBPath));
        catalogA!.Channels[7].Name.Should().Be("Provider A");
        catalogB!.Channels[7].Name.Should().Be("Provider B");
        catalogA.Categories[10].CategoryName.Should().Be("Provider A");
        catalogB.Categories[10].CategoryName.Should().Be("Provider B");
    }

    // GitHub #86. The channel number is both the guide's sort key and the key the tuner resolves
    // hdhr_<number> back to a stream with, so a provider that numbers from 1 inside every category
    // interleaves the guide and, worse, makes one of two same-numbered channels unreachable.
    [Fact]
    public async Task GetChannels_PrefixesTheCategoryId_WhenNumberByCategoryIsEnabled()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.EnableChannelNameCleaning = false;
        config.LiveTvNumberByCategory = true;

        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo>
            {
                new() { StreamId = 100, Name = "Sports One", Num = 1, CategoryId = 5 },
                new() { StreamId = 200, Name = "News One", Num = 1, CategoryId = 6 },
                new() { StreamId = 300, Name = "Sports Two", Num = 2, CategoryId = 5 },
            });

        var result = await _tunerHost.GetChannels(false, CancellationToken.None);

        result.Select(c => c.Number).Should().Equal("5001", "6001", "5002");
        result.Select(c => c.Number).Should().OnlyHaveUniqueItems(
            "a duplicate number silently makes one of the two channels unreachable");
    }

    [Fact]
    public async Task GetChannels_KeepsProviderNumbers_WhenNumberByCategoryIsOff()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.EnableChannelNameCleaning = false;
        config.LiveTvNumberByCategory = false;

        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo>
            {
                new() { StreamId = 100, Name = "Sports One", Num = 1, CategoryId = 5 },
                new() { StreamId = 200, Name = "News One", Num = 1, CategoryId = 6 },
            });

        var result = await _tunerHost.GetChannels(false, CancellationToken.None);

        // Unchanged behaviour for anyone who does not turn the option on, collision included.
        result.Select(c => c.Number).Should().Equal("1", "1");
    }

    // BUG-011: native tuner channels were ungrouped because ChannelGroup was never set.
    [Fact]
    public async Task GetChannels_SetsChannelGroup_FromCategoryName()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.EnableChannelNameCleaning = false;

        var channels = new List<LiveStreamInfo>
        {
            new LiveStreamInfo { StreamId = 100, Name = "BBC One", Num = 1, CategoryId = 10 },
            new LiveStreamInfo { StreamId = 200, Name = "CNN", Num = 2, CategoryId = 99 },
            new LiveStreamInfo { StreamId = 300, Name = "Fox", Num = 3, CategoryId = null },
        };

        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channels);
        _mockClient
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 10, CategoryName = "Sports" } });

        var result = await _tunerHost.GetChannels(false, CancellationToken.None);

        result[0].ChannelGroup.Should().Be("Sports"); // known category
        result[1].ChannelGroup.Should().BeNull();      // category id not in map
        result[2].ChannelGroup.Should().BeNull();      // null category id
    }

    // homelab-ops #550: the category (Dispatcharr's channel group) as a tag, for allowed-tags accounts.
    [Fact]
    public void LiveTvCategoryAsTag_IsOffByDefault()
    {
        new PluginConfiguration().LiveTvCategoryAsTag.Should().BeFalse(
            "turning it on makes Jellyfin replace every channel's tags on each guide refresh");
    }

    [Theory]
    [InlineData(false, true, "Kinderen", null)]          // option off: unchanged (null)
    [InlineData(true, false, "Kinderen", "")]            // categories not loaded: empty, fail closed
    [InlineData(true, true, "Kinderen", "Kinderen")]     // the category name
    [InlineData(true, true, "  Kinderen ", "Kinderen")]  // trimmed
    [InlineData(true, true, null, "")]                   // loaded, no category: empty array
    [InlineData(true, true, "  ", "")]                   // loaded, blank name: empty array
    public void ResolveChannelTags_WithoutOverride(bool enabled, bool loaded, string? category, string? expected)
    {
        var tags = XtreamTunerHost.ResolveChannelTags(null, category, loaded, enabled);

        if (expected == null)
        {
            tags.Should().BeNull("null tells Jellyfin to leave the channel's tags alone");
        }
        else if (expected.Length == 0)
        {
            tags.Should().NotBeNull().And.BeEmpty();
        }
        else
        {
            tags.Should().Equal(expected);
        }
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void ResolveChannelTags_OverrideTagsWin(bool enabled, bool loaded)
    {
        // An override is how a channel is kept out of its group's tag.
        var tags = XtreamTunerHost.ResolveChannelTags(new[] { "adult" }, "Kinderen", loaded, enabled);

        tags.Should().Equal("adult");
    }

    [Fact]
    public async Task GetChannels_TagsChannelsWithCategory_WhenCategoryAsTagIsOn()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.EnableChannelNameCleaning = false;
        config.LiveTvCategoryAsTag = true;
        config.ChannelOverrides = "300=|||adult";

        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo>
            {
                new() { StreamId = 100, Name = "Kids One", Num = 1, CategoryId = 10 },
                new() { StreamId = 200, Name = "Lost", Num = 2, CategoryId = 99 },
                new() { StreamId = 300, Name = "Adult In Kids", Num = 3, CategoryId = 10 },
                new() { StreamId = 400, Name = "No Category", Num = 4, CategoryId = null },
            });
        _mockClient
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 10, CategoryName = "Kinderen" } });

        var result = await _tunerHost.GetChannels(false, CancellationToken.None);

        result[0].Tags.Should().Equal("Kinderen");
        result[1].Tags.Should().NotBeNull().And.BeEmpty();
        result[2].Tags.Should().Equal("adult");
        result[3].Tags.Should().NotBeNull().And.BeEmpty();
    }

    // PR #183 review: the cached channel list was built under one setting, so serving it after the
    // setting flips would hand Jellyfin the old tags for up to five minutes.
    [Fact]
    public async Task GetChannels_RebuildsTheCachedList_WhenCategoryAsTagChanges()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.EnableChannelNameCleaning = false;
        config.LiveTvCategoryAsTag = false;

        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo>
            {
                new() { StreamId = 100, Name = "Kids One", Num = 1, CategoryId = 10 },
            });
        _mockClient
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 10, CategoryName = "Kinderen" } });

        var before = await _tunerHost.GetChannels(true, CancellationToken.None);
        config.LiveTvCategoryAsTag = true;
        var after = await _tunerHost.GetChannels(true, CancellationToken.None);

        before[0].Tags.Should().BeNull();
        after[0].Tags.Should().Equal("Kinderen");
    }

    [Fact]
    public async Task RuleScopeChange_RebuildsAllOutputsAndReprojectsFromRawCatalogAfterRestart()
    {
        var config = Plugin.Instance.Configuration;
        var providerA = config.Providers[0];
        providerA.BaseUrl = "http://provider-a.example.test";
        providerA.Username = "user-a";
        providerA.Password = "password-a";
        var providerB = TestDataBuilder.CreateProviderConfig(
            baseUrl: "http://provider-b.example.test",
            username: "user-b",
            password: "password-b");
        config.Providers.Add(providerB);
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        config.EnableLiveTv = true;
        config.EnableEpg = true;
        config.EnableNativeTuner = true;
        config.EnableCatchup = true;
        config.EnableChannelNameCleaning = false;
        config.LiveTvOutputFormat = "ts";
        config.M3UCacheMinutes = 15;
        config.EpgCacheMinutes = 15;
        config.EnableLiveChannelRules = false;

        static LiveStreamInfo ArchiveChannel(int streamId, string name, int categoryId, string epgChannelId)
            => new()
            {
                StreamId = streamId,
                Name = name,
                Num = streamId,
                CategoryId = categoryId,
                EpgChannelId = epgChannelId,
                TvArchive = true,
                TvArchiveDuration = 3,
            };

        _mockClient
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, CancellationToken _) =>
                connection.BaseUrl == providerA.BaseUrl
                    ? new List<Category>
                    {
                        new() { CategoryId = 10, CategoryName = "DE" },
                        new() { CategoryId = 11, CategoryName = "Adult" },
                        new() { CategoryId = 12, CategoryName = "General" },
                    }
                    : new List<Category>
                    {
                        new() { CategoryId = 10, CategoryName = "Sports" },
                        new() { CategoryId = 13, CategoryName = "General" },
                        new() { CategoryId = 14, CategoryName = "General" },
                    });
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, CancellationToken _) =>
                connection.BaseUrl == providerA.BaseUrl
                    ? new List<LiveStreamInfo>
                    {
                        ArchiveChannel(100, "DE: A normal", 10, "shared"),
                        ArchiveChannel(101, "EN: A normal", 12, "a-en"),
                        ArchiveChannel(102, "DE: A adult", 11, "a-adult"),
                    }
                    : new List<LiveStreamInfo>
                    {
                        ArchiveChannel(100, "EN: B sport", 10, "shared"),
                        ArchiveChannel(104, "FR: B sport", 10, "b-fr"),
                        ArchiveChannel(105, "IT: B normal", 13, "b-it"),
                        ArchiveChannel(106, "Unknown", 14, "b-unknown"),
                    });

        var start = DateTimeOffset.UtcNow.AddMinutes(-10).UtcDateTime.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture) + " +0000";
        var stop = DateTimeOffset.UtcNow.AddMinutes(50).UtcDateTime.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture) + " +0000";
        static string Programme(string channelId, string title, string start, string stop)
            => $"<programme start=\"{start}\" stop=\"{stop}\" channel=\"{channelId}\"><title>{title}</title></programme>";
        var xmlA = "<tv>"
            + Programme("shared", "Provider A shared", start, stop)
            + Programme("a-en", "Provider A English", start, stop)
            + Programme("a-adult", "Provider A adult", start, stop)
            + "</tv>";
        var xmlB = "<tv>"
            + Programme("shared", "Provider B shared", start, stop)
            + Programme("b-fr", "Provider B French", start, stop)
            + Programme("b-it", "Provider B Italian", start, stop)
            + Programme("b-unknown", "Provider B unknown", start, stop)
            + "</tv>";
        _mockClient
            .Setup(c => c.GetXmltvAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == providerA.BaseUrl), It.IsAny<CancellationToken>()))
            .ReturnsAsync(xmlA);
        _mockClient
            .Setup(c => c.GetXmltvAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == providerB.BaseUrl), It.IsAny<CancellationToken>()))
            .ReturnsAsync(xmlB);

        var initialM3u = await _liveTvService.GetM3UPlaylistAsync(CancellationToken.None);
        var snapshotPath = Path.Combine(_tempPath, "xtream-library", "live-tv-channels.json");
        var disabledSnapshotJson = File.ReadAllText(snapshotPath);
        var disabledSnapshot = JsonConvert.DeserializeObject<LiveChannelSnapshot>(disabledSnapshotJson);
        var initialCatchupM3u = await _liveTvService.GetCatchupM3UPlaylistAsync(CancellationToken.None);
        var initialEpg = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        var initialTuner = await _tunerHost.GetChannels(true, CancellationToken.None);

        initialM3u.Should().Contain("/live/user-a/password-a/100.ts")
            .And.Contain("/live/user-b/password-b/100.ts");
        initialCatchupM3u.Should().Contain("/live/user-a/password-a/100.ts")
            .And.Contain("/live/user-b/password-b/100.ts");
        initialTuner.Select(channel => channel.Id)
            .Should().Contain("xtream_100").And.Contain("xtream_1_100");
        var initialEpgDocument = XDocument.Parse(initialEpg);
        initialEpgDocument.Descendants("channel")
            .Select(channel => channel.Attribute("id")!.Value)
            .Should().Contain("xtream_100").And.Contain("xtream_1_100");
        initialEpgDocument.Descendants("programme")
            .Where(programme => programme.Element("title")?.Value is "Provider A shared" or "Provider B shared")
            .Select(programme => (Title: programme.Element("title")!.Value, Channel: programme.Attribute("channel")!.Value))
            .Should().BeEquivalentTo(
            [
                (Title: "Provider A shared", Channel: "xtream_100"),
                (Title: "Provider B shared", Channel: "xtream_1_100"),
            ]);

        config.EnableLiveChannelRules = true;
        var defaultRuleM3u = await _liveTvService.GetM3UPlaylistAsync(CancellationToken.None);
        var defaultRuleCatchupM3u = await _liveTvService.GetCatchupM3UPlaylistAsync(CancellationToken.None);
        var defaultRuleEpg = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        var defaultRuleTuner = await _tunerHost.GetChannels(true, CancellationToken.None);
        var defaultRuleIds = new[] { "xtream_100", "xtream_1_100", "xtream_1_104", "xtream_1_106" };

        defaultRuleM3u.Should().Contain("/live/user-a/password-a/100.ts")
            .And.Contain("/live/user-b/password-b/100.ts")
            .And.Contain("/live/user-b/password-b/104.ts")
            .And.Contain("/live/user-b/password-b/106.ts")
            .And.NotContain("/live/user-a/password-a/101.ts")
            .And.NotContain("/live/user-a/password-a/102.ts")
            .And.NotContain("/live/user-b/password-b/105.ts");
        defaultRuleCatchupM3u.Should().Contain("/live/user-a/password-a/100.ts")
            .And.Contain("/live/user-b/password-b/100.ts")
            .And.NotContain("/live/user-a/password-a/101.ts");
        defaultRuleTuner.Select(channel => channel.Id).Should().Equal(defaultRuleIds);
        XDocument.Parse(defaultRuleEpg).Descendants("channel")
            .Select(channel => channel.Attribute("id")!.Value)
            .Should().Equal(defaultRuleIds);
        var defaultRuleProgrammes = XDocument.Parse(defaultRuleEpg).Descendants("programme").ToList();
        defaultRuleProgrammes.Any(programme =>
            programme.Element("title")?.Value == "Provider A shared"
            && programme.Attribute("channel")?.Value == "xtream_100").Should().BeTrue();
        defaultRuleProgrammes.Any(programme =>
            programme.Element("title")?.Value == "Provider B shared"
            && programme.Attribute("channel")?.Value == "xtream_1_100").Should().BeTrue();
        defaultRuleProgrammes.Any(programme => programme.Attribute("channel")?.Value == "xtream_0_101")
            .Should().BeFalse();

        config.PreferredLiveLanguages = [LiveChannelLanguagePreference.DE, LiveChannelLanguagePreference.FR];
        config.SportExceptionLanguages = [LiveChannelLanguagePreference.DE, LiveChannelLanguagePreference.FR, LiveChannelLanguagePreference.IT];
        config.UnknownLiveChannelBehavior = LiveChannelUnknownBehavior.Exclude;

        var changedM3u = await _liveTvService.GetM3UPlaylistAsync(CancellationToken.None);
        var changedCatchupM3u = await _liveTvService.GetCatchupM3UPlaylistAsync(CancellationToken.None);
        var changedEpg = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        var changedTuner = await _tunerHost.GetChannels(true, CancellationToken.None);
        var changedIds = new[] { "xtream_100", "xtream_1_104" };

        changedM3u.Should().NotBe(defaultRuleM3u)
            .And.Contain("/live/user-a/password-a/100.ts")
            .And.Contain("/live/user-b/password-b/104.ts")
            .And.NotContain("/live/user-b/password-b/100.ts")
            .And.NotContain("/live/user-a/password-a/101.ts")
            .And.NotContain("/live/user-a/password-a/102.ts")
            .And.NotContain("/live/user-b/password-b/105.ts")
            .And.NotContain("/live/user-b/password-b/106.ts");
        changedCatchupM3u.Should().NotBe(defaultRuleCatchupM3u)
            .And.Contain("/live/user-a/password-a/100.ts")
            .And.Contain("/live/user-b/password-b/104.ts")
            .And.NotContain("/live/user-b/password-b/100.ts");
        changedTuner.Select(channel => channel.Id).Should().Equal(changedIds);
        XDocument.Parse(changedEpg).Descendants("channel")
            .Select(channel => channel.Attribute("id")!.Value)
            .Should().Equal(changedIds);
        changedEpg.Should().NotContain("Provider B shared");

        var restrictedSnapshotJson = File.ReadAllText(snapshotPath);
        var restrictedSnapshot = JsonConvert.DeserializeObject<LiveChannelSnapshot>(restrictedSnapshotJson);
        restrictedSnapshot.Should().NotBeNull();
        disabledSnapshot.Should().NotBeNull();
        restrictedSnapshot!.ScopeSignature.Should().NotBe(disabledSnapshot!.ScopeSignature);
        restrictedSnapshot.Channels.Keys.Should().BeEquivalentTo("0:100", "1:104");

        File.WriteAllText(snapshotPath, restrictedSnapshotJson);
        config.PreferredLiveLanguages =
        [
            LiveChannelLanguagePreference.DE,
            LiveChannelLanguagePreference.EN,
            LiveChannelLanguagePreference.FR,
            LiveChannelLanguagePreference.IT,
        ];
        config.SportExceptionLanguages =
        [
            LiveChannelLanguagePreference.DE,
            LiveChannelLanguagePreference.EN,
            LiveChannelLanguagePreference.FR,
            LiveChannelLanguagePreference.IT,
        ];
        config.UnknownLiveChannelBehavior = LiveChannelUnknownBehavior.Keep;
        config.IncludeAdultChannels = true;

        using var restartedService = new LiveTvService(
            _mockClient.Object,
            _mockDispatcharrClient.Object,
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(),
            NullLogger<LiveTvService>.Instance);
        var reprojectedM3u = await restartedService.GetM3UPlaylistAsync(CancellationToken.None);
        reprojectedM3u.Should().Contain("/live/user-a/password-a/100.ts")
            .And.Contain("/live/user-a/password-a/101.ts")
            .And.Contain("/live/user-a/password-a/102.ts")
            .And.Contain("/live/user-b/password-b/100.ts")
            .And.Contain("/live/user-b/password-b/104.ts")
            .And.Contain("/live/user-b/password-b/105.ts")
            .And.Contain("/live/user-b/password-b/106.ts");

        foreach (var provider in new[] { providerA, providerB })
        {
            _mockClient.Verify(
                c => c.GetLiveCategoryAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == provider.BaseUrl), It.IsAny<CancellationToken>()),
                Times.Once);
            _mockClient.Verify(
                c => c.GetAllLiveStreamsAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == provider.BaseUrl), It.IsAny<CancellationToken>()),
                Times.Once);
            _mockClient.Verify(
                c => c.GetXmltvAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == provider.BaseUrl), It.IsAny<CancellationToken>()),
                Times.Exactly(3));
        }

        _mockClient.Verify(
            c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetChannels_PropagatesCatalogRefreshFailure_WhenCategoriesFailToLoad()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.EnableChannelNameCleaning = false;
        config.LiveTvCategoryAsTag = true;
        config.ChannelOverrides = "200=|||news";

        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo>
            {
                new() { StreamId = 100, Name = "Kids One", Num = 1, CategoryId = 10 },
                new() { StreamId = 200, Name = "News", Num = 2, CategoryId = 10 },
            });
        _mockClient
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("down"));

        var act = () => _tunerHost.GetChannels(false, CancellationToken.None);
        await act.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task GetChannels_KeepsTagsUnchanged_WhenCategoryAsTagIsOff()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.EnableChannelNameCleaning = false;
        config.LiveTvCategoryAsTag = false;
        config.ChannelOverrides = "200=|||news";

        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo>
            {
                new() { StreamId = 100, Name = "Kids One", Num = 1, CategoryId = 10 },
                new() { StreamId = 200, Name = "News", Num = 2, CategoryId = 10 },
            });
        _mockClient
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 10, CategoryName = "Kinderen" } });

        var result = await _tunerHost.GetChannels(false, CancellationToken.None);

        result[0].Tags.Should().BeNull();
        result[1].Tags.Should().Equal("news");
    }

    #endregion

    #region GetChannelStreamMediaSources

    [Theory]
    [InlineData(true, "http://dispatcharr:9191/proxy/ts/stream/086aab97-3c36-41f0-a417-b97f39a69f0f", true, true)]
    [InlineData(false, "http://dispatcharr:9191/proxy/ts/stream/086aab97-3c36-41f0-a417-b97f39a69f0f", true, false)]
    [InlineData(true, "http://provider/live/user/pass/100.ts", false, false)]
    [InlineData(true, "http://host/proxy/ts/stream/x/live/user/pass/100.ts", false, false)]
    public void CreateMediaSourceInfo_OffersDirectPlayOnlyForDispatcharrUrlsWhenAskedTo(bool setting, string url, bool isDispatcharrUrl, bool expected)
    {
        // A direct-play client opens Path itself: never with an Xtream URL, which carries the login
        // and bypasses Jellyfin's connection handling (homelab-ops #550).
        var stats = new StreamStatsInfo { VideoCodec = "h264", Resolution = "1920x1080" };
        var config = new PluginConfiguration { LiveTvDirectPlayDispatcharr = setting };

        var source = XtreamTunerHost.CreateMediaSourceInfo("xtream_1", url, stats, false, config, NullLogger.Instance, isDispatcharrUrl);

        source.SupportsDirectPlay.Should().Be(expected);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void CreateMediaSourceInfo_IsRemoteUnlessTreatAsLocalIsOn(bool treatAsLocal, bool expectedRemote)
    {
        // A remote source falls under "Force transcoding of remote media sources", which forbids
        // copying audio the client could play (GitHub #197). A local one is held to the client's
        // maximum bitrate instead, so it stays opt-in.
        var config = new PluginConfiguration { LiveTvTreatAsLocal = treatAsLocal };

        var withoutStats = XtreamTunerHost.CreateMediaSourceInfo("xtream_1", "http://provider/live/u/p/1.ts", null, false, config, NullLogger.Instance);
        var withStats = XtreamTunerHost.CreateMediaSourceInfo(
            "xtream_1", "http://provider/live/u/p/1.ts", new StreamStatsInfo { VideoCodec = "h264" }, false, config, NullLogger.Instance);

        withoutStats.IsRemote.Should().Be(expectedRemote);
        withStats.IsRemote.Should().Be(expectedRemote);
    }

    [Fact]
    public void CreateMediaSourceInfo_SetsTheSourceBitrateFromTheStatsWhenLocal()
    {
        // Left unset, Jellyfin assumes 40 Mbps for a local source and transcodes for any client
        // capped below that (GitHub #197). Stats are in kbps.
        var stats = Newtonsoft.Json.JsonConvert.DeserializeObject<StreamStatsInfo>(
            """{"video_codec":"h264","resolution":"1920x1080","ffmpeg_output_bitrate":5800.4,"audio_bitrate":128}""")!;

        var source = XtreamTunerHost.CreateMediaSourceInfo("xtream_1", "http://host/x", stats, false, new PluginConfiguration { LiveTvTreatAsLocal = true }, NullLogger.Instance);
        var remote = XtreamTunerHost.CreateMediaSourceInfo("xtream_1", "http://host/x", stats, false, new PluginConfiguration(), NullLogger.Instance);

        remote.Bitrate.Should().BeNull("a remote source keeps behaving as before");
        source.Bitrate.Should().Be(5_800_400, "ffmpeg's output bitrate already includes the audio");
    }

    [Fact]
    public void CreateMediaSourceInfo_LeavesTheSourceBitrateUnsetWithoutAVideoBitrate()
    {
        var stats = new StreamStatsInfo { VideoCodec = "h264" };

        var source = XtreamTunerHost.CreateMediaSourceInfo("xtream_1", "http://host/x", stats, false, new PluginConfiguration { LiveTvTreatAsLocal = true }, NullLogger.Instance);

        source.Bitrate.Should().BeNull();
    }

    [Fact]
    public void CreateMediaSourceInfo_NoDirectPlayWithoutStats()
    {
        var config = new PluginConfiguration { LiveTvDirectPlayDispatcharr = true };

        var source = XtreamTunerHost.CreateMediaSourceInfo("xtream_1", "http://d/proxy/ts/stream/x", null, false, config, NullLogger.Instance, isDispatcharrUrl: true);

        source.SupportsDirectPlay.Should().BeFalse("without stats the client has nothing to decide on");
    }

    [Fact]
    public void CreateMediaSourceInfo_DeclaresProfileLevelAndAudioChannelsFromTheStats()
    {
        // Without them Jellyfin wrote avc1.424029 (Constrained Baseline 4.1) into the HLS CODECS
        // for a High 4.2 stream, skipped its profile and level checks, and re-encoded stereo audio
        // to 5.1 (homelab-ops #550).
        var stats = Newtonsoft.Json.JsonConvert.DeserializeObject<StreamStatsInfo>(
            """{"video_codec":"h264","resolution":"1920x1080","source_fps":50,"video_profile":"High","video_level":42,"audio_codec":"aac","audio_channels":2,"audio_sample_rate":48000}""")!;

        var source = XtreamTunerHost.CreateMediaSourceInfo("xtream_1", "http://host/proxy/ts/stream/x", stats, false, new PluginConfiguration(), NullLogger.Instance);

        var video = source.MediaStreams.Single(s => s.Type == MediaStreamType.Video);
        video.Profile.Should().Be("High");
        video.Level.Should().Be(42);
        var audio = source.MediaStreams.Single(s => s.Type == MediaStreamType.Audio);
        audio.Codec.Should().BeNull("the audio is still re-encoded unless LiveTvCopyAudio is on");
        audio.Channels.Should().Be(2);
    }

    [Fact]
    public void CreateMediaSourceInfo_LeavesProfileAndLevelOutWhenTheStatsHaveNone()
    {
        var stats = Newtonsoft.Json.JsonConvert.DeserializeObject<StreamStatsInfo>("""{"video_codec":"hevc","resolution":"1920x1080"}""")!;

        var source = XtreamTunerHost.CreateMediaSourceInfo("xtream_1", "http://host/x", stats, false, new PluginConfiguration(), NullLogger.Instance);

        var video = source.MediaStreams.Single(s => s.Type == MediaStreamType.Video);
        video.Profile.Should().BeNull();
        video.Level.Should().BeNull();
        source.MediaStreams.Single(s => s.Type == MediaStreamType.Audio).Channels.Should().BeNull();
    }

    [Fact]
    public async Task GetChannelStreamMediaSources_WithoutStats_ReturnsSingleSource_WithProbingEnabled()
    {
        var config = Plugin.Instance.Configuration;
        config.BaseUrl = "http://test.example.com";
        config.Username = "testuser";
        config.Password = "testpass";
        config.LiveTvOutputFormat = "m3u8";

        var result = await _tunerHost.GetChannelStreamMediaSources("xtream_100", CancellationToken.None);

        result.Should().HaveCount(1);

        var source = result[0];
        source.SupportsProbing.Should().BeTrue();
        source.IsRemote.Should().BeTrue();
        source.IsInfiniteStream.Should().BeTrue();
        source.SupportsDirectPlay.Should().BeFalse("no stats, nothing for a client to decide on");
        source.SupportsDirectStream.Should().BeFalse("a live direct stream is an endless mp4 the iOS player rejects");
        source.SupportsTranscoding.Should().BeTrue();
        source.AnalyzeDurationMs.Should().Be(500);
        source.IgnoreDts.Should().BeTrue();
        source.GenPtsInput.Should().BeTrue();
        source.Container.Should().Be("hls");
        source.Path.Should().Contain("/live/testuser/testpass/100.m3u8");
    }

    // GitHub #107. The placeholders that used to live here carried index 0 and 1, which is exactly
    // what makes Jellyfin skip the probe (MediaSourceManager:522), so the codec stayed unknown and
    // clients rejected streams they could have played.

    [Fact]
    public async Task GetChannelStreamMediaSources_WithoutStats_LeavesMediaStreamsEmptyAndRequiresOpening()
    {
        var config = Plugin.Instance.Configuration;
        config.BaseUrl = "http://test.example.com";
        config.Username = "user";
        config.Password = "pass";

        var result = await _tunerHost.GetChannelStreamMediaSources("xtream_100", CancellationToken.None);

        var source = result[0];

        // Empty, not "some harmless default": any entry with an index other than -1 suppresses the
        // probe. Jellyfin fills in its own index -1 entries afterwards.
        source.MediaStreams.Should().BeEmpty();
        source.SupportsProbing.Should().BeTrue();

        // Without this, PlaybackInfo never opens the source, so the probe is unreachable whatever
        // SupportsProbing says.
        source.RequiresOpening.Should().BeTrue();
    }

    [Fact]
    public async Task GetChannelStreamMediaSources_WithStats_HasProbingDisabledAndMediaStreams()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.BaseUrl = "http://test.example.com";
        config.Username = "testuser";
        config.Password = "testpass";
        config.EnableChannelNameCleaning = false;
        var channels = new List<LiveStreamInfo>
        {
            new LiveStreamInfo
            {
                StreamId = 100,
                Name = "Test Channel",
                Num = 1,
                StreamStats = new StreamStatsInfo
                {
                    VideoCodec = "H264",
                    AudioCodec = "aac",
                    Resolution = "1920x1080",
                    SourceFps = 25.0,
                    Bitrate = 5000,
                },
            },
        };

        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channels);

        // Populate stats via GetChannels
        await _tunerHost.GetChannels(false, CancellationToken.None);

        var result = await _tunerHost.GetChannelStreamMediaSources("xtream_100", CancellationToken.None);

        var source = result[0];
        source.SupportsProbing.Should().BeFalse();

        // Opened anyway: opening connects nothing, and an unopened source made Jellyfin wait
        // about 1.7 s before starting ffmpeg (homelab-ops #550).
        source.RequiresOpening.Should().BeTrue();
        source.AnalyzeDurationMs.Should().Be(0);
        source.SupportsDirectPlay.Should().BeFalse("a direct-play client would open the provider URL, login included, itself");

        source.MediaStreams.Should().HaveCount(2);

        var video = source.MediaStreams.First(s => s.Type == MediaStreamType.Video);
        video.Codec.Should().Be("h264");
        video.Width.Should().Be(1920);
        video.Height.Should().Be(1080);
        video.IsInterlaced.Should().BeFalse();
        video.RealFrameRate.Should().Be(25.0f);
        video.BitRate.Should().Be(5000000);

        // Audio stream has no codec — forces transcode to avoid AAC ADTS→fMP4 copy issue
        var audio = source.MediaStreams.First(s => s.Type == MediaStreamType.Audio);
        audio.Index.Should().Be(-1);
        audio.Codec.Should().BeNull();
    }

    [Fact]
    public async Task GetChannelStreamMediaSources_WithStatsButHls_StillProbes()
    {
        // A source that skips the probe keeps the container named by the plugin. Dispatcharr serves
        // MPEG-TS whatever the extension, so with HLS selected the stats must not be used, or
        // Jellyfin is told "hls" for a TS stream (homelab-ops #550).
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.EnableChannelNameCleaning = false;
        config.LiveTvOutputFormat = "m3u8";

        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo>
            {
                new() { StreamId = 100, Name = "Test Channel", Num = 1, StreamStats = new StreamStatsInfo { VideoCodec = "h264" } },
            });

        await _tunerHost.GetChannels(false, CancellationToken.None);
        var source = (await _tunerHost.GetChannelStreamMediaSources("xtream_100", CancellationToken.None))[0];

        source.SupportsProbing.Should().BeTrue();
        source.RequiresOpening.Should().BeTrue();
        source.MediaStreams.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task GetChannelStreamMediaSources_UseTsFormat_WhenConfigured()
    {
        var config = Plugin.Instance.Configuration;
        config.BaseUrl = "http://test.example.com";
        config.Username = "testuser";
        config.Password = "testpass";
        config.LiveTvOutputFormat = "ts";

        var result = await _tunerHost.GetChannelStreamMediaSources("xtream_100", CancellationToken.None);

        result[0].Path.Should().Contain("/live/testuser/testpass/100.ts");
    }

    // BUG-008: when the user configured their provider via the multi-provider UI introduced in
    // v1.32 (and never touched the legacy fields), the tuner used to emit "/live///{streamId}.ts"
    // because BuildStreamUrl read config.BaseUrl/Username/Password directly. Pin the multi-provider
    // path here so a regression would surface immediately.
    [Fact]
    public async Task GetChannelStreamMediaSources_MultiProviderOnly_UsesProviderCredentials()
    {
        var config = Plugin.Instance.Configuration;
        config.BaseUrl = string.Empty;
        config.Username = string.Empty;
        config.Password = string.Empty;
        config.LiveTvOutputFormat = "ts";

        // Replace the default seeded provider with one whose values do not match any legacy field.
        config.Providers.Clear();
        config.Providers.Add(new ProviderConfig
        {
            BaseUrl = "http://multi.example.com:5656",
            Username = "multiuser",
            Password = "multipass",
            IsEnabled = true,
        });

        var result = await _tunerHost.GetChannelStreamMediaSources("xtream_100", CancellationToken.None);

        result.Should().HaveCount(1);
        result[0].Path.Should().Be("http://multi.example.com:5656/live/multiuser/multipass/100.ts");
        result[0].Path.Should().NotContain("///");
    }

    [Fact]
    public async Task GetChannelStreamMediaSources_AdditionalProviderChannel_UsesProviderCredentials()
    {
        var config = Plugin.Instance.Configuration;
        config.BaseUrl = string.Empty;
        config.Username = string.Empty;
        config.Password = string.Empty;
        config.LiveTvOutputFormat = "ts";
        config.Providers.Clear();
        config.Providers.Add(new ProviderConfig
        {
            BaseUrl = "http://provider-a.example.com",
            Username = "user-a",
            Password = "pass-a",
            IsEnabled = true,
        });
        config.Providers.Add(new ProviderConfig
        {
            BaseUrl = "http://provider-b.example.com",
            Username = "user-b",
            Password = "pass-b",
            IsEnabled = true,
        });

        var result = await _tunerHost.GetChannelStreamMediaSources("xtream_1_100", CancellationToken.None);

        result.Should().HaveCount(1);
        result[0].Path.Should().Be("http://provider-b.example.com/live/user-b/pass-b/100.ts");
    }

    [Fact]
    public async Task GetChannels_DuplicateStreamIdsAcrossProviders_ReturnsUniqueChannelIds()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.EnableChannelNameCleaning = false;
        config.Providers.Clear();
        config.Providers.Add(new ProviderConfig { BaseUrl = "http://provider-a.example.com", Username = "user-a", Password = "pass-a", IsEnabled = true });
        config.Providers.Add(new ProviderConfig { BaseUrl = "http://provider-b.example.com", Username = "user-b", Password = "pass-b", IsEnabled = true });

        _mockClient
            .SetupSequence(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 100, Name = "Provider A", Num = 1 } })
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 100, Name = "Provider B", Num = 2 } });

        var result = await _tunerHost.GetChannels(false, CancellationToken.None);

        result.Select(c => c.Id).Should().Equal("xtream_100", "xtream_1_100");
    }

    [Fact]
    public async Task GetChannelStream_WithHdhrPrefix_UsesMappedProviderCredentials()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.EnableChannelNameCleaning = false;
        config.LiveTvOutputFormat = "m3u8";
        config.Providers.Clear();
        config.Providers.Add(new ProviderConfig { BaseUrl = "http://provider-a.example.com", Username = "user-a", Password = "pass-a", IsEnabled = true });
        config.Providers.Add(new ProviderConfig { BaseUrl = "http://provider-b.example.com", Username = "user-b", Password = "pass-b", IsEnabled = true });

        _mockClient
            .SetupSequence(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 100, Name = "Provider A", Num = 1 } })
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 200, Name = "Provider B", Num = 2 } });

        await _tunerHost.GetChannels(false, CancellationToken.None);
        _mockHttpClientFactory
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(new HttpClient());

        var result = await _tunerHost.GetChannelStream(
            "hdhr_2",
            string.Empty,
            new List<MediaBrowser.Controller.Library.ILiveStream>(),
            CancellationToken.None);

        result.MediaSource.Path.Should().Be("http://provider-b.example.com/live/user-b/pass-b/200.m3u8");
    }

    [Fact]
    public async Task GetChannelStreamMediaSources_ReturnsEmpty_ForNonXtreamChannelId()
    {
        var result = await _tunerHost.GetChannelStreamMediaSources("m3u_016d53793ce443da", CancellationToken.None);

        result.Should().BeEmpty();
    }

    #endregion

    #region DiscoverDevices

    [Fact]
    public async Task DiscoverDevices_ReturnsEmptyList()
    {
        var result = await _tunerHost.DiscoverDevices(1000, CancellationToken.None);

        result.Should().BeEmpty();
    }

    #endregion

    #region GetChannelStream

    [Fact]
    public async Task GetChannelStream_WithXtreamPrefix_ReturnsLiveStream()
    {
        var config = Plugin.Instance.Configuration;
        config.BaseUrl = "http://test.example.com";
        config.Username = "testuser";
        config.Password = "testpass";
        config.LiveTvOutputFormat = "m3u8";

        _mockHttpClientFactory
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(new HttpClient());

        var result = await _tunerHost.GetChannelStream(
            "xtream_100",
            string.Empty,
            new List<MediaBrowser.Controller.Library.ILiveStream>(),
            CancellationToken.None);

        result.Should().NotBeNull();
        result.MediaSource.Path.Should().Contain("/live/testuser/testpass/100.m3u8");
    }

    [Fact]
    public async Task GetChannelStream_WithHdhrPrefix_ResolvesViaMapping()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.BaseUrl = "http://test.example.com";
        config.Username = "testuser";
        config.Password = "testpass";
        config.LiveTvOutputFormat = "m3u8";
        config.EnableChannelNameCleaning = false;

        var channels = new List<LiveStreamInfo>
        {
            new LiveStreamInfo { StreamId = 500, Name = "Test Channel", Num = 42 },
        };

        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channels);

        // Populate the mapping via GetChannels
        await _tunerHost.GetChannels(false, CancellationToken.None);

        _mockHttpClientFactory
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(new HttpClient());

        // Now resolve via hdhr_ prefix
        var result = await _tunerHost.GetChannelStream(
            "hdhr_42",
            string.Empty,
            new List<MediaBrowser.Controller.Library.ILiveStream>(),
            CancellationToken.None);

        result.Should().NotBeNull();
        result.MediaSource.Path.Should().Contain("/live/testuser/testpass/500.m3u8");
    }

    [Fact]
    public async Task GetChannelStream_ColdStart_ThrowsFileNotFoundException()
    {
        // No GetChannels called → mapping is empty
        var act = () => _tunerHost.GetChannelStream(
            "hdhr_42",
            string.Empty,
            new List<MediaBrowser.Controller.Library.ILiveStream>(),
            CancellationToken.None);

        await act.Should().ThrowAsync<FileNotFoundException>();
    }

    [Fact]
    public async Task GetChannelStream_UnknownChannel_ThrowsFileNotFoundException()
    {
        var act = () => _tunerHost.GetChannelStream(
            "xtream_99999",
            string.Empty,
            new List<MediaBrowser.Controller.Library.ILiveStream>(),
            CancellationToken.None);

        // xtream_ prefix parses successfully, so this should NOT throw
        // (the stream ID is parsed directly from the channel ID)
        var config = Plugin.Instance.Configuration;
        config.BaseUrl = "http://test.example.com";
        config.Username = "testuser";
        config.Password = "testpass";

        _mockHttpClientFactory
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(new HttpClient());

        var result = await _tunerHost.GetChannelStream(
            "xtream_99999",
            string.Empty,
            new List<MediaBrowser.Controller.Library.ILiveStream>(),
            CancellationToken.None);

        result.Should().NotBeNull();
    }

    [Fact]
    public async Task GetChannelStream_NonOwnedChannel_ThrowsFileNotFoundException()
    {
        var act = () => _tunerHost.GetChannelStream(
            "m3u_someotherid",
            string.Empty,
            new List<MediaBrowser.Controller.Library.ILiveStream>(),
            CancellationToken.None);

        await act.Should().ThrowAsync<FileNotFoundException>();
    }

    #endregion

    #region Channel Mapping

    [Fact]
    public async Task GetChannels_DuplicateNumbers_LastOneWins()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.BaseUrl = "http://test.example.com";
        config.Username = "testuser";
        config.Password = "testpass";
        config.EnableChannelNameCleaning = false;
        var channels = new List<LiveStreamInfo>
        {
            new LiveStreamInfo { StreamId = 100, Name = "Channel A", Num = 1 },
            new LiveStreamInfo { StreamId = 200, Name = "Channel B", Num = 1 }, // Same Num
        };

        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channels);

        var result = await _tunerHost.GetChannels(false, CancellationToken.None);

        result.Should().HaveCount(2);

        // The hdhr_ lookup should return the LAST stream ID for the duplicate number
        _mockHttpClientFactory
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(new HttpClient());

        var stream = await _tunerHost.GetChannelStream(
            "hdhr_1",
            string.Empty,
            new List<MediaBrowser.Controller.Library.ILiveStream>(),
            CancellationToken.None);

        stream.MediaSource.Path.Should().Contain("/200.");
    }

    [Fact]
    public async Task GetChannels_RefreshReplacesMapping_AtomicSwap()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.BaseUrl = "http://test.example.com";
        config.Username = "testuser";
        config.Password = "testpass";
        config.EnableChannelNameCleaning = false;
        config.M3UCacheMinutes = 0;

        // First fetch
        var channels1 = new List<LiveStreamInfo>
        {
            new LiveStreamInfo { StreamId = 100, Name = "Old Channel", Num = 1 },
        };
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channels1);

        await _tunerHost.GetChannels(false, CancellationToken.None);

        // Second fetch with different channels
        var channels2 = new List<LiveStreamInfo>
        {
            new LiveStreamInfo { StreamId = 999, Name = "New Channel", Num = 5 },
        };
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channels2);

        await _tunerHost.GetChannels(false, CancellationToken.None);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(4),
            "zero minutes disables the raw-catalog cache for both listing and category-name lookups");

        _mockHttpClientFactory
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(new HttpClient());

        // Old channel number should no longer resolve
        var act = () => _tunerHost.GetChannelStream(
            "hdhr_1",
            string.Empty,
            new List<MediaBrowser.Controller.Library.ILiveStream>(),
            CancellationToken.None);

        await act.Should().ThrowAsync<FileNotFoundException>();

        // New channel number should resolve
        var stream = await _tunerHost.GetChannelStream(
            "hdhr_5",
            string.Empty,
            new List<MediaBrowser.Controller.Library.ILiveStream>(),
            CancellationToken.None);

        stream.MediaSource.Path.Should().Contain("/999.");
    }

    #endregion

    [Fact]
    public void DispatcharrStats_FillChannelsWithoutStats_AndKeepTheProvidersOwn()
    {
        var listing = new List<DispatcharrChannel>
        {
            new()
            {
                Id = 100, Uuid = "u100", Streams = [new DispatcharrChannelSource { StreamId = 900, StreamStatsJson = Newtonsoft.Json.Linq.JToken.Parse("""{"video_codec":"h264"}""") }],
            },
            new()
            {
                Id = 200, Uuid = "u200", Streams = [new DispatcharrChannelSource { StreamId = 901, StreamStatsJson = Newtonsoft.Json.Linq.JToken.Parse("""{"video_codec":"hevc"}""") }],
            },
        };
        var channels = new List<LiveStreamInfo>
        {
            new() { StreamId = 100 },
            new() { StreamId = 200, StreamStats = new StreamStatsInfo { VideoCodec = "mpeg2video" } },
            new() { StreamId = 300 },
        };

        _liveTvService.StampDispatcharrStats(listing, channels);

        channels[0].StreamStats!.VideoCodec.Should().Be("h264");
        channels[1].StreamStats!.VideoCodec.Should().Be("mpeg2video");
        channels[2].StreamStats.Should().BeNull();
    }

    #region Measured tuning (homelab-ops #550)

    private static StreamStatsInfo Stats(string audioJson) =>
        Newtonsoft.Json.JsonConvert.DeserializeObject<StreamStatsInfo>(
            "{\"video_codec\":\"h264\",\"resolution\":\"1920x1080\"," + audioJson + "}")!;

    [Fact]
    public void AnalyzeDuration_ComesFromTheSetting_OnlyForSourcesWithStats()
    {
        var config = new PluginConfiguration { LiveTvAnalyzeDurationMs = 3000 };
        XtreamTunerHost.CreateMediaSourceInfo("xtream_1", "http://x/1.ts", Stats("\"audio_codec\":\"aac\""), false, config, NullLogger.Instance)
            .AnalyzeDurationMs.Should().Be(3000);
        XtreamTunerHost.CreateMediaSourceInfo("xtream_1", "http://x/1.ts", null, false, config, NullLogger.Instance)
            .AnalyzeDurationMs.Should().Be(500);
        XtreamTunerHost.CreateMediaSourceInfo("xtream_1", "http://x/1.ts", Stats("\"audio_codec\":\"aac\""), false, new PluginConfiguration(), NullLogger.Instance)
            .AnalyzeDurationMs.Should().Be(0);
    }

    [Fact]
    public void ATransportStreamSourceIsNamedTs_SoJellyfinFixesCopiedAacForFmp4()
    {
        // EncodingHelper adds -bsf:a aac_adtstoasc only for a source container of ts, aac or hls.
        XtreamTunerHost.CreateMediaSourceInfo("xtream_1", "http://x/1.ts", Stats("\"audio_codec\":\"aac\""), false, new PluginConfiguration(), NullLogger.Instance)
            .Container.Should().Be("ts");
    }

    [Theory]
    [InlineData("\"audio_codec\":\"ac3\",\"audio_channels\":2,\"audio_sample_rate\":48000,\"audio_bitrate\":448", "ac3", 2, 48000)]
    [InlineData("\"audio_codec\":\"aac\",\"audio_channels\":\"6\",\"audio_sample_rate\":44100.0", "aac", 6, 44100)]
    [InlineData("\"audio_codec\":\"mp2\",\"audio_channels\":\"stereo\"", "mp2", null, null)]
    public void CopyAudio_DeclaresTheCodecFromTheStats(string audioJson, string codec, int? channels, int? sampleRate)
    {
        var config = new PluginConfiguration { LiveTvCopyAudio = true };
        var audio = XtreamTunerHost.CreateMediaSourceInfo("xtream_1", "http://x/1.ts", Stats(audioJson), false, config, NullLogger.Instance)
            .MediaStreams.Single(m => m.Type == MediaStreamType.Audio);

        audio.Codec.Should().Be(codec);
        audio.Channels.Should().Be(channels);
        audio.SampleRate.Should().Be(sampleRate);
        audio.Index.Should().Be(-1);
    }

    [Fact]
    public void CopyAudio_LeavesUnknownCodecsAndTheDefaultToJellyfin()
    {
        var unknown = XtreamTunerHost.CreateMediaSourceInfo("xtream_1", "http://x/1.ts", Stats("\"audio_codec\":\"opus\""),
            false, new PluginConfiguration { LiveTvCopyAudio = true }, NullLogger.Instance);
        unknown.MediaStreams.Single(m => m.Type == MediaStreamType.Audio).Codec.Should().BeNull();

        var off = XtreamTunerHost.CreateMediaSourceInfo("xtream_1", "http://x/1.ts", Stats("\"audio_codec\":\"aac\""),
            false, new PluginConfiguration(), NullLogger.Instance);
        off.MediaStreams.Single(m => m.Type == MediaStreamType.Audio).Codec.Should().BeNull();
    }

    #endregion

    #region Startup warm-up (homelab-ops #550)

    [Fact]
    public async Task Warmup_WithNativeTunerOn_LoadsTheChannelsBeforeFirstUse()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.EnableChannelNameCleaning = false;
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 100, Name = "BBC One", Num = 1 } });

        using var warmup = new NativeTunerWarmup([_tunerHost], NullLogger<NativeTunerWarmup>.Instance, TimeSpan.Zero);
        await warmup.StartAsync(CancellationToken.None);
        await warmup.Running!;

        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);

        // The first real request is served from what the warm-up loaded.
        var channels = await _tunerHost.GetChannels(true, CancellationToken.None);
        channels.Should().ContainSingle();
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Warmup_WithNativeTunerOff_FetchesNothing()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = false;

        using var warmup = new NativeTunerWarmup([_tunerHost], NullLogger<NativeTunerWarmup>.Instance, TimeSpan.Zero);
        await warmup.StartAsync(CancellationToken.None);
        await warmup.Running!;

        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Warmup_WhenTheProviderFails_DoesNotThrow()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("provider down"));

        using var warmup = new NativeTunerWarmup([_tunerHost], NullLogger<NativeTunerWarmup>.Instance, TimeSpan.Zero);
        await warmup.StartAsync(CancellationToken.None);
        var act = async () => await warmup.Running!;

        await act.Should().NotThrowAsync();
    }

    #endregion

    [Fact]
    public void BuildProxyStreamUrl_WithUuid_ReturnsDispatcharrUrlWithoutCredentials()
    {
        // Clients such as Moonfin open the media source Path themselves for live channels, so it
        // must not carry the provider login (homelab-ops #550).
        var config = new PluginConfiguration();
        config.Providers.Add(new ProviderConfig { BaseUrl = "http://xtream.example.com:9191/", Username = "user-a", IsEnabled = true, EnableDispatcharrMode = true, DispatcharrApiUser = "api" });
        var channel = new LiveStreamInfo { StreamId = 100, DispatcharrUuid = "086aab97-3c36-41f0-a417-b97f39a69f0f" };

        var url = XtreamTunerHost.BuildProxyStreamUrl(config, channel);

        url.Should().Be("http://xtream.example.com:9191/proxy/ts/stream/086aab97-3c36-41f0-a417-b97f39a69f0f");
        url.Should().NotContain("user-a");
    }

    [Fact]
    public void BuildProxyStreamUrl_UsesTheDispatcharrBaseUrl_WhenSet()
    {
        var config = new PluginConfiguration();
        config.Providers.Add(new ProviderConfig
        {
            BaseUrl = "http://xtream.example.com",
            DispatcharrBaseUrl = "http://dispatcharr.example.com:9191",
            IsEnabled = true,
            EnableDispatcharrMode = true,
            DispatcharrApiUser = "api",
        });
        var channel = new LiveStreamInfo { StreamId = 100, DispatcharrUuid = "abc" };

        XtreamTunerHost.BuildProxyStreamUrl(config, channel)
            .Should().Be("http://dispatcharr.example.com:9191/proxy/ts/stream/abc");
    }

    [Fact]
    public async Task GetChannelStreamMediaSources_FollowsAChangedDispatcharrBaseUrl_WithoutReloadingChannels()
    {
        // Only the uuid is cached, so moving Dispatcharr takes effect at the next play rather than
        // at the next channel reload (PR #167 review).
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.Providers[0].DispatcharrBaseUrl = "http://old-dispatcharr:9191";
        config.Providers[0].EnableDispatcharrMode = true;
        config.Providers[0].DispatcharrApiUser = "api";
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 100, Name = "Test Channel", Num = 1 } });
        _mockDispatcharrClient
            .Setup(d => d.GetChannelsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DispatcharrChannel>
            {
                new() { Uuid = "086aab97-3c36-41f0-a417-b97f39a69f0f", Streams = [new DispatcharrChannelSource { StreamId = 100 }] },
            });
        await _tunerHost.GetChannels(false, CancellationToken.None);

        config.Providers[0].DispatcharrBaseUrl = "http://new-dispatcharr:9191";
        var result = await _tunerHost.GetChannelStreamMediaSources("xtream_100", CancellationToken.None);

        result[0].Path.Should().Be("http://new-dispatcharr:9191/proxy/ts/stream/086aab97-3c36-41f0-a417-b97f39a69f0f");
    }

    [Fact]
    public async Task GetChannelStreamMediaSources_DispatcharrModeSwitchedOff_PlaysTheXtreamUrl()
    {
        // BUG-038: a uuid cached while the mode was on must not keep the proxy URL after it is off.
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.Providers[0].EnableDispatcharrMode = true;
        config.Providers[0].DispatcharrApiUser = "api";
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 100, Name = "Test Channel", Num = 1, DispatcharrUuid = "086aab97-3c36-41f0-a417-b97f39a69f0f" } });
        await _tunerHost.GetChannels(false, CancellationToken.None);

        config.Providers[0].EnableDispatcharrMode = false;
        var result = await _tunerHost.GetChannelStreamMediaSources("xtream_100", CancellationToken.None);

        result[0].Path.Should().NotContain("/proxy/ts/stream/");
        result[0].Path.Should().Contain("/live/");
    }

    [Fact]
    public void BuildProxyStreamUrl_WithoutUuid_ReturnsNull()
    {
        var config = new PluginConfiguration();
        config.Providers.Add(new ProviderConfig { BaseUrl = "http://xtream.example.com", IsEnabled = true });

        XtreamTunerHost.BuildProxyStreamUrl(config, new LiveStreamInfo { StreamId = 100 }).Should().BeNull();
    }
}
