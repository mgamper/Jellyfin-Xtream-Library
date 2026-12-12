using System;
using System.Collections.Generic;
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

[Collection("PluginSingletonTests")]
public sealed class SeriesFolderIdChangeTests : IDisposable
{
    private const int SeriesId = 7;
    private const int CategoryId = 1;
    private static readonly DateTime InitialModified = new(2025, 1, 5, 11, 9, 15, DateTimeKind.Utc);

    private readonly string _libraryPath = Path.Combine(
        Path.GetTempPath(),
        "xtream-series-folder-id-" + Guid.NewGuid().ToString("N"));
    private readonly string _outsidePath = Path.Combine(
        Path.GetTempPath(),
        "xtream-series-outside-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<IXtreamClient> _client = new();
    private readonly Mock<IMetadataLookupService> _metadataLookup = new();
    private readonly List<Episode> _episodes = new() { NewEpisode(11, 1, "Pilot") };
    private string? _providerTmdbId;
    private DateTime _lastModified = InitialModified;

    public SeriesFolderIdChangeTests()
    {
        Directory.CreateDirectory(_libraryPath);
        _client.Setup(client => client.GetSeriesCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Category> { new() { CategoryId = CategoryId, CategoryName = "Shows" } });
        _client.Setup(client => client.GetSeriesByCategoryAsync(
                It.IsAny<ConnectionInfo>(),
                CategoryId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new List<Series>
            {
                new()
                {
                    SeriesId = SeriesId,
                    Name = "Show (2020)",
                    CategoryId = CategoryId,
                    LastModified = _lastModified,
                },
            });
        _client.Setup(client => client.GetSeriesStreamsBySeriesAsync(
                It.IsAny<ConnectionInfo>(),
                SeriesId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new SeriesStreamInfo
            {
                Info = new SeriesInfo { Name = "Show (2020)", Tmdb = _providerTmdbId },
                Seasons = new List<Season> { new() { SeasonNumber = 1 } },
                Episodes = new Dictionary<int, ICollection<Episode>> { [1] = _episodes.ToList() },
            });
        _metadataLookup.Setup(lookup => lookup.LookupSeriesTvdbIdAsync(
                It.IsAny<string>(),
                It.IsAny<int?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
    }

    public void Dispose()
    {
        if (Directory.Exists(_libraryPath))
        {
            Directory.Delete(_libraryPath, recursive: true);
        }

        if (Directory.Exists(_outsidePath))
        {
            Directory.Delete(_outsidePath, recursive: true);
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task SmartSkipAndCleanupOff_ProviderIdChangeKeepsExistingFolderAndContents()
    {
        var first = await RunSyncAsync().ConfigureAwait(true);
        first.Success.Should().BeTrue(first.Error);

        string seriesRoot = Path.Combine(_libraryPath, "Series");
        var existingFolders = Directory.GetDirectories(seriesRoot);
        existingFolders.Should().ContainSingle();
        string existingFolder = existingFolders[0];
        string[] initialFiles = Directory.GetFiles(existingFolder, "*", SearchOption.AllDirectories);
        var initialContents = initialFiles.ToDictionary(
            path => Path.GetRelativePath(existingFolder, path),
            File.ReadAllBytes,
            StringComparer.Ordinal);

        _providerTmdbId = "9";
        _lastModified = InitialModified.AddHours(1);
        _episodes.Add(NewEpisode(12, 2, "Second"));

        var second = await RunSyncAsync().ConfigureAwait(true);

        second.Success.Should().BeTrue(second.Error);
        Directory.GetDirectories(seriesRoot).Should().Equal(existingFolder);
        second.FilesDeleted.Should().Be(0);
        second.EpisodesDeleted.Should().Be(0);

        foreach (var (relativePath, contents) in initialContents)
        {
            string path = Path.Combine(existingFolder, relativePath);
            File.Exists(path).Should().BeTrue($"existing file {relativePath} must be preserved");
            File.ReadAllBytes(path).Should().Equal(contents, $"existing file {relativePath} must not be rewritten");
        }

        File.Exists(Path.Combine(existingFolder, "Season 1", "Show - S01E02 - Second.strm"))
            .Should().BeTrue("the new episode belongs in the existing ID-tagged folder");
    }

    [Fact]
    public async Task SharedRoot_ForeignProviderCollisionFailsBeforeWritingAndPreservesAllFiles()
    {
        var first = await RunSyncAsync().ConfigureAwait(true);
        first.Success.Should().BeTrue(first.Error);

        string seriesRoot = Path.Combine(_libraryPath, "Series");
        string existingFolder = Directory.GetDirectories(seriesRoot).Should().ContainSingle().Subject;
        var before = Directory.GetFiles(existingFolder, "*", SearchOption.AllDirectories)
            .ToDictionary(
                path => path,
                File.ReadAllBytes,
                StringComparer.Ordinal);

        _episodes.Add(NewEpisode(12, 2, "Second"));
        var second = await RunSyncAsync(includeSecondProvider: true).ConfigureAwait(true);

        second.FailedItems.Should().ContainSingle(item =>
            item.ItemType == "Series" &&
            item.Name == "Show (2020)" &&
            item.ErrorMessage.Contains("ownership", StringComparison.OrdinalIgnoreCase));
        Directory.GetDirectories(seriesRoot).Should().ContainSingle(existingFolder);
        second.FilesDeleted.Should().Be(0);
        second.EpisodesDeleted.Should().Be(0);
        foreach (var (path, contents) in before)
        {
            File.Exists(path).Should().BeTrue();
            File.ReadAllBytes(path).Should().Equal(contents);
        }

        File.Exists(Path.Combine(existingFolder, "Season 1", "Show - S01E02 - Second.strm"))
            .Should().BeFalse("ownership must be checked before writing any episode");
        _client.Verify(
            client => client.GetSeriesStreamsBySeriesAsync(
                It.Is<ConnectionInfo>(connection => connection.BaseUrl == "http://other-provider.test"),
                SeriesId,
                It.IsAny<CancellationToken>()),
            Times.Never());
    }

    [Fact]
    public async Task MixedAndUnknownFolderOwnership_FailsClosedAndProtectsFilesFromCleanup()
    {
        var first = await RunSyncAsync().ConfigureAwait(true);
        first.Success.Should().BeTrue(first.Error);

        string seriesRoot = Path.Combine(_libraryPath, "Series");
        string existingFolder = Directory.GetDirectories(seriesRoot).Should().ContainSingle().Subject;
        string[] strms = Directory.GetFiles(existingFolder, "*.strm", SearchOption.AllDirectories);
        strms.Should().ContainSingle();
        string unknownStrm = Path.Combine(existingFolder, "Season 1", "Foreign - S01E02.strm");
        Directory.CreateDirectory(Path.GetDirectoryName(unknownStrm)!);
        File.WriteAllText(unknownStrm, "http://removed-provider.test/series/old/pass/1000.mkv");
        string foreignNfo = Path.Combine(existingFolder, "Season 1", "Foreign - S01E02.nfo");
        File.WriteAllText(foreignNfo, "<episodedetails><plot>keep</plot></episodedetails>");
        var before = Directory.GetFiles(existingFolder, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.ReadAllBytes, StringComparer.Ordinal);

        var result = await RunSyncAsync(cleanupOrphans: true).ConfigureAwait(true);

        result.FailedItems.Should().ContainSingle(item =>
            item.ItemType == "Series" &&
            item.ErrorMessage.Contains("ownership", StringComparison.OrdinalIgnoreCase));
        result.FilesDeleted.Should().Be(0);
        result.EpisodesDeleted.Should().Be(0);
        foreach (var (path, contents) in before)
        {
            File.Exists(path).Should().BeTrue($"conflict must preserve {Path.GetFileName(path)}");
            File.ReadAllBytes(path).Should().Equal(contents);
        }

        _client.Verify(
            client => client.GetSeriesStreamsBySeriesAsync(
                It.IsAny<ConnectionInfo>(),
                SeriesId,
                It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public async Task OrphanEpisodeNfoWithUnknownOwnership_FailsBeforeAnyWrite()
    {
        var first = await RunSyncAsync().ConfigureAwait(true);
        first.Success.Should().BeTrue(first.Error);

        string seriesRoot = Path.Combine(_libraryPath, "Series");
        string existingFolder = Directory.GetDirectories(seriesRoot).Should().ContainSingle().Subject;
        string nfo = Path.Combine(existingFolder, "Season 1", "Unowned - S01E02.nfo");
        File.WriteAllText(nfo, "<episodedetails><plot>preserve</plot></episodedetails>");
        string[] existingStrms = Directory.GetFiles(existingFolder, "*.strm", SearchOption.AllDirectories);
        var before = existingStrms.Append(nfo)
            .ToDictionary(path => path, File.ReadAllBytes, StringComparer.Ordinal);
        _episodes.Add(NewEpisode(12, 2, "Unowned"));

        var result = await RunSyncAsync().ConfigureAwait(true);

        result.FailedItems.Should().ContainSingle(item =>
            item.ItemType == "Series" &&
            item.ErrorMessage.Contains("ownership", StringComparison.OrdinalIgnoreCase));
        Directory.GetFiles(existingFolder, "*.strm", SearchOption.AllDirectories).Should().HaveCount(1);
        foreach (var (path, contents) in before)
        {
            File.ReadAllBytes(path).Should().Equal(contents);
        }

        File.Exists(Path.Combine(existingFolder, "Season 1", "Show - S01E02 - Unowned.strm"))
            .Should().BeFalse();
        _client.Verify(
            client => client.GetSeriesStreamsBySeriesAsync(
                It.IsAny<ConnectionInfo>(),
                SeriesId,
                It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public async Task AmbiguousMatchingFolders_FailInsteadOfChoosingByEnumerationOrder()
    {
        var first = await RunSyncAsync().ConfigureAwait(true);
        first.Success.Should().BeTrue(first.Error);

        string seriesRoot = Path.Combine(_libraryPath, "Series");
        string existingFolder = Directory.GetDirectories(seriesRoot).Should().ContainSingle().Subject;
        string duplicateFolder = Path.Combine(seriesRoot, "Show (2020) [tmdbid-99]");
        string duplicateEpisodeFolder = Path.Combine(duplicateFolder, "Season 1");
        Directory.CreateDirectory(duplicateEpisodeFolder);
        File.WriteAllText(
            Path.Combine(duplicateEpisodeFolder, "Show - S01E01 - Pilot.strm"),
            File.ReadAllText(Path.Combine(existingFolder, "Season 1", "Show - S01E01 - Pilot.strm")));
        var before = Directory.GetFiles(seriesRoot, "*", SearchOption.AllDirectories)
            .ToDictionary(path => path, File.ReadAllBytes, StringComparer.Ordinal);

        var result = await RunSyncAsync().ConfigureAwait(true);

        result.FailedItems.Should().ContainSingle(item =>
            item.ItemType == "Series" &&
            item.ErrorMessage.Contains("ownership", StringComparison.OrdinalIgnoreCase));
        Directory.GetDirectories(seriesRoot).Should().Contain(existingFolder).And.Contain(duplicateFolder);
        foreach (var (path, contents) in before)
        {
            File.ReadAllBytes(path).Should().Equal(contents);
        }

        _client.Verify(
            client => client.GetSeriesStreamsBySeriesAsync(
                It.IsAny<ConnectionInfo>(),
                SeriesId,
                It.IsAny<CancellationToken>()),
            Times.Once());
    }

    [Fact]
    public async Task SeriesFolderSymlink_FailsClosedWithoutWritingOutsideSeriesRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var first = await RunSyncAsync().ConfigureAwait(true);
        first.Success.Should().BeTrue(first.Error);

        string seriesRoot = Path.Combine(_libraryPath, "Series");
        string existingFolder = Directory.GetDirectories(seriesRoot).Should().ContainSingle().Subject;
        string outsideSeason = Path.Combine(_outsidePath, "Season 1");
        Directory.CreateDirectory(outsideSeason);
        string outsideEpisode = Path.Combine(outsideSeason, "Show - S01E01 - Pilot.strm");
        File.WriteAllText(outsideEpisode, "http://provider.test/u/p/series/7/11.mkv");
        Directory.Delete(existingFolder, recursive: true);
        Directory.CreateSymbolicLink(existingFolder, _outsidePath);
        _episodes.Add(NewEpisode(12, 2, "Second"));

        var result = await RunSyncAsync().ConfigureAwait(true);

        result.FailedItems.Should().ContainSingle(item =>
            item.ItemType == "Series" &&
            item.ErrorMessage.Contains("ownership", StringComparison.OrdinalIgnoreCase));
        File.ReadAllText(outsideEpisode).Should().Be("http://provider.test/u/p/series/7/11.mkv");
        File.Exists(Path.Combine(outsideSeason, "Show - S01E02 - Second.strm")).Should().BeFalse();
    }

    [Fact]
    public async Task SeriesEpisodeSymlink_FailsClosedWithoutOverwritingItsTarget()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var first = await RunSyncAsync().ConfigureAwait(true);
        first.Success.Should().BeTrue(first.Error);

        string seriesRoot = Path.Combine(_libraryPath, "Series");
        string existingFolder = Directory.GetDirectories(seriesRoot).Should().ContainSingle().Subject;
        string outsideTarget = Path.Combine(_outsidePath, "target.strm");
        Directory.CreateDirectory(_outsidePath);
        File.WriteAllText(outsideTarget, "outside content");
        string linkedEpisode = Path.Combine(existingFolder, "Season 1", "Show - S01E02 - Second.strm");
        File.CreateSymbolicLink(linkedEpisode, outsideTarget);
        _episodes.Add(NewEpisode(12, 2, "Second"));

        var result = await RunSyncAsync().ConfigureAwait(true);

        result.FailedItems.Should().ContainSingle(item =>
            item.ItemType == "Series" &&
            item.ErrorMessage.Contains("ownership", StringComparison.OrdinalIgnoreCase));
        File.ReadAllText(outsideTarget).Should().Be("outside content");
        File.Exists(linkedEpisode).Should().BeTrue();
    }

    private async Task<SyncResult> RunSyncAsync(
        bool includeSecondProvider = false,
        bool cleanupOrphans = false)
    {
        var appPaths = new Mock<IServerApplicationPaths>();
        appPaths.Setup(paths => paths.PluginConfigurationsPath).Returns(_libraryPath);
        appPaths.Setup(paths => paths.DataPath).Returns(_libraryPath);
        appPaths.Setup(paths => paths.ProgramDataPath).Returns(_libraryPath);
        appPaths.Setup(paths => paths.CachePath).Returns(_libraryPath);
        appPaths.Setup(paths => paths.TempDirectory).Returns(_libraryPath);
        appPaths.Setup(paths => paths.PluginsPath).Returns(_libraryPath);

        var plugin = new Plugin(appPaths.Object, new RealXmlSerializer());
        var providers = new List<ProviderConfig>
        {
            new()
            {
                Name = "test",
                BaseUrl = "http://provider.test",
                Username = "u",
                Password = "p",
                LibraryPath = _libraryPath,
                SyncMovies = false,
                SyncSeries = true,
                EnableIncrementalSync = true,
                SmartSkipExisting = false,
                CleanupOrphans = cleanupOrphans,
                DownloadArtworkForUnmatched = false,
                SyncParallelism = 1,
            },
        };
        if (includeSecondProvider)
        {
            providers.Add(new ProviderConfig
            {
                Name = "other",
                BaseUrl = "http://other-provider.test",
                Username = "other-user",
                Password = "other-password",
                LibraryPath = _libraryPath,
                SyncMovies = false,
                SyncSeries = true,
                EnableIncrementalSync = true,
                SmartSkipExisting = false,
                CleanupOrphans = true,
                DownloadArtworkForUnmatched = false,
                SyncParallelism = 1,
            });
        }

        plugin.Configuration.Providers = providers;
        plugin.Configuration.EnableLiveTv = false;
        plugin.Configuration.EnableMetadataLookup = true;

        var host = new Mock<IServerApplicationHost>();
        host.Setup(server => server.GetApiUrlForLocalAccess(It.IsAny<System.Net.IPAddress>(), It.IsAny<bool>()))
            .Returns("http://127.0.0.1:8096");

        var dispatcharr = new Mock<IDispatcharrClient>();
        var service = new StrmSyncService(
            _client.Object,
            dispatcharr.Object,
            new Mock<ILibraryManager>().Object,
            _metadataLookup.Object,
            new SnapshotService(appPaths.Object, NullLogger<SnapshotService>.Instance),
            new SeriesCatalogStore(appPaths.Object, NullLogger<SeriesCatalogStore>.Instance),
            new LiveTvService(
                _client.Object,
                dispatcharr.Object,
                appPaths.Object,
                host.Object,
                NullLogger<LiveTvService>.Instance),
            appPaths.Object,
            NullLogger<StrmSyncService>.Instance);

        return await service.SyncAsync(CancellationToken.None).ConfigureAwait(true);
    }

    private static Episode NewEpisode(int id, int number, string title)
        => new()
        {
            EpisodeId = id,
            EpisodeNum = number,
            Season = 1,
            Title = title,
            ContainerExtension = "mkv",
        };
}
