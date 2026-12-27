// Copyright (C) 2024  Roland Breitschaft

using FluentAssertions;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service;
using Jellyfin.Xtream.Library.Service.Models;
using Jellyfin.Xtream.Library.Tests.Helpers;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

[Collection("PluginSingletonTests")]
public sealed class DispatcharrIncrementalSafetyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "xtream-dispatcharr-incremental-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<IXtreamClient> _client = new();
    private readonly Mock<IDispatcharrClient> _dispatcharr = new();
    private readonly StrmSyncService _service;
    private readonly ProviderConfig _provider;
    private readonly SnapshotService _snapshots;

    public DispatcharrIncrementalSafetyTests()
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
            BaseUrl = "http://xtream.test",
            Username = "user",
            Password = "password",
            LibraryPath = _root,
            SyncMovies = true,
            SyncSeries = false,
            SyncParallelism = 1,
            EnableIncrementalSync = true,
            EnableDispatcharrMode = true,
            DispatcharrBaseUrl = "http://dispatcharr.test",
            DispatcharrApiUser = "api",
            DispatcharrApiPass = "password",
            DownloadArtworkForUnmatched = false,
        };
        plugin.Configuration.Providers = [_provider];
        plugin.Configuration.EnableLiveTv = false;
        plugin.Configuration.EnableMetadataLookup = false;
        _client.Setup(c => c.GetVodCategoryAsync(It.IsAny<ConnectionInfo>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Category { CategoryId = 1, CategoryName = "Movies" }]);
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StreamInfo { StreamId = 501, Name = "Film (2020)", ContainerExtension = "mp4" }]);
        _dispatcharr.Setup(d => d.ForConnection(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns(_dispatcharr.Object);
        _dispatcharr.Setup(d => d.GetMovieDetailAsync(It.IsAny<string>(), 501, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DispatcharrMovieDetail { Id = 501, Uuid = "bc35ca4b-3521-416e-9f4f-dd7ee0c3f189" });
        _dispatcharr.Setup(d => d.GetMovieProvidersAsync(It.IsAny<string>(), 501, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DispatcharrMovieProvider { StreamId = 901 }, new DispatcharrMovieProvider { StreamId = 902 }]);
        _dispatcharr.Setup(d => d.GetMovieProviderInfoAsync(It.IsAny<string>(), 501, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new VodInfoResponse());
        var host = new Mock<IServerApplicationHost>();
        host.Setup(h => h.GetApiUrlForLocalAccess(It.IsAny<System.Net.IPAddress>(), It.IsAny<bool>()))
            .Returns("http://127.0.0.1:8096");
        _snapshots = new SnapshotService(paths.Object, NullLogger<SnapshotService>.Instance);
        var live = new LiveTvService(_client.Object, _dispatcharr.Object, paths.Object, host.Object, NullLogger<LiveTvService>.Instance);
        _service = new StrmSyncService(_client.Object, _dispatcharr.Object, new Mock<ILibraryManager>().Object,
            new Mock<IMetadataLookupService>().Object, _snapshots, new SeriesCatalogStore(paths.Object, NullLogger<SeriesCatalogStore>.Instance),
            live, paths.Object, NullLogger<StrmSyncService>.Instance);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task MissingDispatcharrFile_IsNotMaskedByAnUnrelatedFile_WithoutExtraRequests()
    {
        _provider.CleanupOrphans = true;
        var initial = await _service.SyncAsync(CancellationToken.None);
        initial.FailedItems.Should().BeEmpty();
        var files = Directory.GetFiles(Path.Combine(_root, "Movies"), "*.strm", SearchOption.AllDirectories);
        files.Should().HaveCount(2);
        File.Delete(files[0]);
        await File.WriteAllTextAsync(files[0], "http://dispatcharr.test/proxy/vod/movie/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa?stream_id=999");
        string orphan = Path.Combine(Path.GetDirectoryName(files[0])!, "orphan.strm");
        await File.WriteAllTextAsync(orphan, "http://xtream.test/movie/user/password/999.mp4");
        _dispatcharr.Invocations.Clear();
        _client.Invocations.Clear();

        var result = await _service.SyncAsync(CancellationToken.None);
        var repeated = await _service.SyncAsync(CancellationToken.None);

        result.FailedItems.Should().Contain(item => item.ItemType == "Movie" && item.ItemId == 501);
        repeated.FailedItems.Should().Contain(item => item.ItemType == "Movie" && item.ItemId == 501);
        (await File.ReadAllTextAsync(files[0])).Should().Contain("aaaaaaaa");
        File.Exists(orphan).Should().BeTrue();
        _dispatcharr.Verify(d => d.GetMovieDetailAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _dispatcharr.Verify(d => d.GetMovieProvidersAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.GetVodInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExistingDispatcharrFiles_AreSkippedWithoutExtraRequestsOnRepeatedIncrementalSyncs()
    {
        var initial = await _service.SyncAsync(CancellationToken.None);
        initial.FailedItems.Should().BeEmpty();
        var files = MovieFiles();
        SetOldTimestamps(files);
        var before = files.ToDictionary(path => path, File.GetLastWriteTimeUtc);
        _dispatcharr.Invocations.Clear();
        _client.Invocations.Clear();

        var second = await _service.SyncAsync(CancellationToken.None);
        var third = await _service.SyncAsync(CancellationToken.None);

        second.FailedItems.Should().BeEmpty();
        third.FailedItems.Should().BeEmpty();
        second.WasIncrementalSync.Should().BeTrue();
        third.WasIncrementalSync.Should().BeTrue();
        foreach (var file in files)
        {
            File.GetLastWriteTimeUtc(file).Should().Be(before[file]);
        }

        _dispatcharr.Verify(d => d.GetMovieDetailAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _dispatcharr.Verify(d => d.GetMovieProvidersAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.GetVodInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task LegacySnapshot_IsReportedAndPreservedOnRepeatedSyncsWithoutRequests()
    {
        await _service.SyncAsync(CancellationToken.None);
        var files = MovieFiles();
        SetOldTimestamps(files);
        var before = files.ToDictionary(path => path, File.GetLastWriteTimeUtc);
        var snapshot = await LoadSnapshot();
        snapshot.Movies[501].DispatcharrProvenance = null;
        await SaveSnapshot(snapshot);
        _dispatcharr.Invocations.Clear();
        _client.Invocations.Clear();

        var first = await _service.SyncAsync(CancellationToken.None);
        var second = await _service.SyncAsync(CancellationToken.None);

        first.FailedItems.Should().Contain(item => item.ItemId == 501);
        second.FailedItems.Should().Contain(item => item.ItemId == 501);
        (await LoadSnapshot()).Movies[501].DispatcharrProvenance.Should().BeNull();
        foreach (var file in files)
        {
            File.Exists(file).Should().BeTrue();
            File.GetLastWriteTimeUtc(file).Should().Be(before[file]);
        }

        VerifyNoDispatcharrLookups();
    }

    [Fact]
    public async Task UnverifiedMovie_DoesNotForceLookupsForOtherCarriedSnapshotEntries()
    {
        var first = new StreamInfo { StreamId = 501, Name = "Film (2020)", ContainerExtension = "mp4" };
        var second = new StreamInfo { StreamId = 502, Name = "Second Film (2021)", ContainerExtension = "mp4" };
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([first, second]);
        _dispatcharr.Setup(d => d.GetMovieDetailAsync(It.IsAny<string>(), 502, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DispatcharrMovieDetail { Id = 502, Uuid = "ca27f43a-e41d-4c79-a9a8-88d12ce19343" });
        _dispatcharr.Setup(d => d.GetMovieProvidersAsync(It.IsAny<string>(), 502, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DispatcharrMovieProvider { StreamId = 903 }, new DispatcharrMovieProvider { StreamId = 904 }]);
        (await _service.SyncAsync(CancellationToken.None)).FailedItems.Should().BeEmpty();
        var snapshot = await LoadSnapshot();
        string secondChecksum = snapshot.Movies[502].Checksum;
        snapshot.Movies[501].DispatcharrProvenance = null;
        await SaveSnapshot(snapshot);
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([first]);
        _dispatcharr.Invocations.Clear();
        _client.Invocations.Clear();

        (await _service.SyncAsync(CancellationToken.None)).FailedItems.Should().Contain(item => item.ItemId == 501);
        (await LoadSnapshot()).Movies[502].Checksum.Should().Be(secondChecksum);
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([first, second]);
        var result = await _service.SyncAsync(CancellationToken.None);

        result.FailedItems.Should().Contain(item => item.ItemId == 501);
        result.FailedItems.Should().NotContain(item => item.ItemId == 502);
        VerifyNoDispatcharrLookups();
    }

    [Fact]
    public async Task ChangedLegacyMovie_MigratesUsingNormalResponsesWithoutRewritingFiles()
    {
        await _service.SyncAsync(CancellationToken.None);
        var files = MovieFiles();
        SetOldTimestamps(files);
        var before = files.ToDictionary(path => path, File.GetLastWriteTimeUtc);
        var snapshot = await LoadSnapshot();
        snapshot.Movies[501].DispatcharrProvenance = null;
        await SaveSnapshot(snapshot);
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StreamInfo { StreamId = 501, Name = "Film (2020)", ContainerExtension = "mkv" }]);
        _dispatcharr.Invocations.Clear();

        var migrated = await _service.SyncAsync(CancellationToken.None);

        migrated.FailedItems.Should().BeEmpty();
        _dispatcharr.Verify(d => d.GetMovieDetailAsync(It.IsAny<string>(), 501, It.IsAny<CancellationToken>()), Times.Once);
        _dispatcharr.Verify(d => d.GetMovieProvidersAsync(It.IsAny<string>(), 501, It.IsAny<CancellationToken>()), Times.Once);
        var proof = (await LoadSnapshot()).Movies[501].DispatcharrProvenance;
        proof.Should().NotBeNull();
        proof!.ProviderId.Should().Be(_provider.ProviderId);
        proof.MovieId.Should().Be(501);
        proof.MovieUuid.Should().Be("bc35ca4b-3521-416e-9f4f-dd7ee0c3f189");
        proof.ExpectedStreamIds.Should().BeEquivalentTo([901, 902]);
        proof.Outputs.Should().HaveCount(2);
        string json = JsonConvert.SerializeObject(proof);
        json.Should().NotContain("password").And.NotContain("http://");
        foreach (var file in files)
        {
            File.GetLastWriteTimeUtc(file).Should().Be(before[file]);
        }

        _dispatcharr.Invocations.Clear();
        _client.Invocations.Clear();
        (await _service.SyncAsync(CancellationToken.None)).FailedItems.Should().BeEmpty();
        VerifyNoDispatcharrLookups();
    }

    [Fact]
    public async Task MultipleMappedFolders_RequireEveryExpectedOutputWithoutExtraRequests()
    {
        _provider.MovieFolderMode = "Multiple";
        _provider.MovieFolderMappings = "First=1\nSecond=1";
        (await _service.SyncAsync(CancellationToken.None)).FailedItems.Should().BeEmpty();
        var files = MovieFiles();
        files.Should().HaveCount(4);
        var proof = (await LoadSnapshot()).Movies[501].DispatcharrProvenance!;
        proof.Outputs.Should().HaveCount(4);
        _dispatcharr.Invocations.Clear();
        _client.Invocations.Clear();
        (await _service.SyncAsync(CancellationToken.None)).FailedItems.Should().BeEmpty();
        File.Delete(files[0]);

        var result = await _service.SyncAsync(CancellationToken.None);

        result.FailedItems.Should().Contain(item => item.ItemId == 501);
        VerifyNoDispatcharrLookups();
    }

    [Fact]
    public async Task ChangedLegacyMovie_WithUnrelatedOutputIsNotMigratedOrOverwritten()
    {
        await _service.SyncAsync(CancellationToken.None);
        var snapshot = await LoadSnapshot();
        snapshot.Movies[501].DispatcharrProvenance = null;
        await SaveSnapshot(snapshot);
        string path = MovieFiles()[0];
        const string unrelated = "http://sibling.test/unrelated";
        await File.WriteAllTextAsync(path, unrelated);
        _client.Setup(c => c.GetVodStreamsByCategoryAsync(It.IsAny<ConnectionInfo>(), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new StreamInfo { StreamId = 501, Name = "Film (2020)", ContainerExtension = "mkv" }]);
        _dispatcharr.Invocations.Clear();

        var result = await _service.SyncAsync(CancellationToken.None);

        result.FailedItems.Should().Contain(item => item.ItemId == 501);
        (await File.ReadAllTextAsync(path)).Should().Be(unrelated);
        (await LoadSnapshot()).Movies[501].DispatcharrProvenance.Should().BeNull();
        _dispatcharr.Verify(d => d.GetMovieDetailAsync(It.IsAny<string>(), 501, It.IsAny<CancellationToken>()), Times.Once);
        _dispatcharr.Verify(d => d.GetMovieProvidersAsync(It.IsAny<string>(), 501, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("partial-proof")]
    [InlineData("wrong-uuid")]
    [InlineData("unknown-version")]
    [InlineData("wrong-provider")]
    [InlineData("wrong-movie")]
    [InlineData("wrong-destination")]
    public async Task InvalidOutputOrProvenance_IsNotSkippedOrRepairedWithExtraRequests(string scenario)
    {
        await _service.SyncAsync(CancellationToken.None);
        var snapshot = await LoadSnapshot();
        var proof = snapshot.Movies[501].DispatcharrProvenance!;
        switch (scenario)
        {
            case "missing":
                File.Delete(MovieFiles()[0]);
                break;
            case "partial-proof":
                proof.Outputs.RemoveAt(0);
                await SaveSnapshot(snapshot);
                break;
            case "wrong-uuid":
                proof.MovieUuid = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
                await SaveSnapshot(snapshot);
                break;
            case "unknown-version":
                proof.Version = 99;
                await SaveSnapshot(snapshot);
                break;
            case "wrong-provider":
                proof.ProviderId = Guid.NewGuid().ToString("N");
                await SaveSnapshot(snapshot);
                break;
            case "wrong-movie":
                proof.MovieId = 777;
                await SaveSnapshot(snapshot);
                break;
            case "wrong-destination":
                proof.Outputs[0].RelativePath = Path.Combine("..", "outside.strm");
                await SaveSnapshot(snapshot);
                break;
        }

        _dispatcharr.Invocations.Clear();
        _client.Invocations.Clear();
        var result = await _service.SyncAsync(CancellationToken.None);
        result.FailedItems.Should().Contain(item => item.ItemId == 501);
        VerifyNoDispatcharrLookups();
    }

    [Fact]
    public async Task SharedFolder_OtherProvidersFileCannotSatisfyRecordedOutput()
    {
        await _service.SyncAsync(CancellationToken.None);
        string path = MovieFiles()[0];
        string siblingUrl = "http://sibling.test/proxy/vod/movie/aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa?stream_id=901";
        await File.WriteAllTextAsync(path, siblingUrl);
        Plugin.Instance.Configuration.Providers.Add(new ProviderConfig
        {
            BaseUrl = "http://sibling-xtream.test",
            Username = "sibling-user",
            Password = "sibling-password",
            LibraryPath = _root,
            DispatcharrBaseUrl = "http://sibling.test",
            EnableDispatcharrMode = true,
            SyncMovies = false,
            SyncSeries = false,
        });
        _dispatcharr.Invocations.Clear();
        _client.Invocations.Clear();

        var result = await _service.SyncAsync(CancellationToken.None);

        result.FailedItems.Should().Contain(item => item.ItemId == 501);
        (await File.ReadAllTextAsync(path)).Should().Be(siblingUrl);
        VerifyNoDispatcharrLookups();
    }

    [Theory]
    [InlineData("http://dispatcharr.test")]
    [InlineData("http://DISPATCHARR.test:80/")]
    public async Task DuplicateDispatcharrRoute_FailsClosedAndPreservesFiles(string siblingRoute)
    {
        await _service.SyncAsync(CancellationToken.None);
        var files = MovieFiles();
        Plugin.Instance.Configuration.Providers.Add(new ProviderConfig
        {
            BaseUrl = "http://other-xtream.test",
            LibraryPath = _root,
            DispatcharrBaseUrl = siblingRoute,
            EnableDispatcharrMode = true,
            IsEnabled = false,
        });
        _dispatcharr.Invocations.Clear();
        _client.Invocations.Clear();

        var result = await _service.SyncAsync(CancellationToken.None);

        result.FailedItems.Should().Contain(item => item.ItemId == 501);
        files.Should().OnlyContain(path => File.Exists(path));
        VerifyNoDispatcharrLookups();
    }

    [Fact]
    public async Task ReorderedProviders_ProofUsesStableIdentityNotPosition()
    {
        await _service.SyncAsync(CancellationToken.None);
        var proof = (await LoadSnapshot()).Movies[501].DispatcharrProvenance!;
        var other = new ProviderConfig
        {
            BaseUrl = "http://other.test",
            DispatcharrBaseUrl = "http://other-dispatcharr.test",
            EnableDispatcharrMode = true,
            LibraryPath = _root,
        };
        var folders = MovieFiles().Select(path => Path.GetDirectoryName(path)!).Distinct().ToArray();
        var reordered = new List<ProviderConfig> { other, _provider };

        DispatcharrMovieProvenanceVerifier.Verify(_provider, reordered, 501, Path.Combine(_root, "Movies"), folders, proof, out _).Should().BeTrue();
        DispatcharrMovieProvenanceVerifier.Verify(other, reordered, 501, Path.Combine(_root, "Movies"), folders, proof, out _).Should().BeFalse();
    }

    [Fact]
    public async Task ProviderReorder_DoesNotAdoptAnotherProvidersSnapshotOrRewriteFiles()
    {
        await _service.SyncAsync(CancellationToken.None);
        var files = MovieFiles();
        SetOldTimestamps(files);
        var before = files.ToDictionary(path => path, File.GetLastWriteTimeUtc);
        var other = new ProviderConfig
        {
            BaseUrl = _provider.BaseUrl,
            LibraryPath = Path.Combine(_root, "other"),
            IsEnabled = false,
        };
        Plugin.Instance.Configuration.Providers = [other, _provider];
        _dispatcharr.Invocations.Clear();

        var result = await _service.SyncAsync(CancellationToken.None);

        result.FailedItems.Should().BeEmpty();
        foreach (var (path, timestamp) in before)
        {
            File.GetLastWriteTimeUtc(path).Should().Be(timestamp);
        }

        var movedSnapshot = await _snapshots.LoadLatestSnapshotAsync(SnapshotService.BuildProviderKey(1, _provider.BaseUrl));
        movedSnapshot!.Movies[501].DispatcharrProvenance!.ProviderId.Should().Be(_provider.ProviderId);
        _dispatcharr.Verify(d => d.GetMovieDetailAsync(It.IsAny<string>(), 501, It.IsAny<CancellationToken>()), Times.Once);
        _dispatcharr.Verify(d => d.GetMovieProvidersAsync(It.IsAny<string>(), 501, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReorderedProviderCannotUsePreviousOccupantsSnapshot()
    {
        await _service.SyncAsync(CancellationToken.None);
        string otherRoot = Path.Combine(_root, "other");
        foreach (string file in MovieFiles())
        {
            string destination = Path.Combine(otherRoot, Path.GetRelativePath(_root, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }

        var other = new ProviderConfig
        {
            BaseUrl = _provider.BaseUrl,
            Username = _provider.Username,
            Password = _provider.Password,
            LibraryPath = otherRoot,
            SyncMovies = true,
            SyncSeries = false,
            SyncParallelism = 1,
            EnableIncrementalSync = true,
            EnableDispatcharrMode = true,
            DispatcharrBaseUrl = _provider.DispatcharrBaseUrl,
            DispatcharrApiUser = _provider.DispatcharrApiUser,
            DispatcharrApiPass = _provider.DispatcharrApiPass,
        };
        _provider.IsEnabled = false;
        Plugin.Instance.Configuration.Providers = [other, _provider];
        _dispatcharr.Invocations.Clear();
        _client.Invocations.Clear();

        var result = await _service.SyncAsync(CancellationToken.None);

        result.FailedItems.Should().Contain(item => item.ItemId == 501);
        Directory.GetFiles(otherRoot, "*.strm", SearchOption.AllDirectories).Should().HaveCount(2);
        VerifyNoDispatcharrLookups();
    }

    [Fact]
    public async Task CaptureFindsTheVerifiedOutputAfterItsPathMovesWithinTheDestination()
    {
        await _service.SyncAsync(CancellationToken.None);
        var files = MovieFiles();
        string folder = Path.GetDirectoryName(files[0])!;
        string moved = Path.Combine(folder, "moved.strm");
        File.Move(files[0], moved);
        var candidate = new DispatcharrMovieProvenanceVerifier.Candidate(
            "bc35ca4b-3521-416e-9f4f-dd7ee0c3f189", false, [901, 902], [folder]);

        var proof = DispatcharrMovieProvenanceVerifier.Capture(
            _provider, Plugin.Instance.Configuration.Providers, 501, Path.Combine(_root, "Movies"), candidate);

        proof.Should().NotBeNull();
        proof!.Outputs.Should().Contain(output => output.RelativePath.EndsWith("moved.strm", StringComparison.Ordinal));
        DispatcharrMovieProvenanceVerifier.Verify(
            _provider, Plugin.Instance.Configuration.Providers, 501, Path.Combine(_root, "Movies"), [folder], proof, out var paths).Should().BeTrue();
        paths.Should().Contain(moved);
    }

    [Fact]
    public async Task DuplicateStableProviderId_CannotVerifyExistingOutput()
    {
        await _service.SyncAsync(CancellationToken.None);
        Plugin.Instance.Configuration.Providers.Add(new ProviderConfig
        {
            ProviderId = _provider.ProviderId,
            BaseUrl = "http://other.test",
            LibraryPath = Path.Combine(_root, "other"),
            IsEnabled = false,
        });
        _dispatcharr.Invocations.Clear();
        _client.Invocations.Clear();

        var result = await _service.SyncAsync(CancellationToken.None);

        result.FailedItems.Should().Contain(item => item.ItemId == 501);
        VerifyNoDispatcharrLookups();
    }

    [Fact]
    public async Task DispatcharrDetailWithDifferentMovieId_IsRejectedWithoutWriting()
    {
        _dispatcharr.Setup(d => d.GetMovieDetailAsync(It.IsAny<string>(), 501, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DispatcharrMovieDetail { Id = 777, Uuid = "bc35ca4b-3521-416e-9f4f-dd7ee0c3f189" });

        var result = await _service.SyncAsync(CancellationToken.None);

        result.FailedItems.Should().Contain(item => item.ItemId == 501);
        MovieFiles().Should().BeEmpty();
        _dispatcharr.Verify(d => d.GetMovieProvidersAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SnapshotSerialization_ReadsLegacyAndRoundTripsCredentialFreeProvenance()
    {
        var legacy = JsonConvert.DeserializeObject<ContentSnapshot>("{\"Movies\":{\"501\":{\"StreamId\":501}}}");
        legacy!.Movies[501].DispatcharrProvenance.Should().BeNull();
        await _service.SyncAsync(CancellationToken.None);
        var original = (await LoadSnapshot()).Movies[501].DispatcharrProvenance!;
        var json = JsonConvert.SerializeObject(original);
        var copy = JsonConvert.DeserializeObject<DispatcharrMovieProvenance>(json);

        copy.Should().BeEquivalentTo(original);
        json.Should().NotContain("password").And.NotContain("http://");
    }

    [Fact]
    public async Task XtreamFallbackInDispatcharrMode_IsVerifiedWithoutNewRequests()
    {
        _dispatcharr.Setup(d => d.GetMovieProvidersAsync(It.IsAny<string>(), 501, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        (await _service.SyncAsync(CancellationToken.None)).FailedItems.Should().BeEmpty();
        (await LoadSnapshot()).Movies[501].DispatcharrProvenance!.IsXtreamFallback.Should().BeTrue();
        _dispatcharr.Invocations.Clear();
        _client.Invocations.Clear();

        var result = await _service.SyncAsync(CancellationToken.None);

        result.FailedItems.Should().BeEmpty();
        VerifyNoDispatcharrLookups();
    }

    private string[] MovieFiles() => Directory.GetFiles(Path.Combine(_root, "Movies"), "*.strm", SearchOption.AllDirectories);

    private static void SetOldTimestamps(IEnumerable<string> files)
    {
        var old = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (string file in files)
        {
            File.SetLastWriteTimeUtc(file, old);
        }
    }

    private async Task<ContentSnapshot> LoadSnapshot()
        => (await _snapshots.LoadLatestSnapshotAsync(SnapshotService.BuildProviderKey(0, _provider.BaseUrl)))!;

    private Task SaveSnapshot(ContentSnapshot snapshot)
        => _snapshots.SaveSnapshotAsync(snapshot, SnapshotService.BuildProviderKey(0, _provider.BaseUrl));

    private void VerifyNoDispatcharrLookups()
    {
        _dispatcharr.Verify(d => d.GetMovieDetailAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _dispatcharr.Verify(d => d.GetMovieProvidersAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _dispatcharr.Verify(d => d.GetMovieProviderInfoAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _client.Verify(c => c.GetVodInfoAsync(It.IsAny<ConnectionInfo>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
