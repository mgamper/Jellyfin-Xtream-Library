// Copyright (C) 2024  Roland Breitschaft

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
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
using Newtonsoft.Json;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

[Collection("PluginSingletonTests")]
public sealed class CatalogCleanupIntegrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "xtream-catalog-integration-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<IXtreamClient> _client = new();
    private readonly ProviderConfig _provider;
    private readonly StrmSyncService _service;
    private List<StreamInfo> _movies = Movies(1, 10);

    public CatalogCleanupIntegrationTests()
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
        _provider = new ProviderConfig
        {
            BaseUrl = "http://provider.test",
            Username = "user",
            Password = "password",
            LibraryPath = _root,
            SyncMovies = true,
            SyncSeries = false,
            SyncParallelism = 1,
            CleanupOrphans = true,
            OrphanSafetyThreshold = 1,
            LightweightMovieSync = true,
            DownloadArtworkForUnmatched = false,
        };
        plugin.Configuration.Providers = [_provider];
        plugin.Configuration.EnableMetadataLookup = false;
        plugin.Configuration.EnableLiveTv = false;
        _client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Category { CategoryId = 1, CategoryName = "Movies" }]);
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _movies);
        var host = new Mock<IServerApplicationHost>();
        host.Setup(h => h.GetApiUrlForLocalAccess(It.IsAny<IPAddress>(), It.IsAny<bool>()))
            .Returns("http://127.0.0.1:8096");
        var dispatcharr = new Mock<IDispatcharrClient>();
        _service = new StrmSyncService(
            _client.Object,
            dispatcharr.Object,
            new Mock<ILibraryManager>().Object,
            new Mock<IMetadataLookupService>().Object,
            new SnapshotService(paths.Object, NullLogger<SnapshotService>.Instance),
            new SeriesCatalogStore(paths.Object, NullLogger<SeriesCatalogStore>.Instance),
            new LiveTvService(_client.Object, dispatcharr.Object, paths.Object, host.Object, NullLogger<LiveTvService>.Instance),
            paths.Object,
            NullLogger<StrmSyncService>.Instance);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task BootstrapPreservesOrphanThenComparableRunCleansItWithoutDetailRequests()
    {
        string orphan = SeedOrphan();

        var first = await _service.SyncAsync(CancellationToken.None);
        File.Exists(orphan).Should().BeTrue();
        first.CatalogCleanupReasons.Should().Contain(reason => reason.Contains("No comparable", StringComparison.Ordinal));
        first.MoviesDeleted.Should().Be(0);

        var second = await _service.SyncAsync(CancellationToken.None);
        second.MoviesDeleted.Should().Be(1);
        File.Exists(orphan).Should().BeFalse();
        _client.Verify(c => c.GetVodInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ExactlyTenPercentMayBeRemovedButMoreThanTenPercentCannotBeHiddenByAdditions()
    {
        (await _service.SyncAsync(CancellationToken.None)).Success.Should().BeTrue();
        string first = MovieFile(1);
        string second = MovieFile(2);
        string baseline = await File.ReadAllTextAsync(BaselinePath);
        _movies = Movies(3, 8).Concat(Movies(100, 2)).ToList();

        var blocked = await _service.SyncAsync(CancellationToken.None);
        var repeated = await _service.SyncAsync(CancellationToken.None);
        blocked.CatalogCleanupReasons.Should().Contain(reason => reason.Contains("More than 10%", StringComparison.Ordinal));
        repeated.MoviesDeleted.Should().Be(0);
        File.Exists(first).Should().BeTrue();
        File.Exists(second).Should().BeTrue();
        (await File.ReadAllTextAsync(BaselinePath)).Should().Be(baseline);

        _movies = Movies(2, 9);
        var allowed = await _service.SyncAsync(CancellationToken.None);
        allowed.MoviesDeleted.Should().BeGreaterThanOrEqualTo(1);
        File.Exists(first).Should().BeFalse();
        File.Exists(second).Should().BeTrue();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.BadGateway)]
    public async Task HttpFailuresPreserveFilesAndAcceptedBaseline(HttpStatusCode status)
    {
        await _service.SyncAsync(CancellationToken.None);
        string orphan = SeedOrphan();
        string baseline = await File.ReadAllTextAsync(BaselinePath);
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("synthetic failure", null, status));

        var result = await _service.SyncAsync(CancellationToken.None);

        result.Success.Should().BeFalse();
        File.Exists(orphan).Should().BeTrue();
        (await File.ReadAllTextAsync(BaselinePath)).Should().Be(baseline);
    }

    [Fact]
    public async Task InvalidJsonAndCancellationPreserveFilesAndAcceptedBaseline()
    {
        await _service.SyncAsync(CancellationToken.None);
        string orphan = SeedOrphan();
        string baseline = await File.ReadAllTextAsync(BaselinePath);
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new JsonReaderException("synthetic invalid JSON"));
        (await _service.SyncAsync(CancellationToken.None)).Success.Should().BeFalse();

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        (await _service.SyncAsync(cts.Token)).Success.Should().BeFalse();
        File.Exists(orphan).Should().BeTrue();
        (await File.ReadAllTextAsync(BaselinePath)).Should().Be(baseline);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderTimeoutPreservesFilesAndAcceptedBaseline(bool taskCanceled)
    {
        await _service.SyncAsync(CancellationToken.None);
        string orphan = SeedOrphan();
        string baseline = await File.ReadAllTextAsync(BaselinePath);
        Exception timeout = taskCanceled ? new TaskCanceledException("synthetic timeout") : new TimeoutException("synthetic timeout");
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ThrowsAsync(timeout);

        var result = await _service.SyncAsync(CancellationToken.None);

        result.Success.Should().BeFalse();
        File.Exists(orphan).Should().BeTrue();
        (await File.ReadAllTextAsync(BaselinePath)).Should().Be(baseline);
    }

    [Fact]
    public async Task PersistenceFailureBlocksCleanupAndDoesNotAdvanceTheBaseline()
    {
        await _service.SyncAsync(CancellationToken.None);
        string orphan = SeedOrphan();
        string baseline = await File.ReadAllTextAsync(BaselinePath);
        Directory.CreateDirectory(BaselinePath + ".next");

        var result = await _service.SyncAsync(CancellationToken.None);

        result.Success.Should().BeFalse();
        result.CatalogCleanupReasons.Should().Contain(reason => reason.Contains("persisted", StringComparison.Ordinal));
        File.Exists(orphan).Should().BeTrue();
        (await File.ReadAllTextAsync(BaselinePath)).Should().Be(baseline);
    }

    [Fact]
    public async Task ReorderingProvidersDoesNotDiscardTheStableBaseline()
    {
        await _service.SyncAsync(CancellationToken.None);
        string orphan = SeedOrphan();
        Plugin.Instance.Configuration.Providers.Insert(0, new ProviderConfig { IsEnabled = false });

        var result = await _service.SyncAsync(CancellationToken.None);

        result.MoviesDeleted.Should().Be(1);
        File.Exists(orphan).Should().BeFalse();
    }

    [Fact]
    public async Task SuspiciousProviderDoesNotPreventIndependentProviderCleanupInSharedFolder()
    {
        var other = new ProviderConfig
        {
            BaseUrl = "http://other.test",
            Username = "user",
            Password = "password",
            LibraryPath = _root,
            SyncMovies = true,
            SyncSeries = false,
            SyncParallelism = 1,
            CleanupOrphans = true,
            OrphanSafetyThreshold = 1,
            LightweightMovieSync = true,
            DownloadArtworkForUnmatched = false,
        };
        Plugin.Instance.Configuration.Providers.Add(other);
        var otherMovies = Movies(1, 10).Select(movie =>
        {
            movie.Name = "Other " + movie.Name;
            return movie;
        }).ToList();
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((ConnectionInfo connection, int _, CancellationToken _) =>
                connection.BaseUrl.Contains("other.test", StringComparison.Ordinal) ? otherMovies : _movies);
        (await _service.SyncAsync(CancellationToken.None)).Success.Should().BeTrue();
        string original = MovieFile(1);
        string folder = Path.Combine(_root, "Movies", "Other Old Movie (2020)");
        Directory.CreateDirectory(folder);
        string otherOrphan = Path.Combine(folder, "Other Old Movie (2020).strm");
        await File.WriteAllTextAsync(otherOrphan, "http://other.test/movie/user/password/999.mp4");
        _movies = Movies(3, 8).Concat(Movies(100, 2)).ToList();

        var result = await _service.SyncAsync(CancellationToken.None);

        result.CatalogCleanupReasons.Should().Contain(reason => reason.Contains("More than 10%", StringComparison.Ordinal));
        File.Exists(original).Should().BeTrue();
        File.Exists(otherOrphan).Should().BeFalse();
    }

    [Fact]
    public async Task PartialCategoryFailureDoesNotAdvanceBaselineOrRemoveExistingFiles()
    {
        _client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new Category { CategoryId = 1, CategoryName = "Movies" },
                new Category { CategoryId = 2, CategoryName = "Other" },
            ]);
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 2, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StreamInfo { StreamId = 77, Name = "Category Two (2020)", CategoryId = 2, ContainerExtension = "mp4" }]);
        await _service.SyncAsync(CancellationToken.None);
        string baseline = await File.ReadAllTextAsync(BaselinePath);
        string orphan = SeedOrphan();
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 2, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("synthetic category failure"));

        var result = await _service.SyncAsync(CancellationToken.None);

        result.Success.Should().BeFalse();
        File.Exists(orphan).Should().BeTrue();
        (await File.ReadAllTextAsync(BaselinePath)).Should().Be(baseline);
    }

    [Fact]
    public async Task ConfigurationChangedDuringListingBlocksCleanupAndBaselineAdvancement()
    {
        await _service.SyncAsync(CancellationToken.None);
        string baseline = await File.ReadAllTextAsync(BaselinePath);
        string orphan = SeedOrphan();
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                _provider.CatalogIncludedTags = "changed during sync";
                return _movies;
            });

        var result = await _service.SyncAsync(CancellationToken.None);

        result.CatalogCleanupReasons.Should().Contain(reason => reason.Contains("configuration changed", StringComparison.Ordinal));
        File.Exists(orphan).Should().BeTrue();
        (await File.ReadAllTextAsync(BaselinePath)).Should().Be(baseline);
    }

    [Fact]
    public async Task SuspiciousRenumberingDoesNotAuthorizeOrphanDeletion()
    {
        await _service.SyncAsync(CancellationToken.None);
        string primary = MovieFile(1);
        _movies = Movies(3, 8).Concat(Movies(100, 2)).ToList();
        _movies[8].Name = "Movie 01 (2020)";

        var result = await _service.SyncAsync(CancellationToken.None);

        result.CatalogCleanupReasons.Should().Contain(reason => reason.Contains("More than 10%", StringComparison.Ordinal));
        File.Exists(primary).Should().BeTrue();
    }

    [Fact]
    public async Task LayoutChangeDoesNotBootstrapARepeatedTruncatedCatalog()
    {
        await _service.SyncAsync(CancellationToken.None);
        string baseline = await File.ReadAllTextAsync(BaselinePath);
        string original = MovieFile(1);
        _provider.MovieFolderMode = "Multiple";
        _provider.MovieFolderMappings = "Kids=1";
        _movies = Movies(3, 8).Concat(Movies(100, 2)).ToList();

        var first = await _service.SyncAsync(CancellationToken.None);
        var second = await _service.SyncAsync(CancellationToken.None);

        first.CatalogCleanupReasons.Should().Contain(reason => reason.Contains("More than 10%", StringComparison.Ordinal));
        second.CatalogCleanupReasons.Should().Contain(reason => reason.Contains("More than 10%", StringComparison.Ordinal));
        File.Exists(original).Should().BeTrue();
        (await File.ReadAllTextAsync(BaselinePath)).Should().Be(baseline);
    }

    private string BaselinePath => Path.Combine(_root, "xtream-library", ".catalog-completeness", "baselines.json");

    private static List<StreamInfo> Movies(int first, int count) => Enumerable.Range(first, count)
        .Select(id => new StreamInfo { StreamId = id, Name = $"Movie {id:D2} (2020)", CategoryId = 1, ContainerExtension = "mp4" })
        .ToList();

    private string MovieFile(int id) => Path.Combine(_root, "Movies", $"Movie {id:D2} (2020)", $"Movie {id:D2} (2020).strm");

    private string SeedOrphan()
    {
        string folder = Path.Combine(_root, "Movies", "Old Movie (2020)");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "Old Movie (2020).strm");
        File.WriteAllText(path, "http://provider.test/movie/user/password/999.mp4");
        return path;
    }
}
