// Copyright (C) 2024  Roland Breitschaft

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Service;
using Xunit;

namespace Jellyfin.Xtream.Library.Tests.Service;

public sealed class CatalogCompletenessStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "xtream-catalog-safety-" + Guid.NewGuid().ToString("N"));
    private readonly ProviderConfig _provider = new()
    {
        BaseUrl = "http://provider.test",
        Username = "synthetic-user",
        Password = "synthetic-password",
        LibraryPath = "/synthetic/library",
    };

    public CatalogCompletenessStoreTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task BootstrapRequiresOneSuccessfulNonDestructiveRunAndPersistsNoCredentials()
    {
        var first = NewStore();
        var decision = await Prepare(first, Enumerable.Range(1, 10));
        decision.CleanupAllowed.Should().BeFalse();
        decision.Reason.Should().Contain("No comparable");
        first.Commit(CancellationToken.None);

        string json = await File.ReadAllTextAsync(BaselinePath);
        json.Should().NotContain(_provider.Username).And.NotContain(_provider.Password).And.NotContain(_provider.BaseUrl);
        json.Should().Contain(_provider.ProviderId);

        var second = NewStore();
        (await Prepare(second, Enumerable.Range(1, 10))).CleanupAllowed.Should().BeTrue();
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task MissingDistinctIdsDetermineThresholdEvenWhenAdditionsMaskRemovals(int missing, bool allowed)
    {
        await BootstrapMovies();
        var observed = Enumerable.Range(1 + missing, 10 - missing)
            .Concat(Enumerable.Range(100, missing + 3));

        var decision = await Prepare(NewStore(), observed);

        decision.CleanupAllowed.Should().Be(allowed);
        if (!allowed)
        {
            decision.Reason.Should().Contain("More than 10%");
        }
    }

    [Fact]
    public async Task RepeatedSuspiciousObservationsNeverReplaceTheAcceptedBaseline()
    {
        await BootstrapMovies();
        string accepted = await File.ReadAllTextAsync(BaselinePath);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var store = NewStore();
            (await Prepare(store, Enumerable.Range(3, 8).Concat([101, 102]))).CleanupAllowed.Should().BeFalse();
            store.Commit(CancellationToken.None);
            (await File.ReadAllTextAsync(BaselinePath)).Should().Be(accepted);
        }
    }

    [Fact]
    public async Task FailedEmptyAndMissingCategoryObservationsCannotAdvanceBaseline()
    {
        await BootstrapMovies();
        string accepted = await File.ReadAllTextAsync(BaselinePath);
        var store = NewStore();
        (await Prepare(store, Enumerable.Range(1, 10), complete: false)).CleanupAllowed.Should().BeFalse();
        (await Prepare(store, [])).CleanupAllowed.Should().BeFalse();
        var missingCategory = new CatalogObservation(_provider, true, false);
        missingCategory.SetCategories([1, 2]);
        missingCategory.RecordListing(1, Enumerable.Range(1, 10));
        (await Prepare(store, Enumerable.Range(1, 10), observation: missingCategory)).CleanupAllowed.Should().BeFalse();
        store.Commit(CancellationToken.None);
        (await File.ReadAllTextAsync(BaselinePath)).Should().Be(accepted);
    }

    [Fact]
    public async Task CorruptBaselineFailsClosed()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(BaselinePath)!);
        await File.WriteAllTextAsync(BaselinePath, "{}");
        var store = new CatalogCompletenessStore(_root);

        store.Load().Should().NotBeNull();
        (await Prepare(store, Enumerable.Range(1, 10))).CleanupAllowed.Should().BeFalse();
        store.Commit(CancellationToken.None);
        (await File.ReadAllTextAsync(BaselinePath)).Should().Be("{}");
    }

    [Fact]
    public async Task ProviderReorderIsSafeAndDuplicateIdentityFailsClosed()
    {
        var other = new ProviderConfig { BaseUrl = "http://other.test", Username = "other", LibraryPath = "/other" };
        var first = NewStore();
        (await Prepare(first, Enumerable.Range(1, 10), providers: [_provider, other])).CleanupAllowed.Should().BeFalse();
        first.Commit(CancellationToken.None);
        var reordered = NewStore();
        (await Prepare(reordered, Enumerable.Range(1, 10), providers: [other, _provider])).CleanupAllowed.Should().BeTrue();

        other.ProviderId = _provider.ProviderId;
        (await Prepare(NewStore(), Enumerable.Range(1, 10), providers: [_provider, other]))
            .Reason.Should().Contain("duplicated");
    }

    [Fact]
    public async Task ConfigurationChangeBootstrapsWithoutOverwritingThePriorBaseline()
    {
        await BootstrapMovies();
        _provider.CatalogIncludedTags = "changed";
        var store = NewStore();
        (await Prepare(store, Enumerable.Range(1, 10))).CleanupAllowed.Should().BeFalse();
        store.Commit(CancellationToken.None);

        _provider.CatalogIncludedTags = string.Empty;
        (await Prepare(NewStore(), Enumerable.Range(1, 10))).CleanupAllowed.Should().BeTrue();
    }

    [Fact]
    public async Task LayoutChangeCannotTurnARepeatedTruncationIntoATrustedBaseline()
    {
        await BootstrapMovies();
        string accepted = await File.ReadAllTextAsync(BaselinePath);
        _provider.MovieFolderMode = "Multiple";
        _provider.MovieFolderMappings = "Movies=1";
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var store = NewStore();
            var decision = await Prepare(store, Enumerable.Range(3, 8).Concat([101, 102]));
            decision.CleanupAllowed.Should().BeFalse();
            decision.Reason.Should().Contain("More than 10%");
            store.Commit(CancellationToken.None);
            (await File.ReadAllTextAsync(BaselinePath)).Should().Be(accepted);
        }
    }

    [Fact]
    public async Task ReturningToAnOlderLayoutComparesTheMostRecentlyAcceptedCatalog()
    {
        await BootstrapMovies();
        _provider.MovieFolderMode = "Multiple";
        _provider.MovieFolderMappings = "Movies=1";
        var changed = NewStore();
        (await Prepare(changed, Enumerable.Range(1, 10).Append(101))).CleanupAllowed.Should().BeFalse();
        changed.Commit(CancellationToken.None);

        _provider.MovieFolderMode = "Single";
        _provider.MovieFolderMappings = string.Empty;
        var decision = await Prepare(NewStore(), Enumerable.Range(1, 9));

        decision.CleanupAllowed.Should().BeFalse("the newer baseline lost two of its eleven identities");
        decision.Reason.Should().Contain("More than 10%");
    }

    [Fact]
    public async Task FilterChangeDoesNotHideProviderCatalogTruncation()
    {
        await BootstrapMovies();
        string accepted = await File.ReadAllTextAsync(BaselinePath);
        _provider.CatalogIncludedTags = "changed";
        var store = NewStore();

        var decision = await Prepare(store, Enumerable.Range(3, 8).Concat([101, 102]));

        decision.CleanupAllowed.Should().BeFalse();
        decision.Reason.Should().Contain("provider catalog");
        store.Commit(CancellationToken.None);
        (await File.ReadAllTextAsync(BaselinePath)).Should().Be(accepted);
    }

    [Fact]
    public async Task SmartSkippedSeriesRetainKnownEpisodeIdentities()
    {
        var first = NewStore();
        var details = SeriesDetails(Enumerable.Range(1, 10));
        (await Prepare(first, [7], movies: false, details: details)).CleanupAllowed.Should().BeFalse();
        first.Commit(CancellationToken.None);

        var skipped = NewStore();
        (await Prepare(skipped, [7], movies: false)).CleanupAllowed.Should().BeTrue();
        skipped.Commit(CancellationToken.None);

        var reduced = NewStore();
        var result = await Prepare(reduced, [7], movies: false, details: SeriesDetails(Enumerable.Range(3, 8).Concat([101, 102])));
        result.CleanupAllowed.Should().BeFalse();
        result.Reason.Should().Contain("episode");
    }

    [Fact]
    public async Task InvalidSeriesDetailsAndEmptyPreviouslyPopulatedCategoryFailClosed()
    {
        var first = NewStore();
        (await Prepare(first, [7], movies: false, details: SeriesDetails([11]))).CleanupAllowed.Should().BeFalse();
        first.Commit(CancellationToken.None);

        var store = NewStore();
        (await Prepare(store, [7], movies: false, details: SeriesDetails([0]))).Reason.Should().Contain("invalid");
        var empty = new CatalogObservation(_provider, false, false);
        empty.SetCategories([1]);
        empty.RecordListing(1, []);
        (await Prepare(store, [7], movies: false, observation: empty)).Reason.Should().Contain("category is empty");
    }

    [Fact]
    public async Task BaselineWriteFailureBlocksCleanup()
    {
        string parent = Path.GetDirectoryName(BaselinePath)!;
        Directory.CreateDirectory(Path.GetDirectoryName(parent)!);
        await File.WriteAllTextAsync(parent, "not a directory");
        var store = NewStore();

        var decision = await Prepare(store, Enumerable.Range(1, 10));

        decision.CleanupAllowed.Should().BeFalse();
        decision.Reason.Should().Contain("persisted");
        store.Failed.Should().BeTrue();
    }

    [Fact]
    public async Task CancellationCannotCommitAPreparedObservation()
    {
        await BootstrapMovies();
        string accepted = await File.ReadAllTextAsync(BaselinePath);
        var store = NewStore();
        (await Prepare(store, Enumerable.Range(1, 10))).CleanupAllowed.Should().BeTrue();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        Action commit = () => store.Commit(cts.Token);
        commit.Should().Throw<OperationCanceledException>();
        (await File.ReadAllTextAsync(BaselinePath)).Should().Be(accepted);
    }

    private string BaselinePath => Path.Combine(_root, "xtream-library", ".catalog-completeness", "baselines.json");

    private CatalogCompletenessStore NewStore()
    {
        var store = new CatalogCompletenessStore(_root);
        store.Load().Should().BeNull();
        return store;
    }

    private async Task BootstrapMovies()
    {
        var store = NewStore();
        (await Prepare(store, Enumerable.Range(1, 10))).CleanupAllowed.Should().BeFalse();
        store.Commit(CancellationToken.None);
    }

    private Task<CatalogDecision> Prepare(
        CatalogCompletenessStore store,
        IEnumerable<int> ids,
        bool movies = true,
        bool complete = true,
        IReadOnlyCollection<ProviderConfig>? providers = null,
        CatalogObservation? observation = null,
        IReadOnlyDictionary<int, SeriesStreamInfo>? details = null)
    {
        var materialized = ids.ToArray();
        if (observation is null)
        {
            observation = new CatalogObservation(_provider, movies, false);
            observation.SetCategories([1]);
            observation.RecordListing(1, materialized);
        }

        return store.PrepareAsync(
            _provider,
            providers ?? [_provider],
            movies,
            false,
            observation,
            materialized,
            details ?? new Dictionary<int, SeriesStreamInfo>(),
            complete,
            CancellationToken.None);
    }

    private static IReadOnlyDictionary<int, SeriesStreamInfo> SeriesDetails(IEnumerable<int> episodeIds)
        => new Dictionary<int, SeriesStreamInfo>
        {
            [7] = new SeriesStreamInfo
            {
                Episodes = new Dictionary<int, ICollection<Episode>>
                {
                    [1] = episodeIds.Select(id => new Episode { EpisodeId = id }).ToArray(),
                },
            },
        };
}
