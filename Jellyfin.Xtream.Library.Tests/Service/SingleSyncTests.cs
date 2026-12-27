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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service;
using Jellyfin.Xtream.Library.Tests.Helpers;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

/// <summary>
/// Only one sync runs at a time, whoever starts it. The Sync and Retry buttons and the
/// scheduled task all end up in SyncAsync, and the buttons' own "already running" check leaves a
/// window before the sync marks itself as running.
/// </summary>
[Collection("PluginSingletonTests")]
public class SingleSyncTests : IDisposable
{
    private readonly string _libraryPath = Path.Combine(Path.GetTempPath(), "xtream-singlesync-" + Guid.NewGuid().ToString("N"));

    public SingleSyncTests() => Directory.CreateDirectory(_libraryPath);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_libraryPath, recursive: true);
        }
        catch (IOException)
        {
            // Best effort.
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task SecondSyncWhileOneRuns_ReturnsAtOnceWithoutRunning()
    {
        var release = new TaskCompletionSource<List<Category>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var categoryCalls = 0;
        var client = new Mock<IXtreamClient>();
        client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref categoryCalls);
                entered.TrySetResult();
                return release.Task;
            });

        var service = CreateService(client.Object);

        var first = service.SyncAsync(CancellationToken.None);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        service.IsSyncActive.Should().BeTrue();

        var second = await service.SyncAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        second.Error.Should().Contain("already in progress");
        categoryCalls.Should().Be(1, "the second sync must not touch the provider");

        release.SetResult(new List<Category>());
        await first.WaitAsync(TimeSpan.FromSeconds(30));
        service.IsSyncActive.Should().BeFalse("the slot is free again once the sync ends");
    }

    [Fact]
    public async Task RecoveryBlockedSyncIsRecordedInLastResultAndHistory()
    {
        var client = new Mock<IXtreamClient>();
        var service = CreateService(client.Object);
        string transactionDirectory = Path.Combine(_libraryPath, "xtream-library", ".transactions");
        Directory.CreateDirectory(transactionDirectory);
        string journalPath = Path.Combine(transactionDirectory, Guid.NewGuid().ToString("N") + "-1.json");
        await File.WriteAllTextAsync(journalPath, "{}");

        var result = await service.SyncAsync(CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ManualRecoveryRequired.Should().BeTrue();
        result.Error.Should().Contain("manual intervention");
        service.LastSyncResult.Should().BeSameAs(result);
        service.SyncHistory.Should().ContainSingle();
        service.SyncHistory[0].ManualRecoveryRequired.Should().BeTrue();
        client.Verify(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TwoProviderPartialBlockContinuesHealthyProviderAndPreservesDiagnostics()
    {
        var providerA = new ProviderConfig
        {
            ProviderId = Guid.NewGuid().ToString("N"),
            Name = "Provider A",
            BaseUrl = "http://provider-a.test",
            Username = "provider-a",
            Password = "secret-a",
            LibraryPath = Path.Combine(_libraryPath, "provider-a"),
            SyncMovies = true,
            SyncSeries = false,
            SyncParallelism = 1,
        };
        var providerB = new ProviderConfig
        {
            ProviderId = Guid.NewGuid().ToString("N"),
            Name = "Provider B",
            BaseUrl = "http://provider-b.test",
            Username = "provider-b",
            Password = "secret-b",
            LibraryPath = Path.Combine(_libraryPath, "provider-b"),
            SyncMovies = true,
            SyncSeries = false,
            SyncParallelism = 1,
        };

        var client = new Mock<IXtreamClient>();
        client.Setup(c => c.GetVodCategoryAsync(It.Is<ConnectionInfo>(info => info.UserName == "provider-a"), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        client.Setup(c => c.GetVodCategoryAsync(It.Is<ConnectionInfo>(info => info.UserName == "provider-b"), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var service = CreateService(client.Object, [providerA, providerB]);
        string providerBMovies = Path.Combine(providerB.LibraryPath, "Movies");
        Directory.CreateDirectory(providerBMovies);
        string providerBFile = Path.Combine(providerBMovies, "Blocked.strm");
        await File.WriteAllTextAsync(providerBFile, "old");

        var journal = new RecoverableSyncJournal(
            _libraryPath,
            providerB.ProviderId,
            DateTime.UtcNow.Ticks,
            [providerBMovies],
            _ => true,
            NullLogger.Instance);
        await journal.StartAsync(CancellationToken.None);
        await journal.ReplaceTextAsync(providerBFile, "new", CancellationToken.None);
        await journal.LeavePartialAsync(CancellationToken.None);

        string journalPath = Directory.GetFiles(
            Path.Combine(_libraryPath, "xtream-library", ".transactions"),
            "*.json",
            SearchOption.TopDirectoryOnly).Should().ContainSingle().Subject;
        Directory.Delete(journalPath + ".backups", recursive: true);

        var result = await service.SyncAsync(CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ManualRecoveryRequired.Should().BeTrue();
        result.BlockedProviderRecoveryReasons.Should().ContainKey(providerB.ProviderId);
        result.BlockedProviderRecoveryReasons[providerB.ProviderId].Should().NotBeNullOrEmpty();
        result.Error.Should().Contain(providerB.ProviderId);
        (await File.ReadAllTextAsync(providerBFile)).Should().Be("new",
            "the blocked provider must not be rolled back or mutated again by the sync loop");
        service.LastSyncResult.Should().BeSameAs(result);
        service.SyncHistory.Should().ContainSingle();
        service.SyncHistory[0].BlockedProviderRecoveryReasons.Should().ContainKey(providerB.ProviderId);

        client.Verify(
            c => c.GetVodCategoryAsync(
                It.Is<ConnectionInfo>(info => info.UserName == "provider-a"),
                It.IsAny<CancellationToken>()),
            Times.Once);
        client.Verify(
            c => c.GetVodCategoryAsync(
                It.Is<ConnectionInfo>(info => info.UserName == "provider-b"),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task SyncWithoutProvidersStillCleansObsoleteLegacyHistory()
    {
        var client = new Mock<IXtreamClient>();
        var service = CreateService(client.Object);
        Plugin.Instance.Configuration.Providers.Clear();
        var root = Path.Combine(_libraryPath, "xtream-library", "catchup-history");
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, CatchupHistoryStore.FileName("0123456789abcdef", 7));
        var now = DateTimeOffset.UtcNow;
        var json = System.Text.Json.JsonSerializer.Serialize(new CatchupHistoryFile
        {
            Version = 1,
            Programmes = [new CatchupHistoryEntry(now.AddDays(-41).ToUnixTimeSeconds(), now.AddDays(-40).ToUnixTimeSeconds(), "old", string.Empty)],
        });
        await File.WriteAllTextAsync(path, json);

        var result = await service.SyncAsync(CancellationToken.None);

        result.Error.Should().Contain("No providers");
        File.Exists(path).Should().BeFalse();
        client.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
        client.Verify(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SyncRefreshesLiveDataOnceButKeepsMovieScheduleIndependent()
    {
        var client = new Mock<IXtreamClient>();
        client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category>());
        client.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Category { CategoryId = 1, CategoryName = "Group" }]);
        client.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 1, Name = "Channel", EpgChannelId = "one" }]);
        var start = DateTime.UtcNow.AddHours(-1).ToString("yyyyMMddHHmmss +0000", CultureInfo.InvariantCulture);
        var stop = DateTime.UtcNow.AddHours(3).ToString("yyyyMMddHHmmss +0000", CultureInfo.InvariantCulture);
        client.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync($"<tv><programme channel=\"one\" start=\"{start}\" stop=\"{stop}\"><title>Show</title></programme></tv>");
        var service = CreateService(client.Object);
        Plugin.Instance.Configuration.EnableLiveTv = true;
        Plugin.Instance.Configuration.EnableEpg = true;
        Plugin.Instance.Configuration.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;

        var first = await service.SyncAsync(CancellationToken.None);
        var second = await service.SyncAsync(CancellationToken.None);

        first.Success.Should().BeTrue(first.Error);
        second.Success.Should().BeTrue(second.Error);
        client.Verify(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        client.Verify(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SyncReportsProviderEpgFailureWithoutRepeatingItOnNextSync()
    {
        var client = new Mock<IXtreamClient>();
        client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category>());
        client.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Category { CategoryId = 1, CategoryName = "Group" }]);
        client.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 1, Name = "Channel", EpgChannelId = "one" }]);
        client.Setup(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        var service = CreateService(client.Object);
        Plugin.Instance.Configuration.EnableLiveTv = true;
        Plugin.Instance.Configuration.EnableEpg = true;
        Plugin.Instance.Configuration.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;

        var first = await service.SyncAsync(CancellationToken.None);
        var second = await service.SyncAsync(CancellationToken.None);

        first.Success.Should().BeFalse();
        first.Error.Should().Contain("EPG");
        second.Success.Should().BeFalse();
        client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SyncRefreshesOnlyRequiredJsonFallbackAndReusesItOnNextRun()
    {
        var client = new Mock<IXtreamClient>();
        client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category>());
        client.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Category { CategoryId = 1, CategoryName = "Group" }]);
        client.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 1, Name = "Channel" }]);
        var now = DateTimeOffset.UtcNow;
        client.Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EpgListings
            {
                Listings = [new EpgProgram { Title = "U2hvdw==", StartTimestamp = now.AddHours(-1).ToUnixTimeSeconds(), StopTimestamp = now.AddHours(3).ToUnixTimeSeconds() }],
            });
        var service = CreateService(client.Object);
        Plugin.Instance.Configuration.EnableLiveTv = true;
        Plugin.Instance.Configuration.EnableEpg = true;
        Plugin.Instance.Configuration.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;

        var first = await service.SyncAsync(CancellationToken.None);
        var second = await service.SyncAsync(CancellationToken.None);

        first.Success.Should().BeTrue(first.Error);
        second.Success.Should().BeTrue(second.Error);
        client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()), Times.Once);
        client.Verify(c => c.GetXmltvAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SyncReportsFailedJsonFallbackWithoutRetryStorm()
    {
        var client = new Mock<IXtreamClient>();
        client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category>());
        client.Setup(c => c.GetLiveCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Category { CategoryId = 1, CategoryName = "Group" }]);
        client.Setup(c => c.GetAllLiveStreamsAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new LiveStreamInfo { StreamId = 1, Name = "Channel" }]);
        client.Setup(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((EpgListings?)null);
        var service = CreateService(client.Object);
        Plugin.Instance.Configuration.EnableLiveTv = true;
        Plugin.Instance.Configuration.EnableEpg = true;
        Plugin.Instance.Configuration.LiveChannelMode = LiveChannelSelectionMode.IncludeAll;

        var first = await service.SyncAsync(CancellationToken.None);
        var second = await service.SyncAsync(CancellationToken.None);

        first.Success.Should().BeFalse();
        second.Success.Should().BeFalse();
        client.Verify(c => c.GetSimpleDataTableAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()), Times.Once);
    }

    private StrmSyncService CreateService(IXtreamClient client)
        => CreateService(client, new List<ProviderConfig>
        {
            new()
            {
                Name = "test",
                BaseUrl = "http://provider.test",
                Username = "u",
                Password = "p",
                LibraryPath = _libraryPath,
                SyncMovies = true,
                SyncSeries = false,
                SyncParallelism = 1,
            },
        });

    private StrmSyncService CreateService(IXtreamClient client, IReadOnlyCollection<ProviderConfig> providers)
    {
        var appPaths = new Mock<IServerApplicationPaths>();
        appPaths.Setup(p => p.PluginConfigurationsPath).Returns(_libraryPath);
        appPaths.Setup(p => p.DataPath).Returns(_libraryPath);
        appPaths.Setup(p => p.ProgramDataPath).Returns(_libraryPath);
        appPaths.Setup(p => p.CachePath).Returns(_libraryPath);
        appPaths.Setup(p => p.TempDirectory).Returns(_libraryPath);
        appPaths.Setup(p => p.PluginsPath).Returns(_libraryPath);

        var plugin = new Plugin(appPaths.Object, new RealXmlSerializer());
        plugin.Configuration.Providers = providers.ToList();
        plugin.Configuration.EnableLiveTv = false;
        plugin.Configuration.EnableMetadataLookup = false;

        var host = new Mock<IServerApplicationHost>();
        host.Setup(h => h.GetApiUrlForLocalAccess(It.IsAny<System.Net.IPAddress>(), It.IsAny<bool>()))
            .Returns("http://127.0.0.1:8096");

        return new StrmSyncService(
            client,
            new Mock<IDispatcharrClient>().Object,
            new Mock<ILibraryManager>().Object,
            new Mock<IMetadataLookupService>().Object,
            new SnapshotService(appPaths.Object, NullLogger<SnapshotService>.Instance),
            new SeriesCatalogStore(appPaths.Object, NullLogger<SeriesCatalogStore>.Instance),
            new LiveTvService(client, new Mock<IDispatcharrClient>().Object, appPaths.Object, host.Object, NullLogger<LiveTvService>.Instance),
            appPaths.Object,
            NullLogger<StrmSyncService>.Instance);
    }
}
