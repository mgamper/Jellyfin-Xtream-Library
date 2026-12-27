// Copyright (C) 2024  Roland Breitschaft

using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Jellyfin.Xtream.Library.Api;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service;
using Jellyfin.Xtream.Library.Service.Models;
using Jellyfin.Xtream.Library.Tests.Helpers;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Api;

[Collection("PluginSingletonTests")]
public sealed class CleanupSafetyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "xtream-clean-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<IXtreamClient> _client = new();
    private readonly SnapshotService _snapshots;
    private readonly StrmSyncService _sync;
    private readonly SyncController _controller;

    public CleanupSafetyTests()
    {
        Directory.CreateDirectory(_root);
        var paths = new Mock<IServerApplicationPaths>();
        paths.Setup(p => p.DataPath).Returns(_root);
        paths.Setup(p => p.PluginConfigurationsPath).Returns(_root);
        paths.Setup(p => p.ProgramDataPath).Returns(_root);
        paths.Setup(p => p.CachePath).Returns(_root);
        paths.Setup(p => p.TempDirectory).Returns(_root);
        paths.Setup(p => p.PluginsPath).Returns(_root);
        var plugin = new Plugin(paths.Object, new RealXmlSerializer());
        plugin.Configuration.Providers =
        [
            new ProviderConfig
            {
                BaseUrl = "http://provider0.test",
                Username = "u",
                Password = "p",
                LibraryPath = Path.Combine(_root, "library"),
                SyncMovies = true,
                SyncSeries = false,
                SyncParallelism = 1,
            },
        ];
        plugin.Configuration.EnableLiveTv = false;
        var dispatcharr = new Mock<IDispatcharrClient>();
        var lookup = new Mock<IMetadataLookupService>();
        var host = new Mock<IServerApplicationHost>();
        host.Setup(h => h.GetApiUrlForLocalAccess(It.IsAny<System.Net.IPAddress>(), It.IsAny<bool>()))
            .Returns("http://127.0.0.1:8096");
        _snapshots = new SnapshotService(paths.Object, NullLogger<SnapshotService>.Instance);
        var live = new LiveTvService(_client.Object, dispatcharr.Object, paths.Object, host.Object, NullLogger<LiveTvService>.Instance);
        _sync = new StrmSyncService(_client.Object, dispatcharr.Object, new Mock<ILibraryManager>().Object, lookup.Object,
            _snapshots, new SeriesCatalogStore(paths.Object, NullLogger<SeriesCatalogStore>.Instance), live, paths.Object,
            NullLogger<StrmSyncService>.Instance);
        _controller = new SyncController(_sync, _client.Object, dispatcharr.Object, lookup.Object, _snapshots, paths.Object,
            NullLogger<SyncController>.Instance);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SharedFolderCleanup_RefusesAndPreservesFilesAndSnapshots(bool movies)
    {
        var first = Plugin.Instance.Configuration.Providers[0];
        Plugin.Instance.Configuration.Providers.Add(new ProviderConfig { BaseUrl = "http://provider1.test", LibraryPath = first.LibraryPath });
        var file = CreateFile(movies ? "Movies" : "Series", "shared.strm");
        await _snapshots.SaveSnapshotAsync(new ContentSnapshot(), ProviderKey(first.BaseUrl));
        await _snapshots.SaveSnapshotAsync(new ContentSnapshot(), ProviderKey("http://provider1.test", 1));

        var result = movies ? await _controller.CleanMovies() : await _controller.CleanSeries();

        result.Should().BeOfType<BadRequestObjectResult>();
        File.Exists(file).Should().BeTrue();
        (await _snapshots.LoadLatestSnapshotAsync(ProviderKey(first.BaseUrl))).Should().NotBeNull();
        (await _snapshots.LoadLatestSnapshotAsync(ProviderKey("http://provider1.test", 1))).Should().NotBeNull();
    }

    [Fact]
    public async Task CleanupWithSymlink_RefusesWithoutDeletingTarget()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var file = CreateFile("outside", "other.strm");
        var movies = Path.Combine(Plugin.Instance.Configuration.Providers[0].LibraryPath, "Movies");
        Directory.CreateDirectory(movies);
        Directory.CreateSymbolicLink(Path.Combine(movies, "linked"), Path.GetDirectoryName(file)!);

        var result = await _controller.CleanMovies();

        result.Should().BeOfType<BadRequestObjectResult>();
        File.Exists(file).Should().BeTrue();
    }

    [Theory]
    [InlineData("http://provider1.test/movie/u/p/501.mp4")]
    [InlineData("unidentified stream")]
    public async Task CleanupWithForeignOrUnknownMovie_Refuses(string content)
    {
        var file = CreateFile("Movies", "foreign.strm");
        await File.WriteAllTextAsync(file, content);
        var first = Plugin.Instance.Configuration.Providers[0];
        await _snapshots.SaveSnapshotAsync(new ContentSnapshot(), ProviderKey(first.BaseUrl));

        var result = await _controller.CleanMovies();

        result.Should().BeOfType<BadRequestObjectResult>();
        (await File.ReadAllTextAsync(file)).Should().Be(content);
        (await _snapshots.LoadLatestSnapshotAsync(ProviderKey(first.BaseUrl))).Should().NotBeNull();
    }

    [Fact]
    public async Task IsolatedCleanup_InvalidatesSnapshotsAndDeletesFiles()
    {
        var first = Plugin.Instance.Configuration.Providers[0];
        Plugin.Instance.Configuration.Providers.Add(new ProviderConfig
        {
            BaseUrl = "http://provider1.test",
            LibraryPath = Path.Combine(_root, "other-library"),
        });
        var file = CreateFile("Movies", "own.strm");
        await _snapshots.SaveSnapshotAsync(new ContentSnapshot(), ProviderKey(first.BaseUrl));
        await _snapshots.SaveSnapshotAsync(new ContentSnapshot());
        await _snapshots.SaveSnapshotAsync(new ContentSnapshot(), ProviderKey("http://provider1.test", 1));

        var result = await _controller.CleanMovies();

        result.Should().BeOfType<OkObjectResult>();
        File.Exists(file).Should().BeFalse();
        (await _snapshots.LoadLatestSnapshotAsync(ProviderKey(first.BaseUrl))).Should().BeNull();
        (await _snapshots.LoadLatestSnapshotAsync()).Should().BeNull();
        (await _snapshots.LoadLatestSnapshotAsync(ProviderKey("http://provider1.test", 1))).Should().NotBeNull();
    }

    [Fact]
    public async Task DeletionFailure_DoesNotLeaveValidSnapshot()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var first = Plugin.Instance.Configuration.Providers[0];
        var file = CreateFile("Movies", "locked/own.strm");
        var deletedFile = CreateFile("Movies", "deleted.strm");
        var directory = Path.GetDirectoryName(file)!;
        await _snapshots.SaveSnapshotAsync(new ContentSnapshot(), ProviderKey(first.BaseUrl));
        var oldMode = File.GetUnixFileMode(directory);
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var result = await _controller.CleanMovies();

            result.Should().BeOfType<BadRequestObjectResult>();
            File.Exists(file).Should().BeTrue();
            File.Exists(deletedFile).Should().BeFalse();
            var response = ((BadRequestObjectResult)result).Value!;
            response.GetType().GetProperty("Deleted")!.GetValue(response).Should().Be(1);
            (await _snapshots.LoadLatestSnapshotAsync(ProviderKey(first.BaseUrl))).Should().BeNull();
        }
        finally
        {
            File.SetUnixFileMode(directory, oldMode);
        }

        first.EnableIncrementalSync = true;
        _client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Category { CategoryId = 1, CategoryName = "Movies" }]);
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StreamInfo { StreamId = 501, Name = "Recovered Film (2020)", ContainerExtension = "mp4" }]);
        _sync.ClearSuppression();
        var subsequent = await _sync.SyncAsync(CancellationToken.None);
        subsequent.WasIncrementalSync.Should().BeFalse("the partial cleanup invalidated its snapshot first");
        subsequent.MoviesCreated.Should().Be(1);
    }

    [Fact]
    public async Task SnapshotInvalidationFailure_DoesNotDeleteLibraryFiles()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        var first = Plugin.Instance.Configuration.Providers[0];
        var file = CreateFile("Movies", "own.strm");
        await _snapshots.SaveSnapshotAsync(new ContentSnapshot(), ProviderKey(first.BaseUrl));
        var snapshotDirectory = Path.Combine(_root, "xtream-library", ".snapshots", "provider-" + ProviderKey(first.BaseUrl));
        var oldMode = File.GetUnixFileMode(snapshotDirectory);
        File.SetUnixFileMode(snapshotDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var result = await _controller.CleanMovies();

            result.Should().BeOfType<BadRequestObjectResult>();
            File.Exists(file).Should().BeTrue();
            (await _snapshots.LoadLatestSnapshotAsync(ProviderKey(first.BaseUrl))).Should().NotBeNull();
        }
        finally
        {
            File.SetUnixFileMode(snapshotDirectory, oldMode);
        }
    }

    [Fact]
    public async Task ActiveCancellationResistantSync_TimesOutWithoutDeleting()
    {
        var release = new TaskCompletionSource<List<Category>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                entered.TrySetResult();
                return release.Task;
            });
        var file = CreateFile("Movies", "own.strm");
        var sync = _sync.SyncAsync(CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var result = await _controller.CleanMovies().WaitAsync(TimeSpan.FromSeconds(25));
            result.Should().BeOfType<BadRequestObjectResult>();
            File.Exists(file).Should().BeTrue();
            _sync.IsSyncActive.Should().BeTrue();
        }
        finally
        {
            release.TrySetResult([]);
            await sync.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    [Fact]
    public async Task CleanupReservation_BlocksSyncAndOtherCleanup()
    {
        _sync.TryEnterCleanup().Should().BeTrue();
        try
        {
            _sync.TryEnterCleanup().Should().BeFalse();
            var result = await _sync.SyncAsync(CancellationToken.None);
            result.Error.Should().Contain("already in progress");
            _client.Verify(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            _sync.ExitCleanup();
        }

        _sync.TryEnterCleanup().Should().BeTrue();
        _sync.ExitCleanup();
    }

    private string CreateFile(string folder, string name)
    {
        var path = Path.Combine(Plugin.Instance.Configuration.Providers[0].LibraryPath, folder, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, folder == "Series"
            ? "http://provider0.test/series/u/p/501.mp4"
            : "http://provider0.test/movie/u/p/501.mp4");
        return path;
    }

    private static string ProviderKey(string url, int index = 0)
        => $"{index}-{Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(url)))[..8].ToLowerInvariant()}";
}
