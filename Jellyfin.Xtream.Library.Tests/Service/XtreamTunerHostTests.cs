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
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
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
using MediaBrowser.Controller.Channels;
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
    private sealed class CallbackLogger<T>(Action<string> callback) : ILogger<T>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => callback(formatter(state, exception));
    }

    private readonly string _tempPath = Path.Combine(Path.GetTempPath(), "test-tuner-" + System.Guid.NewGuid().ToString("N"));
    private readonly Mock<IXtreamClient> _mockClient;
    private readonly Mock<IDispatcharrClient> _mockDispatcharrClient = new();
    private readonly LiveTvService _liveTvService;
    private readonly Mock<IHttpClientFactory> _mockHttpClientFactory;
    private readonly XtreamTunerHost _tunerHost;

    public XtreamTunerHostTests()
    {
        _mockDispatcharrClient.Setup(d => d.ForConnection(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns(_mockDispatcharrClient.Object);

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

    private static string NativeId(int streamId, int providerIndex = 0, PluginConfiguration? config = null)
        => XtreamTunerHost.BuildNativeChannelId(config ?? Plugin.Instance.Configuration, providerIndex, streamId);

    private static string NativeIdForCanonicalId(string canonicalId)
    {
        var id = canonicalId["xtream_".Length..].Split('_');
        return id.Length == 1
            ? NativeId(int.Parse(id[0], System.Globalization.CultureInfo.InvariantCulture))
            : NativeId(
                int.Parse(id[1], System.Globalization.CultureInfo.InvariantCulture),
                int.Parse(id[0], System.Globalization.CultureInfo.InvariantCulture));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TunerProjection_ConfigurationChangesAndReturnsCannotCacheOtherScope(bool reorder)
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.LiveTvCategoryAsTag = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var firstBaseUrl = config.Providers[0].BaseUrl;
        config.Providers.Add(TestDataBuilder.CreateProviderConfig(baseUrl: "http://other-tuner.invalid"));
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, CancellationToken _) => new List<LiveStreamInfo>
            {
                new() { StreamId = 11, Name = connection.BaseUrl == firstBaseUrl ? "First" : "Second", CategoryId = 1 },
            });
        using var logger = new TunerProjectionBarrierLogger();
        var tuner = new XtreamTunerHost(_liveTvService, _mockHttpClientFactory.Object, logger);
        var request = Task.Run(() => tuner.GetChannels(false, CancellationToken.None));
        try
        {
            await logger.BeforeProjection.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (reorder)
            {
                config.Providers.Reverse();
            }
            else
            {
                config.LiveChannelMode = LiveChannelSelectionMode.Custom;
                config.SelectedLiveCategoryIds = [999];
            }

            logger.ContinueProjection.Set();
            await Task.WhenAny(logger.AfterProjection.Task, request).WaitAsync(TimeSpan.FromSeconds(10));
            if (reorder)
            {
                config.Providers.Reverse();
            }
            else
            {
                config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
            }
        }
        finally
        {
            logger.ContinueProjection.Set();
            logger.ContinuePublication.Set();
        }

        try
        {
            (await request).Select(channel => (channel.Id, channel.Name)).Should()
                .BeEquivalentTo([(NativeId(11), "First"), (NativeId(11, 1), "Second")]);
        }
        catch (InvalidOperationException)
        {
            // A changed scope may instead reject the in-flight projection.
        }

        (await tuner.GetChannels(true, CancellationToken.None)).Select(channel => (channel.Id, channel.Name)).Should()
            .BeEquivalentTo([(NativeId(11), "First"), (NativeId(11, 1), "Second")]);
    }

    [Fact]
    public async Task ScheduledCatalogRefresh_OnlyFetchesDueProviders()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var first = config.Providers[0];
        var second = TestDataBuilder.CreateProviderConfig(baseUrl: "http://other-provider.test");
        config.Providers.Add(second);
        var now = DateTime.UtcNow;
        _liveTvService.CatalogUtcNow = () => now;
        var store = new LiveChannelCatalogStore(
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            NullLogger<LiveChannelCatalogStore>.Instance);
        foreach (var (provider, age) in new[] { (first, TimeSpan.FromHours(23)), (second, TimeSpan.FromHours(24)) })
        {
            var snapshot = LiveChannelCatalogSnapshot.FromListings(
                LiveTvService.BuildLiveChannelCatalogStorageKey(provider),
                [new Category { CategoryId = 1, CategoryName = "Group" }],
                [new LiveStreamInfo { StreamId = 1, Name = "Old" }],
                provider.Username,
                provider.Password);
            snapshot.CreatedAt = now - age;
            await store.SaveAsync(snapshot, CancellationToken.None);
        }

        _mockClient.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Category { CategoryId = 1, CategoryName = "Group" }]);
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 2, Name = "Updated" }]);

        await _liveTvService.RefreshDueChannelsAsync(CancellationToken.None);

        _mockClient.Verify(c => c.GetLiveCategoryAsync(
            It.Is<ConnectionInfo>(connection => connection.BaseUrl == first.BaseUrl),
            It.IsAny<CancellationToken>()), Times.Never);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(
            It.Is<ConnectionInfo>(connection => connection.BaseUrl == second.BaseUrl),
            It.IsAny<CancellationToken>()), Times.Once);
        (await _liveTvService.GetFilteredChannelsAsync(CancellationToken.None))
            .Select(channel => (channel.ProviderIndex, channel.StreamId))
            .Should().Equal((0, 1), (1, 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScheduledCatalogRefresh_ContinuesAfterProviderFailureAndDefersRetry(bool timeout)
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        var first = config.Providers[0];
        var second = TestDataBuilder.CreateProviderConfig(baseUrl: "http://other-provider.test");
        config.Providers.Add(second);
        _mockClient.Setup(c => c.GetLiveCategoryAsync(
                It.Is<ConnectionInfo>(connection => connection.BaseUrl == first.BaseUrl), It.IsAny<CancellationToken>()))
            .ThrowsAsync(timeout
                ? new TimeoutException("Synthetic timeout")
                : new HttpRequestException("Synthetic failure", null, HttpStatusCode.Forbidden));
        _mockClient.Setup(c => c.GetLiveCategoryAsync(
                It.Is<ConnectionInfo>(connection => connection.BaseUrl == second.BaseUrl), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Category { CategoryId = 1, CategoryName = "Group" }]);
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 2, Name = "Updated" }]);

        await FluentActions.Awaiting(() => _liveTvService.RefreshDueChannelsAsync(CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();
        await FluentActions.Awaiting(() => _liveTvService.RefreshDueChannelsAsync(CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();

        _mockClient.Verify(c => c.GetLiveCategoryAsync(
            It.Is<ConnectionInfo>(connection => connection.BaseUrl == first.BaseUrl), It.IsAny<CancellationToken>()), Times.Once);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(
            It.Is<ConnectionInfo>(connection => connection.BaseUrl == second.BaseUrl), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ScheduledCatalogRefresh_EmptyProviderPreservesCatalogAndContinues()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        var first = config.Providers[0];
        var second = TestDataBuilder.CreateProviderConfig(baseUrl: "http://other-provider.test");
        config.Providers.Add(second);
        var store = new LiveChannelCatalogStore(
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            NullLogger<LiveChannelCatalogStore>.Instance);
        var firstKey = LiveTvService.BuildLiveChannelCatalogStorageKey(first);
        var previous = LiveChannelCatalogSnapshot.FromListings(
            firstKey,
            [new Category { CategoryId = 1, CategoryName = "Old group" }],
            [new LiveStreamInfo { StreamId = 99, Name = "Old channel" }],
            first.Username,
            first.Password);
        previous.CreatedAt = DateTime.UtcNow.AddHours(-25);
        await store.SaveAsync(previous, CancellationToken.None);
        _mockClient.Setup(c => c.GetLiveCategoryAsync(
                It.Is<ConnectionInfo>(connection => connection.BaseUrl == first.BaseUrl), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _mockClient.Setup(c => c.GetLiveCategoryAsync(
                It.Is<ConnectionInfo>(connection => connection.BaseUrl == second.BaseUrl), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Category { CategoryId = 2, CategoryName = "New group" }]);
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(
                It.Is<ConnectionInfo>(connection => connection.BaseUrl == first.BaseUrl), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 100, Name = "Rejected" }]);
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(
                It.Is<ConnectionInfo>(connection => connection.BaseUrl == second.BaseUrl), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 2, Name = "Updated" }]);

        await FluentActions.Awaiting(() => _liveTvService.RefreshDueChannelsAsync(CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();
        await FluentActions.Awaiting(() => _liveTvService.RefreshDueChannelsAsync(CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();

        (await store.LoadAsync(firstKey, CancellationToken.None))!.Channels.Keys.Should().Equal(99);
        (await store.LoadAsync(LiveTvService.BuildLiveChannelCatalogStorageKey(second), CancellationToken.None))!
            .Channels.Keys.Should().Equal(2);
        _mockClient.Verify(c => c.GetLiveCategoryAsync(
            It.Is<ConnectionInfo>(connection => connection.BaseUrl == first.BaseUrl), It.IsAny<CancellationToken>()), Times.Once);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(
            It.Is<ConnectionInfo>(connection => connection.BaseUrl == second.BaseUrl), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("refresh", false)]
    [InlineData("scope", false)]
    [InlineData("password", false)]
    [InlineData("remove", false)]
    [InlineData("reorder", false)]
    [InlineData("refresh", true)]
    [InlineData("scope", true)]
    [InlineData("password", true)]
    [InlineData("remove", true)]
    [InlineData("reorder", true)]
    public async Task M3uSnapshot_DoesNotPersistStaleProjection(string change, bool catchup)
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        if (change == "reorder")
        {
            config.Providers.Add(TestDataBuilder.CreateProviderConfig(baseUrl: "http://other-provider.test"));
        }

        var snapshotDirectory = Path.Combine(_tempPath, "xtream-library");
        var snapshotPath = Path.Combine(snapshotDirectory, "live-tv-channels.json");
        Directory.CreateDirectory(snapshotDirectory);
        var previous = LiveChannelSnapshot.FromChannels([new LiveStreamInfo { StreamId = 99, Name = "Existing" }]);
        previous.Version = 2;
        var previousJson = JsonConvert.SerializeObject(previous);
        await File.WriteAllTextAsync(snapshotPath, previousJson);

        var calls = 0;
        _mockClient.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Category { CategoryId = 1, CategoryName = "Group" }]);
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            [
                new LiveStreamInfo
                {
                    StreamId = Interlocked.Increment(ref calls) == 1 ? 11 : 22,
                    Name = "Channel",
                    CategoryId = 1,
                    TvArchive = true,
                    TvArchiveDuration = 1,
                },
            ]);
        var appHost = new Mock<IServerApplicationHost>();
        appHost.Setup(h => h.GetApiUrlForLocalAccess(It.IsAny<IPAddress>(), It.IsAny<bool>()))
            .Returns("http://127.0.0.1:8096");
        using var logger = new SnapshotBarrierLogger();
        using var service = new LiveTvService(
            _mockClient.Object,
            _mockDispatcharrClient.Object,
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            appHost.Object,
            logger);

        var m3u = Task.Run(() => catchup
            ? service.GetCatchupM3UPlaylistAsync(CancellationToken.None)
            : service.GetM3UPlaylistAsync(CancellationToken.None));
        string expectedSnapshot;
        try
        {
            await logger.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (change != "refresh")
            {
                switch (change)
                {
                    case "scope":
                        config.ExcludedLiveStreamIds = [11];
                        break;
                    case "password":
                        config.Providers[0].Password = "changed-synthetic-password";
                        break;
                    case "remove":
                        config.Providers.Clear();
                        break;
                    case "reorder":
                        config.Providers.Reverse();
                        break;
                    default:
                        throw new InvalidOperationException("Unknown test scenario.");
                }

                expectedSnapshot = previousJson;
            }
            else
            {
                await service.RefreshChannelsAsync(CancellationToken.None);
                expectedSnapshot = await File.ReadAllTextAsync(snapshotPath);
                expectedSnapshot.Should().Contain("22");
            }
        }
        finally
        {
            logger.Release.Set();
        }

        await m3u;
        (await File.ReadAllTextAsync(snapshotPath)).Should().Be(expectedSnapshot);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(
            It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()),
            Times.Exactly(change is "refresh" or "reorder" ? 2 : 1));
    }

    [Fact]
    public async Task RefreshSnapshot_CatalogChangesAfterProjection_DoesNotPersistOlderChannels()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var directory = Path.Combine(_tempPath, "xtream-library");
        var snapshotPath = Path.Combine(directory, "live-tv-channels.json");
        Directory.CreateDirectory(directory);
        var previous = JsonConvert.SerializeObject(LiveChannelSnapshot.FromChannels(
            [new LiveStreamInfo { StreamId = 99, Name = "Existing" }]));
        await File.WriteAllTextAsync(snapshotPath, previous);

        var calls = 0;
        _mockClient.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Category { CategoryId = 1, CategoryName = "Group" }]);
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => [new LiveStreamInfo
            {
                StreamId = Interlocked.Increment(ref calls) == 1 ? 11 : 22,
                Name = "Channel",
                CategoryId = 1,
            }]);
        using var newerCancellation = new CancellationTokenSource();
        using var logger = new RefreshProjectionBarrierLogger(newerCancellation);
        using var service = new LiveTvService(
            _mockClient.Object,
            _mockDispatcharrClient.Object,
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(),
            logger);

        var older = Task.Run(() => service.RefreshChannelsAsync(CancellationToken.None));
        try
        {
            await logger.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await FluentActions.Awaiting(() => service.RefreshChannelsAsync(newerCancellation.Token))
                .Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            logger.Release.Set();
        }

        try
        {
            await older;
        }
        catch (InvalidOperationException)
        {
            // Rejecting the stale projection is also a valid outcome.
        }

        var persisted = JsonConvert.DeserializeObject<LiveChannelSnapshot>(await File.ReadAllTextAsync(snapshotPath));
        persisted!.ToChannels()!.Should().NotContain(channel => channel.StreamId == 11);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task PlaylistSnapshot_CatalogChangesDuringFileWrite_PreservesPreviousSnapshot()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var provider = config.Providers[0];
        var paths = Mock.Of<IServerApplicationPaths>(item => item.DataPath == _tempPath);
        var store = new LiveChannelCatalogStore(paths, NullLogger<LiveChannelCatalogStore>.Instance);
        var key = LiveTvService.BuildLiveChannelCatalogStorageKey(provider);
        await store.SaveAsync(LiveChannelCatalogSnapshot.FromListings(
            key,
            [new Category { CategoryId = 1, CategoryName = "Group" }],
            [new LiveStreamInfo { StreamId = 11, Name = "Old", CategoryId = 1 }],
            provider.Username,
            provider.Password), CancellationToken.None);
        var snapshotPath = Path.Combine(_tempPath, "xtream-library", "live-tv-channels.json");
        var previous = JsonConvert.SerializeObject(LiveChannelSnapshot.FromChannels(
            [new LiveStreamInfo { StreamId = 99, Name = "Existing" }]));
        await File.WriteAllTextAsync(snapshotPath, previous);

        _mockClient.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Category { CategoryId = 1, CategoryName = "Group" }]);
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 22, Name = "New", CategoryId = 1 }]);
        using var cancellation = new CancellationTokenSource();
        using var logger = new SnapshotPublicationBarrierLogger(cancellation);
        using var service = new LiveTvService(
            _mockClient.Object, _mockDispatcharrClient.Object, paths,
            Mock.Of<IServerApplicationHost>(), logger);
        var playlist = Task.Run(() => service.GetM3UPlaylistAsync(CancellationToken.None));
        try
        {
            await logger.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await FluentActions.Awaiting(() => service.RefreshChannelsAsync(cancellation.Token))
                .Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            logger.Release.Set();
        }

        await playlist;
        (await File.ReadAllTextAsync(snapshotPath)).Should().Be(previous);
    }

    [Fact]
    public async Task PlaylistSnapshot_ConfigurationChangesAndReturnsDuringProjection_DoesNotMisattributeChannels()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var provider = config.Providers[0];
        var key = LiveTvService.BuildLiveChannelCatalogStorageKey(provider);
        var catalog = LiveChannelCatalogSnapshot.FromListings(
            key,
            [new Category { CategoryId = 1, CategoryName = "Group" }],
            [new LiveStreamInfo { StreamId = 11, Name = "Channel", CategoryId = 1 }],
            provider.Username,
            provider.Password);
        var loading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLoad = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Mock<ILiveChannelCatalogStore>();
        store.Setup(item => item.LoadAsync(key, It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken ct) =>
            {
                loading.TrySetResult();
                await releaseLoad.Task.WaitAsync(ct);
                return catalog;
            });
        using var unusedCancellation = new CancellationTokenSource();
        using var logger = new RefreshProjectionBarrierLogger(unusedCancellation);
        using var service = new LiveTvService(
            _mockClient.Object, _mockDispatcharrClient.Object,
            Mock.Of<IServerApplicationPaths>(item => item.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(), logger, store.Object);

        var playlist = Task.Run(() => service.GetM3UPlaylistAsync(CancellationToken.None));
        try
        {
            await loading.Task.WaitAsync(TimeSpan.FromSeconds(10));
            config.LiveChannelMode = LiveChannelSelectionMode.Custom;
            releaseLoad.TrySetResult();
            await logger.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        }
        finally
        {
            releaseLoad.TrySetResult();
            logger.Release.Set();
        }

        var result = await playlist;
        result.Should().Contain("Channel");
        var snapshotPath = Path.Combine(_tempPath, "xtream-library", "live-tv-channels.json");
        if (File.Exists(snapshotPath))
        {
            var snapshot = JsonConvert.DeserializeObject<LiveChannelSnapshot>(await File.ReadAllTextAsync(snapshotPath));
            snapshot!.ToChannels()!.Should().ContainSingle(channel => channel.StreamId == 11);
        }
    }

    [Fact]
    public async Task ScheduledAndManualCatalogRefreshShareAnInflightRequest()
    {
        Plugin.Instance.Configuration.EnableLiveTv = true;
        Plugin.Instance.Configuration.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockClient.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, CancellationToken token) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
                return new List<Category> { new() { CategoryId = 1, CategoryName = "Group" } };
            });
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 1, Name = "Channel" }]);

        var scheduled = _liveTvService.RefreshDueChannelsAsync(CancellationToken.None);
        await started.Task;
        var manual = _liveTvService.RefreshChannelsAsync(CancellationToken.None);
        release.SetResult();
        await scheduled;
        await manual;

        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ScheduledAndManualMultiProviderRefreshShareCompletedAndInflightCatalogs()
    {
        using var fixture = await CreateCatalogBatchFixtureAsync();
        var (service, handler, logger) = (fixture.Service, fixture.Handler, fixture.Logger);

        var scheduled = service.RefreshDueChannelsAsync(CancellationToken.None);
        await handler.SecondProviderStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var manual = service.RefreshChannelsAsync(CancellationToken.None);
        try
        {
            await logger.Joined.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            handler.ReleaseSecondProvider.TrySetResult();
        }

        await scheduled;
        await manual;
        (handler.Attempts("first-batch.invalid", "get_live_categories"),
            handler.Attempts("first-batch.invalid", "get_live_streams"),
            handler.Attempts("second-batch.invalid", "get_live_categories"),
            handler.Attempts("second-batch.invalid", "get_live_streams")).Should().Be((1, 1, 1, 1));

        await service.RefreshChannelsAsync(CancellationToken.None);
        handler.Attempts("first-batch.invalid", "get_live_categories").Should().Be(2);
        handler.Attempts("first-batch.invalid", "get_live_streams").Should().Be(2);
        handler.Attempts("second-batch.invalid", "get_live_categories").Should().Be(2);
        handler.Attempts("second-batch.invalid", "get_live_streams").Should().Be(2);
    }

    [Fact]
    public async Task ManualRefreshStillForcesProviderSkippedAsFreshByScheduledBatch()
    {
        using var fixture = await CreateCatalogBatchFixtureAsync();
        var key = LiveTvService.BuildLiveChannelCatalogStorageKey(fixture.First);
        var fresh = await fixture.Store.LoadAsync(key, CancellationToken.None);
        fresh.Should().NotBeNull();
        fresh!.CreatedAt = DateTime.UtcNow;
        await fixture.Store.SaveAsync(fresh, CancellationToken.None);

        var scheduled = fixture.Service.RefreshDueChannelsAsync(CancellationToken.None);
        await fixture.Handler.SecondProviderStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var manual = fixture.Service.RefreshChannelsAsync(CancellationToken.None);
        await fixture.Logger.Joined.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Handler.ReleaseSecondProvider.TrySetResult();
        await scheduled;
        await manual;

        fixture.Handler.Attempts("first-batch.invalid", "get_live_categories").Should().Be(1);
        fixture.Handler.Attempts("first-batch.invalid", "get_live_streams").Should().Be(1);
        fixture.Handler.Attempts("second-batch.invalid", "get_live_categories").Should().Be(1);
        fixture.Handler.Attempts("second-batch.invalid", "get_live_streams").Should().Be(1);
    }

    [Fact]
    public async Task CancellingManualBatchWaitDoesNotCancelScheduledRefresh()
    {
        using var fixture = await CreateCatalogBatchFixtureAsync();
        using var cancellation = new CancellationTokenSource();
        var scheduled = fixture.Service.RefreshDueChannelsAsync(CancellationToken.None);
        await fixture.Handler.SecondProviderStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var manual = fixture.Service.RefreshChannelsAsync(cancellation.Token);
        await fixture.Logger.Joined.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        await FluentActions.Awaiting(() => manual).Should().ThrowAsync<OperationCanceledException>();
        fixture.Handler.ReleaseSecondProvider.TrySetResult();
        await scheduled;

        fixture.Handler.Attempts("first-batch.invalid", "get_live_categories").Should().Be(1);
        fixture.Handler.Attempts("first-batch.invalid", "get_live_streams").Should().Be(1);
        fixture.Handler.Attempts("second-batch.invalid", "get_live_categories").Should().Be(1);
        fixture.Handler.Attempts("second-batch.invalid", "get_live_streams").Should().Be(1);
    }

    [Fact]
    public async Task CancelledScheduledBatchAllowsManualRetryOfOnlyUnfinishedProvider()
    {
        using var fixture = await CreateCatalogBatchFixtureAsync();
        using var cancellation = new CancellationTokenSource();
        var scheduled = fixture.Service.RefreshDueChannelsAsync(cancellation.Token);
        await fixture.Handler.SecondProviderStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var manual = fixture.Service.RefreshChannelsAsync(CancellationToken.None);
        await fixture.Logger.Joined.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        await FluentActions.Awaiting(() => scheduled).Should().ThrowAsync<OperationCanceledException>();
        fixture.Handler.ReleaseSecondProvider.TrySetResult();
        await manual;

        fixture.Handler.Attempts("first-batch.invalid", "get_live_categories").Should().Be(1);
        fixture.Handler.Attempts("first-batch.invalid", "get_live_streams").Should().Be(1);
        fixture.Handler.Attempts("second-batch.invalid", "get_live_categories").Should().Be(2);
        fixture.Handler.Attempts("second-batch.invalid", "get_live_streams").Should().Be(1);
    }

    [Fact]
    public async Task FailedProviderIsNotRetriedByOverlappingManualBatch()
    {
        using var fixture = await CreateCatalogBatchFixtureAsync();
        fixture.Handler.SecondProviderStatus = HttpStatusCode.BadGateway;
        var scheduled = fixture.Service.RefreshDueChannelsAsync(CancellationToken.None);
        await fixture.Handler.SecondProviderStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var manual = fixture.Service.RefreshChannelsAsync(CancellationToken.None);
        await fixture.Logger.Joined.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.Handler.ReleaseSecondProvider.TrySetResult();

        await FluentActions.Awaiting(() => scheduled).Should().ThrowAsync<InvalidOperationException>();
        (await FluentActions.Awaiting(() => manual).Should().ThrowAsync<HttpRequestException>())
            .Which.StatusCode.Should().Be(HttpStatusCode.BadGateway);
        fixture.Handler.Attempts("first-batch.invalid", "get_live_categories").Should().Be(1);
        fixture.Handler.Attempts("first-batch.invalid", "get_live_streams").Should().Be(1);
        fixture.Handler.Attempts("second-batch.invalid", "get_live_categories").Should().Be(1);
        fixture.Handler.Attempts("second-batch.invalid", "get_live_streams").Should().Be(0);
    }

    [Fact]
    public async Task EmptyProviderIsNotRetriedByOverlappingManualBatch()
    {
        using var fixture = await CreateCatalogBatchFixtureAsync();
        fixture.Handler.FirstProviderEmpty = true;
        var scheduled = fixture.Service.RefreshDueChannelsAsync(CancellationToken.None);
        await fixture.Handler.SecondProviderStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var manual = fixture.Service.RefreshChannelsAsync(CancellationToken.None);
        try
        {
            await fixture.Logger.Joined.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            fixture.Handler.ReleaseSecondProvider.TrySetResult();
        }

        await FluentActions.Awaiting(() => scheduled).Should().ThrowAsync<InvalidOperationException>();
        await FluentActions.Awaiting(() => manual).Should().ThrowAsync<InvalidDataException>();
        fixture.Handler.Attempts("first-batch.invalid", "get_live_categories").Should().Be(1);
        fixture.Handler.Attempts("first-batch.invalid", "get_live_streams").Should().Be(1);
        fixture.Handler.Attempts("second-batch.invalid", "get_live_categories").Should().Be(1);
        fixture.Handler.Attempts("second-batch.invalid", "get_live_streams").Should().Be(1);
        (await fixture.Store.LoadAsync(LiveTvService.BuildLiveChannelCatalogStorageKey(fixture.First), CancellationToken.None))!
            .Channels.Keys.Should().Equal(1);
        (await fixture.Store.LoadAsync(
            LiveTvService.BuildLiveChannelCatalogStorageKey(Plugin.Instance.Configuration.Providers[1]), CancellationToken.None))!
            .Channels.Keys.Should().Equal(2);
    }

    [Fact]
    public async Task ChangedCredentialsAreNotReusedFromOverlappingScheduledBatch()
    {
        using var fixture = await CreateCatalogBatchFixtureAsync();
        var originalKey = LiveTvService.BuildLiveChannelCatalogStorageKey(fixture.First);
        var scheduled = fixture.Service.RefreshDueChannelsAsync(CancellationToken.None);
        await fixture.Handler.SecondProviderStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var manual = fixture.Service.RefreshChannelsAsync(CancellationToken.None);
        await fixture.Logger.Joined.Task.WaitAsync(TimeSpan.FromSeconds(10));
        fixture.First.Password = "different-synthetic-password";
        var changedKey = LiveTvService.BuildLiveChannelCatalogStorageKey(fixture.First);
        fixture.Handler.ReleaseSecondProvider.TrySetResult();

        await FluentActions.Awaiting(() => scheduled).Should().ThrowAsync<InvalidOperationException>();
        await manual;
        originalKey.Should().NotBe(changedKey);
        (await fixture.Store.LoadAsync(originalKey, CancellationToken.None)).Should().NotBeNull();
        (await fixture.Store.LoadAsync(changedKey, CancellationToken.None)).Should().NotBeNull();
        fixture.Handler.Attempts("first-batch.invalid", "get_live_categories").Should().Be(2);
        fixture.Handler.Attempts("first-batch.invalid", "get_live_streams").Should().Be(2);
        fixture.Handler.Attempts("second-batch.invalid", "get_live_categories").Should().Be(1);
        fixture.Handler.Attempts("second-batch.invalid", "get_live_streams").Should().Be(1);
    }

    [Fact]
    public void GetCreds_SnapshotsEachProvidersRequestSettings()
    {
        var first = Plugin.Instance.Configuration.Providers[0];
        first.TimeoutSeconds = 30;
        first.RequestDelayMs = 10;
        first.SyncParallelism = 2;
        var second = TestDataBuilder.CreateProviderConfig(baseUrl: "http://other-provider.test");
        second.TimeoutSeconds = 90;
        second.RequestDelayMs = 50;
        second.SyncParallelism = 3;
        Plugin.Instance.Configuration.Providers.Add(second);

        var firstConnection = Plugin.Instance.GetCreds(0);
        var secondConnection = Plugin.Instance.GetCreds(1);
        var syncConnection = Plugin.CreateProviderConnection(first);
        first.TimeoutSeconds = 120;
        first.RequestDelayMs = 100;
        first.SyncParallelism = 9;

        firstConnection.RequestPolicy!.Timeout.Should().Be(TimeSpan.FromSeconds(30));
        firstConnection.RequestPolicy.RequestDelayMs.Should().Be(10);
        firstConnection.RequestPolicy.MaxConcurrency.Should().Be(2);
        syncConnection.RequestPolicy!.ProviderKey.Should().Be(firstConnection.RequestPolicy.ProviderKey);
        syncConnection.RequestPolicy.MaxConcurrency.Should().Be(2);
        syncConnection.RequestPolicy.Timeout.Should().Be(TimeSpan.FromSeconds(30));
        syncConnection.RequestPolicy.RequestDelayMs.Should().Be(10);
        secondConnection.RequestPolicy!.Timeout.Should().Be(TimeSpan.FromSeconds(90));
        secondConnection.RequestPolicy.RequestDelayMs.Should().Be(50);
        secondConnection.RequestPolicy.MaxConcurrency.Should().Be(3);
    }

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

        result[0].Id.Should().Be(NativeId(100));
        result[0].TunerChannelId.Should().Be("xtream_100");
        result[0].Name.Should().Be("BBC One");
        result[0].Number.Should().Be("1");
        result[0].ImageUrl.Should().Be("http://logo.com/bbc.png");

        result[1].Id.Should().Be(NativeId(200));
        result[1].TunerChannelId.Should().Be("xtream_200");
        result[1].Name.Should().Be("CNN");
        result[1].Number.Should().Be("2");
        result[1].ImageUrl.Should().BeNull();

        // Local-path logo is rewritten to the ChannelLogo proxy endpoint (issue #53).
        result[2].Id.Should().Be(NativeId(300));
        result[2].TunerChannelId.Should().Be("xtream_300");
        result[2].ImageUrl.Should().Be("http://127.0.0.1:8096/XtreamLibrary/ChannelLogo/300");
    }

    [Fact]
    public async Task RepeatedTunerGuideAndPlaybackRequests_UseCatalogWithoutRefetch()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.EnableEpg = true;
        config.EpgCacheMinutes = 15;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var start = DateTime.UtcNow.AddMinutes(-10).ToString("yyyyMMddHHmmss +0000", System.Globalization.CultureInfo.InvariantCulture);
        var stop = DateTime.UtcNow.AddMinutes(50).ToString("yyyyMMddHHmmss +0000", System.Globalization.CultureInfo.InvariantCulture);
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Name = "News", EpgChannelId = "guide.id" } });
        _mockClient.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync($"<tv><channel id=\"guide.id\"><display-name>News</display-name></channel><programme channel=\"guide.id\" start=\"{start}\" stop=\"{stop}\"><title>News programme</title></programme></tv>");

        (await _tunerHost.GetChannels(false, CancellationToken.None)).Should().HaveCount(1);
        _mockClient.Invocations.Clear();

        (await _tunerHost.GetChannels(false, CancellationToken.None)).Should().HaveCount(1);
        (await _tunerHost.GetChannels(false, CancellationToken.None)).Should().HaveCount(1);
        (await _liveTvService.GetXmltvEpgAsync(CancellationToken.None)).Should().Contain("News programme");
        (await _liveTvService.GetXmltvEpgAsync(CancellationToken.None)).Should().Contain("News programme");
        var playback = await _tunerHost.GetChannelStreamMediaSources(NativeId(1), CancellationToken.None);
        playback.Should().ContainSingle();
        playback[0].Path.Should().Contain("/1.");

        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockClient.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockClient.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockClient.VerifySet(c => c.Timeout = It.IsAny<TimeSpan>(), Times.Never);
    }

    [Fact]
    public async Task ColdGuideRequest_CachesGuideAfterCatalogIsFetched()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableEpg = true;
        config.EpgCacheMinutes = 15;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var start = DateTime.UtcNow.AddMinutes(-10).ToString("yyyyMMddHHmmss +0000", System.Globalization.CultureInfo.InvariantCulture);
        var stop = DateTime.UtcNow.AddMinutes(50).ToString("yyyyMMddHHmmss +0000", System.Globalization.CultureInfo.InvariantCulture);
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Name = "News", EpgChannelId = "guide.id" } });
        _mockClient.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync($"<tv><programme channel=\"guide.id\" start=\"{start}\" stop=\"{stop}\"><title>News programme</title></programme></tv>");

        (await _liveTvService.GetXmltvEpgAsync(CancellationToken.None)).Should().Contain("News programme");
        (await _liveTvService.GetXmltvEpgAsync(CancellationToken.None)).Should().Contain("News programme");

        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockClient.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TitlelessInitialProviderGuideUsesJsonFallbackAcrossRestart()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableEpg = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var now = DateTimeOffset.UtcNow;
        var start = now.AddMinutes(-10).ToString("yyyyMMddHHmmss +0000", System.Globalization.CultureInfo.InvariantCulture);
        var stop = now.AddMinutes(50).ToString("yyyyMMddHHmmss +0000", System.Globalization.CultureInfo.InvariantCulture);
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 1, Name = "News", EpgChannelId = "guide.id" }]);
        _mockClient.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync($"<tv><programme channel=\"guide.id\" start=\"{start}\" stop=\"{stop}\"><title> </title></programme></tv>");
        _mockClient.Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EpgListings
            {
                Listings = [new EpgProgram { Title = "RmFsbGJhY2sgc2hvdw==", StartTimestamp = now.AddMinutes(-10).ToUnixTimeSeconds(), StopTimestamp = now.AddMinutes(50).ToUnixTimeSeconds() }],
            });

        (await _liveTvService.GetXmltvEpgAsync(CancellationToken.None)).Should().Contain("Fallback show");
        using var restarted = new LiveTvService(
            _mockClient.Object, _mockDispatcharrClient.Object,
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(), NullLogger<LiveTvService>.Instance);
        (await restarted.GetXmltvEpgAsync(CancellationToken.None)).Should().Contain("Fallback show");
        _mockClient.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockClient.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PartiallyValidFeedWithOnlyTitlelessCurrentProgrammeUsesFallback()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableEpg = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var now = DateTimeOffset.UtcNow;
        static string Stamp(DateTimeOffset value) => value.ToString("yyyyMMddHHmmss +0000", System.Globalization.CultureInfo.InvariantCulture);
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 1, Name = "News", EpgChannelId = "guide.id" }]);
        _mockClient.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync($"<tv><programme channel=\"guide.id\" start=\"{Stamp(now.AddHours(-3))}\" stop=\"{Stamp(now.AddHours(-2))}\"><title>Past</title></programme><programme channel=\"guide.id\" start=\"{Stamp(now.AddMinutes(-10))}\" stop=\"{Stamp(now.AddMinutes(50))}\" /></tv>");
        _mockClient.Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EpgListings
            {
                Listings = [new EpgProgram { Title = "RmFsbGJhY2sgc2hvdw==", StartTimestamp = now.AddMinutes(-10).ToUnixTimeSeconds(), StopTimestamp = now.AddMinutes(50).ToUnixTimeSeconds() }],
            });

        var guide = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        guide.Descendants("programme").Should().ContainSingle()
            .Which.Element("title")!.Value.Should().Be("Fallback show");
        _mockClient.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockClient.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProviderGuideCacheSurvivesConcurrentBuildsCatalogRefreshAndProviderReorder()
    {
        var config = Plugin.Instance.Configuration;
        var first = config.Providers[0];
        first.BaseUrl = "http://first.invalid";
        var second = TestDataBuilder.CreateProviderConfig(baseUrl: "http://second.invalid");
        config.Providers.Add(second);
        config.EnableLiveTv = true;
        config.EnableEpg = true;
        config.EpgCacheMinutes = 0;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var now = DateTimeOffset.UtcNow;
        var start = now.AddMinutes(-5).ToString("yyyyMMddHHmmss +0000", System.Globalization.CultureInfo.InvariantCulture);
        var stop = now.AddDays(2).ToString("yyyyMMddHHmmss +0000", System.Globalization.CultureInfo.InvariantCulture);
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Name = "News", EpgChannelId = "shared" } });
        _mockClient.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 1, CategoryName = "News" } });
        _mockClient.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, CancellationToken _) =>
                $"<tv><programme channel=\"shared\" start=\"{start}\" stop=\"{stop}\"><title>{(connection.BaseUrl == first.BaseUrl ? "First" : "Second")}</title></programme></tv>");

        static Dictionary<string, string> Programmes(string xml)
            => XDocument.Parse(xml).Descendants("programme").ToDictionary(
                element => element.Attribute("channel")!.Value,
                element => element.Element("title")!.Value);

        var guides = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => _liveTvService.GetXmltvEpgAsync(CancellationToken.None)));
        foreach (var guide in guides)
        {
            Programmes(guide).Should().Contain("xtream_1", "First").And.Contain("xtream_1_1", "Second");
        }

        await _liveTvService.RefreshChannelsAsync(CancellationToken.None);
        Programmes(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None))
            .Should().Contain("xtream_1", "First").And.Contain("xtream_1_1", "Second");

        config.Providers.Reverse();
        using var restarted = new LiveTvService(
            _mockClient.Object, _mockDispatcharrClient.Object,
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(), NullLogger<LiveTvService>.Instance);
        Programmes(await restarted.GetXmltvEpgAsync(CancellationToken.None))
            .Should().Contain("xtream_1", "Second").And.Contain("xtream_1_1", "First");

        _mockClient.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        _mockClient.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        restarted.InvalidateCache(refreshProviderEpg: true);
        Programmes(await restarted.GetXmltvEpgAsync(CancellationToken.None))
            .Should().Contain("xtream_1", "Second").And.Contain("xtream_1_1", "First");
        _mockClient.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(4));
    }

    [Fact]
    public async Task ProviderReorderDuringGuideFetchDoesNotCrossProgrammeIdentity()
    {
        var config = Plugin.Instance.Configuration;
        var first = config.Providers[0];
        first.BaseUrl = "http://first.invalid";
        config.Providers.Add(TestDataBuilder.CreateProviderConfig(baseUrl: "http://second.invalid"));
        config.EnableLiveTv = true;
        config.EnableEpg = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var now = DateTimeOffset.UtcNow;
        var start = now.AddMinutes(-5).ToString("yyyyMMddHHmmss +0000", System.Globalization.CultureInfo.InvariantCulture);
        var stop = now.AddDays(1).ToString("yyyyMMddHHmmss +0000", System.Globalization.CultureInfo.InvariantCulture);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = 0;
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Name = "News", EpgChannelId = "shared" } });
        _mockClient.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo connection, CancellationToken token) =>
            {
                if (Interlocked.Exchange(ref blocked, 1) == 0)
                {
                    started.SetResult();
                    await release.Task.WaitAsync(token);
                }

                var title = connection.BaseUrl == first.BaseUrl ? "First" : "Second";
                return $"<tv><programme channel=\"shared\" start=\"{start}\" stop=\"{stop}\"><title>{title}</title></programme></tv>";
            });

        var oldBuild = _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        config.Providers.Reverse();
        release.SetResult();
        await FluentActions.Awaiting(() => oldBuild).Should().ThrowAsync<InvalidOperationException>();

        var programmes = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None))
            .Descendants("programme").ToDictionary(element => element.Attribute("channel")!.Value, element => element.Element("title")!.Value);
        programmes.Should().Contain("xtream_1", "Second").And.Contain("xtream_1_1", "First");
    }

    [Fact]
    public async Task ProviderXmltvReorderAndReturnRetainsProjectionIdentity()
    {
        var config = Plugin.Instance.Configuration;
        var first = config.Providers[0];
        first.BaseUrl = "http://first.invalid";
        config.Providers.Add(TestDataBuilder.CreateProviderConfig(baseUrl: "http://second.invalid"));
        config.EnableLiveTv = true;
        config.EnableEpg = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new ConcurrentQueue<string>();
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, CancellationToken _) =>
                [new LiveStreamInfo { StreamId = connection.BaseUrl == first.BaseUrl ? 100 : 200, Name = "News", EpgChannelId = "shared" }]);
        _mockClient.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo connection, CancellationToken token) =>
            {
                requests.Enqueue(connection.BaseUrl);
                if (connection.BaseUrl == first.BaseUrl)
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(token);
                }

                var now = DateTimeOffset.UtcNow;
                var start = now.AddMinutes(-5).ToString("yyyyMMddHHmmss +0000", System.Globalization.CultureInfo.InvariantCulture);
                var stop = now.AddHours(1).ToString("yyyyMMddHHmmss +0000", System.Globalization.CultureInfo.InvariantCulture);
                return $"<tv><programme channel=\"shared\" start=\"{start}\" stop=\"{stop}\"><title>{connection.BaseUrl}</title></programme></tv>";
            });

        var guideTask = _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            config.Providers.Reverse();
            config.Providers.Reverse();
        }
        finally
        {
            release.TrySetResult();
        }

        var programmes = XDocument.Parse(await guideTask).Descendants("programme").ToDictionary(
            item => item.Attribute("channel")!.Value, item => item.Element("title")!.Value);
        programmes.Should().Contain("xtream_100", "http://first.invalid")
            .And.Contain("xtream_1_200", "http://second.invalid");
        requests.Should().Equal("http://first.invalid", "http://second.invalid");
        _mockClient.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ProviderRemovalOrCredentialChangeDuringXmltvFetchRejectsGuide(int change)
    {
        var config = Plugin.Instance.Configuration;
        var first = config.Providers[0];
        first.BaseUrl = "http://first.invalid";
        first.Username = "first-user";
        first.Password = "first-password";
        config.Providers.Add(TestDataBuilder.CreateProviderConfig(baseUrl: "http://second.invalid"));
        config.EnableLiveTv = true;
        config.EnableEpg = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ConnectionInfo? requested = null;
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 1, Name = "News", EpgChannelId = "shared" }]);
        _mockClient.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo connection, CancellationToken token) =>
            {
                requested = connection;
                started.TrySetResult();
                await release.Task.WaitAsync(token);
                return "<tv></tv>";
            });

        var guide = _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (change == 1)
            {
                config.Providers.RemoveAt(0);
            }
            else if (change == 2)
            {
                config.Providers.Clear();
            }
            else
            {
                first.Password = "new-password";
            }
        }
        finally
        {
            release.TrySetResult();
        }

        await FluentActions.Awaiting(() => guide).Should().ThrowAsync<InvalidOperationException>();
        requested.Should().NotBeNull();
        requested!.BaseUrl.Should().Be("http://first.invalid");
        requested.UserName.Should().Be("first-user");
        requested.Password.Should().Be("first-password");
        _mockClient.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CatalogRefreshDuringGuideFetchRejectsOldProjection()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableEpg = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var streamId = 1;
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new List<LiveStreamInfo> { new() { StreamId = streamId, Name = "News", EpgChannelId = "shared" } });
        _mockClient.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 1, CategoryName = "News" } });
        _mockClient.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, CancellationToken token) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
                var now = DateTimeOffset.UtcNow;
                var start = now.AddMinutes(-5).ToString("yyyyMMddHHmmss +0000", System.Globalization.CultureInfo.InvariantCulture);
                var stop = now.AddHours(1).ToString("yyyyMMddHHmmss +0000", System.Globalization.CultureInfo.InvariantCulture);
                return $"<tv><programme channel=\"shared\" start=\"{start}\" stop=\"{stop}\"><title>News</title></programme></tv>";
            });

        var oldGuide = _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            streamId = 2;
            await _liveTvService.RefreshChannelsAsync(CancellationToken.None);
        }
        finally
        {
            release.TrySetResult();
        }

        await FluentActions.Awaiting(() => oldGuide).Should().ThrowAsync<InvalidOperationException>();
        var channels = XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None))
            .Descendants("channel").Select(element => element.Attribute("id")!.Value);
        channels.Should().Equal("xtream_2");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectedGuideBuildPreservesPreviouslyCachedGuide(bool newScopeAtStart)
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableEpg = false;
        config.EpgCacheMinutes = 60;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 1, Name = "News" }]);
        var oldPassword = config.Providers[0].Password;
        if (newScopeAtStart)
        {
            await _liveTvService.GetFilteredChannelsAsync(CancellationToken.None);
            config.Providers[0].Password = "changed-password";
            await _liveTvService.GetFilteredChannelsAsync(CancellationToken.None);
            config.Providers[0].Password = oldPassword;
        }

        var cacheNow = DateTime.UtcNow;
        _liveTvService.EpgCacheUtcNow = () => cacheNow;
        var original = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        cacheNow = cacheNow.AddHours(2);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        _liveTvService.EpgUtcNow = () =>
        {
            started.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("Guide barrier timed out.");
            }

            return DateTimeOffset.UtcNow;
        };
        if (newScopeAtStart)
        {
            config.Providers[0].Password = "changed-password";
        }

        var stale = Task.Run(() => _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            config.Providers[0].Password = newScopeAtStart ? oldPassword : "changed-password";
        }
        finally
        {
            release.Set();
        }

        await FluentActions.Awaiting(() => stale).Should().ThrowAsync<InvalidOperationException>();
        config.Providers[0].Password = oldPassword;
        cacheNow = cacheNow.AddHours(-2);
        var cached = await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        ReferenceEquals(cached, original).Should().BeTrue("a rejected build must not discard the previously cached guide");
    }

    [Fact]
    public async Task ConfigurationChangeDuringCachedGuideReadDoesNotReturnOldIdentity()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableEpg = false;
        config.EpgCacheMinutes = 60;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 1, Name = "News" }]);
        await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        _liveTvService.EpgCacheUtcNow = () =>
        {
            started.TrySetResult();
            if (!release.Wait(TimeSpan.FromSeconds(10)))
            {
                throw new TimeoutException("Cached guide barrier timed out.");
            }

            return DateTime.UtcNow;
        };
        var cachedRead = Task.Run(() => _liveTvService.GetXmltvEpgAsync(CancellationToken.None));
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            config.Providers[0].Password = "new-password";
        }
        finally
        {
            release.Set();
        }

        await FluentActions.Awaiting(() => cachedRead).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task GuideFallback_ProviderReorderAndReturnKeepsProjectionCredentials()
    {
        var config = Plugin.Instance.Configuration;
        var first = config.Providers[0];
        first.BaseUrl = "http://first.invalid";
        config.Providers.Add(TestDataBuilder.CreateProviderConfig(baseUrl: "http://second.invalid"));
        config.EnableLiveTv = true;
        config.EnableEpg = true;
        config.EpgParallelism = 1;
        config.EnableCatchup = true;
        config.ShowCatchupInJellyfin = true;
        config.CatchupDays = 7;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var providerKeys = LiveTvService.BuildCatchupProviderIdentities(config);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new ConcurrentDictionary<int, string>();
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, CancellationToken _) => new List<LiveStreamInfo>
            {
                new() { StreamId = connection.BaseUrl == first.BaseUrl ? 100 : 200, Name = "News", TvArchive = true, TvArchiveDuration = 3 },
            });
        _mockClient.Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo connection, int streamId, CancellationToken token) =>
            {
                requests[streamId] = connection.BaseUrl;
                if (streamId == 100)
                {
                    firstStarted.TrySetResult();
                    await firstRelease.Task.WaitAsync(token);
                }
                else
                {
                    secondStarted.TrySetResult();
                    await secondRelease.Task.WaitAsync(token);
                }

                var now = DateTimeOffset.UtcNow;
                return new EpgListings
                {
                    Listings = [new EpgProgram { Title = connection.BaseUrl, StartTimestamp = now.AddMinutes(-5).ToUnixTimeSeconds(), StopTimestamp = now.AddHours(1).ToUnixTimeSeconds() }],
                };
            });

        var guide = _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            config.Providers.Reverse();
            firstRelease.TrySetResult();
            await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            config.Providers.Reverse();
        }
        finally
        {
            firstRelease.TrySetResult();
            secondRelease.TrySetResult();
        }

        var programmes = XDocument.Parse(await guide).Descendants("programme").ToDictionary(
            item => item.Attribute("channel")!.Value,
            item => item.Element("title")!.Value);
        requests[100].Should().Be("http://first.invalid");
        requests[200].Should().Be("http://second.invalid");
        programmes.Should().Contain("xtream_100", "http://first.invalid")
            .And.Contain("xtream_1_200", "http://second.invalid");
        var historyA = await _liveTvService.CatchupHistory.LoadAsync(providerKeys[0], 100, CancellationToken.None);
        var historyB = await _liveTvService.CatchupHistory.LoadAsync(providerKeys[1], 200, CancellationToken.None);
        historyA.Select(entry => entry.Title).Should().Equal("http://first.invalid");
        historyB.Select(entry => entry.Title).Should().Equal("http://second.invalid");
        (await _liveTvService.CatchupHistory.LoadAsync(providerKeys[0], 200, CancellationToken.None)).Should().BeEmpty();
        (await _liveTvService.CatchupHistory.LoadAsync(providerKeys[1], 100, CancellationToken.None)).Should().BeEmpty();
        _mockClient.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task CatchupHistory_SameHostAndUsernameWithDifferentCredentialsDoesNotMixAccounts()
    {
        var config = Plugin.Instance.Configuration;
        var first = config.Providers[0];
        first.BaseUrl = "http://shared.invalid";
        first.Username = "shared-user";
        first.Password = "first-password";
        var second = TestDataBuilder.CreateProviderConfig(baseUrl: first.BaseUrl, username: first.Username, password: "second-password");
        config.Providers.Add(second);
        config.EnableLiveTv = true;
        config.EnableEpg = true;
        config.EnableCatchup = true;
        config.ShowCatchupInJellyfin = true;
        config.CatchupDays = 7;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 7, Name = "News", TvArchive = true, TvArchiveDuration = 3 }]);
        _mockClient.Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 7, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, int _, CancellationToken _) =>
            {
                var now = DateTimeOffset.UtcNow;
                var title = connection.Password == "first-password" ? "First account" : "Second account";
                return new EpgListings
                {
                    Listings = [new EpgProgram { Title = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(title)), StartTimestamp = now.AddMinutes(-5).ToUnixTimeSeconds(), StopTimestamp = now.AddMinutes(30).ToUnixTimeSeconds() }],
                };
            });

        await _liveTvService.GetXmltvEpgAsync(CancellationToken.None);
        var keys = LiveTvService.BuildCatchupProviderIdentities(config);
        var firstHistory = await _liveTvService.CatchupHistory.LoadAsync(keys[0], 7, CancellationToken.None);
        var secondHistory = await _liveTvService.CatchupHistory.LoadAsync(keys[1], 7, CancellationToken.None);
        firstHistory.Select(entry => entry.Title).Should().Equal("First account");
        secondHistory.Select(entry => entry.Title).Should().Equal("Second account");
    }

    [Fact]
    public async Task CatchupHistoryCleanup_UsesQualifiedLocalCatalogsAcrossReorderAndCredentialChange()
    {
        var config = Plugin.Instance.Configuration;
        var first = config.Providers[0];
        first.BaseUrl = "http://shared.invalid";
        first.Password = "first-password";
        var second = TestDataBuilder.CreateProviderConfig(baseUrl: first.BaseUrl, username: first.Username, password: "second-password");
        config.Providers.Add(second);
        config.CatchupDays = 10;
        var identities = LiveTvService.BuildCatchupProviderIdentities(config);
        var paths = Mock.Of<IServerApplicationPaths>(item => item.DataPath == _tempPath);
        var store = new LiveChannelCatalogStore(paths, NullLogger<LiveChannelCatalogStore>.Instance);
        foreach (var (provider, days) in new[] { (first, 2), (second, 10) })
        {
            var catalog = LiveChannelCatalogSnapshot.FromListings(
                LiveTvService.BuildLiveChannelCatalogStorageKey(provider),
                [new Category { CategoryId = 1, CategoryName = "News" }],
                [new LiveStreamInfo { StreamId = 7, Name = "News", TvArchive = true, TvArchiveDuration = days }],
                provider.Username,
                provider.Password);
            await store.SaveAsync(catalog);
        }

        var now = DateTimeOffset.UtcNow;
        var entry = new CatchupHistoryEntry(now.AddDays(-6).ToUnixTimeSeconds(), now.AddDays(-5).ToUnixTimeSeconds(), "history", string.Empty);
        await _liveTvService.CatchupHistory.RecordAsync(
            [new CatchupHistoryPull(identities[0], 7, 10, [entry]), new CatchupHistoryPull(identities[1], 7, 10, [entry])],
            now, false, CancellationToken.None);
        config.Providers.Reverse();

        await _liveTvService.CleanupCatchupHistoryAsync(CancellationToken.None);

        (await _liveTvService.CatchupHistory.LoadAsync(identities[0], 7, CancellationToken.None)).Should().BeEmpty();
        (await _liveTvService.CatchupHistory.LoadAsync(identities[1], 7, CancellationToken.None)).Should().Equal(entry);
        second.Password = "new-password";
        await _liveTvService.CleanupCatchupHistoryAsync(CancellationToken.None);
        (await _liveTvService.CatchupHistory.LoadAsync(identities[1], 7, CancellationToken.None)).Should().Equal(entry);
        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatchupHistoryCleanup_PreservesActiveHistoryWithoutFreshCatalog(bool staleCatalog)
    {
        var config = Plugin.Instance.Configuration;
        var provider = config.Providers[0];
        var identity = LiveTvService.BuildCatchupProviderIdentities(config)[0];
        if (staleCatalog)
        {
            var paths = Mock.Of<IServerApplicationPaths>(item => item.DataPath == _tempPath);
            var store = new LiveChannelCatalogStore(paths, NullLogger<LiveChannelCatalogStore>.Instance);
            var catalog = LiveChannelCatalogSnapshot.FromListings(
                LiveTvService.BuildLiveChannelCatalogStorageKey(provider),
                [new Category { CategoryId = 1, CategoryName = "News" }],
                [new LiveStreamInfo { StreamId = 7, Name = "News", TvArchive = true, TvArchiveDuration = 1 }],
                provider.Username,
                provider.Password);
            catalog.CreatedAt = DateTime.UtcNow.AddHours(-25);
            await store.SaveAsync(catalog);
        }

        var now = DateTimeOffset.UtcNow;
        var entry = new CatchupHistoryEntry(now.AddDays(-41).ToUnixTimeSeconds(), now.AddDays(-40).ToUnixTimeSeconds(), "history", string.Empty);
        await _liveTvService.CatchupHistory.RecordAsync(
            [new CatchupHistoryPull(identity, 7, 30, [entry])], now.AddDays(-40), false, CancellationToken.None);

        await _liveTvService.CleanupCatchupHistoryAsync(CancellationToken.None);

        (await _liveTvService.CatchupHistory.LoadAsync(identity, 7, CancellationToken.None)).Should().Equal(entry);
        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatchupHistoryCleanup_ConfigurationChangeDuringCatalogLoadCannotPruneOldAccount(bool restore)
    {
        var config = Plugin.Instance.Configuration;
        var provider = config.Providers[0];
        provider.Password = "first-password";
        config.CatchupDays = 2;
        var identity = LiveTvService.BuildCatchupProviderIdentities(config)[0];
        var catalog = LiveChannelCatalogSnapshot.FromListings(
            LiveTvService.BuildLiveChannelCatalogStorageKey(provider),
            [new Category { CategoryId = 1, CategoryName = "News" }],
            [new LiveStreamInfo { StreamId = 7, Name = "News", TvArchive = true, TvArchiveDuration = 2 }],
            provider.Username,
            provider.Password);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var store = new Mock<ILiveChannelCatalogStore>();
        store.Setup(item => item.LoadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken token) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
                return catalog;
            });
        var paths = Mock.Of<IServerApplicationPaths>(item => item.DataPath == _tempPath);
        using var service = new LiveTvService(
            _mockClient.Object, _mockDispatcharrClient.Object, paths,
            Mock.Of<IServerApplicationHost>(), NullLogger<LiveTvService>.Instance, store.Object);
        var now = DateTimeOffset.UtcNow;
        var entry = new CatchupHistoryEntry(now.AddDays(-6).ToUnixTimeSeconds(), now.AddDays(-5).ToUnixTimeSeconds(), "history", string.Empty);
        await service.CatchupHistory.RecordAsync([new CatchupHistoryPull(identity, 7, 10, [entry])], now, false, CancellationToken.None);
        var cleanup = service.CleanupCatchupHistoryAsync(CancellationToken.None);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            provider.Password = "changed-password";
            if (restore)
            {
                provider.Password = "first-password";
            }
        }
        finally
        {
            release.TrySetResult();
        }

        await cleanup;
        var retained = await service.CatchupHistory.LoadAsync(identity, 7, CancellationToken.None);
        if (restore)
        {
            retained.Should().BeEmpty();
        }
        else
        {
            retained.Should().Equal(entry);
        }

        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CatchupHistoryCleanup_CatalogRefreshDuringLoadRejectsStaleRetentionPlan()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.CatchupDays = 2;
        var provider = config.Providers[0];
        var identity = LiveTvService.BuildCatchupProviderIdentities(config)[0];
        var catalog = LiveChannelCatalogSnapshot.FromListings(
            LiveTvService.BuildLiveChannelCatalogStorageKey(provider),
            [new Category { CategoryId = 1, CategoryName = "News" }],
            [new LiveStreamInfo { StreamId = 7, Name = "News", TvArchive = true, TvArchiveDuration = 2 }],
            provider.Username,
            provider.Password);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int loads = 0;
        var store = new Mock<ILiveChannelCatalogStore>();
        store.Setup(item => item.LoadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken token) =>
            {
                if (Interlocked.Increment(ref loads) == 1)
                {
                    started.TrySetResult();
                    await release.Task.WaitAsync(token);
                }

                return catalog;
            });
        store.Setup(item => item.SaveAsync(It.IsAny<LiveChannelCatalogSnapshot>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockClient.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Category { CategoryId = 1, CategoryName = "News" }]);
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 7, Name = "News", TvArchive = true, TvArchiveDuration = 10 }]);
        var paths = Mock.Of<IServerApplicationPaths>(item => item.DataPath == _tempPath);
        using var service = new LiveTvService(
            _mockClient.Object, _mockDispatcharrClient.Object, paths,
            Mock.Of<IServerApplicationHost>(), NullLogger<LiveTvService>.Instance, store.Object);
        var now = DateTimeOffset.UtcNow;
        var entry = new CatchupHistoryEntry(now.AddDays(-6).ToUnixTimeSeconds(), now.AddDays(-5).ToUnixTimeSeconds(), "history", string.Empty);
        await service.CatchupHistory.RecordAsync([new CatchupHistoryPull(identity, 7, 10, [entry])], now, false, CancellationToken.None);
        var cleanup = service.CleanupCatchupHistoryAsync(CancellationToken.None);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await service.RefreshChannelsAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            service.CatalogGeneration.Should().BeGreaterThan(0);
        }
        finally
        {
            release.TrySetResult();
        }

        await cleanup;
        (await service.CatchupHistory.LoadAsync(identity, 7, CancellationToken.None)).Should().Equal(entry);
    }

    [Fact]
    public async Task CatchupPlayback_DoesNotLoadUnavailableUnrelatedProvider()
    {
        var config = Plugin.Instance.Configuration;
        var first = config.Providers[0];
        first.BaseUrl = "http://first.invalid";
        config.EnableLiveTv = true;
        config.EnableCatchup = true;
        config.ShowCatchupInJellyfin = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 7, Name = "News", TvArchive = true, TvArchiveDuration = 3 }]);
        _mockClient.Setup(c => c.GetUserAndServerInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlayerApi { ServerInfo = new ServerInfo { Timezone = "UTC" } });
        var catchup = new XtreamCatchupChannel(
            _liveTvService,
            new CatchupEpgCache(_mockClient.Object, NullLogger<CatchupEpgCache>.Instance),
            NullLogger<XtreamCatchupChannel>.Instance);
        var key = LiveTvService.BuildCatchupProviderIdentities(config)[0];
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var id = CatchupItemId.ForProgramme(key, 7, now - 3600, now - 1800);
        (await catchup.GetChannelItemMediaInfo(id, CancellationToken.None)).Should().ContainSingle();

        config.Providers.Add(TestDataBuilder.CreateProviderConfig(baseUrl: "http://unavailable.invalid"));
        _mockClient.Setup(c => c.GetLiveCategoryAsync(
                It.Is<ConnectionInfo>(connection => connection.BaseUrl == "http://unavailable.invalid"),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Synthetic provider outage"));

        (await catchup.GetChannelItemMediaInfo(id, CancellationToken.None)).Single().Path.Should().StartWith(first.BaseUrl);
        config.Providers.Reverse();
        (await catchup.GetChannelItemMediaInfo(id, CancellationToken.None)).Single().Path.Should().StartWith(first.BaseUrl);
        config.LiveChannelMode = LiveChannelSelectionMode.ExcludeSelected;
        config.ExcludedLiveStreamIds = [7];
        (await catchup.GetChannelItemMediaInfo(id, CancellationToken.None)).Should().BeEmpty();
        config.ExcludedLiveStreamIds = [];
        config.Providers.Remove(first);
        (await catchup.GetChannelItemMediaInfo(id, CancellationToken.None)).Should().BeEmpty();
        _mockClient.Verify(c => c.GetLiveCategoryAsync(
            It.Is<ConnectionInfo>(connection => connection.BaseUrl == "http://unavailable.invalid"),
            It.IsAny<CancellationToken>()), Times.Never);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(
            It.Is<ConnectionInfo>(connection => connection.BaseUrl == "http://unavailable.invalid"),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CatchupPlayback_RejectsUnknownAndAmbiguousProviderIdentityBeforeRequests()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableCatchup = true;
        config.ShowCatchupInJellyfin = true;
        var key = LiveTvService.BuildCatchupProviderIdentities(config)[0];
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var catchup = new XtreamCatchupChannel(
            _liveTvService,
            new CatchupEpgCache(_mockClient.Object, NullLogger<CatchupEpgCache>.Instance),
            NullLogger<XtreamCatchupChannel>.Instance);
        var unknown = CatchupItemId.ForProgramme("h2-" + new string('0', 64), 7, now - 3600, now - 1800);
        (await catchup.GetChannelItemMediaInfo(unknown, CancellationToken.None)).Should().BeEmpty();
        (await catchup.GetChannelItemMediaInfo("xcu|p|0|7|1|2", CancellationToken.None)).Should().BeEmpty();

        var duplicate = TestDataBuilder.CreateProviderConfig(baseUrl: "http://other.invalid");
        duplicate.ProviderId = config.Providers[0].ProviderId;
        config.Providers.Add(duplicate);
        var id = CatchupItemId.ForProgramme(key, 7, now - 3600, now - 1800);
        await FluentActions.Awaiting(() => catchup.GetChannelItemMediaInfo(id, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();
        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task CatchupPlayback_InFlightProviderAndScopeChangesRemainBoundToOwner(int change)
    {
        var config = Plugin.Instance.Configuration;
        var first = config.Providers[0];
        first.BaseUrl = "http://first.invalid";
        first.Password = "first-password";
        config.Providers.Add(TestDataBuilder.CreateProviderConfig(baseUrl: "http://unavailable.invalid"));
        config.EnableLiveTv = true;
        config.EnableCatchup = true;
        config.ShowCatchupInJellyfin = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        _mockClient.Setup(c => c.GetLiveCategoryAsync(
                It.Is<ConnectionInfo>(connection => connection.BaseUrl == "http://unavailable.invalid"),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Synthetic provider outage"));
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 7, Name = "News", TvArchive = true, TvArchiveDuration = 3 }]);
        var started = new TaskCompletionSource<ConnectionInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockClient.Setup(c => c.GetUserAndServerInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo connection, CancellationToken token) =>
            {
                started.TrySetResult(connection);
                await release.Task.WaitAsync(token);
                return new PlayerApi { ServerInfo = new ServerInfo { Timezone = "UTC" } };
            });
        var catchup = new XtreamCatchupChannel(
            _liveTvService,
            new CatchupEpgCache(_mockClient.Object, NullLogger<CatchupEpgCache>.Instance),
            NullLogger<XtreamCatchupChannel>.Instance);
        var key = LiveTvService.BuildCatchupProviderIdentities(config)[0];
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var playback = catchup.GetChannelItemMediaInfo(
            CatchupItemId.ForProgramme(key, 7, now - 3600, now - 1800), CancellationToken.None);
        try
        {
            var connection = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            connection.BaseUrl.Should().Be(first.BaseUrl);
            connection.Password.Should().Be("first-password");
            switch (change)
            {
                case 0:
                case 4:
                    config.Providers.Reverse();
                    if (change == 4)
                    {
                        config.Providers.Reverse();
                    }

                    break;
                case 1:
                case 5:
                    first.Password = "changed-password";
                    if (change == 5)
                    {
                        first.Password = "first-password";
                    }

                    break;
                case 2:
                    config.LiveChannelMode = LiveChannelSelectionMode.ExcludeSelected;
                    config.ExcludedLiveStreamIds = [7];
                    break;
                default:
                    config.Providers.Remove(first);
                    break;
            }
        }
        finally
        {
            release.TrySetResult();
        }

        if (change >= 4)
        {
            (await playback).Single().Path.Should().Contain("/first-password/");
        }
        else
        {
            await FluentActions.Awaiting(() => playback).Should().ThrowAsync<InvalidOperationException>();
        }

        _mockClient.Verify(c => c.GetLiveCategoryAsync(
            It.Is<ConnectionInfo>(connection => connection.BaseUrl == "http://unavailable.invalid"),
            It.IsAny<CancellationToken>()), Times.Never);
        _mockClient.Verify(c => c.GetUserAndServerInfoAsync(
            It.Is<ConnectionInfo>(connection => connection.BaseUrl == "http://unavailable.invalid"),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CatchupPlayback_RejectsCatalogGenerationChangeDuringClockRequest()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableCatchup = true;
        config.ShowCatchupInJellyfin = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        _mockClient.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Category { CategoryId = 1, CategoryName = "News" }]);
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 7, Name = "News", TvArchive = true, TvArchiveDuration = 3 }]);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockClient.Setup(c => c.GetUserAndServerInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, CancellationToken token) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
                return new PlayerApi { ServerInfo = new ServerInfo { Timezone = "UTC" } };
            });
        var catchup = new XtreamCatchupChannel(
            _liveTvService,
            new CatchupEpgCache(_mockClient.Object, NullLogger<CatchupEpgCache>.Instance),
            NullLogger<XtreamCatchupChannel>.Instance);
        var key = LiveTvService.BuildCatchupProviderIdentities(config)[0];
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var playback = catchup.GetChannelItemMediaInfo(
            CatchupItemId.ForProgramme(key, 7, now - 3600, now - 1800), CancellationToken.None);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var before = _liveTvService.CatalogGeneration;
            await _liveTvService.RefreshChannelsAsync(CancellationToken.None);
            _liveTvService.CatalogGeneration.Should().BeGreaterThan(before);
        }
        finally
        {
            release.TrySetResult();
        }

        await FluentActions.Awaiting(() => playback).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task CatchupPlayback_CancelledWaiterDoesNotCancelAnotherOwnersCatalogRequest()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableCatchup = true;
        config.ShowCatchupInJellyfin = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockClient.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, CancellationToken token) =>
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
                return new List<Category>();
            });
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 7, Name = "News", TvArchive = true, TvArchiveDuration = 3 }]);
        _mockClient.Setup(c => c.GetUserAndServerInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlayerApi { ServerInfo = new ServerInfo { Timezone = "UTC" } });
        var logger = new CatalogJoinLogger();
        var paths = Mock.Of<IServerApplicationPaths>(item => item.DataPath == _tempPath);
        using var service = new LiveTvService(
            _mockClient.Object, _mockDispatcharrClient.Object, paths, Mock.Of<IServerApplicationHost>(), logger);
        var catchup = new XtreamCatchupChannel(
            service,
            new CatchupEpgCache(_mockClient.Object, NullLogger<CatchupEpgCache>.Instance),
            NullLogger<XtreamCatchupChannel>.Instance);
        var key = LiveTvService.BuildCatchupProviderIdentities(config)[0];
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var id = CatchupItemId.ForProgramme(key, 7, now - 3600, now - 1800);
        using var cancellation = new CancellationTokenSource();
        var cancelled = catchup.GetChannelItemMediaInfo(id, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var surviving = catchup.GetChannelItemMediaInfo(id, CancellationToken.None);
        try
        {
            await logger.Joined.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            await FluentActions.Awaiting(() => cancelled).Should().ThrowAsync<OperationCanceledException>();
        }
        finally
        {
            release.TrySetResult();
        }

        (await surviving).Should().ContainSingle();
        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CatchupItems_ResolveIdentityAcrossReorderAndRejectRemovedOrChangedAccounts()
    {
        var config = Plugin.Instance.Configuration;
        var first = config.Providers[0];
        first.BaseUrl = "http://shared.invalid";
        first.Username = "shared-user";
        first.Password = "first-password";
        var second = TestDataBuilder.CreateProviderConfig(baseUrl: first.BaseUrl, username: first.Username, password: "second-password");
        config.Providers.Add(second);
        config.EnableLiveTv = true;
        config.EnableCatchup = true;
        config.ShowCatchupInJellyfin = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 7, Name = "News", TvArchive = true, TvArchiveDuration = 3 }]);
        _mockClient.Setup(c => c.GetUserAndServerInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlayerApi { ServerInfo = new ServerInfo { Timezone = "UTC" } });
        var cache = new CatchupEpgCache(_mockClient.Object, NullLogger<CatchupEpgCache>.Instance);
        var catchup = new XtreamCatchupChannel(_liveTvService, cache, NullLogger<XtreamCatchupChannel>.Instance);
        var keys = LiveTvService.BuildCatchupProviderIdentities(config);
        var firstKey = keys[0];
        var secondKey = keys[1];
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var firstProgramme = CatchupItemId.ForProgramme(firstKey, 7, now - 3600, now - 1800);
        var secondProgramme = CatchupItemId.ForProgramme(secondKey, 7, now - 3600, now - 1800);

        var initial = await catchup.GetChannelItems(new InternalChannelItemQuery(), CancellationToken.None);
        initial.Items.Select(item => item.Id).Should().BeEquivalentTo(
            CatchupItemId.ForChannel(firstKey, 7), CatchupItemId.ForChannel(secondKey, 7));
        firstKey.Should().NotBe(secondKey);
        var firstSource = (await catchup.GetChannelItemMediaInfo(firstProgramme, CancellationToken.None)).Single();
        firstSource.Path.Should().Contain("/shared-user/first-password/");

        config.Providers.Reverse();
        var reordered = await catchup.GetChannelItems(new InternalChannelItemQuery(), CancellationToken.None);
        reordered.Items.Select(item => item.Id).Should().BeEquivalentTo(initial.Items.Select(item => item.Id));
        (await catchup.GetChannelItemMediaInfo(firstProgramme, CancellationToken.None)).Single().Path
            .Should().Contain("/shared-user/first-password/");
        (await catchup.GetChannelItemMediaInfo(secondProgramme, CancellationToken.None)).Single().Path
            .Should().Contain("/shared-user/second-password/");

        config.Providers.Remove(first);
        (await catchup.GetChannelItemMediaInfo(firstProgramme, CancellationToken.None)).Should().BeEmpty();
        second.Password = "changed-password";
        (await catchup.GetChannelItemMediaInfo(secondProgramme, CancellationToken.None)).Should().BeEmpty();
        (await catchup.GetChannelItemMediaInfo("xcu|p|0|7|1|2", CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public void CatchupListingCacheKeyIsBoundedAndChangesWithProviderCredentials()
    {
        var config = Plugin.Instance.Configuration;
        for (int i = 0; i < 10; i++)
        {
            config.Providers.Add(TestDataBuilder.CreateProviderConfig(baseUrl: $"http://provider-{i}.invalid"));
        }

        var catchup = new XtreamCatchupChannel(
            _liveTvService,
            new CatchupEpgCache(_mockClient.Object, NullLogger<CatchupEpgCache>.Instance),
            NullLogger<XtreamCatchupChannel>.Instance);
        var before = catchup.GetCacheKey(null);
        before.Length.Should().BeLessThan(100);
        config.Providers[0].Password = "new-password";
        catchup.GetCacheKey(null).Should().NotBe(before);
    }

    [Fact]
    public async Task CatchupPlayback_RejectsCredentialChangeWhileClockRequestIsInFlight()
    {
        var config = Plugin.Instance.Configuration;
        var provider = config.Providers[0];
        provider.Password = "first-password";
        config.EnableLiveTv = true;
        config.EnableCatchup = true;
        config.ShowCatchupInJellyfin = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 7, Name = "News", TvArchive = true, TvArchiveDuration = 3 }]);
        var started = new TaskCompletionSource<ConnectionInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockClient.Setup(c => c.GetUserAndServerInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo connection, CancellationToken token) =>
            {
                started.TrySetResult(connection);
                await release.Task.WaitAsync(token);
                return new PlayerApi { ServerInfo = new ServerInfo { Timezone = "UTC" } };
            });
        var catchup = new XtreamCatchupChannel(
            _liveTvService,
            new CatchupEpgCache(_mockClient.Object, NullLogger<CatchupEpgCache>.Instance),
            NullLogger<XtreamCatchupChannel>.Instance);
        var key = LiveTvService.BuildCatchupProviderIdentities(config)[0];
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var playback = catchup.GetChannelItemMediaInfo(
            CatchupItemId.ForProgramme(key, 7, now - 3600, now - 1800), CancellationToken.None);
        var connection = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        provider.Password = "second-password";
        release.SetResult();

        await FluentActions.Awaiting(() => playback).Should().ThrowAsync<InvalidOperationException>();
        connection.Password.Should().Be("first-password");
        _mockClient.Verify(c => c.GetUserAndServerInfoAsync(
            It.Is<ConnectionInfo>(candidate => candidate.Password == "second-password"), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task CatchupBrowse_InFlightProviderChangesNeverUseAnotherAccount(int change)
    {
        var config = Plugin.Instance.Configuration;
        var first = config.Providers[0];
        first.BaseUrl = "http://shared.invalid";
        first.Username = "shared-user";
        first.Password = "first-password";
        var second = TestDataBuilder.CreateProviderConfig(baseUrl: first.BaseUrl, username: first.Username, password: "second-password");
        config.Providers.Add(second);
        config.EnableLiveTv = true;
        config.EnableCatchup = true;
        config.ShowCatchupInJellyfin = true;
        config.CatchupBlockMinutes = 0;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 7, Name = "News", TvArchive = true, TvArchiveDuration = 3 }]);
        var started = new TaskCompletionSource<ConnectionInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockClient.Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 7, It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo connection, int _, CancellationToken token) =>
            {
                started.TrySetResult(connection);
                await release.Task.WaitAsync(token);
                var now = DateTimeOffset.UtcNow;
                return new EpgListings
                {
                    Listings = [new EpgProgram { Title = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(connection.Password)), StartTimestamp = now.AddMinutes(-20).ToUnixTimeSeconds(), StopTimestamp = now.AddMinutes(-10).ToUnixTimeSeconds() }],
                };
            });
        var catchup = new XtreamCatchupChannel(
            _liveTvService,
            new CatchupEpgCache(_mockClient.Object, NullLogger<CatchupEpgCache>.Instance),
            NullLogger<XtreamCatchupChannel>.Instance);
        var key = LiveTvService.BuildCatchupProviderIdentities(config)[0];
        var day = (DateTime.Now.Date - DateTime.Now.AddMinutes(-20).Date).Days;
        var browse = catchup.GetChannelItems(
            new InternalChannelItemQuery { FolderId = CatchupItemId.ForDay(key, 7, day) },
            CancellationToken.None);
        var captured = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        captured.Password.Should().Be("first-password");
        switch (change)
        {
            case 0:
                config.Providers.Reverse();
                break;
            case 1:
                config.Providers.Remove(first);
                break;
            case 2:
                first.Password = "changed-password";
                break;
            default:
                first.Password = "changed-password";
                first.Password = "first-password";
                break;
        }

        release.SetResult();
        if (change == 3)
        {
            var result = await browse;
            result.Items.Should().ContainSingle(item => item.Name.Contains("first-password", StringComparison.Ordinal));
        }
        else
        {
            await FluentActions.Awaiting(() => browse).Should().ThrowAsync<InvalidOperationException>();
        }

        _mockClient.Verify(c => c.GetSimpleDataTableAsync(
            It.Is<ConnectionInfo>(connection => connection.Password == "second-password"), 7, It.IsAny<CancellationToken>()), Times.Never);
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
        firstTunerChannels.Select(channel => channel.Id).Should().Equal(NativeId(11));
        firstTunerChannels.Select(channel => channel.TunerChannelId).Should().Equal("xtream_11");

        var provider = config.Providers[0];
        var providerKey = LiveTvService.BuildLiveChannelCatalogStorageKey(provider);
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
        secondTunerChannels.Select(channel => channel.Id).Should().Equal(NativeId(11), NativeId(12));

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
        var providerKey = LiveTvService.BuildLiveChannelCatalogStorageKey(provider);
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
    public async Task GetFilteredChannels_UsesStaleCatalogsWithoutProviderRequests()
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
        var freshProviderKey = LiveTvService.BuildLiveChannelCatalogStorageKey(providerA);
        var staleProviderKey = LiveTvService.BuildLiveChannelCatalogStorageKey(providerB);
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
        channels.Single(channel => channel.ProviderIndex == 1).Name.Should().Be("Old stale channel");
        _mockClient.Verify(
            c => c.GetLiveCategoryAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == providerA.BaseUrl), It.IsAny<CancellationToken>()),
            Times.Never);
        _mockClient.Verify(
            c => c.GetAllLiveStreamsAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == providerA.BaseUrl), It.IsAny<CancellationToken>()),
            Times.Never);
        _mockClient.Verify(
            c => c.GetLiveCategoryAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == providerB.BaseUrl), It.IsAny<CancellationToken>()),
            Times.Never);
        _mockClient.Verify(
            c => c.GetAllLiveStreamsAsync(It.Is<ConnectionInfo>(connection => connection.BaseUrl == providerB.BaseUrl), It.IsAny<CancellationToken>()),
            Times.Never);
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
    public async Task GetFilteredChannels_UsesExpiredCatalogWithoutAttemptingRefresh()
    {
        var config = Plugin.Instance.Configuration;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        config.M3UCacheMinutes = 1;
        var provider = config.Providers[0];
        var providerKey = LiveTvService.BuildLiveChannelCatalogStorageKey(provider);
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

        var channels = await service.GetFilteredChannelsAsync(CancellationToken.None);
        channels.Select(channel => channel.StreamId).Should().Equal(99);
        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
        (await store.LoadAsync(providerKey, CancellationToken.None))!.Channels.Should().ContainKey(99);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    public async Task RefreshChannelsAsync_EmptyResponsePreservesCatalog(bool emptyCategories, bool emptyChannels, bool previouslyNoCategories)
    {
        var provider = Plugin.Instance.Configuration.Providers[0];
        var providerKey = LiveTvService.BuildLiveChannelCatalogStorageKey(provider);
        var store = new LiveChannelCatalogStore(
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            NullLogger<LiveChannelCatalogStore>.Instance);
        await store.SaveAsync(LiveChannelCatalogSnapshot.FromListings(
            providerKey,
            previouslyNoCategories ? Array.Empty<Category>() : new[] { new Category { CategoryId = 1, CategoryName = "Group" } },
            new[] { new LiveStreamInfo { StreamId = 99, Name = "Stored" } },
            provider.Username,
            provider.Password), CancellationToken.None);
        _mockClient.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(emptyCategories ? new List<Category>() : new List<Category> { new() { CategoryId = 1, CategoryName = "Group" } });
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(emptyChannels ? new List<LiveStreamInfo>() : new List<LiveStreamInfo> { new() { StreamId = 100, Name = "Replacement" } });

        using var service = new LiveTvService(
            _mockClient.Object,
            _mockDispatcharrClient.Object,
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(),
            NullLogger<LiveTvService>.Instance,
            store);

        await FluentActions.Awaiting(() => service.RefreshChannelsAsync(CancellationToken.None))
            .Should().ThrowAsync<InvalidDataException>();
        (await store.LoadAsync(providerKey, CancellationToken.None))!.Channels.Should().ContainKey(99);
        (await service.GetFilteredChannelsAsync(CancellationToken.None)).Select(channel => channel.StreamId).Should().Equal(99);
    }

    [Fact]
    public async Task GetFilteredChannels_ChangedPasswordDoesNotReuseCatalog()
    {
        var config = Plugin.Instance.Configuration;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var provider = config.Providers[0];
        var providerKey = LiveTvService.BuildLiveChannelCatalogStorageKey(provider);
        var store = new LiveChannelCatalogStore(
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            NullLogger<LiveChannelCatalogStore>.Instance);
        await store.SaveAsync(LiveChannelCatalogSnapshot.FromListings(
            providerKey,
            Array.Empty<Category>(),
            new[] { new LiveStreamInfo { StreamId = 99, Name = "Old account" } },
            provider.Username,
            provider.Password), CancellationToken.None);
        provider.Password = "different-fake-password";
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 100, Name = "New account" } });

        using var service = new LiveTvService(
            _mockClient.Object,
            _mockDispatcharrClient.Object,
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(),
            NullLogger<LiveTvService>.Instance,
            store);

        (await service.GetFilteredChannelsAsync(CancellationToken.None)).Select(channel => channel.StreamId).Should().Equal(100);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetFilteredChannels_PasswordChangedDuringRefreshDoesNotPersistCatalog()
    {
        var provider = Plugin.Instance.Configuration.Providers[0];
        var originalKey = LiveTvService.BuildLiveChannelCatalogStorageKey(provider);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<List<LiveStreamInfo>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                started.TrySetResult();
                return release.Task;
            });

        var refresh = _liveTvService.GetFilteredChannelsAsync(CancellationToken.None);
        await started.Task;
        provider.Password = "changed-fake-password";
        release.SetResult(new List<LiveStreamInfo> { new() { StreamId = 1, Name = "Channel" } });

        await FluentActions.Awaiting(() => refresh).Should().ThrowAsync<InvalidOperationException>();
        var store = new LiveChannelCatalogStore(
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            NullLogger<LiveChannelCatalogStore>.Instance);
        (await store.LoadAsync(originalKey, CancellationToken.None)).Should().BeNull();
        (await store.LoadAsync(LiveTvService.BuildLiveChannelCatalogStorageKey(provider), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task GetFilteredChannels_ForbiddenIsNotRetriedOnEveryRequest()
    {
        _mockClient.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden));

        await FluentActions.Awaiting(() => _liveTvService.GetFilteredChannelsAsync(CancellationToken.None))
            .Should().ThrowAsync<HttpRequestException>();
        await FluentActions.Awaiting(() => _liveTvService.GetFilteredChannelsAsync(CancellationToken.None))
            .Should().ThrowAsync<HttpRequestException>();

        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetFilteredChannels_SameUsernameDifferentCredentialsRemainIsolated()
    {
        var config = Plugin.Instance.Configuration;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var first = config.Providers[0];
        var second = TestDataBuilder.CreateProviderConfig(first.BaseUrl, first.Username, "other-fake-password");
        config.Providers.Add(second);
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, CancellationToken _) => new List<LiveStreamInfo>
            {
                new() { StreamId = connection.Password == first.Password ? 1 : 2, Name = "Channel" },
            });

        var initial = await _liveTvService.GetFilteredChannelsAsync(CancellationToken.None);
        var repeated = await _liveTvService.GetFilteredChannelsAsync(CancellationToken.None);

        initial.Select(channel => (channel.ProviderIndex, channel.StreamId)).Should().Equal((0, 1), (1, 2));
        repeated.Select(channel => (channel.ProviderIndex, channel.StreamId)).Should().Equal((0, 1), (1, 2));
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task GetFilteredChannels_CancelledWaiterDoesNotCancelSharedRefresh()
    {
        Plugin.Instance.Configuration.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<List<Category>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockClient.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns((ConnectionInfo _, CancellationToken token) =>
            {
                started.TrySetResult();
                return release.Task.WaitAsync(token);
            });
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Name = "Channel" } });

        using var cancellation = new CancellationTokenSource();
        var first = _liveTvService.GetFilteredChannelsAsync(cancellation.Token);
        await started.Task;
        var second = _liveTvService.GetFilteredChannelsAsync(CancellationToken.None);
        await Task.Delay(50);
        cancellation.Cancel();
        await FluentActions.Awaiting(() => first).Should().ThrowAsync<OperationCanceledException>();
        release.SetResult(new List<Category>());

        (await second).Select(channel => channel.StreamId).Should().Equal(1);
        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task LegacyCatalog_UsesCompatibleProjectionWithoutTrustingOrReplacingRawData()
    {
        var config = Plugin.Instance.Configuration;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.EnableEpg = false;
        var provider = config.Providers[0];
        provider.EnableDispatcharrMode = true;
        provider.DispatcharrApiUser = "fake-api-user";
        provider.DispatcharrBaseUrl = "http://dispatcharr.example.test";
        var legacyKey = LiveTvService.BuildLiveChannelCatalogProviderKey(provider);
        var storageKey = LiveTvService.BuildLiveChannelCatalogStorageKey(provider);
        var store = new LiveChannelCatalogStore(
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            NullLogger<LiveChannelCatalogStore>.Instance);
        var channel = new LiveStreamInfo { StreamId = 9, Name = "Stored", ProviderIndex = 0, CategoryId = 10, DispatcharrUuid = "00000000-0000-0000-0000-000000000001" };
        var catalog = LiveChannelCatalogSnapshot.FromListings(
            legacyKey, Array.Empty<Category>(), new[] { channel }, provider.Username, provider.Password);
        await store.SaveAsync(catalog, CancellationToken.None);
        var snapshot = LiveChannelSnapshot.FromChannels(
            new[] { channel },
            categoryNames: new Dictionary<int, string> { [10] = "Group" },
            providerFingerprints: LiveTvService.BuildProviderFingerprints(config),
            scopeSignature: LiveChannelScopeSignature.CreateSnapshotSignature(config));
        snapshot.CreatedAt = catalog.CreatedAt.AddSeconds(1);
        var snapshotPath = Path.Combine(_tempPath, "xtream-library", "live-tv-channels.json");
        await File.WriteAllTextAsync(snapshotPath, JsonConvert.SerializeObject(snapshot));
        _mockDispatcharrClient.Setup(item => item.GetChannelsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DispatcharrChannel>
            {
                new() { Uuid = "00000000-0000-0000-0000-000000000002", Streams = [new DispatcharrChannelSource { StreamId = 9 }] },
            });
        using var service = new LiveTvService(
            _mockClient.Object,
            _mockDispatcharrClient.Object,
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(),
            NullLogger<LiveTvService>.Instance,
            store);
        var tuner = new XtreamTunerHost(service, _mockHttpClientFactory.Object, NullLogger<XtreamTunerHost>.Instance);

        (await service.GetFilteredChannelsAsync(CancellationToken.None)).Select(item => item.StreamId).Should().Equal(9);
        (await service.GetCategoryNameMapAsync(CancellationToken.None)).Should().ContainKey(10);
        (await tuner.GetChannels(false, CancellationToken.None)).Select(item => item.Id).Should().Equal(NativeId(9));
        (await tuner.GetChannelStreamMediaSources(NativeId(9), CancellationToken.None))[0].Path
            .Should().Contain("/proxy/ts/stream/00000000-0000-0000-0000-000000000002");
        (await service.GetXmltvEpgAsync(CancellationToken.None)).Should().Contain("xtream_9");
        (await store.LoadAsync(storageKey, CancellationToken.None)).Should().BeNull();
        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);

        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo>());
        await FluentActions.Awaiting(() => service.RefreshChannelsAsync(CancellationToken.None))
            .Should().ThrowAsync<InvalidDataException>();
        (await store.LoadAsync(storageKey, CancellationToken.None)).Should().BeNull();
        (await store.LoadAsync(legacyKey, CancellationToken.None))!.Channels.Should().ContainKey(9);
        (await service.GetFilteredChannelsAsync(CancellationToken.None)).Select(item => item.StreamId).Should().Equal(9);

        config.IncludeAdultChannels = !config.IncludeAdultChannels;
        _mockClient.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 10, CategoryName = "Group" } });
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 100, Name = "Current" } });
        (await service.GetFilteredChannelsAsync(CancellationToken.None)).Select(item => item.StreamId).Should().Equal(100);
        (await store.LoadAsync(storageKey, CancellationToken.None))!.Channels.Should().ContainKey(100);
        (await store.LoadAsync(legacyKey, CancellationToken.None))!.Channels.Should().ContainKey(9);
    }

    [Fact]
    public async Task GetFilteredChannels_CancellationDoesNotPersistAnEmptyCatalog()
    {
        var config = Plugin.Instance.Configuration;
        var provider = config.Providers[0];
        var providerKey = LiveTvService.BuildLiveChannelCatalogStorageKey(provider);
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
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 1, CategoryName = "Group" } });
        _mockClient
            .SetupSequence(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 1, Name = "Old" } })
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 2, Name = "New" } });

        await _liveTvService.RefreshChannelsAsync(CancellationToken.None);
        await _liveTvService.RefreshChannelsAsync(CancellationToken.None);

        var provider = config.Providers[0];
        var providerKey = LiveTvService.BuildLiveChannelCatalogStorageKey(provider);
        var path = Path.Combine(_tempPath, "xtream-library", "live-tv-catalog", $"provider-{providerKey}", "catalog.json");
        var catalog = JsonConvert.DeserializeObject<LiveChannelCatalogSnapshot>(File.ReadAllText(path));
        catalog.Should().NotBeNull();
        catalog!.Channels.Keys.Should().Equal(2);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task RefreshChannelsAsync_ExplicitRefreshIgnoresFutureCatalogTimestamp()
    {
        var config = Plugin.Instance.Configuration;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var provider = config.Providers[0];
        var key = LiveTvService.BuildLiveChannelCatalogStorageKey(provider);
        var store = new LiveChannelCatalogStore(
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            NullLogger<LiveChannelCatalogStore>.Instance);
        var previous = LiveChannelCatalogSnapshot.FromListings(
            key,
            new[] { new Category { CategoryId = 1, CategoryName = "Group" } },
            new[] { new LiveStreamInfo { StreamId = 1, Name = "Old" } },
            provider.Username,
            provider.Password);
        previous.CreatedAt = DateTime.UtcNow.AddDays(1);
        await store.SaveAsync(previous, CancellationToken.None);
        _mockClient.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 1, CategoryName = "Group" } });
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 2, Name = "New" } });
        using var service = new LiveTvService(
            _mockClient.Object,
            _mockDispatcharrClient.Object,
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(),
            NullLogger<LiveTvService>.Instance,
            store);

        (await service.GetFilteredChannelsAsync(CancellationToken.None)).Select(channel => channel.StreamId).Should().Equal(1);
        await service.RefreshChannelsAsync(CancellationToken.None);
        (await service.GetFilteredChannelsAsync(CancellationToken.None)).Select(channel => channel.StreamId).Should().Equal(2);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RefreshChannelsAsync_FailedForceRefreshLeavesStoredCatalogAndThrows()
    {
        var config = Plugin.Instance.Configuration;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var provider = config.Providers[0];
        var providerKey = LiveTvService.BuildLiveChannelCatalogStorageKey(provider);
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
            .ThrowsAsync(new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden));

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
        (await service.GetFilteredChannelsAsync(CancellationToken.None)).Select(channel => channel.StreamId).Should().Equal(99);
        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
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
    public async Task RefreshChannelsAsync_JoiningCacheOnlyFlightStillRefreshes()
    {
        var config = Plugin.Instance.Configuration;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var provider = config.Providers[0];
        var key = LiveTvService.BuildLiveChannelCatalogStorageKey(provider);
        var oldCatalog = LiveChannelCatalogSnapshot.FromListings(
            key,
            new[] { new Category { CategoryId = 1, CategoryName = "Group" } },
            new[] { new LiveStreamInfo { StreamId = 1, Name = "Old" } },
            provider.Username,
            provider.Password);
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRead = new TaskCompletionSource<LiveChannelCatalogSnapshot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var store = new Mock<ILiveChannelCatalogStore>();
        store.Setup(item => item.LoadAsync(key, It.IsAny<CancellationToken>()))
            .Returns((string _, CancellationToken token) =>
            {
                var count = Interlocked.Increment(ref reads);
                if (count == 3)
                {
                    readStarted.TrySetResult();
                    return releaseRead.Task.WaitAsync(token);
                }

                return Task.FromResult(count < 3 ? null : oldCatalog);
            });
        store.Setup(item => item.SaveAsync(It.IsAny<LiveChannelCatalogSnapshot>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockClient.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 1, CategoryName = "Group" } });
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { new() { StreamId = 2, Name = "New" } });
        using var service = new LiveTvService(
            _mockClient.Object,
            _mockDispatcharrClient.Object,
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(),
            NullLogger<LiveTvService>.Instance,
            store.Object);

        var normal = service.GetFilteredChannelsAsync(CancellationToken.None);
        await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var forced = service.RefreshChannelsAsync(CancellationToken.None);
        forced.IsCompleted.Should().BeFalse();
        releaseRead.SetResult(oldCatalog);
        (await normal).Select(channel => channel.StreamId).Should().Equal(1);
        await forced;

        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        (await service.GetFilteredChannelsAsync(CancellationToken.None)).Select(channel => channel.StreamId).Should().Equal(2);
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
        var keyA = LiveTvService.BuildLiveChannelCatalogStorageKey(providerA);
        var keyB = LiveTvService.BuildLiveChannelCatalogStorageKey(providerB);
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

    [Theory]
    [InlineData(403)]
    [InlineData(429)]
    [InlineData(0)]
    public async Task PartialRefresh_AllOutputsUseRetainedProviderCatalogs(int failureStatus)
    {
        var config = Plugin.Instance.Configuration;
        var providerA = config.Providers[0];
        providerA.BaseUrl = "http://provider-a.example.test";
        providerA.Username = "user-a";
        providerA.Password = "password-a";
        var providerB = TestDataBuilder.CreateProviderConfig("http://provider-b.example.test", "user-b", "password-b");
        config.Providers.Add(providerB);
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.EnableCatchup = true;
        config.EnableEpg = false;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        config.LiveTvOutputFormat = "ts";
        config.M3UCacheMinutes = 60;
        config.EpgCacheMinutes = 60;

        static LiveStreamInfo Channel(int id, string name, int category) => new()
        {
            StreamId = id,
            Name = name,
            Num = id,
            CategoryId = category,
            TvArchive = true,
            TvArchiveDuration = 3,
        };

        var categories = new[] { new Category { CategoryId = 1, CategoryName = "Group" } };
        var store = new LiveChannelCatalogStore(
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            NullLogger<LiveChannelCatalogStore>.Instance);
        foreach (var (provider, id) in new[] { (providerA, 101), (providerB, 201) })
        {
            await store.SaveAsync(LiveChannelCatalogSnapshot.FromListings(
                LiveTvService.BuildLiveChannelCatalogStorageKey(provider),
                categories,
                new[] { Channel(id, $"Old {id}", 1) },
                provider.Username,
                provider.Password), CancellationToken.None);
        }

        var oldA = Channel(101, "Old A", 1);
        var oldB = Channel(201, "Old B", 1);
        oldB.ProviderIndex = 1;
        var snapshot = LiveChannelSnapshot.FromChannels(
            new[] { oldA, oldB },
            providerFingerprints: LiveTvService.BuildProviderFingerprints(config),
            scopeSignature: LiveChannelScopeSignature.CreateSnapshotSignature(config));
        var snapshotDirectory = Path.Combine(_tempPath, "xtream-library");
        Directory.CreateDirectory(snapshotDirectory);
        await File.WriteAllTextAsync(Path.Combine(snapshotDirectory, "live-tv-channels.json"), JsonConvert.SerializeObject(snapshot));

        var failedProviderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedProviderResult = new TaskCompletionSource<List<Category>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockClient.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns((ConnectionInfo connection, CancellationToken _) =>
            {
                if (connection.BaseUrl == providerB.BaseUrl)
                {
                    failedProviderStarted.TrySetResult();
                    return failedProviderResult.Task;
                }

                return Task.FromResult(categories.ToList());
            });
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { Channel(102, "New A", 1) });

        async Task AssertOutputs(LiveTvService service, XtreamTunerHost tuner, string[] ids, string[] urls)
        {
            var m3u = await service.GetM3UPlaylistAsync(CancellationToken.None);
            var catchupM3u = await service.GetCatchupM3UPlaylistAsync(CancellationToken.None);
            foreach (var url in urls)
            {
                m3u.Should().Contain(url);
                catchupM3u.Should().Contain(url);
            }

            m3u.Split("#EXTINF:").Length.Should().Be(ids.Length + 1);
            catchupM3u.Split("#EXTINF:").Length.Should().Be(ids.Length + 1);
            (await tuner.GetChannels(true, CancellationToken.None)).Select(channel => channel.Id)
                .Should().BeEquivalentTo(ids.Select(NativeIdForCanonicalId));
            (await tuner.GetChannels(true, CancellationToken.None)).Select(channel => channel.TunerChannelId)
                .Should().BeEquivalentTo(ids);
            (await service.GetCatchupCapableChannelsAsync(CancellationToken.None))
                .Select(channel => XtreamTunerHost.BuildChannelId(channel.ProviderIndex, channel.StreamId))
                .Should().BeEquivalentTo(ids);
            XDocument.Parse(await service.GetXmltvEpgAsync(CancellationToken.None)).Descendants("channel")
                .Select(channel => channel.Attribute("id")!.Value).Should().BeEquivalentTo(ids);
        }

        await AssertOutputs(_liveTvService, _tunerHost, ["xtream_101", "xtream_1_201"], ["/live/user-a/password-a/101.ts", "/live/user-b/password-b/201.ts"]);
        var refresh = _liveTvService.RefreshChannelsAsync(CancellationToken.None);
        await failedProviderStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await AssertOutputs(_liveTvService, _tunerHost, ["xtream_102", "xtream_1_201"], ["/live/user-a/password-a/102.ts", "/live/user-b/password-b/201.ts"]);
        failedProviderResult.SetException(failureStatus == 0
            ? new TimeoutException("Synthetic timeout")
            : new HttpRequestException("Synthetic failure", null, (HttpStatusCode)failureStatus));
        if (failureStatus == 0)
        {
            await FluentActions.Awaiting(() => refresh).Should().ThrowAsync<TimeoutException>();
        }
        else
        {
            (await FluentActions.Awaiting(() => refresh).Should().ThrowAsync<HttpRequestException>())
                .Which.StatusCode.Should().Be((HttpStatusCode)failureStatus);
        }
        (await store.LoadAsync(LiveTvService.BuildLiveChannelCatalogStorageKey(providerA), CancellationToken.None))!.Channels.Keys.Should().Equal(102);
        (await store.LoadAsync(LiveTvService.BuildLiveChannelCatalogStorageKey(providerB), CancellationToken.None))!.Channels.Keys.Should().Equal(201);
        await AssertOutputs(_liveTvService, _tunerHost, ["xtream_102", "xtream_1_201"], ["/live/user-a/password-a/102.ts", "/live/user-b/password-b/201.ts"]);

        using var restarted = new LiveTvService(
            _mockClient.Object, _mockDispatcharrClient.Object,
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(), NullLogger<LiveTvService>.Instance, store);
        var restartedTuner = new XtreamTunerHost(restarted, _mockHttpClientFactory.Object, NullLogger<XtreamTunerHost>.Instance);
        await AssertOutputs(restarted, restartedTuner, ["xtream_102", "xtream_1_201"], ["/live/user-a/password-a/102.ts", "/live/user-b/password-b/201.ts"]);

        config.Providers.Reverse();
        await AssertOutputs(restarted, restartedTuner, ["xtream_201", "xtream_1_102"], ["/live/user-a/password-a/102.ts", "/live/user-b/password-b/201.ts"]);
        config.LiveChannelMode = LiveChannelSelectionMode.ExcludeSelected;
        config.ExcludedLiveStreamIds = [102];
        await AssertOutputs(restarted, restartedTuner, ["xtream_201"], ["/live/user-b/password-b/201.ts"]);
        config.Providers.Remove(providerA);
        await AssertOutputs(restarted, restartedTuner, ["xtream_201"], ["/live/user-b/password-b/201.ts"]);

        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockClient.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockClient.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PartialRefresh_CombinesUpdatedCatalogWithMissingProvidersCompatibleSnapshot()
    {
        var config = Plugin.Instance.Configuration;
        var providerA = config.Providers[0];
        providerA.BaseUrl = "http://provider-a.example.test";
        var providerB = TestDataBuilder.CreateProviderConfig("http://provider-b.example.test", "user-b", "password-b");
        config.Providers.Add(providerB);
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.EnableCatchup = true;
        config.EnableEpg = false;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;

        static LiveStreamInfo Channel(int id, int providerIndex) => new()
        {
            StreamId = id,
            Name = $"Channel {id}",
            Num = id,
            ProviderIndex = providerIndex,
            TvArchive = true,
            TvArchiveDuration = 1,
        };

        var categories = new List<Category> { new() { CategoryId = 1, CategoryName = "Group" } };
        var store = new LiveChannelCatalogStore(
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            NullLogger<LiveChannelCatalogStore>.Instance);
        await store.SaveAsync(LiveChannelCatalogSnapshot.FromListings(
            LiveTvService.BuildLiveChannelCatalogStorageKey(providerA),
            categories,
            new[] { Channel(101, 0) },
            providerA.Username,
            providerA.Password), CancellationToken.None);
        var snapshot = LiveChannelSnapshot.FromChannels(
            new[] { Channel(101, 0), Channel(201, 1) },
            providerFingerprints: LiveTvService.BuildProviderFingerprints(config),
            scopeSignature: LiveChannelScopeSignature.CreateSnapshotSignature(config));
        var snapshotDirectory = Path.Combine(_tempPath, "xtream-library");
        Directory.CreateDirectory(snapshotDirectory);
        await File.WriteAllTextAsync(Path.Combine(snapshotDirectory, "live-tv-channels.json"), JsonConvert.SerializeObject(snapshot));
        _mockClient.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns((ConnectionInfo connection, CancellationToken _) => connection.BaseUrl == providerB.BaseUrl
                ? Task.FromException<List<Category>>(new HttpRequestException("Synthetic failure", null, HttpStatusCode.Forbidden))
                : Task.FromResult(categories));
        _mockClient.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LiveStreamInfo> { Channel(102, 0) });

        await FluentActions.Awaiting(() => _liveTvService.RefreshChannelsAsync(CancellationToken.None))
            .Should().ThrowAsync<HttpRequestException>();
        var m3u = await _liveTvService.GetM3UPlaylistAsync(CancellationToken.None);
        m3u.Should().Contain("/102.").And.Contain("/201.").And.NotContain("/101.");
        (await _liveTvService.GetCatchupM3UPlaylistAsync(CancellationToken.None))
            .Should().Contain("/102.").And.Contain("/201.").And.NotContain("/101.");
        (await _tunerHost.GetChannels(true, CancellationToken.None)).Select(channel => channel.Id)
            .Should().BeEquivalentTo(NativeId(102), NativeId(201, 1));
        (await _liveTvService.GetCatchupCapableChannelsAsync(CancellationToken.None))
            .Select(channel => XtreamTunerHost.BuildChannelId(channel.ProviderIndex, channel.StreamId))
            .Should().BeEquivalentTo("xtream_102", "xtream_1_201");
        XDocument.Parse(await _liveTvService.GetXmltvEpgAsync(CancellationToken.None)).Descendants("channel")
            .Select(channel => channel.Attribute("id")!.Value).Should().BeEquivalentTo("xtream_102", "xtream_1_201");

        using var restarted = new LiveTvService(
            _mockClient.Object, _mockDispatcharrClient.Object,
            Mock.Of<IServerApplicationPaths>(paths => paths.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(), NullLogger<LiveTvService>.Instance, store);
        (await restarted.GetFilteredChannelsAsync(CancellationToken.None))
            .Select(channel => XtreamTunerHost.BuildChannelId(channel.ProviderIndex, channel.StreamId))
            .Should().BeEquivalentTo("xtream_102", "xtream_1_201");
        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockClient.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockClient.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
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
            .Should().Contain(NativeId(100)).And.Contain(NativeId(100, 1));
        initialTuner.Select(channel => channel.TunerChannelId)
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
        var defaultRuleNativeIds = new[] { NativeId(100), NativeId(100, 1), NativeId(104, 1), NativeId(106, 1) };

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
        defaultRuleTuner.Select(channel => channel.Id).Should().Equal(defaultRuleNativeIds);
        defaultRuleTuner.Select(channel => channel.TunerChannelId).Should().Equal(defaultRuleIds);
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
        var changedNativeIds = new[] { NativeId(100), NativeId(104, 1) };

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
        changedTuner.Select(channel => channel.Id).Should().Equal(changedNativeIds);
        changedTuner.Select(channel => channel.TunerChannelId).Should().Equal(changedIds);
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
                Times.Once);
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
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.BaseUrl = "http://test.example.com";
        config.Username = "testuser";
        config.Password = "testpass";
        config.LiveTvOutputFormat = "m3u8";
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 100, Name = "News" }]);
        await _tunerHost.GetChannels(false, CancellationToken.None);

        var result = await _tunerHost.GetChannelStreamMediaSources(NativeId(100), CancellationToken.None);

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
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.BaseUrl = "http://test.example.com";
        config.Username = "user";
        config.Password = "pass";
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 100, Name = "News" }]);
        await _tunerHost.GetChannels(false, CancellationToken.None);

        var result = await _tunerHost.GetChannelStreamMediaSources(NativeId(100), CancellationToken.None);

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

        var result = await _tunerHost.GetChannelStreamMediaSources(NativeId(100), CancellationToken.None);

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
        var source = (await _tunerHost.GetChannelStreamMediaSources(NativeId(100), CancellationToken.None))[0];

        source.SupportsProbing.Should().BeTrue();
        source.RequiresOpening.Should().BeTrue();
        source.MediaStreams.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task GetChannelStreamMediaSources_UseTsFormat_WhenConfigured()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.BaseUrl = "http://test.example.com";
        config.Username = "testuser";
        config.Password = "testpass";
        config.LiveTvOutputFormat = "ts";
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 100, Name = "News" }]);
        await _tunerHost.GetChannels(false, CancellationToken.None);

        var result = await _tunerHost.GetChannelStreamMediaSources(NativeId(100), CancellationToken.None);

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
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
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
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 100, Name = "News" }]);
        await _tunerHost.GetChannels(false, CancellationToken.None);

        var result = await _tunerHost.GetChannelStreamMediaSources(NativeId(100), CancellationToken.None);

        result.Should().HaveCount(1);
        result[0].Path.Should().Be("http://multi.example.com:5656/live/multiuser/multipass/100.ts");
        result[0].Path.Should().NotContain("///");
    }

    [Fact]
    public async Task GetChannelStreamMediaSources_AdditionalProviderChannel_UsesProviderCredentials()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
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
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, CancellationToken _) =>
                [new LiveStreamInfo { StreamId = 100, Name = connection.BaseUrl.Contains("provider-a", StringComparison.Ordinal) ? "Provider A" : "Provider B" }]);
        await _tunerHost.GetChannels(false, CancellationToken.None);

        var result = await _tunerHost.GetChannelStreamMediaSources(NativeId(100, 1), CancellationToken.None);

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

        result.Select(c => c.Id).Should().Equal(NativeId(100), NativeId(100, 1));
        result.Select(c => c.TunerChannelId).Should().Equal("xtream_100", "xtream_1_100");
    }

    [Fact]
    public async Task NativeTunerIdentity_IsStableAcrossReorderAndKeepsCanonicalGuideIds()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.EnableChannelNameCleaning = false;
        config.Providers.Clear();
        config.Providers.Add(TestDataBuilder.CreateProviderConfig("http://provider-a.example.com", "user-a", "pass-a", "Provider A"));
        config.Providers.Add(TestDataBuilder.CreateProviderConfig("http://provider-b.example.com", "user-b", "pass-b", "Provider B"));
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, CancellationToken _) =>
                [new LiveStreamInfo { StreamId = 100, Name = connection.BaseUrl.Contains("provider-a", StringComparison.Ordinal) ? "Provider A" : "Provider B", Num = 1 }]);

        var before = await _tunerHost.GetChannels(false, CancellationToken.None);
        var beforeA = before.Single(channel => channel.Name == "Provider A");
        var beforeB = before.Single(channel => channel.Name == "Provider B");
        beforeA.Id.Should().Be(NativeId(100, 0));
        beforeB.Id.Should().Be(NativeId(100, 1));
        beforeA.Id.Should().NotBe(beforeB.Id);
        beforeA.TunerChannelId.Should().Be("xtream_100");
        beforeB.TunerChannelId.Should().Be("xtream_1_100");

        config.Providers.Reverse();
        var after = await _tunerHost.GetChannels(false, CancellationToken.None);
        after.Single(channel => channel.Name == "Provider A").Id.Should().Be(beforeA.Id);
        after.Single(channel => channel.Name == "Provider B").Id.Should().Be(beforeB.Id);
        after.Single(channel => channel.Name == "Provider A").TunerChannelId.Should().Be("xtream_1_100");
        after.Single(channel => channel.Name == "Provider B").TunerChannelId.Should().Be("xtream_100");

        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task NativeTunerIdentity_RejectsRemovedProviderWithoutLoadingOtherProviders()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.Providers.Clear();
        config.Providers.Add(TestDataBuilder.CreateProviderConfig("http://provider-a.example.com", "user-a", "pass-a"));
        config.Providers.Add(TestDataBuilder.CreateProviderConfig("http://provider-b.example.com", "user-b", "pass-b"));
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, CancellationToken _) =>
                [new LiveStreamInfo { StreamId = 100, Name = connection.BaseUrl.Contains("provider-a", StringComparison.Ordinal) ? "Provider A" : "Provider B" }]);

        var channels = await _tunerHost.GetChannels(false, CancellationToken.None);
        var removedProviderId = channels.Single(channel => channel.Name == "Provider B").Id;
        config.Providers.RemoveAt(1);

        (await _tunerHost.GetChannelStreamMediaSources(removedProviderId, CancellationToken.None)).Should().BeEmpty();
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task NativeTunerIdentity_RejectsOldCredentialsAndUsesOnlyReplacementCredentials()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.LiveTvOutputFormat = "ts";
        config.Providers.Clear();
        config.Providers.Add(TestDataBuilder.CreateProviderConfig("http://provider-a.example.com", "user-a", "pass-old"));
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 100, Name = "Provider A" }]);

        var oldId = (await _tunerHost.GetChannels(false, CancellationToken.None)).Single().Id;
        var replacement = LiveTvService.CloneProjectionConfiguration(config);
        replacement.Providers[0].Password = "pass-new";
        Plugin.Instance.UpdateConfiguration(replacement);

        (await _tunerHost.GetChannelStreamMediaSources(oldId, CancellationToken.None)).Should().BeEmpty();
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);

        var newId = NativeId(100);
        _mockHttpClientFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient());
        var source = (await _tunerHost.GetChannelStreamMediaSources(newId, CancellationToken.None)).Single();
        source.Path.Should().Be("http://provider-a.example.com/live/user-a/pass-new/100.ts");
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task NativeTunerIdentity_RejectsChannelAfterVisibilityChanges()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 100, Name = "Visible Channel" }]);

        var id = (await _tunerHost.GetChannels(false, CancellationToken.None)).Single().Id;
        config.LiveChannelMode = LiveChannelSelectionMode.ExcludeSelected;
        config.ExcludedLiveStreamIds = [100];

        (await _tunerHost.GetChannelStreamMediaSources(id, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task NativeTunerPlayback_RejectsAbaConfigurationChangeDuringProjection()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.Providers[0].Password = "original-password";
        var id = NativeId(100);
        var categoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCategory = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockClient
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(async (ConnectionInfo _, CancellationToken token) =>
            {
                categoryStarted.TrySetResult();
                await releaseCategory.Task.WaitAsync(token);
                return new List<Category>();
            });
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 100, Name = "News" }]);

        var playback = _tunerHost.GetChannelStreamMediaSources(id, CancellationToken.None);
        try
        {
            await categoryStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var changed = LiveTvService.CloneProjectionConfiguration(Plugin.Instance.Configuration);
            changed.Providers[0].Password = "temporary-password";
            Plugin.Instance.UpdateConfiguration(changed);
            changed.Providers[0].Password = "original-password";
            Plugin.Instance.UpdateConfiguration(changed);
        }
        finally
        {
            releaseCategory.TrySetResult();
        }

        await FluentActions.Awaiting(() => playback).Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task NativeTunerPlayback_RejectsAbaConfigurationChangeAfterProjectionPublication()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.Providers[0].Password = "original-password";
        var id = NativeId(100);
        var changedConfiguration = 0;
        var tuner = new XtreamTunerHost(
            _liveTvService,
            _mockHttpClientFactory.Object,
            new CallbackLogger<XtreamTunerHost>(message =>
            {
                if (message.StartsWith("Channel list cached with", StringComparison.Ordinal)
                    && Interlocked.Exchange(ref changedConfiguration, 1) == 0)
                {
                    var changed = LiveTvService.CloneProjectionConfiguration(Plugin.Instance.Configuration);
                    changed.Providers[0].Password = "temporary-password";
                    Plugin.Instance.UpdateConfiguration(changed);
                    changed.Providers[0].Password = "original-password";
                    Plugin.Instance.UpdateConfiguration(changed);
                }
            }));
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 100, Name = "News" }]);

        (await tuner.GetChannelStreamMediaSources(id, CancellationToken.None)).Should().BeEmpty();
        changedConfiguration.Should().Be(1);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GetChannelStream_WithHdhrPrefix_IsRejected()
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
        var act = () => _tunerHost.GetChannelStream(
            "hdhr_2",
            string.Empty,
            new List<MediaBrowser.Controller.Library.ILiveStream>(),
            CancellationToken.None);

        await act.Should().ThrowAsync<FileNotFoundException>();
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
    public async Task GetChannelStream_WithStableNativeId_ReturnsLiveStream()
    {
        var config = Plugin.Instance.Configuration;
        config.BaseUrl = "http://test.example.com";
        config.Username = "testuser";
        config.Password = "testpass";
        config.LiveTvOutputFormat = "m3u8";
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 100, Name = "News" }]);
        await _tunerHost.GetChannels(false, CancellationToken.None);

        _mockHttpClientFactory
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(new HttpClient());

        var result = await _tunerHost.GetChannelStream(
            NativeId(100),
            string.Empty,
            new List<MediaBrowser.Controller.Library.ILiveStream>(),
            CancellationToken.None);

        result.Should().NotBeNull();
        result.MediaSource.Path.Should().Contain("/live/testuser/testpass/100.m3u8");
    }

    [Fact]
    public async Task GetChannelStream_WithHdhrPrefix_IsRejectedAfterProjection()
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

        var act = () => _tunerHost.GetChannelStream(
            "hdhr_42",
            string.Empty,
            new List<MediaBrowser.Controller.Library.ILiveStream>(),
            CancellationToken.None);

        await act.Should().ThrowAsync<FileNotFoundException>();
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

        await act.Should().ThrowAsync<FileNotFoundException>();
        (await _tunerHost.GetChannelStreamMediaSources("xtream_99999", CancellationToken.None)).Should().BeEmpty();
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
    public async Task GetChannels_DuplicateNumbers_DoNotEnableHdhrResolution()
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

        var act = () => _tunerHost.GetChannelStream(
            "hdhr_1",
            string.Empty,
            new List<MediaBrowser.Controller.Library.ILiveStream>(),
            CancellationToken.None);

        await act.Should().ThrowAsync<FileNotFoundException>();
    }

    [Fact]
    public async Task GetChannels_RefreshRejectsOldStableAndLegacyChannelIds()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.EnableNativeTuner = true;
        config.BaseUrl = "http://test.example.com";
        config.Username = "testuser";
        config.Password = "testpass";
        config.EnableChannelNameCleaning = false;
        config.M3UCacheMinutes = 0;
        _mockClient
            .Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = 1, CategoryName = "Group" } });

        // First fetch
        var channels1 = new List<LiveStreamInfo>
        {
            new LiveStreamInfo { StreamId = 100, Name = "Old Channel", Num = 1 },
        };
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channels1);

        await _tunerHost.GetChannels(false, CancellationToken.None);

        // Explicit refresh with different channels
        var channels2 = new List<LiveStreamInfo>
        {
            new LiveStreamInfo { StreamId = 999, Name = "New Channel", Num = 5 },
        };
        _mockClient
            .Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channels2);

        await _liveTvService.RefreshChannelsAsync(CancellationToken.None);
        var refreshedChannels = await _tunerHost.GetChannels(false, CancellationToken.None);
        _mockClient.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));

        var oldIdAct = () => _tunerHost.GetChannelStream(
            NativeId(100),
            string.Empty,
            new List<MediaBrowser.Controller.Library.ILiveStream>(),
            CancellationToken.None);
        await oldIdAct.Should().ThrowAsync<FileNotFoundException>();
        var legacyIdAct = () => _tunerHost.GetChannelStream(
            "hdhr_5",
            string.Empty,
            new List<MediaBrowser.Controller.Library.ILiveStream>(),
            CancellationToken.None);
        await legacyIdAct.Should().ThrowAsync<FileNotFoundException>();

        _mockHttpClientFactory
            .Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(new HttpClient());
        var stream = await _tunerHost.GetChannelStream(
            refreshedChannels.Single().Id,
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

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CatchupHistoryCleanup_RunsOnStartupOrActivityWithoutProviderRequests(int trigger)
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = trigger == 2;
        config.EnableCatchup = true;
        config.ShowCatchupInJellyfin = true;
        config.EnableNativeTuner = false;
        var now = DateTimeOffset.UtcNow;
        const string legacy = "0123456789abcdef";
        var old = new CatchupHistoryEntry(now.AddDays(-41).ToUnixTimeSeconds(), now.AddDays(-40).ToUnixTimeSeconds(), "old", string.Empty);
        await _liveTvService.CatchupHistory.RecordAsync(
            [new CatchupHistoryPull(legacy, 7, 30, [old])], now.AddDays(-40), false, CancellationToken.None);
        var path = Path.Combine(_tempPath, "xtream-library", "catchup-history", CatchupHistoryStore.FileName(legacy, 7));
        File.Exists(path).Should().BeTrue();

        if (trigger == 0)
        {
            using var warmup = new NativeTunerWarmup([_tunerHost], NullLogger<NativeTunerWarmup>.Instance, TimeSpan.Zero);
            await warmup.StartAsync(CancellationToken.None);
            await warmup.Running!;
        }
        else
        {
            var catchup = new XtreamCatchupChannel(
                _liveTvService,
                new CatchupEpgCache(_mockClient.Object, NullLogger<CatchupEpgCache>.Instance),
                NullLogger<XtreamCatchupChannel>.Instance);
            if (trigger == 1)
            {
                await catchup.GetChannelItems(new InternalChannelItemQuery { FolderId = "legacy-invalid" }, CancellationToken.None);
            }
            else
            {
                var id = CatchupItemId.ForProgramme("h2-" + new string('0', 64), 7, 1, 2);
                (await catchup.GetChannelItemMediaInfo(id, CancellationToken.None)).Should().BeEmpty();
            }
        }

        File.Exists(path).Should().BeFalse();
        _mockClient.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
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
        var result = await _tunerHost.GetChannelStreamMediaSources(NativeId(100), CancellationToken.None);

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
        var result = await _tunerHost.GetChannelStreamMediaSources(NativeId(100), CancellationToken.None);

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

    [Theory]
    [InlineData(HttpStatusCode.OK, "[]", "")]
    [InlineData(HttpStatusCode.NotFound, "", "old-uuid")]
    [InlineData(HttpStatusCode.OK, "null", "old-uuid")]
    [InlineData(HttpStatusCode.OK, "invalid-json", "old-uuid")]
    [InlineData(HttpStatusCode.OK, "[{}]", "old-uuid")]
    public async Task DispatcharrProjection_OnlyConfirmedEmptyClearsExistingMapping(
        HttpStatusCode status,
        string payload,
        string expectedUuid)
    {
        var provider = Plugin.Instance.Configuration.Providers[0];
        provider.EnableDispatcharrMode = true;
        provider.DispatcharrBaseUrl = "http://dispatcharr.invalid";
        provider.DispatcharrApiUser = "api";
        provider.DispatcharrApiPass = "password";
        provider.RequestDelayMs = 0;
        using var http = new HttpClient(new DispatcharrTestHandler((request, _) =>
            Task.FromResult(request.RequestUri!.AbsolutePath.Contains("/token/", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access\":\"token\"}") }
                : new HttpResponseMessage(status) { Content = new StringContent(payload) })));
        using var service = new LiveTvService(
            _mockClient.Object,
            new DispatcharrClient(http, NullLogger<DispatcharrClient>.Instance),
            Mock.Of<IServerApplicationPaths>(p => p.DataPath == _tempPath),
            Mock.Of<IServerApplicationHost>(),
            NullLogger<LiveTvService>.Instance);
        var channel = new LiveStreamInfo { StreamId = 9, DispatcharrUuid = "old-uuid" };

        await service.StampDispatcharrUuidsAsync(provider, [channel], CancellationToken.None);

        channel.DispatcharrUuid.Should().Be(expectedUuid);
    }

    [Fact]
    public async Task DispatcharrProjection_ConcurrentWaitersShareRequestAndCancellationIsIsolated()
    {
        var provider = Plugin.Instance.Configuration.Providers[0];
        provider.EnableDispatcharrMode = true;
        provider.DispatcharrApiUser = "api";
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IReadOnlyList<DispatcharrChannel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockDispatcharrClient.Setup(d => d.GetChannelsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string _, CancellationToken token) =>
            {
                started.TrySetResult();
                return release.Task.WaitAsync(token);
            });
        var survivorChannel = new LiveStreamInfo { StreamId = 9 };
        using var cancelled = new CancellationTokenSource();
        var first = _liveTvService.StampDispatcharrUuidsAsync(provider, [new LiveStreamInfo { StreamId = 9 }], cancelled.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = _liveTvService.StampDispatcharrUuidsAsync(provider, [survivorChannel], CancellationToken.None);
        cancelled.Cancel();
        await FluentActions.Awaiting(() => first).Should().ThrowAsync<OperationCanceledException>();
        release.SetResult([new DispatcharrChannel { Id = 9, Uuid = "00000000-0000-0000-0000-000000000001" }]);
        await second.WaitAsync(TimeSpan.FromSeconds(10));

        survivorChannel.DispatcharrUuid.Should().Be("00000000-0000-0000-0000-000000000001");
        _mockDispatcharrClient.Verify(d => d.GetChannelsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DispatcharrProjection_LastCancelledWaiterCancelsRequest()
    {
        var provider = Plugin.Instance.Configuration.Providers[0];
        provider.EnableDispatcharrMode = true;
        provider.DispatcharrApiUser = "api";
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockDispatcharrClient.Setup(d => d.GetChannelsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, CancellationToken token) =>
            {
                started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                }
                finally
                {
                    stopped.TrySetResult();
                }

                return Array.Empty<DispatcharrChannel>();
            });
        using var cancellation = new CancellationTokenSource();
        var request = _liveTvService.StampDispatcharrUuidsAsync(provider, [new LiveStreamInfo { StreamId = 9 }], cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        await FluentActions.Awaiting(() => request).Should().ThrowAsync<OperationCanceledException>();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("xtream-password")]
    [InlineData("dispatcharr-password")]
    [InlineData("delay")]
    [InlineData("generation")]
    public async Task DispatcharrProjection_IncompatibleRequestsDoNotShareFlight(string changed)
    {
        var config = Plugin.Instance.Configuration;
        var provider = config.Providers[0];
        provider.EnableDispatcharrMode = true;
        provider.DispatcharrApiUser = "api";
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IReadOnlyList<DispatcharrChannel>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockDispatcharrClient.Setup(d => d.GetChannelsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string _, CancellationToken token) =>
            {
                started.TrySetResult();
                return release.Task.WaitAsync(token);
            });
        var first = _liveTvService.StampDispatcharrUuidsAsync(provider, [new LiveStreamInfo { StreamId = 9 }], CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var replacement = LiveTvService.CloneProjectionConfiguration(config);
        var next = replacement.Providers[0];
        switch (changed)
        {
            case "identity":
                next.ProviderId = Guid.NewGuid().ToString();
                break;
            case "xtream-password":
                next.Password += "-changed";
                break;
            case "dispatcharr-password":
                next.DispatcharrApiPass += "-changed";
                break;
            case "delay":
                next.RequestDelayMs++;
                break;
            case "generation":
                Plugin.Instance.UpdateConfiguration(replacement);
                break;
        }

        var second = _liveTvService.StampDispatcharrUuidsAsync(next, [new LiveStreamInfo { StreamId = 9 }], CancellationToken.None);
        _mockDispatcharrClient.Verify(d => d.GetChannelsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        release.SetResult([new DispatcharrChannel { Id = 9, Uuid = "00000000-0000-0000-0000-000000000001" }]);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class DispatcharrTestHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private async Task<CatalogBatchFixture> CreateCatalogBatchFixtureAsync()
    {
        var config = Plugin.Instance.Configuration;
        config.EnableLiveTv = true;
        config.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;
        var first = config.Providers[0];
        first.BaseUrl = "http://first-batch.invalid";
        config.Providers.Add(TestDataBuilder.CreateProviderConfig(baseUrl: "http://second-batch.invalid"));
        foreach (var provider in config.Providers)
        {
            provider.RequestDelayMs = 0;
            provider.MaxRetries = 0;
        }

        var paths = Mock.Of<IServerApplicationPaths>(item => item.DataPath == _tempPath);
        var store = new LiveChannelCatalogStore(paths, NullLogger<LiveChannelCatalogStore>.Instance);
        foreach (var provider in config.Providers)
        {
            var old = LiveChannelCatalogSnapshot.FromListings(
                LiveTvService.BuildLiveChannelCatalogStorageKey(provider),
                [new Category { CategoryId = 1, CategoryName = "Old" }],
                [new LiveStreamInfo { StreamId = 1, Name = "Old" }],
                provider.Username,
                provider.Password);
            old.CreatedAt = DateTime.UtcNow.AddDays(-2);
            await store.SaveAsync(old, CancellationToken.None);
        }

        var handler = new CatalogAttemptHandler();
        var httpClient = new HttpClient(handler);
        var client = new XtreamClient(httpClient, NullLogger<XtreamClient>.Instance);
        var logger = new CatalogJoinLogger();
        var service = new LiveTvService(client, _mockDispatcharrClient.Object, paths,
            Mock.Of<IServerApplicationHost>(), logger, store);
        return new CatalogBatchFixture(service, httpClient, handler, logger, store, first);
    }

    private sealed class CatalogBatchFixture(
        LiveTvService service,
        HttpClient httpClient,
        CatalogAttemptHandler handler,
        CatalogJoinLogger logger,
        LiveChannelCatalogStore store,
        ProviderConfig first) : IDisposable
    {
        public LiveTvService Service { get; } = service;

        public CatalogAttemptHandler Handler { get; } = handler;

        public CatalogJoinLogger Logger { get; } = logger;

        public LiveChannelCatalogStore Store { get; } = store;

        public ProviderConfig First { get; } = first;

        public void Dispose()
        {
            Service.Dispose();
            httpClient.Dispose();
        }
    }

    private sealed class CatalogAttemptHandler : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<(string Host, string Action), int> _attempts = new();

        public TaskCompletionSource SecondProviderStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseSecondProvider { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public HttpStatusCode SecondProviderStatus { get; set; } = HttpStatusCode.OK;

        public bool FirstProviderEmpty { get; set; }

        public int Attempts(string host, string action) => _attempts.GetValueOrDefault((host, action));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri ?? throw new InvalidOperationException("Request URI is missing.");
            var action = uri.Query.Contains("action=get_live_categories", StringComparison.Ordinal)
                ? "get_live_categories"
                : uri.Query.Contains("action=get_live_streams", StringComparison.Ordinal)
                    ? "get_live_streams"
                    : throw new InvalidOperationException("Unexpected provider action.");
            _attempts.AddOrUpdate((uri.Host, action), 1, static (_, count) => count + 1);
            if (uri.Host == "second-batch.invalid" && action == "get_live_categories")
            {
                SecondProviderStarted.TrySetResult();
                await ReleaseSecondProvider.Task.WaitAsync(cancellationToken);
                if (SecondProviderStatus != HttpStatusCode.OK)
                {
                    return new HttpResponseMessage(SecondProviderStatus);
                }
            }

            var body = FirstProviderEmpty && uri.Host == "first-batch.invalid" && action == "get_live_categories"
                ? "[]"
                : action == "get_live_categories"
                ? "[{\"category_id\":\"1\",\"category_name\":\"Group\"}]"
                : "[{\"stream_id\":2,\"name\":\"Channel\",\"category_id\":\"1\"}]";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        }
    }

    private sealed class TunerProjectionBarrierLogger : ILogger<XtreamTunerHost>, IDisposable
    {
        public TaskCompletionSource BeforeProjection { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource AfterProjection { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim ContinueProjection { get; } = new();

        public ManualResetEventSlim ContinuePublication { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (message.StartsWith("Projecting Live TV channels", StringComparison.Ordinal))
            {
                BeforeProjection.TrySetResult();
                if (!ContinueProjection.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("Timed out before tuner projection.");
                }
            }
            else if (message.StartsWith("Tag channels with their category", StringComparison.Ordinal))
            {
                AfterProjection.TrySetResult();
                if (!ContinuePublication.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("Timed out before tuner publication.");
                }
            }
        }

        public void Dispose()
        {
            ContinueProjection.Dispose();
            ContinuePublication.Dispose();
        }
    }

    private sealed class SnapshotBarrierLogger : ILogger<LiveTvService>, IDisposable
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim Release { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (formatter(state, exception).StartsWith("Live TV playlist:", StringComparison.Ordinal))
            {
                Started.TrySetResult();
                if (!Release.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("Timed out waiting to release the M3U projection.");
                }
            }
        }

        public void Dispose() => Release.Dispose();
    }

    private sealed class RefreshProjectionBarrierLogger(CancellationTokenSource newerCancellation) : ILogger<LiveTvService>, IDisposable
    {
        private int _projections;

        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim Release { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!formatter(state, exception).StartsWith("Projected ", StringComparison.Ordinal))
            {
                return;
            }

            if (Interlocked.Increment(ref _projections) == 1)
            {
                Started.TrySetResult();
                if (!Release.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("Timed out waiting to release the refresh projection.");
                }
            }
            else
            {
                newerCancellation.Cancel();
            }
        }

        public void Dispose() => Release.Dispose();
    }

    private sealed class SnapshotPublicationBarrierLogger(CancellationTokenSource newerCancellation) : ILogger<LiveTvService>, IDisposable
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ManualResetEventSlim Release { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (message.StartsWith("Prepared Live TV channel snapshot", StringComparison.Ordinal))
            {
                Started.TrySetResult();
                if (!Release.Wait(TimeSpan.FromSeconds(10)))
                {
                    throw new TimeoutException("Timed out waiting to publish the snapshot.");
                }
            }
            else if (message.StartsWith("Refreshed raw Live TV catalog", StringComparison.Ordinal))
            {
                newerCancellation.Cancel();
            }
        }

        public void Dispose() => Release.Dispose();
    }

    private sealed class CatalogJoinLogger : ILogger<LiveTvService>
    {
        public TaskCompletionSource Joined { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (message.Contains("Coalesced Live TV catalog request", StringComparison.Ordinal)
                || message.Contains("Waiting for active scheduled Live TV catalog refresh", StringComparison.Ordinal))
            {
                Joined.TrySetResult();
            }
        }
    }
}
