// Copyright (C) 2024  Roland Breitschaft
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Library.Client.Models;
using Newtonsoft.Json;

namespace Jellyfin.Xtream.Library.Service;

internal sealed class CatalogCompletenessStore
{
    private const int CurrentVersion = 1;
    private readonly string _path;
    private readonly string _pendingPath;
    private readonly string _baselineBackupPath;
    private readonly List<CatalogObservation> _stagedScopes = new();
    private CatalogBaselineFile? _file;
    private string? _failureReason;
    private bool _changed;
    private bool _failed;

    internal CatalogCompletenessStore(string dataPath)
    {
        _path = Path.Combine(dataPath, "xtream-library", ".catalog-completeness", "baselines.json");
        _pendingPath = _path + ".next";
        _baselineBackupPath = _path + ".backup";
    }

    internal bool Failed => _failed;

    internal string? Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                _file = new CatalogBaselineFile();
                return null;
            }

            var file = JsonConvert.DeserializeObject<CatalogBaselineFile>(File.ReadAllText(_path));
            if (file is null || file.Version != CurrentVersion || file.Generation <= 0
                || file.Baselines is null || file.Baselines.Count == 0
                || file.Baselines.Any(pair => !IsValid(pair.Key, pair.Value) || pair.Value.Generation > file.Generation))
            {
                _failed = true;
                _failureReason = "The catalog baseline is invalid or uses an unsupported version.";
                return _failureReason;
            }

            _file = file;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _failed = true;
            _failureReason = "The catalog baseline could not be read or is corrupt.";
            return _failureReason;
        }
    }

    internal async Task<CatalogDecision> PrepareAsync(
        ProviderConfig provider,
        IReadOnlyCollection<ProviderConfig> providers,
        bool movies,
        bool metadataLookup,
        CatalogObservation observation,
        IEnumerable<int> itemIds,
        IReadOnlyDictionary<int, SeriesStreamInfo> seriesDetails,
        bool complete,
        CancellationToken cancellationToken)
    {
        if (_failed || _file is null)
        {
            return new(false, _failureReason ?? "The catalog baseline is unavailable.");
        }

        if (!Guid.TryParse(provider.ProviderId, out var providerId) || providerId == Guid.Empty
            || !Guid.TryParse(observation.ProviderId, out var observedProviderId) || providerId != observedProviderId
            || providers.Count(p => Guid.TryParse(p.ProviderId, out var id) && id == providerId) != 1)
        {
            return new(false, "The provider identity is missing, duplicated, or changed.");
        }

        if (!complete)
        {
            return new(false, "The provider sync was incomplete or reported errors.");
        }

        if (!ConfigurationMatches(observation, providers, metadataLookup))
        {
            return new(false, "The provider configuration changed during the catalog observation.");
        }

        var ids = itemIds.Distinct().Order().ToArray();
        if (observation.Categories.Count == 0 || observation.Categories.Any(id => id < 0) || ids.Length == 0
            || observation.Categories.Any(id => !observation.Listings.ContainsKey(id))
            || ids.Any(id => id <= 0))
        {
            return new(false, "The selected catalog is empty, invalid, or incomplete.");
        }

        string fingerprint = CalculateFingerprint(provider, movies, metadataLookup);
        string membershipFingerprint = CalculateMembershipFingerprint(provider, movies);
        string sourceFingerprint = CalculateSourceFingerprint(provider);
        string type = movies ? "movies" : "series";
        string key = providerId.ToString("N") + "/" + type + "/" + fingerprint;
        _file.Baselines.TryGetValue(key, out var previous);
        var categoryIds = observation.Categories.Order().ToArray();
        var sourceBaselines = _file.Baselines.Values
            .Where(baseline =>
                string.Equals(baseline.ProviderId, providerId.ToString("N"), StringComparison.Ordinal)
                && string.Equals(baseline.ContentType, type, StringComparison.Ordinal)
                && string.Equals(baseline.SourceFingerprint, sourceFingerprint, StringComparison.Ordinal))
            .OrderByDescending(baseline => baseline.Generation);
        var previousListings = new Dictionary<int, int[]>();
        foreach (var baseline in sourceBaselines)
        {
            foreach (int categoryId in baseline.CategoryIds.Where(observation.ShouldSync))
            {
                previousListings.TryAdd(categoryId, baseline.CategoryItems[categoryId]);
            }
        }

        if (previousListings.Keys.Except(categoryIds).Any())
        {
            return new(false, "A previously selected provider category is missing.");
        }

        foreach (var (categoryId, oldItems) in previousListings)
        {
            if (oldItems.Length > 0 && observation.Listings[categoryId].Length == 0)
            {
                return new(false, "A previously populated provider category is empty.");
            }
        }

        var sourceIds = categoryIds.SelectMany(id => observation.Listings[id]).ToHashSet();
        if (ids.Any(id => !sourceIds.Contains(id)))
        {
            return new(false, "The selected catalog contains identities absent from its category listings.");
        }

        var oldSourceIds = previousListings.Values.SelectMany(items => items);
        var newSourceIds = categoryIds.SelectMany(id => observation.Listings[id]);
        if (ExceedsReduction(oldSourceIds, newSourceIds))
        {
            return new(false, "More than 10% of previously accepted provider catalog identities are missing.");
        }

        var comparable = _file.Baselines.Values
            .Where(baseline =>
                string.Equals(baseline.ProviderId, providerId.ToString("N"), StringComparison.Ordinal)
                && string.Equals(baseline.ContentType, type, StringComparison.Ordinal)
                && string.Equals(baseline.MembershipFingerprint, membershipFingerprint, StringComparison.Ordinal)
                && (ReferenceEquals(baseline, previous) || baseline.CategoryIds.Order().SequenceEqual(categoryIds)))
            .OrderByDescending(baseline => baseline.Generation)
            .FirstOrDefault();
        if (comparable is not null)
        {
            if (comparable.CategoryIds.Except(categoryIds).Any())
            {
                return new(false, "A previously selected provider category is missing.");
            }

            foreach (var categoryId in comparable.CategoryIds)
            {
                if (comparable.CategoryItems.TryGetValue(categoryId, out var oldItems)
                    && oldItems.Length > 0
                    && observation.Listings[categoryId].Length == 0)
                {
                    return new(false, "A previously populated provider category is empty.");
                }
            }

            if (ExceedsReduction(comparable.ItemIds, ids))
            {
                return new(false, "More than 10% of previously accepted catalog identities are missing.");
            }
        }

        var episodes = new Dictionary<int, int[]>();
        bool episodeBootstrap = false;
        if (!movies)
        {
            foreach (int seriesId in ids)
            {
                if (seriesDetails.TryGetValue(seriesId, out var detail))
                {
                    var episodeList = detail.Episodes?.Values.SelectMany(list => list ?? Array.Empty<Episode>()).ToArray();
                    if (episodeList is null || episodeList.Length == 0
                        || detail.Episodes!.Values.Any(list => list is null)
                        || episodeList.Any(e => e is null || e.EpisodeId <= 0))
                    {
                        return new(false, "A required series detail response has invalid or missing episode identities.");
                    }

                    var currentEpisodes = episodeList.Select(e => e.EpisodeId).Distinct().Order().ToArray();
                    if (comparable?.EpisodeIds.TryGetValue(seriesId, out var priorEpisodes) == true)
                    {
                        if (ExceedsReduction(priorEpisodes, currentEpisodes))
                        {
                            return new(false, "More than 10% of previously accepted episode identities are missing.");
                        }
                    }
                    else if (comparable is not null)
                    {
                        episodeBootstrap = true;
                    }

                    episodes[seriesId] = currentEpisodes;
                }
                else if (comparable?.EpisodeIds.TryGetValue(seriesId, out var priorEpisodes) == true)
                {
                    // Smart skip deliberately did not request details; retain the last observation.
                    episodes[seriesId] = priorEpisodes;
                }
            }
        }

        var candidate = new CatalogBaseline
        {
            ProviderId = providerId.ToString("N"),
            ContentType = type,
            Fingerprint = fingerprint,
            MembershipFingerprint = membershipFingerprint,
            SourceFingerprint = sourceFingerprint,
            Generation = ++_file.Generation,
            ObservedAtUtc = DateTime.UtcNow,
            CategoryIds = categoryIds,
            ItemIds = ids,
            CategoryItems = categoryIds.ToDictionary(id => id, id => observation.Listings[id]),
            EpisodeIds = episodes,
        };
        _file.Baselines[key] = candidate;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await File.WriteAllTextAsync(_pendingPath, JsonConvert.SerializeObject(_file), cancellationToken).ConfigureAwait(false);
            _changed = true;
            _stagedScopes.Add(observation);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _failed = true;
            _failureReason = "The catalog baseline could not be persisted.";
            return new(false, _failureReason);
        }

        if (previous is null)
        {
            return new(false, "No comparable catalog baseline exists; this successful run establishes one without cleanup.");
        }

        if (episodeBootstrap)
        {
            return new(false, "Series episode identities need an initial successful observation before cleanup.");
        }

        return new(true, string.Empty);
    }

    internal void Commit(CancellationToken cancellationToken, PluginConfiguration? configuration = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_changed && !_failed)
        {
            if (configuration is not null
                && _stagedScopes.Any(scope => !ConfigurationMatches(scope, configuration.Providers, configuration.EnableMetadataLookup)))
            {
                throw new InvalidOperationException("The provider configuration changed before the catalog baseline could be committed.");
            }

            File.Move(_pendingPath, _path, overwrite: true);
        }
    }

    internal void CommitProvider(
        ProviderConfig provider,
        PluginConfiguration configuration,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_failed || _file is null)
        {
            throw new InvalidOperationException("The provider catalog baseline is unavailable.");
        }

        if (!Guid.TryParse(provider.ProviderId, out var providerId) || providerId == Guid.Empty)
        {
            throw new InvalidOperationException("The provider identity is missing.");
        }

        var providerScopes = _stagedScopes
            .Where(scope => string.Equals(scope.ProviderId, provider.ProviderId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (providerScopes.Length == 0)
        {
            return;
        }

        foreach (CatalogObservation scope in providerScopes)
        {
            if (!ConfigurationMatches(scope, configuration.Providers, configuration.EnableMetadataLookup))
            {
                throw new InvalidOperationException("The provider configuration changed before baseline commit.");
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        if (File.Exists(_path))
        {
            File.Copy(_path, _baselineBackupPath, overwrite: true);
        }
        else if (File.Exists(_baselineBackupPath))
        {
            File.Delete(_baselineBackupPath);
        }

        File.WriteAllText(_pendingPath, JsonConvert.SerializeObject(_file));
        File.Move(_pendingPath, _path, overwrite: true);
        foreach (CatalogObservation scope in providerScopes)
        {
            _stagedScopes.Remove(scope);
        }

        _changed = _stagedScopes.Count > 0;
    }

    internal void RestoreProviderBaseline()
    {
        if (File.Exists(_baselineBackupPath))
        {
            File.Copy(_baselineBackupPath, _path, overwrite: true);
            File.Delete(_baselineBackupPath);
        }
        else if (File.Exists(_path))
        {
            File.Delete(_path);
        }
    }

    internal void ClearProviderBaselineBackup()
    {
        if (File.Exists(_baselineBackupPath))
        {
            File.Delete(_baselineBackupPath);
        }
    }

    private static bool ExceedsReduction(IEnumerable<int> previous, IEnumerable<int> current)
    {
        var oldIds = previous.ToHashSet();
        var newIds = current.ToHashSet();
        return oldIds.Count > 0 && ((long)oldIds.Count(id => !newIds.Contains(id)) * 10) > oldIds.Count;
    }

    private static bool IsValid(string key, CatalogBaseline? baseline)
    {
        if (baseline is null || !Guid.TryParse(baseline.ProviderId, out var providerId)
            || providerId == Guid.Empty || baseline.Generation <= 0 || baseline.ObservedAtUtc == default
            || (baseline.ContentType != "movies" && baseline.ContentType != "series")
            || baseline.Fingerprint is null || baseline.Fingerprint.Length != 64 || !baseline.Fingerprint.All(Uri.IsHexDigit)
            || baseline.MembershipFingerprint is null || baseline.MembershipFingerprint.Length != 64 || !baseline.MembershipFingerprint.All(Uri.IsHexDigit)
            || baseline.SourceFingerprint is null || baseline.SourceFingerprint.Length != 64 || !baseline.SourceFingerprint.All(Uri.IsHexDigit)
            || baseline.CategoryIds is null || baseline.CategoryIds.Length == 0
            || baseline.CategoryIds.Any(id => id < 0) || baseline.CategoryIds.Distinct().Count() != baseline.CategoryIds.Length
            || baseline.ItemIds is null || baseline.ItemIds.Length == 0
            || baseline.ItemIds.Any(id => id <= 0)
            || baseline.CategoryItems is null || baseline.CategoryItems.Count != baseline.CategoryIds.Length || baseline.EpisodeIds is null)
        {
            return false;
        }

        if (!string.Equals(
                key,
                providerId.ToString("N") + "/" + baseline.ContentType + "/" + baseline.Fingerprint,
                StringComparison.Ordinal)
            || !baseline.CategoryIds.All(id => baseline.CategoryItems.TryGetValue(id, out var items) && items is not null && items.All(item => item > 0)))
        {
            return false;
        }

        var sourceIds = baseline.CategoryItems.Values.SelectMany(items => items).ToHashSet();
        var itemIds = baseline.ItemIds.ToHashSet();
        return itemIds.IsSubsetOf(sourceIds)
            && baseline.EpisodeIds.All(pair => itemIds.Contains(pair.Key) && pair.Value is not null && pair.Value.Length > 0 && pair.Value.All(id => id > 0));
    }

    internal static bool ConfigurationMatches(
        CatalogObservation observation,
        IEnumerable<ProviderConfig> providers,
        bool metadataLookup)
    {
        if (!Guid.TryParse(observation.ProviderId, out var expectedId))
        {
            return false;
        }

        var matches = providers.Where(provider => Guid.TryParse(provider.ProviderId, out var id) && id == expectedId).ToArray();
        return matches.Length == 1
            && matches[0].IsEnabled
            && (observation.Movies ? matches[0].SyncMovies : matches[0].SyncSeries)
            && string.Equals(
                observation.Fingerprint,
                CalculateFingerprint(matches[0], observation.Movies, metadataLookup),
                StringComparison.Ordinal);
    }

    internal static string CalculateFingerprint(ProviderConfig provider, bool movies, bool metadataLookup)
    {
        object scope = movies
            ? new
            {
                provider.MovieCategoriesMode,
                Categories = (provider.SelectedVodCategoryIds ?? []).Order().ToArray(),
                Excluded = (provider.ExcludedVodStreamIds ?? []).Order().ToArray(),
                provider.MovieFolderMode,
                provider.MovieFolderMappings,
                provider.EnableCatalogRules,
                provider.CatalogIncludedTags,
                provider.CatalogMatchProviderCategories,
                provider.CatalogMatchTitlePrefixes,
                provider.CatalogNoMatchBehavior,
                provider.CatalogExcludedMoviePrefixes,
                provider.CatalogExcludedMoviePatterns,
                provider.GroupMoviesByTmdbId,
                provider.OneStreamPerVersionLabel,
                provider.LightweightMovieSync,
                provider.EnableDispatcharrMode,
                provider.EffectiveDispatcharrBaseUrl,
                provider.DispatcharrApiUser,
                provider.DispatcharrApiPass,
                provider.VersionLanguageRules,
                provider.VersionLanguageDefault,
                provider.TmdbFolderIdOverrides,
            }
            : new
            {
                provider.SeriesCategoriesMode,
                Categories = (provider.SelectedSeriesCategoryIds ?? []).Order().ToArray(),
                Excluded = (provider.ExcludedSeriesIds ?? []).Order().ToArray(),
                provider.SeriesFolderMode,
                provider.SeriesFolderMappings,
                provider.EnableSeriesCatalogRules,
                provider.SeriesCatalogIncludedTags,
                provider.SeriesCatalogMatchProviderCategories,
                provider.SeriesCatalogMatchTitlePrefixes,
                provider.SeriesCatalogNoMatchBehavior,
                provider.SeriesCatalogExcludedPrefixes,
                provider.SeriesCatalogExcludedPatterns,
                provider.TvdbFolderIdOverrides,
            };
        string input = JsonConvert.SerializeObject(new
        {
            provider.BaseUrl,
            Login = SnapshotService.CalculateLoginFingerprint(provider),
            provider.EffectiveLibraryPath,
            provider.CustomTitleRemoveTerms,
            provider.RegexRemovalPatterns,
            MetadataLookup = metadataLookup,
            Scope = scope,
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
    }

    private static string CalculateMembershipFingerprint(ProviderConfig provider, bool movies)
    {
        object scope = movies
            ? new
            {
                Excluded = (provider.ExcludedVodStreamIds ?? []).Order().ToArray(),
                provider.EnableCatalogRules,
                provider.CatalogIncludedTags,
                provider.CatalogMatchProviderCategories,
                provider.CatalogMatchTitlePrefixes,
                provider.CatalogNoMatchBehavior,
                provider.CatalogExcludedMoviePrefixes,
                provider.CatalogExcludedMoviePatterns,
            }
            : new
            {
                Excluded = (provider.ExcludedSeriesIds ?? []).Order().ToArray(),
                provider.EnableSeriesCatalogRules,
                provider.SeriesCatalogIncludedTags,
                provider.SeriesCatalogMatchProviderCategories,
                provider.SeriesCatalogMatchTitlePrefixes,
                provider.SeriesCatalogNoMatchBehavior,
                provider.SeriesCatalogExcludedPrefixes,
                provider.SeriesCatalogExcludedPatterns,
            };
        string input = JsonConvert.SerializeObject(new
        {
            provider.BaseUrl,
            Login = SnapshotService.CalculateLoginFingerprint(provider),
            Scope = scope,
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
    }

    private static string CalculateSourceFingerprint(ProviderConfig provider)
    {
        string input = JsonConvert.SerializeObject(new
        {
            provider.BaseUrl,
            Login = SnapshotService.CalculateLoginFingerprint(provider),
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
    }

    private sealed class CatalogBaselineFile
    {
        [JsonProperty(Required = Required.Always)]
        public int Version { get; set; } = CurrentVersion;

        [JsonProperty(Required = Required.Always)]
        public long Generation { get; set; }

        [JsonProperty(Required = Required.Always)]
        public Dictionary<string, CatalogBaseline> Baselines { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class CatalogBaseline
    {
        [JsonProperty(Required = Required.Always)]
        public string ProviderId { get; set; } = string.Empty;

        [JsonProperty(Required = Required.Always)]
        public string ContentType { get; set; } = string.Empty;

        [JsonProperty(Required = Required.Always)]
        public string Fingerprint { get; set; } = string.Empty;

        [JsonProperty(Required = Required.Always)]
        public string MembershipFingerprint { get; set; } = string.Empty;

        [JsonProperty(Required = Required.Always)]
        public string SourceFingerprint { get; set; } = string.Empty;

        [JsonProperty(Required = Required.Always)]
        public long Generation { get; set; }

        [JsonProperty(Required = Required.Always)]
        public DateTime ObservedAtUtc { get; set; }

        [JsonProperty(Required = Required.Always)]
        public int[] CategoryIds { get; set; } = [];

        [JsonProperty(Required = Required.Always)]
        public int[] ItemIds { get; set; } = [];

        [JsonProperty(Required = Required.Always)]
        public Dictionary<int, int[]> CategoryItems { get; set; } = new();

        [JsonProperty(Required = Required.Always)]
        public Dictionary<int, int[]> EpisodeIds { get; set; } = new();
    }
}

internal sealed class CatalogObservation
{
    private Func<int, bool> _shouldSync = _ => true;

    internal CatalogObservation(ProviderConfig provider, bool movies, bool metadataLookup)
    {
        ProviderId = provider.ProviderId;
        Movies = movies;
        Fingerprint = CatalogCompletenessStore.CalculateFingerprint(provider, movies, metadataLookup);
    }

    internal string ProviderId { get; }

    internal bool Movies { get; }

    internal string Fingerprint { get; }

    internal HashSet<int> Categories { get; } = new();

    internal ConcurrentDictionary<int, int[]> Listings { get; } = new();

    internal ConcurrentDictionary<int, bool> ProcessedIds { get; } = new();

    internal void SetCategories(IEnumerable<int> categories)
    {
        Categories.UnionWith(categories);
    }

    internal void SetSelection(Func<int, bool> shouldSync)
    {
        _shouldSync = shouldSync;
    }

    internal bool ShouldSync(int categoryId) => _shouldSync(categoryId);

    internal void RecordListing(int categoryId, IEnumerable<int> itemIds)
    {
        Listings[categoryId] = itemIds.Distinct().Order().ToArray();
    }
}

internal sealed class CatalogDecision(bool cleanupAllowed, string reason)
{
    internal bool CleanupAllowed { get; } = cleanupAllowed;

    internal string Reason { get; } = reason;
}
