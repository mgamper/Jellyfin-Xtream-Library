// CS0618: Legacy PluginConfiguration fields still used here; Phase 5 migrates to GetLiveTvProvider().
#pragma warning disable CS0618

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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Jellyfin.Xtream.Library.Client;
using Jellyfin.Xtream.Library.Client.Models;
using Jellyfin.Xtream.Library.Configuration;
using Jellyfin.Xtream.Library.Service.Models;
using MediaBrowser.Controller;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;

namespace Jellyfin.Xtream.Library.Service;

/// <summary>
/// Service for generating M3U playlists and XMLTV EPG files for Live TV.
/// </summary>
public class LiveTvService : IDisposable
{
    private readonly IXtreamClient _client;
    private readonly IDispatcharrClient _dispatcharrClient;
    private readonly IServerApplicationPaths _appPaths;
    private readonly IServerApplicationHost _appHost;
    private readonly ILogger<LiveTvService> _logger;
    private readonly ILiveChannelCatalogStore _liveChannelCatalogStore;
    private readonly ExternalXmltvAggregator _externalXmltvAggregator;
    private readonly ProviderEpgCache _providerEpgCache;
    private readonly ExternalChannelLogoCache _externalChannelLogoCache;
    private readonly bool _ownsExternalChannelLogoCache;
    private readonly bool _ownsExternalXmltvAggregator;
    private readonly ExternalXmltvCacheStore? _ownedExternalXmltvCacheStore;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _catalogRefreshLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LiveChannelCatalogSnapshot> _catalogCache = new(StringComparer.Ordinal);
    private readonly object _catalogPublicationLock = new();
    private readonly object _catalogFlightsLock = new();
    private readonly Dictionary<string, CatalogFlight> _catalogFlights = new(StringComparer.Ordinal);
    private readonly object _dispatcharrFlightsLock = new();
    private readonly Dictionary<DispatcharrFlightKey, DispatcharrFlight> _dispatcharrFlights = new();
    private readonly ConcurrentDictionary<string, DateTime> _catalogForbiddenUntil = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTime> _automaticCatalogRetryAfter = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _m3uLock = new(1, 1);
    private readonly SemaphoreSlim _epgLock = new(1, 1);
    private readonly SemaphoreSlim _snapshotLock = new(1, 1);
    private readonly SemaphoreSlim _dueCatalogLock = new(1, 1);

    private CatalogRefreshBatch? _activeDueCatalogBatch;
    private string? _cachedM3U;
    private string? _cachedCatchupM3U;
    private string? _cachedEpgXml;
    private string? _playlistsScopeSignature;
    private string? _cachedEpgScopeSignature;
    private DateTime _m3uCacheTime = DateTime.MinValue;
    private DateTime _catchupCacheTime = DateTime.MinValue;
    private DateTime _epgCacheTime = DateTime.MinValue;
    private long _catalogGeneration;
    private long _m3uCatalogGeneration;
    private long _catchupCatalogGeneration;
    private long _epgCatalogGeneration;
    private int _providerEpgRefreshRequested;
    private DateTimeOffset _nextExternalLogoRefreshUtc = DateTimeOffset.MaxValue;
    private bool _disposed;
    private CatchupHistoryStore? _catchupHistory;
    private PortraitProgramImageResolver? _portraitImages;

    /// <summary>
    /// Initializes a new instance of the <see cref="LiveTvService"/> class.
    /// </summary>
    /// <param name="client">The Xtream API client.</param>
    /// <param name="dispatcharrClient">The Dispatcharr REST client, used to resolve channel uuids
    /// so Live TV URLs can be built without credentials (GitHub #113).</param>
    /// <param name="appPaths">The Jellyfin application paths (used to locate the channel snapshot file).</param>
    /// <param name="appHost">The Jellyfin application host (used to resolve the server base URL for channel-logo proxy links).</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="liveChannelCatalogStore">The persistent provider-wide Live TV catalog store.</param>
    /// <param name="externalXmltvAggregator">The external XMLTV aggregator service.</param>
    /// <param name="externalChannelLogoCache">The external channel logo cache.</param>
    public LiveTvService(
        IXtreamClient client,
        IDispatcharrClient dispatcharrClient,
        IServerApplicationPaths appPaths,
        IServerApplicationHost appHost,
        ILogger<LiveTvService> logger,
        ILiveChannelCatalogStore? liveChannelCatalogStore = null,
        ExternalXmltvAggregator? externalXmltvAggregator = null,
        ExternalChannelLogoCache? externalChannelLogoCache = null)
    {
        _client = client;
        _dispatcharrClient = dispatcharrClient;
        _appPaths = appPaths;
        _appHost = appHost;
        _logger = logger;
        _providerEpgCache = new ProviderEpgCache(
            client,
            Path.Combine(appPaths.DataPath, "xtream-library", "provider-epg-cache"),
            logger)
        {
            UtcNow = () => EpgCacheUtcNow(),
        };
        _ownsExternalChannelLogoCache = externalChannelLogoCache == null;
        _externalChannelLogoCache = externalChannelLogoCache
            ?? new ExternalChannelLogoCache(
                Path.Combine(appPaths.DataPath, "xtream-library", "external-channel-logos"),
                NullLogger<ExternalChannelLogoCache>.Instance);
        _liveChannelCatalogStore = liveChannelCatalogStore
            ?? new LiveChannelCatalogStore(appPaths, NullLogger<LiveChannelCatalogStore>.Instance);
        if (externalXmltvAggregator == null)
        {
            var ownedCacheStore = new ExternalXmltvCacheStore(
                Path.Combine(appPaths.DataPath, "xtream-library", "external-xmltv-cache"),
                NullLogger<ExternalXmltvCacheStore>.Instance);
            var ownedAggregator = new ExternalXmltvAggregator(
                new ExternalXmltvFetcher(NullLogger<ExternalXmltvFetcher>.Instance),
                new ExternalXmltvParser(NullLogger<ExternalXmltvParser>.Instance),
                ownedCacheStore,
                NullLogger<ExternalXmltvAggregator>.Instance);
            _ownedExternalXmltvCacheStore = ownedCacheStore;
            _ownsExternalXmltvAggregator = true;
            _externalXmltvAggregator = ownedAggregator;
        }
        else
        {
            _externalXmltvAggregator = externalXmltvAggregator;
        }
    }

    /// <summary>
    /// Decision for which fetch path <see cref="GetFilteredChannelsAsync(CancellationToken)"/> takes when
    /// resolving Live TV channels for the active configuration.
    /// </summary>
    internal enum CategoryFetchStrategy
    {
        /// <summary>Fetch every channel the provider exposes.</summary>
        AllFromProvider,

        /// <summary>Don't fetch anything — produce an empty channel set.</summary>
        None,

        /// <summary>Fetch channels from the selected categories only.</summary>
        BySelectedCategories,
    }

    internal long CatalogGeneration
    {
        get
        {
            lock (_catalogPublicationLock)
            {
                return _catalogGeneration;
            }
        }
    }

    internal Func<DateTimeOffset> EpgUtcNow { get; set; } = () => DateTimeOffset.UtcNow;

    internal Func<DateTime> EpgCacheUtcNow { get; set; } = () => DateTime.UtcNow;

    internal Func<DateTime> CatalogUtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>
    /// Gets the recorded guide of catch-up channels (GitHub #108). Created on first use, next to
    /// the channel snapshot.
    /// </summary>
    internal CatchupHistoryStore CatchupHistory => LazyInitializer.EnsureInitialized(
        ref _catchupHistory,
        () => new CatchupHistoryStore(Path.Combine(_appPaths.DataPath, "xtream-library", "catchup-history"), _logger));

    /// <summary>
    /// Gets the portrait poster lookup for programme images. Created on first use.
    /// </summary>
    internal PortraitProgramImageResolver PortraitImages => LazyInitializer.EnsureInitialized(
        ref _portraitImages,
        () => new PortraitProgramImageResolver(Path.Combine(_appPaths.DataPath, "xtream-library", "portrait-program-images.json"), _logger));

    internal async Task CleanupCatchupHistoryAsync(CancellationToken cancellationToken)
    {
        try
        {
            var config = CloneProjectionConfiguration(Plugin.Instance.Configuration);
            var generation = CatalogGeneration;
            var identities = BuildCatchupProviderIdentities(config);
            var now = DateTimeOffset.UtcNow;
            var active = new Dictionary<string, IReadOnlyDictionary<int, int>?>(StringComparer.Ordinal);
            foreach (var (index, provider) in ResolveLiveTvProviders(config))
            {
                var key = BuildLiveChannelCatalogStorageKey(provider);
                var catalog = await TryGetLocalCatalogAsync(key, cancellationToken).ConfigureAwait(false);
                IReadOnlyDictionary<int, int>? days = null;
                if (config.CatchupDays is >= 1 and <= 30
                    && catalog != null
                    && catalog.Version == LiveChannelCatalogSnapshot.CurrentVersion
                    && string.Equals(catalog.ProviderKey, key, StringComparison.Ordinal)
                    && catalog.CreatedAt <= now.UtcDateTime
                    && catalog.CreatedAt > now.UtcDateTime.AddHours(-24)
                    && catalog.Categories is { Count: > 0 }
                    && catalog.Channels is { Count: > 0 }
                    && catalog.Channels.All(pair => pair.Value is not null && pair.Key == pair.Value.StreamId))
                {
                    days = catalog.Channels.Values
                        .Where(channel => channel.TvArchive && channel.TvArchiveDuration > 0)
                        .ToDictionary(
                            channel => channel.StreamId,
                            channel => CatchupPlanner.DayCount(config.CatchupDays, channel.TvArchiveDuration));
                }

                active.Add(identities[index], days);
            }

            void PublishChange(Action change)
                => PublishTunerProjection(
                    config,
                    generation,
                    () =>
                    {
                        var current = Plugin.Instance.Configuration;
                        var currentIdentities = BuildCatchupProviderIdentities(current);
                        if (current.CatchupDays != config.CatchupDays
                            || identities.Count != currentIdentities.Count
                            || identities.Any(pair => !currentIdentities.TryGetValue(pair.Key, out var value)
                                || !string.Equals(pair.Value, value, StringComparison.Ordinal)))
                        {
                            throw new InvalidOperationException("Catch-up history cleanup configuration changed.");
                        }

                        change();
                    },
                    cancellationToken);

            await CatchupHistory.CleanupAsync(active, now, TimeZoneInfo.Local, PublishChange, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogWarning(ex, "Catch-up history cleanup skipped because provider identity or configuration changed");
        }
    }

    /// <summary>
    /// Resolves a channel logo value for output: local filesystem paths are rewritten to the
    /// ChannelLogo proxy endpoint; http(s) URLs pass through. See issue #53.
    /// </summary>
    /// <param name="streamIcon">The channel's logo value (may be null).</param>
    /// <param name="streamId">The channel stream ID.</param>
    /// <returns>The logo URL to expose to Jellyfin, or null if there is no logo.</returns>
    public string? ResolveChannelLogoUrl(string? streamIcon, int streamId)
        => ChannelLogoResolver.ResolveDisplayUrl(streamIcon, streamId, GetServerBaseUrl());

    /// <summary>
    /// Gets the M3U playlist for Live TV channels.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The M3U playlist content.</returns>
    public async Task<string> GetM3UPlaylistAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("Live TV M3U playlist requested");
        var config = Plugin.Instance.Configuration;

        await _m3uLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsurePlaylistScope(config);
            var catalogGeneration = CatalogGeneration;

            // Check cache
            if (_cachedM3U != null
                && _m3uCatalogGeneration == catalogGeneration
                && DateTime.UtcNow - _m3uCacheTime < TimeSpan.FromMinutes(config.M3UCacheMinutes))
            {
                _logger.LogDebug("Returning cached M3U playlist");
                return _cachedM3U;
            }

            _logger.LogInformation("Generating M3U playlist");
            var projectionConfig = CloneProjectionConfiguration(config);
            var snapshotIdentity = CaptureSnapshotIdentity(projectionConfig);
            var (channels, projectionGeneration) = await GetFilteredChannelsWithGenerationAsync(cancellationToken, projectionConfig).ConfigureAwait(false);
            var categoryNames = await GetCategoryNameMapAsync(cancellationToken, projectionConfig).ConfigureAwait(false);
            var baseUrl = GetServerBaseUrl();
            if (!IsCurrentSnapshotIdentity(snapshotIdentity, projectionGeneration))
            {
                throw new InvalidOperationException("Live TV catalog or configuration changed during playlist generation.");
            }

            var m3u = GenerateM3U(channels, projectionConfig, catchupOnly: false, baseUrl, categoryNames);
            if (!IsCurrentSnapshotIdentity(snapshotIdentity, projectionGeneration))
            {
                throw new InvalidOperationException("Live TV catalog or configuration changed during playlist generation.");
            }

            ReportCredentialExposure(channels, projectionConfig, catchupOnly: false);

            _cachedM3U = m3u;
            _m3uCatalogGeneration = projectionGeneration;
            _m3uCacheTime = DateTime.UtcNow;

            // Seed the snapshot so the next cold start does not repeat this fetch.
            await PersistSnapshotAsync(channels, categoryNames, snapshotIdentity, projectionGeneration, cancellationToken).ConfigureAwait(false);

            return m3u;
        }
        finally
        {
            _m3uLock.Release();
        }
    }

    /// <summary>
    /// Gets the M3U playlist for catch-up enabled channels only.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The catch-up M3U playlist content.</returns>
    public async Task<string> GetCatchupM3UPlaylistAsync(CancellationToken cancellationToken)
    {
        var config = Plugin.Instance.Configuration;

        await _m3uLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsurePlaylistScope(config);
            var catalogGeneration = CatalogGeneration;

            if (_cachedCatchupM3U != null
                && _catchupCatalogGeneration == catalogGeneration
                && DateTime.UtcNow - _catchupCacheTime < TimeSpan.FromMinutes(config.M3UCacheMinutes))
            {
                _logger.LogDebug("Returning cached Catchup M3U playlist");
                return _cachedCatchupM3U;
            }

            _logger.LogInformation("Generating Catchup M3U playlist");
            var projectionConfig = CloneProjectionConfiguration(config);
            var snapshotIdentity = CaptureSnapshotIdentity(projectionConfig);
            var (channels, projectionGeneration) = await GetFilteredChannelsWithGenerationAsync(cancellationToken, projectionConfig).ConfigureAwait(false);
            var categoryNames = await GetCategoryNameMapAsync(cancellationToken, projectionConfig).ConfigureAwait(false);
            var baseUrl = GetServerBaseUrl();
            if (!IsCurrentSnapshotIdentity(snapshotIdentity, projectionGeneration))
            {
                throw new InvalidOperationException("Live TV catalog or configuration changed during playlist generation.");
            }

            var m3u = GenerateM3U(channels, projectionConfig, catchupOnly: true, baseUrl, categoryNames);
            if (!IsCurrentSnapshotIdentity(snapshotIdentity, projectionGeneration))
            {
                throw new InvalidOperationException("Live TV catalog or configuration changed during playlist generation.");
            }

            ReportCredentialExposure(channels, projectionConfig, catchupOnly: true);

            _cachedCatchupM3U = m3u;
            _catchupCatalogGeneration = projectionGeneration;
            _catchupCacheTime = DateTime.UtcNow;

            await PersistSnapshotAsync(channels, categoryNames, snapshotIdentity, projectionGeneration, cancellationToken).ConfigureAwait(false);

            return m3u;
        }
        finally
        {
            _m3uLock.Release();
        }
    }

    /// <summary>
    /// Gets the XMLTV EPG for Live TV channels.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The XMLTV EPG content.</returns>
    public async Task<string> GetXmltvEpgAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("Live TV XMLTV guide requested");
        await _epgLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var config = CloneProjectionConfiguration(Plugin.Instance.Configuration);
            var catalogGeneration = CatalogGeneration;
            var scopeSignature = LiveChannelScopeSignature.CreateEpgCacheSignature(config);

            var epgCacheDuration = TimeSpan.FromMinutes(config.EpgCacheMinutes);
            if (config.EnableEpg && config.EnableExternalXmltvSources)
            {
                foreach (var source in config.ExternalXmltvSources)
                {
                    if (!source.Enabled)
                    {
                        continue;
                    }

                    var sourceDuration = source.GetRefreshInterval(_logger);
                    if (sourceDuration < epgCacheDuration)
                    {
                        epgCacheDuration = sourceDuration;
                    }
                }
            }

            var cachedEpg = _cachedEpgXml;
            if (cachedEpg != null
                && string.Equals(_cachedEpgScopeSignature, scopeSignature, StringComparison.Ordinal)
                && Volatile.Read(ref _providerEpgRefreshRequested) == 0
                && _epgCatalogGeneration == catalogGeneration
                && EpgCacheUtcNow() - _epgCacheTime < epgCacheDuration
                && EpgCacheUtcNow() < _nextExternalLogoRefreshUtc.UtcDateTime)
            {
                Plugin.WithExternalXmltvConfigurationLock(() =>
                {
                    lock (_catalogPublicationLock)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (catalogGeneration != _catalogGeneration
                            || !string.Equals(scopeSignature, LiveChannelScopeSignature.CreateEpgCacheSignature(Plugin.Instance.Configuration), StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException("Live TV catalog or configuration changed during cached guide lookup.");
                        }
                    }
                });
                _logger.LogDebug("Returning cached XMLTV EPG");
                return cachedEpg;
            }

            _logger.LogInformation("Generating XMLTV EPG");
            bool forceProviderRefresh = Interlocked.Exchange(ref _providerEpgRefreshRequested, 0) != 0;
            var previousLogoRefreshUtc = _nextExternalLogoRefreshUtc;
            bool completed = false;
            try
            {
                var (channels, projectionGeneration) = await GetFilteredChannelsWithGenerationAsync(cancellationToken, config).ConfigureAwait(false);
                var now = EpgUtcNow();
                var window = (Start: now.AddHours(-1).ToUnixTimeSeconds(), End: now.AddDays(config.EpgDaysToFetch).ToUnixTimeSeconds());
                var epgXml = await GenerateXmltvAsync(channels, config, projectionGeneration, GetServerBaseUrl(), window, forceProviderRefresh, cancellationToken).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();

                var finalScope = LiveChannelScopeSignature.CreateEpgCacheSignature(config);
                Plugin.WithExternalXmltvConfigurationLock(() =>
                {
                    lock (_catalogPublicationLock)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (projectionGeneration != CatalogGeneration
                            || !string.Equals(finalScope, LiveChannelScopeSignature.CreateEpgCacheSignature(Plugin.Instance.Configuration), StringComparison.Ordinal))
                        {
                            throw new InvalidOperationException("Live TV catalog or configuration changed during guide generation.");
                        }

                        _cachedEpgXml = epgXml;
                        _cachedEpgScopeSignature = finalScope;
                        _epgCatalogGeneration = projectionGeneration;
                        _epgCacheTime = EpgCacheUtcNow();
                    }
                });
                completed = true;

                return epgXml;
            }
            finally
            {
                if (!completed)
                {
                    _nextExternalLogoRefreshUtc = previousLogoRefreshUtc;
                }

                if (forceProviderRefresh && !completed)
                {
                    Interlocked.Exchange(ref _providerEpgRefreshRequested, 1);
                }
            }
        }
        finally
        {
            _epgLock.Release();
        }
    }

    /// <summary>
    /// Builds an index to identity fingerprint map for the enabled Live TV providers. The
    /// fingerprint is a hash so the snapshot file carries no base URL or username: it is only
    /// used to detect that a stored provider index still means the same provider.
    /// </summary>
    /// <param name="config">The plugin configuration.</param>
    /// <returns>The provider index to fingerprint map.</returns>
    internal static Dictionary<int, string> BuildProviderFingerprints(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var map = new Dictionary<int, string>();
        foreach (var (index, provider) in ResolveLiveTvProviders(config))
        {
            map[index] = BuildLiveChannelCatalogProviderKey(provider)[..16];
        }

        return map;
    }

    /// <summary>
    /// Builds a stable, non-secret provider identity from the same base URL and username material
    /// used by the existing snapshot fingerprints. Provider order and password are not included.
    /// </summary>
    /// <param name="provider">The provider configuration.</param>
    /// <returns>A lowercase SHA-256 digest suitable for provider-specific catalog storage.</returns>
    internal static string BuildLiveChannelCatalogProviderKey(ProviderConfig provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        var material = string.Create(CultureInfo.InvariantCulture, $"{provider.BaseUrl}|{provider.Username}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    internal static string BuildLiveChannelCatalogStorageKey(ProviderConfig provider)
        => LiveChannelCatalogSnapshot.CreateCredentialFingerprint(BuildLiveChannelCatalogProviderKey(provider), provider.Password);

    internal static Dictionary<int, string> BuildCatchupProviderIdentities(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var identities = new Dictionary<int, string>();
        var providerIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (index, provider) in ResolveLiveTvProviders(config))
        {
            if (string.IsNullOrWhiteSpace(provider.ProviderId) || !providerIds.Add(provider.ProviderId))
            {
                throw new InvalidOperationException("Catch-up providers must have unique, nonempty provider IDs.");
            }

            var credentials = BuildLiveChannelCatalogStorageKey(provider);
            var material = string.Create(CultureInfo.InvariantCulture, $"catchup-v2:{provider.ProviderId.Length}:{provider.ProviderId}:{credentials}");
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(material));
            identities[index] = "h2-" + Convert.ToHexString(digest).ToLowerInvariant();
        }

        return identities;
    }

    internal static Dictionary<int, string> BuildNativeTunerProviderIdentities(PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var identities = new Dictionary<int, string>();
        var providerIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (index, provider) in ResolveLiveTvProviders(config))
        {
            if (string.IsNullOrWhiteSpace(provider.ProviderId) || !providerIds.Add(provider.ProviderId))
            {
                throw new InvalidOperationException("Native tuner providers must have unique, nonempty provider IDs.");
            }

            var credentials = BuildLiveChannelCatalogStorageKey(provider);
            var material = string.Create(CultureInfo.InvariantCulture, $"native-tuner-v2:{provider.ProviderId.Length}:{provider.ProviderId}:{credentials}");
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(material));
            identities[index] = Convert.ToHexString(digest).ToLowerInvariant();
        }

        return identities;
    }

    /// <summary>
    /// Applies the same channel-scope rules used after provider fetches when rendering a snapshot.
    /// </summary>
    /// <param name="channels">The channels restored from a snapshot.</param>
    /// <param name="config">The plugin configuration.</param>
    /// <returns>The filtered channel list.</returns>
    internal static List<LiveStreamInfo> ApplyRenderTimeFilters(List<LiveStreamInfo> channels, PluginConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(channels);
        ArgumentNullException.ThrowIfNull(config);

        var result = LiveChannelScopeFilter.Apply(channels, config);

        // The snapshot keeps the Dispatcharr uuid each channel had when it was written. With
        // Dispatcharr Mode switched off since, that uuid must not decide the stream URL or the
        // catch-up attribute: it kept proxy URLs in the playlist until the snapshot file was
        // deleted by hand (BUG-038).
        foreach (var channel in result)
        {
            if (!string.IsNullOrEmpty(channel.DispatcharrUuid)
                && !UsesDispatcharrUrls(config.Providers.ElementAtOrDefault(channel.ProviderIndex)))
            {
                channel.DispatcharrUuid = string.Empty;
            }
        }

        return result;
    }

    /// <summary>
    /// Whether a provider's Live TV channels may use Dispatcharr's own URLs: the same test the
    /// uuid lookup uses before it asks Dispatcharr anything (BUG-038).
    /// </summary>
    /// <param name="provider">The provider, or null.</param>
    /// <returns>True when Dispatcharr Mode is on and set up.</returns>
    internal static bool UsesDispatcharrUrls(ProviderConfig? provider)
        => provider is not null
            && provider.EnableDispatcharrMode
            && !string.IsNullOrEmpty(provider.DispatcharrApiUser);

    /// <summary>
    /// Decides whether a completed fetch may write its snapshot. A slow fetch finishing last
    /// must not move the stored data backwards.
    /// </summary>
    /// <param name="fetchStartedAtUtc">When this caller started fetching.</param>
    /// <param name="existingCreatedAtUtc">The stored snapshot's timestamp, null when there is none.</param>
    /// <returns>True when this caller's data is not older than what is already stored.</returns>
    internal static bool ShouldWriteSnapshot(DateTime fetchStartedAtUtc, DateTime? existingCreatedAtUtc)
        => existingCreatedAtUtc is null || existingCreatedAtUtc <= fetchStartedAtUtc;

    private static SnapshotIdentity CaptureSnapshotIdentity(PluginConfiguration config)
        => new(
            DateTime.UtcNow,
            LiveChannelScopeSignature.CreateTunerCacheSignature(config),
            LiveChannelScopeSignature.CreateSnapshotSignature(config),
            BuildProviderFingerprints(config));

    internal static PluginConfiguration CloneProjectionConfiguration(PluginConfiguration config)
        => Plugin.WithExternalXmltvConfigurationLock(
            () => JsonConvert.DeserializeObject<PluginConfiguration>(JsonConvert.SerializeObject(config))
                ?? throw new InvalidOperationException("Could not capture Live TV projection configuration."));

    internal static (PluginConfiguration Configuration, long ConfigurationGeneration) CaptureProjectionConfiguration()
        => Plugin.WithExternalXmltvConfigurationLock(
            () => (
                CloneProjectionConfiguration(Plugin.Instance.Configuration),
                Plugin.Instance.ConfigurationGeneration));

    private bool IsCurrentSnapshotIdentity(SnapshotIdentity identity, long generation)
    {
        var config = Plugin.Instance.Configuration;
        return generation == CatalogGeneration
            && string.Equals(identity.TunerScope, LiveChannelScopeSignature.CreateTunerCacheSignature(config), StringComparison.Ordinal)
            && string.Equals(identity.SnapshotScope, LiveChannelScopeSignature.CreateSnapshotSignature(config), StringComparison.Ordinal);
    }

    internal void PublishTunerProjection(PluginConfiguration config, long generation, Action publish, CancellationToken cancellationToken)
        => PublishTunerProjectionCore(config, generation, null, publish, cancellationToken);

    internal void PublishTunerProjection(
        PluginConfiguration config,
        long generation,
        long expectedConfigurationGeneration,
        Action publish,
        CancellationToken cancellationToken)
        => PublishTunerProjectionCore(config, generation, expectedConfigurationGeneration, publish, cancellationToken);

    private void PublishTunerProjectionCore(
        PluginConfiguration config,
        long generation,
        long? expectedConfigurationGeneration,
        Action publish,
        CancellationToken cancellationToken)
    {
        var scope = LiveChannelScopeSignature.CreateTunerCacheSignature(config);
        Plugin.WithExternalXmltvConfigurationLock(() =>
        {
            lock (_catalogPublicationLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if ((expectedConfigurationGeneration.HasValue
                        && expectedConfigurationGeneration.Value != Plugin.Instance.ConfigurationGeneration)
                    || generation != CatalogGeneration
                    || !string.Equals(scope, LiveChannelScopeSignature.CreateTunerCacheSignature(Plugin.Instance.Configuration), StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Live TV catalog or configuration changed during tuner projection.");
                }

                publish();
            }
        });
    }

    internal bool TryWithCurrentTunerProjection(
        PluginConfiguration config,
        long expectedConfigurationGeneration,
        long expectedCatalogGeneration,
        Func<bool> action,
        CancellationToken cancellationToken)
    {
        var scope = LiveChannelScopeSignature.CreateTunerCacheSignature(config);
        return Plugin.WithExternalXmltvConfigurationLock(() =>
        {
            lock (_catalogPublicationLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (expectedConfigurationGeneration != Plugin.Instance.ConfigurationGeneration
                    || expectedCatalogGeneration != _catalogGeneration
                    || !string.Equals(scope, LiveChannelScopeSignature.CreateTunerCacheSignature(Plugin.Instance.Configuration), StringComparison.Ordinal))
                {
                    return false;
                }

                return action();
            }
        });
    }

    /// <summary>
    /// Persists the channel set without computing a delta or invalidating the cache. Used after a
    /// cold generation so the next restart has something to render from: the snapshot was
    /// previously only ever written by a library sync, which a Live-TV-only user never runs.
    /// </summary>
    /// <param name="channels">The channels just fetched.</param>
    /// <param name="categoryNames">The category names just fetched.</param>
    /// <param name="identity">The configuration identity captured before the projection.</param>
    /// <param name="generation">The catalog generation used for the projection.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the snapshot has been written.</returns>
    private async Task PersistSnapshotAsync(
        List<LiveStreamInfo> channels,
        IReadOnlyDictionary<int, string> categoryNames,
        SnapshotIdentity identity,
        long generation,
        CancellationToken cancellationToken)
    {
        await _snapshotLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previous = await LoadChannelSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (!IsCurrentSnapshotIdentity(identity, generation)
                || !ShouldWriteSnapshot(identity.StartedAt, previous?.CreatedAt))
            {
                _logger.LogInformation("Skipping stale Live TV snapshot projection");
                return;
            }

            await SaveChannelSnapshotAsync(
                LiveChannelSnapshot.FromChannels(
                    channels,
                    categoryNames,
                    identity.ProviderFingerprints,
                    identity.SnapshotScope),
                identity,
                generation,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Best effort: failing to cache must not fail the request that just succeeded.
            _logger.LogWarning(ex, "Could not persist the Live TV channel snapshot");
        }
        finally
        {
            _snapshotLock.Release();
        }
    }

    /// <summary>
    /// Drops both playlist caches when their scope or output-affecting configuration changes.
    /// Called under <c>_m3uLock</c>.
    /// </summary>
    /// <param name="config">The current configuration.</param>
    private void EnsurePlaylistScope(PluginConfiguration config)
    {
        var signature = LiveChannelScopeSignature.CreateM3UCacheSignature(config);
        if (_playlistsScopeSignature is not null
            && !string.Equals(_playlistsScopeSignature, signature, StringComparison.Ordinal))
        {
            _cachedM3U = null;
            _cachedCatchupM3U = null;
            _m3uCacheTime = DateTime.MinValue;
            _catchupCacheTime = DateTime.MinValue;
            _logger.LogInformation("Live TV scope or playlist settings changed; rebuilding the playlists");
        }

        _playlistsScopeSignature = signature;
    }

    /// <summary>
    /// Invalidates the M3U and EPG caches.
    /// </summary>
    /// <param name="refreshProviderEpg">Whether the next guide build explicitly refreshes provider programmes.</param>
    public void InvalidateCache(bool refreshProviderEpg = false)
    {
        if (refreshProviderEpg)
        {
            Interlocked.Exchange(ref _providerEpgRefreshRequested, 1);
        }

        _cachedM3U = null;
        _cachedCatchupM3U = null;
        _cachedEpgXml = null;
        _m3uCacheTime = DateTime.MinValue;
        _catchupCacheTime = DateTime.MinValue;
        _epgCacheTime = DateTime.MinValue;
        _playlistsScopeSignature = null;
        _cachedEpgScopeSignature = null;
        _logger.LogInformation("Live TV cache invalidated");
    }

    /// <summary>
    /// Refreshes the Live TV channel set: fetches the current channels, computes a delta
    /// against the previously persisted snapshot, persists the new snapshot, and invalidates
    /// the M3U/EPG cache so the next tuner poll sees the fresh data.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The delta between the previous and current channel set.</returns>
    public async Task<LiveChannelDelta> RefreshChannelsAsync(CancellationToken cancellationToken)
    {
        CatalogRefreshBatch? batch;
        lock (_catalogFlightsLock)
        {
            batch = _activeDueCatalogBatch;
        }

        if (batch != null)
        {
            _logger.LogDebug("Waiting for active scheduled Live TV catalog refresh");
            await batch.Completed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        return await RefreshChannelsAsync(forceCatalogRefresh: true, cancellationToken, batch).ConfigureAwait(false);
    }

    internal async Task<LiveChannelDelta?> RefreshDueChannelsAsync(CancellationToken cancellationToken)
    {
        await _dueCatalogLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        var batch = new CatalogRefreshBatch();
        lock (_catalogFlightsLock)
        {
            _activeDueCatalogBatch = batch;
        }

        try
        {
            return await RefreshDueChannelsCoreAsync(batch, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_catalogFlightsLock)
            {
                _activeDueCatalogBatch = null;
                batch.Completed.TrySetResult();
            }

            _dueCatalogLock.Release();
        }
    }

    private async Task<LiveChannelDelta?> RefreshDueChannelsCoreAsync(CatalogRefreshBatch batch, CancellationToken cancellationToken)
    {
        var config = Plugin.Instance.Configuration;
        var scope = LiveChannelScopeSignature.CreateTunerCacheSignature(config);
        bool refreshed = false;
        bool failed = false;
        foreach (var (index, provider) in ResolveLiveTvProviders(config).ToList())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var key = BuildLiveChannelCatalogStorageKey(provider);
            var current = await TryGetLocalCatalogAsync(key, cancellationToken).ConfigureAwait(false);
            var now = CatalogUtcNow();
            if (current != null && current.CreatedAt <= now && current.CreatedAt > now.Subtract(TimeSpan.FromHours(24)))
            {
                continue;
            }

            if (_automaticCatalogRetryAfter.TryGetValue(key, out var retryAfter) && now < retryAfter)
            {
                _logger.LogWarning("Live TV catalog refresh for provider {ProviderIndex} is temporarily deferred after a failure", index);
                failed = true;
                continue;
            }

            try
            {
                await GetProviderCatalogAsync(config, index, provider, forceRefresh: true, cancellationToken, onlyIfDue: true).ConfigureAwait(false);
                batch.Outcomes[key] = null;
                _automaticCatalogRetryAfter.TryRemove(key, out _);
                refreshed = true;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or TimeoutException)
            {
                _logger.LogWarning("Live TV catalog refresh failed for provider {ProviderIndex}; keeping any compatible cached data", index);
                batch.Outcomes[key] = ExceptionDispatchInfo.Capture(ex);
                _automaticCatalogRetryAfter[key] = CatalogUtcNow().AddMinutes(5);
                failed = true;
            }

            if (!string.Equals(scope, LiveChannelScopeSignature.CreateTunerCacheSignature(Plugin.Instance.Configuration), StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Live TV configuration changed during catalog refresh.");
            }
        }

        if (failed)
        {
            throw new InvalidOperationException("One or more Live TV provider catalogs could not be refreshed.");
        }

        return refreshed
            ? await RefreshChannelsAsync(forceCatalogRefresh: false, cancellationToken).ConfigureAwait(false)
            : null;
    }

    internal async Task RefreshDueEpgAsync(CancellationToken cancellationToken)
    {
        await _epgLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var config = CloneProjectionConfiguration(Plugin.Instance.Configuration);
            if (!config.EnableEpg)
            {
                return;
            }

            var scope = LiveChannelScopeSignature.CreateTunerCacheSignature(config);
            var projectionGeneration = CatalogGeneration;
            var channels = await ProjectChannelsAsync(config, cancellationToken, skipUnavailableCatalogs: true).ConfigureAwait(false);
            if (projectionGeneration != CatalogGeneration
                || !string.Equals(scope, LiveChannelScopeSignature.CreateTunerCacheSignature(Plugin.Instance.Configuration), StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Live TV catalog or configuration changed during EPG refresh projection.");
            }

            var interval = TimeSpan.FromHours(Math.Clamp(config.ProviderEpgRefreshHours, 1, 8760));
            bool failed = false;
            foreach (var providerIndex in channels.Where(channel => !string.IsNullOrEmpty(channel.EpgChannelId))
                         .Select(channel => channel.ProviderIndex).Distinct())
            {
                var connection = Plugin.CreateProviderConnection(config.Providers[providerIndex]);
                if (!await _providerEpgCache.RefreshXmltvIfDueAsync(connection, interval, cancellationToken).ConfigureAwait(false))
                {
                    failed = true;
                }

                if (!string.Equals(scope, LiveChannelScopeSignature.CreateTunerCacheSignature(Plugin.Instance.Configuration), StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Provider configuration or channel scope changed during EPG refresh.");
                }
            }

            if (channels.Count > 0)
            {
                var now = EpgUtcNow();
                var window = (Start: now.AddHours(-1).ToUnixTimeSeconds(), End: now.AddDays(config.EpgDaysToFetch).ToUnixTimeSeconds());
                try
                {
                    await GenerateXmltvAsync(channels, config, projectionGeneration, string.Empty, window, false, cancellationToken, refreshFallbackDue: true).ConfigureAwait(false);
                }
                catch (HttpRequestException)
                {
                    failed = true;
                }
            }

            if (config.EnableExternalXmltvSources && config.ExternalXmltvSources.Count > 0 && channels.Count > 0)
            {
                var externalScope = LiveChannelScopeSignature.CreateEpgCacheSignature(config);
                var sources = await _externalXmltvAggregator.ProcessExternalSourcesAsync(
                    config.ExternalXmltvSources, channels, config.Providers, cancellationToken).ConfigureAwait(false);
                try
                {
                    PublishExternalXmltvState(config, externalScope, projectionGeneration, cancellationToken);
                    foreach (var source in config.ExternalXmltvSources.Where(source => source.Enabled))
                    {
                        var document = sources.FirstOrDefault(item => ReferenceEquals(item.Source, source));
                        if (document == null || document.CacheEntry.IsTemporary
                            || DateTime.UtcNow - document.CacheEntry.ValidatedUtc >= source.GetRefreshInterval(_logger))
                        {
                            failed = true;
                        }
                    }
                }
                finally
                {
                    _externalXmltvAggregator.CleanupTemporaryDocuments(sources);
                }
            }

            _cachedEpgXml = null;
            if (failed)
            {
                throw new InvalidOperationException("One or more EPG sources failed to refresh or are temporarily deferred.");
            }
        }
        finally
        {
            _epgLock.Release();
        }
    }

    private async Task<LiveChannelDelta> RefreshChannelsAsync(bool forceCatalogRefresh, CancellationToken cancellationToken, CatalogRefreshBatch? batch = null)
    {
        var projectionConfig = CloneProjectionConfiguration(Plugin.Instance.Configuration);
        var identity = CaptureSnapshotIdentity(projectionConfig);
        if (forceCatalogRefresh)
        {
            await RefreshProviderCatalogsAsync(projectionConfig, batch, cancellationToken).ConfigureAwait(false);
        }

        var (channels, projectionGeneration) = await GetFilteredChannelsWithGenerationAsync(cancellationToken, projectionConfig).ConfigureAwait(false);
        if (!IsCurrentSnapshotIdentity(identity, projectionGeneration))
        {
            throw new InvalidOperationException("Live TV catalog or configuration changed during catalog refresh.");
        }

        // Persisted alongside the channels so group titles survive a restart without a second
        // round trip to the provider.
        var categoryNames = await GetCategoryNameMapAsync(cancellationToken, projectionConfig).ConfigureAwait(false);

        await _snapshotLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previous = await LoadChannelSnapshotAsync(cancellationToken).ConfigureAwait(false);
            if (!IsCurrentSnapshotIdentity(identity, projectionGeneration))
            {
                throw new InvalidOperationException("Live TV catalog or configuration changed during catalog refresh.");
            }

            var delta = LiveChannelSnapshot.ComputeDelta(previous, channels);

            if (ShouldWriteSnapshot(identity.StartedAt, previous?.CreatedAt))
            {
                var next = LiveChannelSnapshot.FromChannels(
                    channels,
                    categoryNames,
                    identity.ProviderFingerprints,
                    identity.SnapshotScope);
                if (!await SaveChannelSnapshotAsync(next, identity, projectionGeneration, cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException("Live TV catalog or configuration changed during snapshot publication.");
                }
            }
            else
            {
                // A fresher snapshot landed while this fetch was running. Keep it and report the
                // delta we computed rather than moving the stored data backwards.
                _logger.LogInformation(
                    "A newer Live TV snapshot was written while this refresh was fetching; keeping the newer one");
            }

            _logger.LogInformation(
                "Live TV refresh: {Total} channels ({Added} added, {Updated} updated, {Removed} removed, {Unchanged} unchanged)",
                delta.TotalChannels,
                delta.AddedCount,
                delta.UpdatedCount,
                delta.RemovedCount,
                delta.UnchangedCount);

            // Force the next tuner poll to pick up the fresh channel set.
            InvalidateCache();

            return delta;
        }
        finally
        {
            _snapshotLock.Release();
        }
    }

    private async Task RefreshProviderCatalogsAsync(PluginConfiguration config, CatalogRefreshBatch? batch, CancellationToken cancellationToken)
    {
        foreach (var provider in ResolveLiveTvProviders(config).ToList())
        {
            var providerKey = BuildLiveChannelCatalogStorageKey(provider.Provider);
            if (batch != null && batch.Outcomes.TryGetValue(providerKey, out var failure))
            {
                failure?.Throw();
                if (await TryGetLocalCatalogAsync(providerKey, cancellationToken).ConfigureAwait(false) != null)
                {
                    continue;
                }
            }

            await GetProviderCatalogAsync(
                config, provider.Index, provider.Provider, forceRefresh: true, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Gets the server base URL used to build channel-logo proxy links. Channel images are
    /// fetched server-side, so the loopback/LAN URL is sufficient and is stable across requests
    /// (keeping the cached M3U/EPG coherent). Returns an empty string if it cannot be resolved.
    /// </summary>
    private string GetServerBaseUrl()
    {
        try
        {
            return _appHost.GetApiUrlForLocalAccess(System.Net.IPAddress.Loopback, false) ?? string.Empty;
        }
        catch (System.Exception ex)
        {
            _logger.LogDebug(ex, "Could not resolve server base URL for channel logo proxy");
            return string.Empty;
        }
    }

    private string GetChannelSnapshotPath() =>
        Path.Combine(_appPaths.DataPath, "xtream-library", "live-tv-channels.json");

    private async Task<LiveChannelSnapshot?> LoadChannelSnapshotAsync(CancellationToken cancellationToken)
    {
        var path = GetChannelSnapshotPath();
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            return JsonConvert.DeserializeObject<LiveChannelSnapshot>(json);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read Live TV channel snapshot at {Path} - treating as missing", path);
            return null;
        }
    }

    private async Task<bool> SaveChannelSnapshotAsync(
        LiveChannelSnapshot snapshot,
        SnapshotIdentity identity,
        long generation,
        CancellationToken cancellationToken)
    {
        var path = GetChannelSnapshotPath();
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var json = JsonConvert.SerializeObject(snapshot, Newtonsoft.Json.Formatting.Indented);
        var tempPath = path + ".tmp";
        await File.WriteAllTextAsync(tempPath, json, cancellationToken).ConfigureAwait(false);
        _logger.LogDebug("Prepared Live TV channel snapshot for publication");
        cancellationToken.ThrowIfCancellationRequested();
        var published = Plugin.WithExternalXmltvConfigurationLock(() =>
        {
            lock (_catalogPublicationLock)
            {
                if (IsCurrentSnapshotIdentity(identity, generation))
                {
                    File.Move(tempPath, path, overwrite: true);
                    return true;
                }
            }

            return false;
        });

        if (published)
        {
            return true;
        }

        File.Delete(tempPath);
        _logger.LogInformation("Skipping stale Live TV snapshot publication");
        return false;
    }

    /// <summary>
    /// Builds a map of Live TV category id to category name for channel grouping
    /// (M3U <c>group-title</c> / native tuner <c>ChannelGroup</c>). Best-effort: any
    /// failure returns an empty map so channel output is never blocked.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="projectionConfig">An already captured projection configuration, when available.</param>
    /// <returns>A dictionary mapping category id to category name (empty on failure).</returns>
    internal async Task<Dictionary<int, string>> GetCategoryNameMapAsync(
        CancellationToken cancellationToken,
        PluginConfiguration? projectionConfig = null)
    {
        var config = projectionConfig ?? CloneProjectionConfiguration(Plugin.Instance.Configuration);
        var liveTvProviders = ResolveLiveTvProviders(config).ToList();
        if (liveTvProviders.Count != 1)
        {
            return new Dictionary<int, string>();
        }

        try
        {
            var provider = liveTvProviders[0];
            var providerKey = BuildLiveChannelCatalogStorageKey(provider.Provider);
            if (await TryGetLocalCatalogAsync(providerKey, cancellationToken).ConfigureAwait(false) == null)
            {
                var projection = await TryGetCompatibleProjectionAsync(config, cancellationToken).ConfigureAwait(false);
                if (projection != null)
                {
                    _logger.LogWarning("Using stored Live TV category projection because no compatible raw catalog is available");
                    return projection.Categories;
                }
            }

            var catalog = await GetProviderCatalogAsync(config, provider.Index, provider.Provider, forceRefresh: false, cancellationToken)
                .ConfigureAwait(false);
            var map = new Dictionary<int, string>(catalog.Categories.Count);
            foreach (var (categoryId, category) in catalog.Categories)
            {
                map[categoryId] = category.CategoryName;
            }

            return map;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to load Live TV categories for channel grouping; channels will be ungrouped");
            return new Dictionary<int, string>();
        }
    }

    /// <summary>
    /// Gets catch-up capable channels from the shared Live TV projection.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Channels the provider keeps an archive for.</returns>
    internal async Task<IReadOnlyList<LiveStreamInfo>> GetCatchupCapableChannelsAsync(CancellationToken cancellationToken)
    {
        var channels = await GetFilteredChannelsAsync(cancellationToken).ConfigureAwait(false);
        return CatchupPlanner.CatchupChannels(channels);
    }

    internal async Task<List<LiveStreamInfo>> GetFilteredChannelsAsync(CancellationToken cancellationToken)
        => (await GetFilteredChannelsWithGenerationAsync(cancellationToken).ConfigureAwait(false)).Channels;

    internal async Task<(List<LiveStreamInfo> Channels, long Generation)> GetFilteredChannelsWithGenerationAsync(
        CancellationToken cancellationToken,
        PluginConfiguration? projectionConfig = null,
        int? providerIndex = null)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var generation = CatalogGeneration;
            var captured = projectionConfig ?? CloneProjectionConfiguration(Plugin.Instance.Configuration);
            var scope = LiveChannelScopeSignature.CreateTunerCacheSignature(captured);
            var channels = await ProjectChannelsAsync(captured, cancellationToken, providerIndex: providerIndex).ConfigureAwait(false);
            if (generation == CatalogGeneration
                && string.Equals(scope, LiveChannelScopeSignature.CreateTunerCacheSignature(Plugin.Instance.Configuration), StringComparison.Ordinal))
            {
                return (channels, generation);
            }

            if (projectionConfig != null
                && !string.Equals(scope, LiveChannelScopeSignature.CreateTunerCacheSignature(Plugin.Instance.Configuration), StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Live TV configuration changed during channel projection.");
            }
        }
    }

    private async Task<List<LiveStreamInfo>> ProjectChannelsAsync(
        PluginConfiguration config,
        CancellationToken cancellationToken,
        bool skipUnavailableCatalogs = false,
        int? providerIndex = null)
    {
        var liveTvProviders = ResolveLiveTvProviders(config)
            .Where(provider => !providerIndex.HasValue || provider.Index == providerIndex.Value)
            .ToList();
        var ruleConfiguration = config.EnableLiveChannelRules
            ? LiveChannelRuleConfigurationMapper.Map(config)
            : null;
        var allChannels = new List<LiveStreamInfo>();

        LiveChannelSnapshot? projection = null;
        var projectionLoaded = false;
        foreach (var provider in liveTvProviders)
        {
            var providerKey = BuildLiveChannelCatalogStorageKey(provider.Provider);
            var catalog = await TryGetLocalCatalogAsync(providerKey, cancellationToken).ConfigureAwait(false);
            if (catalog == null)
            {
                if (!projectionLoaded)
                {
                    projection = await TryGetCompatibleProjectionAsync(config, cancellationToken).ConfigureAwait(false);
                    projectionLoaded = true;
                }

                if (projection != null)
                {
                    _logger.LogWarning("Using stored Live TV channel projection for provider {ProviderIndex} because no compatible raw catalog is available", provider.Index);
                    var storedChannels = ApplyRenderTimeFilters(projection.ToChannels()!, config)
                        .Where(channel => channel.ProviderIndex == provider.Index)
                        .ToList();
                    await StampDispatcharrUuidsAsync(provider.Provider, storedChannels, cancellationToken).ConfigureAwait(false);
                    allChannels.AddRange(storedChannels);
                    continue;
                }

                if (skipUnavailableCatalogs)
                {
                    _logger.LogWarning("Skipping EPG refresh for provider {ProviderIndex}: no compatible local channel data", provider.Index);
                    continue;
                }
            }

            catalog ??= await GetProviderCatalogAsync(
                config,
                provider.Index,
                provider.Provider,
                forceRefresh: false,
                cancellationToken).ConfigureAwait(false);
            var providerChannels = catalog.Channels.Values
                .Select(channel => channel.ToLiveStreamInfo())
                .ToList();
            providerChannels = LiveChannelScopeFilter.Apply(providerChannels, config);
            if (ruleConfiguration is not null)
            {
                providerChannels = providerChannels
                    .Where(channel => LiveChannelRulePolicy.Evaluate(
                        LiveChannelClassifier.Classify(catalog.Channels[channel.StreamId], catalog.Categories),
                        ruleConfiguration).Decision == LiveChannelRuleDecision.Keep)
                    .ToList();
            }

            ApplyChannelOverridesAndProviderIndex(providerChannels, provider.Index, config);
            await StampDispatcharrUuidsAsync(provider.Provider, providerChannels, cancellationToken).ConfigureAwait(false);
            allChannels.AddRange(providerChannels);
        }

        _logger.LogInformation("Projected {Count} Live TV channels from {ProviderCount} provider(s)", allChannels.Count, liveTvProviders.Count);
        return allChannels;
    }

    private async Task<LiveChannelCatalogSnapshot> GetProviderCatalogAsync(
        PluginConfiguration config,
        int providerIndex,
        ProviderConfig provider,
        bool forceRefresh,
        CancellationToken cancellationToken,
        bool onlyIfDue = false)
    {
        var providerKey = BuildLiveChannelCatalogStorageKey(provider);
        cancellationToken.ThrowIfCancellationRequested();
        if (!forceRefresh)
        {
            var stored = await TryGetLocalCatalogAsync(providerKey, cancellationToken).ConfigureAwait(false);
            if (stored != null)
            {
                return stored;
            }
        }

        CatalogFlight flight;
        lock (_catalogFlightsLock)
        {
            if (_catalogFlights.TryGetValue(providerKey, out var existing))
            {
                flight = existing;
                _logger.LogDebug("Coalesced Live TV catalog request for provider {ProviderKey}", providerKey);
            }
            else
            {
                var operationCancellation = new CancellationTokenSource();
                flight = new CatalogFlight(
                    operationCancellation,
                    FetchProviderCatalogAsync(config, providerIndex, provider, providerKey, forceRefresh, onlyIfDue, operationCancellation.Token));
                _catalogFlights.Add(providerKey, flight);
            }

            flight.Waiters++;
        }

        CatalogResult result;
        try
        {
            result = await flight.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            var lastWaiter = false;
            lock (_catalogFlightsLock)
            {
                flight.Waiters--;
                if (flight.Waiters == 0)
                {
                    if (_catalogFlights.TryGetValue(providerKey, out var current) && ReferenceEquals(current, flight))
                    {
                        _catalogFlights.Remove(providerKey);
                    }

                    lastWaiter = true;
                }
            }

            if (lastWaiter)
            {
                if (!flight.Task.IsCompleted)
                {
                    await flight.Cancellation.CancelAsync().ConfigureAwait(false);
                    _ = flight.Task.ContinueWith(
                        task =>
                        {
                            _ = task.Exception;
                            flight.Cancellation.Dispose();
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
                else
                {
                    flight.Cancellation.Dispose();
                }
            }
        }

        var now = CatalogUtcNow();
        if (forceRefresh && !result.Refreshed
            && !(onlyIfDue && result.Snapshot.CreatedAt <= now && result.Snapshot.CreatedAt > now.Subtract(TimeSpan.FromHours(24))))
        {
            lock (_catalogFlightsLock)
            {
                if (_catalogFlights.TryGetValue(providerKey, out var current) && ReferenceEquals(current, flight))
                {
                    _catalogFlights.Remove(providerKey);
                }
            }

            return await GetProviderCatalogAsync(config, providerIndex, provider, forceRefresh: true, cancellationToken, onlyIfDue).ConfigureAwait(false);
        }

        return result.Snapshot;
    }

    private async Task<CatalogResult> FetchProviderCatalogAsync(
        PluginConfiguration config,
        int providerIndex,
        ProviderConfig provider,
        string providerKey,
        bool forceRefresh,
        bool onlyIfDue,
        CancellationToken cancellationToken)
    {
        var refreshLock = _catalogRefreshLocks.GetOrAdd(providerKey, static _ => new SemaphoreSlim(1, 1));
        await refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_catalogCache.TryGetValue(providerKey, out var cached)
                && !forceRefresh)
            {
                _logger.LogDebug("Using cached Live TV catalog for provider {ProviderKey}", providerKey);
                return new CatalogResult(cached, Refreshed: false);
            }

            var stored = await _liveChannelCatalogStore.LoadAsync(providerKey, cancellationToken).ConfigureAwait(false);
            var current = cached ?? stored;
            var now = CatalogUtcNow();
            if (onlyIfDue && current != null && current.CreatedAt <= now
                && current.CreatedAt > now.Subtract(TimeSpan.FromHours(24)))
            {
                _catalogCache[providerKey] = current;
                return new CatalogResult(current, Refreshed: false);
            }

            if (!forceRefresh && stored != null)
            {
                _logger.LogDebug("Using persistent Live TV catalog for provider {ProviderKey}", providerKey);
                _catalogCache[providerKey] = stored;
                return new CatalogResult(stored, Refreshed: false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (_catalogForbiddenUntil.TryGetValue(providerKey, out var forbiddenUntil) && DateTime.UtcNow < forbiddenUntil)
            {
                _logger.LogWarning("Live TV catalog refresh is paused after provider HTTP 403 until {RetryAt}", forbiddenUntil);
                throw new HttpRequestException("Live TV catalog refresh is temporarily paused after HTTP 403.", null, HttpStatusCode.Forbidden);
            }

            var connectionInfo = Plugin.Instance.GetCreds(providerIndex);
            if (!string.Equals(connectionInfo.BaseUrl, provider.BaseUrl.Trim(), StringComparison.Ordinal)
                || !string.Equals(connectionInfo.UserName, provider.Username.Trim(), StringComparison.Ordinal)
                || !string.Equals(connectionInfo.Password, provider.Password.Trim(), StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Provider order changed during Live TV catalog refresh.");
            }

            List<Category> categories;
            List<LiveStreamInfo> channels;
            try
            {
                _logger.LogInformation("Refreshing provider Live TV catalog");
                categories = await _client.GetLiveCategoryAsync(connectionInfo, cancellationToken).ConfigureAwait(false);
                channels = await _client.GetAllLiveStreamsAsync(connectionInfo, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
            {
                var retryAt = DateTime.UtcNow.AddMinutes(Math.Clamp(config.M3UCacheMinutes, 1, 60));
                _catalogForbiddenUntil[providerKey] = retryAt;
                _logger.LogWarning("Provider denied Live TV catalog refresh; further attempts are paused until {RetryAt}", retryAt);
                throw;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var currentConnection = Plugin.Instance.GetCreds(providerIndex);
            if (!string.Equals(providerKey, BuildLiveChannelCatalogStorageKey(provider), StringComparison.Ordinal)
                || !string.Equals(connectionInfo.BaseUrl, currentConnection.BaseUrl, StringComparison.Ordinal)
                || !string.Equals(connectionInfo.UserName, currentConnection.UserName, StringComparison.Ordinal)
                || !string.Equals(connectionInfo.Password, currentConnection.Password, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Provider credentials or order changed during Live TV catalog refresh.");
            }

            var previous = cached ?? stored;
            if (channels.Count == 0 || categories.Count == 0)
            {
                var legacy = previous == null
                    ? await _liveChannelCatalogStore.LoadAsync(BuildLiveChannelCatalogProviderKey(provider), cancellationToken).ConfigureAwait(false)
                    : null;
                var projection = previous == null && legacy == null
                    ? await TryGetCompatibleProjectionAsync(config, cancellationToken).ConfigureAwait(false)
                    : null;
                if (previous != null || legacy != null || projection != null)
                {
                    _logger.LogWarning("Provider returned an ambiguous empty Live TV listing; preserving existing Live TV data");
                    throw new InvalidDataException("Provider returned an ambiguous empty Live TV listing.");
                }
            }

            var snapshot = LiveChannelCatalogSnapshot.FromListings(
                providerKey,
                categories,
                channels,
                connectionInfo.UserName,
                connectionInfo.Password);
            await _liveChannelCatalogStore.SaveAsync(snapshot, cancellationToken).ConfigureAwait(false);
            lock (_catalogPublicationLock)
            {
                _catalogCache[providerKey] = snapshot;
                _catalogGeneration++;
            }

            _logger.LogInformation(
                "Refreshed raw Live TV catalog for provider {ProviderKey}: {CategoryCount} categories and {ChannelCount} channels",
                providerKey,
                snapshot.Categories.Count,
                snapshot.Channels.Count);
            return new CatalogResult(snapshot, Refreshed: true);
        }
        finally
        {
            refreshLock.Release();
        }
    }

    private async Task<LiveChannelCatalogSnapshot?> TryGetLocalCatalogAsync(string providerKey, CancellationToken cancellationToken)
    {
        if (_catalogCache.TryGetValue(providerKey, out var cached))
        {
            _logger.LogDebug("Using cached Live TV catalog for provider {ProviderKey}", providerKey);
            return cached;
        }

        var stored = await _liveChannelCatalogStore.LoadAsync(providerKey, cancellationToken).ConfigureAwait(false);
        if (stored != null)
        {
            stored = _catalogCache.GetOrAdd(providerKey, stored);
            _logger.LogDebug("Using persistent Live TV catalog for provider {ProviderKey}", providerKey);
        }

        return stored;
    }

    private async Task<LiveChannelSnapshot?> TryGetCompatibleProjectionAsync(PluginConfiguration config, CancellationToken cancellationToken)
    {
        var snapshot = await LoadChannelSnapshotAsync(cancellationToken).ConfigureAwait(false);
        if (snapshot == null
            || !snapshot.MatchesScope(LiveChannelScopeSignature.CreateSnapshotSignature(config))
            || !snapshot.MatchesProviders(BuildProviderFingerprints(config))
            || snapshot.Version < LiveChannelSnapshot.RenderableVersion)
        {
            return null;
        }

        return snapshot;
    }

    private static void ApplyChannelOverridesAndProviderIndex(
        List<LiveStreamInfo> channels,
        int providerIndex,
        PluginConfiguration config)
    {
        var overrides = ChannelOverrideParser.Parse(config.ChannelOverrides);
        foreach (var channel in channels)
        {
            if (overrides.TryGetValue(channel.StreamId, out var channelOverride))
            {
                ChannelOverrideParser.ApplyOverride(channel, channelOverride);
            }

            channel.ProviderIndex = providerIndex;
        }
    }

    /// <summary>
    /// Asks Dispatcharr which of its channels these are, and records the uuid on each one it can
    /// answer for (GitHub #113).
    /// <para>
    /// One call per provider, not per channel. Anything unmatched keeps an empty uuid and falls
    /// back to the Xtream URL, which works but carries the provider password, so the count of
    /// those is reported when the playlist is rendered.
    /// </para>
    /// </summary>
    /// <param name="provider">The provider whose channels these are.</param>
    /// <param name="channels">Channels to stamp, modified in place.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task representing the operation.</returns>
    internal async Task StampDispatcharrUuidsAsync(
        ProviderConfig provider,
        List<LiveStreamInfo> channels,
        CancellationToken cancellationToken)
    {
        // Same guard the sync path uses: the flag alone is not enough, a blank API user means
        // Dispatcharr was never actually set up and every call would just fail. The channel
        // objects can come from a cache filled while it was on, so clear what they carry: a uuid
        // left behind kept proxy URLs after the mode was switched off (BUG-038).
        if (!UsesDispatcharrUrls(provider) || channels.Count == 0)
        {
            foreach (var channel in channels)
            {
                channel.DispatcharrUuid = string.Empty;
            }

            return;
        }

        var listing = await GetDispatcharrListingAsync(provider, cancellationToken).ConfigureAwait(false);
        if (listing == null)
        {
            _logger.LogInformation("Dispatcharr channel listing unavailable; retaining existing channel mappings");
            return;
        }

        var map = DispatcharrChannelMap.Build(listing);
        if (listing.Count > 0 && map.Count == 0)
        {
            _logger.LogWarning("Dispatcharr returned no usable channel UUIDs; retaining existing channel mappings");
            return;
        }

        // Only this answer's uuids count: a channel Dispatcharr no longer lists loses its old one.
        int matched = 0;
        foreach (var channel in channels)
        {
            if (map.TryGetValue(channel.StreamId, out var uuid))
            {
                channel.DispatcharrUuid = uuid;
                matched++;
            }
            else
            {
                channel.DispatcharrUuid = string.Empty;
            }
        }

        _logger.LogInformation(
            "Dispatcharr matched {Matched} of {Total} Live TV channels; the rest keep the credentialed URL",
            matched,
            channels.Count);

        StampDispatcharrStats(listing, channels);
    }

    private async Task<IReadOnlyList<DispatcharrChannel>?> GetDispatcharrListingAsync(
        ProviderConfig provider,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = new DispatcharrFlightKey(
            provider.ProviderId,
            BuildLiveChannelCatalogStorageKey(provider),
            provider.EffectiveDispatcharrBaseUrl,
            provider.DispatcharrApiUser,
            provider.DispatcharrApiPass,
            provider.RequestDelayMs,
            Plugin.Instance.ConfigurationGeneration);
        DispatcharrFlight flight;
        lock (_dispatcharrFlightsLock)
        {
            if (!_dispatcharrFlights.TryGetValue(key, out flight!))
            {
                var operationCancellation = new CancellationTokenSource();
                flight = new DispatcharrFlight(operationCancellation, FetchDispatcharrListingAsync(key, operationCancellation.Token));
                _dispatcharrFlights.Add(key, flight);
            }

            flight.Waiters++;
        }

        try
        {
            return await flight.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            var lastWaiter = false;
            lock (_dispatcharrFlightsLock)
            {
                if (--flight.Waiters == 0)
                {
                    if (_dispatcharrFlights.TryGetValue(key, out var current) && ReferenceEquals(current, flight))
                    {
                        _dispatcharrFlights.Remove(key);
                    }

                    lastWaiter = true;
                }
            }

            if (lastWaiter)
            {
                if (!flight.Task.IsCompleted)
                {
                    await flight.Cancellation.CancelAsync().ConfigureAwait(false);
                    _ = flight.Task.ContinueWith(
                        task =>
                        {
                            _ = task.Exception;
                            flight.Cancellation.Dispose();
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
                else
                {
                    flight.Cancellation.Dispose();
                }
            }
        }
    }

    private async Task<IReadOnlyList<DispatcharrChannel>?> FetchDispatcharrListingAsync(
        DispatcharrFlightKey key,
        CancellationToken cancellationToken)
    {
        var dispatcharr = _dispatcharrClient.ForConnection(key.BaseUrl, key.Username, key.Password);
        dispatcharr.RequestDelayMs = key.RequestDelayMs;
        if (dispatcharr is DispatcharrClient client)
        {
            return await client.GetChannelListingResultAsync(key.BaseUrl, cancellationToken).ConfigureAwait(false);
        }

        var listing = await dispatcharr.GetChannelsAsync(key.BaseUrl, cancellationToken).ConfigureAwait(false);
        return listing is { Count: > 0 } ? listing : null;
    }

    /// <summary>
    /// Gives each channel that has none the stream stats Dispatcharr's proxy recorded, so the
    /// native tuner can describe the stream itself and Jellyfin skips its probe: a fixed 3 s wait
    /// plus the probe, and Dispatcharr tearing the channel down between probe and playback
    /// (homelab-ops #550).
    /// <para>
    /// The tuner only uses them with Stream Format TS; see CreateMediaSourceInfo.
    /// </para>
    /// </summary>
    /// <param name="listing">Dispatcharr's channel listing.</param>
    /// <param name="channels">Channels to stamp, modified in place.</param>
    internal void StampDispatcharrStats(IEnumerable<DispatcharrChannel>? listing, List<LiveStreamInfo> channels)
    {
        var stats = DispatcharrChannelMap.BuildStats(listing);
        int stamped = 0;
        foreach (var channel in channels)
        {
            if (channel.StreamStats?.VideoCodec == null && stats.TryGetValue(channel.StreamId, out var found))
            {
                channel.StreamStats = found;
                stamped++;
            }
        }

        _logger.LogInformation(
            "Dispatcharr had stream stats for {Stamped} of {Total} Live TV channels",
            stamped,
            channels.Count);
    }

    /// <summary>
    /// Picks the fetch strategy from selection mode + selected-category count.
    /// Internal for unit testing.
    /// </summary>
    /// <param name="mode">The configured <see cref="LiveChannelSelectionMode"/>.</param>
    /// <param name="selectedCategoryCount">Number of entries in <c>SelectedLiveCategoryIds</c>.</param>
    /// <returns>The strategy used by the legacy category-selection decision.</returns>
    internal static CategoryFetchStrategy ChooseCategoryFetchStrategy(LiveChannelSelectionMode mode, int selectedCategoryCount)
    {
        if (mode == LiveChannelSelectionMode.IncludeAll)
        {
            return CategoryFetchStrategy.AllFromProvider;
        }

        // ExcludeSelected fetches the whole catalogue and drops the excluded categories afterwards,
        // so that categories the provider adds later are picked up on their own. It must not fall
        // through to the count check below: that branch fetches *by* SelectedLiveCategoryIds, which
        // in this mode would return exactly the categories the user asked to be rid of.
        if (mode == LiveChannelSelectionMode.ExcludeSelected)
        {
            return CategoryFetchStrategy.AllFromProvider;
        }

        return selectedCategoryCount == 0
            ? CategoryFetchStrategy.None
            : CategoryFetchStrategy.BySelectedCategories;
    }

    /// <summary>
    /// Removes channels belonging to any of <paramref name="excludedCategoryIds"/>. Used only in
    /// <see cref="LiveChannelSelectionMode.ExcludeSelected"/> mode, where the whole catalogue is
    /// fetched and narrowed here instead of by asking the provider for specific categories.
    /// </summary>
    /// <param name="channels">Source list of channels.</param>
    /// <param name="excludedCategoryIds">Category IDs to exclude. Null or empty returns the list unchanged,
    /// because excluding nothing excludes nothing (GitHub #76 semantics).</param>
    /// <returns>Filtered list of channels.</returns>
    internal static List<LiveStreamInfo> FilterExcludedCategories(List<LiveStreamInfo> channels, int[]? excludedCategoryIds)
    {
        if (excludedCategoryIds == null || excludedCategoryIds.Length == 0)
        {
            return channels;
        }

        var excluded = new HashSet<int>(excludedCategoryIds);
        return channels.Where(c => !IsInExcludedCategory(c, excluded)).ToList();
    }

    /// <summary>
    /// True when any category the channel belongs to is excluded.
    /// <para>
    /// Membership is the union of the scalar primary category and the <c>category_ids</c> array,
    /// because Include mode fetches per category and so pulls in a channel reachable through *any*
    /// of its categories. Matching that union keeps Exclude the exact complement of Include on
    /// providers that put one channel in several categories. A channel the provider gives no
    /// category at all is kept: it is not in the exclusion list.
    /// </para>
    /// </summary>
    private static bool IsInExcludedCategory(LiveStreamInfo channel, HashSet<int> excluded)
    {
        if (channel.CategoryId.HasValue && excluded.Contains(channel.CategoryId.Value))
        {
            return true;
        }

        if (channel.CategoryIds != null)
        {
            foreach (var categoryId in channel.CategoryIds)
            {
                if (excluded.Contains(categoryId))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Removes channels whose stream IDs appear in <paramref name="excludedStreamIds"/>.
    /// Public for unit testing; safe to call with empty/null exclusion lists.
    /// </summary>
    /// <param name="channels">Source list of channels.</param>
    /// <param name="excludedStreamIds">Stream IDs to exclude. Null or empty returns the list unchanged.</param>
    /// <returns>Filtered list of channels.</returns>
    internal static List<LiveStreamInfo> FilterExcludedChannels(List<LiveStreamInfo> channels, int[]? excludedStreamIds)
    {
        if (excludedStreamIds == null || excludedStreamIds.Length == 0)
        {
            return channels;
        }

        var excluded = new HashSet<int>(excludedStreamIds);
        return channels.Where(c => !excluded.Contains(c.StreamId)).ToList();
    }

    internal static string GenerateM3U(List<LiveStreamInfo> channels, PluginConfiguration config, bool catchupOnly, string baseUrl, IReadOnlyDictionary<int, string> categoryNames)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#EXTM3U");

        var filteredChannels = SelectPlaylistChannels(channels, catchupOnly);

        int stride = ChannelNumbering.ComputeStride(filteredChannels);
        bool numberByCategory = config.LiveTvNumberByCategory;

        foreach (var channel in filteredChannels.OrderBy(c => ChannelNumbering.Resolve(c, stride, numberByCategory)))
        {
            var cleanName = ChannelNameCleaner.CleanChannelName(
                channel.Name,
                config.ChannelRemoveTerms,
                config.EnableChannelNameCleaning);

            var epgId = XtreamTunerHost.BuildChannelId(channel.ProviderIndex, channel.StreamId);

            var extinf = new StringBuilder();
            extinf.Append("#EXTINF:-1");
            extinf.Append(CultureInfo.InvariantCulture, $" tvg-id=\"{EscapeAttribute(epgId)}\"");
            extinf.Append(CultureInfo.InvariantCulture, $" tvg-name=\"{EscapeAttribute(cleanName)}\"");
            extinf.Append(CultureInfo.InvariantCulture, $" tvg-chno=\"{ChannelNumbering.Resolve(channel, stride, numberByCategory)}\"");

            var logoUrl = ChannelLogoResolver.ResolveDisplayUrl(channel.StreamIcon, channel.StreamId, baseUrl);
            if (!string.IsNullOrEmpty(logoUrl))
            {
                extinf.Append(CultureInfo.InvariantCulture, $" tvg-logo=\"{EscapeAttribute(logoUrl)}\"");
            }

            // Group channels by their Xtream category so Jellyfin can show category groups.
            if (channel.CategoryId is int catId
                && categoryNames.TryGetValue(catId, out var categoryName)
                && !string.IsNullOrEmpty(categoryName))
            {
                extinf.Append(CultureInfo.InvariantCulture, $" group-title=\"{EscapeAttribute(categoryName)}\"");
            }

            // GitHub #112. Kodi's PVR IPTV Simple Client and several other M3U players read this to
            // file a channel under Radio instead of TV. Emitted only for a stream_type the provider
            // is known to use for radio, never guessed: stream_type is also where providers put
            // their own bookkeeping, and a mislabelled television channel is harder to find than a
            // radio station sitting in the TV list.
            if (LiveStreamKind.IsRadio(channel.StreamType))
            {
                extinf.Append(" radio=\"true\"");
            }

            // Add catch-up attributes if enabled and channel supports it. All three go together:
            // catchup="default" without a source tells the client to build the URL itself from the
            // stream URL, which is the Dispatcharr proxy form and has no archive behind it, so
            // advertising catch-up we cannot supply a template for is worse than staying quiet.
            if (config.EnableCatchup && channel.TvArchive && channel.TvArchiveDuration > 0
                && ShouldEmitCatchupSource(config, channel))
            {
                var catchupDays = CatchupPlanner.DayCount(config.CatchupDays, channel.TvArchiveDuration);
                extinf.Append(" catchup=\"default\"");
                extinf.Append(CultureInfo.InvariantCulture, $" catchup-days=\"{catchupDays}\"");

                // Build catch-up source URL
                var catchupSource = BuildCatchupUrl(config, channel);
                extinf.Append(CultureInfo.InvariantCulture, $" catchup-source=\"{EscapeAttribute(catchupSource)}\"");
            }

            extinf.Append(CultureInfo.InvariantCulture, $",{SingleLine(cleanName)}");

            sb.AppendLine(extinf.ToString());

            // Stream URL
            var streamUrl = BuildStreamUrl(config, channel);
            sb.AppendLine(streamUrl);
        }

        return sb.ToString();
    }

    /// <summary>
    /// Says how much of the playlist still carries the provider password (GitHub #113).
    /// <para>
    /// Logged rather than left silent because the whole point of routing through Dispatcharr is
    /// that these URLs stop being credentials, and a configuration where that quietly does not
    /// happen looks identical from the outside to one where it does.
    /// </para>
    /// </summary>
    /// <param name="channels">The channels behind the playlist, before the catch-up filter.</param>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="catchupOnly">Whether this is the catch-up playlist.</param>
    private void ReportCredentialExposure(List<LiveStreamInfo> channels, PluginConfiguration config, bool catchupOnly)
    {
        // Counted against what was actually written, not the channel list it came from, because
        // Catchup.m3u renders a subset and a figure covering the rest would not describe any file.
        var rendered = SelectPlaylistChannels(channels, catchupOnly);
        if (rendered.Count == 0)
        {
            return;
        }

        int exposed = CountCredentialBearingChannels(rendered);
        int viaCatchup = CountCredentialedCatchupChannels(config, rendered);

        if (exposed == 0 && viaCatchup == 0)
        {
            _logger.LogInformation(
                "Live TV playlist built entirely from Dispatcharr proxy URLs; it carries no provider credentials");
            return;
        }

        if (exposed > 0)
        {
            _logger.LogInformation(
                "Live TV playlist: {Exposed} of {Total} channels have no Dispatcharr match, so those lines carry the provider username and password. This playlist is served without a Jellyfin login.",
                exposed,
                rendered.Count);
        }

        // Reported apart from the figure above because it is a different cause with a different
        // remedy: these lines had their credentials removed and were given them back by a setting.
        if (viaCatchup > 0)
        {
            _logger.LogInformation(
                "Live TV playlist: {Exposed} of {Total} channels carry the provider username and password in their catch-up template, because {Setting} is on. Dispatcharr has no credential-free catch-up URL to use instead (GitHub #115); turning the setting off drops the attribute from those lines.",
                viaCatchup,
                rendered.Count,
                nameof(PluginConfiguration.EmitCredentialedCatchupSource));
        }
    }

    /// <summary>
    /// The channels a playlist actually renders, which is all of them except on Catchup.m3u.
    /// </summary>
    /// <param name="channels">The channels to render from.</param>
    /// <param name="catchupOnly">Whether this is the catch-up playlist.</param>
    /// <returns>The channels that will appear in the file.</returns>
    internal static List<LiveStreamInfo> SelectPlaylistChannels(List<LiveStreamInfo> channels, bool catchupOnly)
        => catchupOnly
            ? channels.Where(c => c.TvArchive && c.TvArchiveDuration > 0).ToList()
            : channels;

    /// <summary>
    /// Counts the channels whose stream URL still has credentials in it, meaning the ones
    /// Dispatcharr could not be matched to (GitHub #113).
    /// </summary>
    /// <param name="channels">The channels that were rendered.</param>
    /// <returns>How many carry credentials.</returns>
    internal static int CountCredentialBearingChannels(IEnumerable<LiveStreamInfo>? channels)
        => channels?.Count(c => string.IsNullOrEmpty(c.DispatcharrUuid)) ?? 0;

    /// <summary>
    /// Whether this channel's catch-up template may go into the playlist (GitHub #115).
    /// </summary>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="channel">The channel being rendered.</param>
    /// <returns><c>true</c> to write the attribute.</returns>
    internal static bool ShouldEmitCatchupSource(PluginConfiguration config, LiveStreamInfo channel)
    {
        // The user asked for it knowing what it costs, so nothing here overrides that.
        if (config.EmitCredentialedCatchupSource)
        {
            return true;
        }

        // A channel Dispatcharr could not be matched to kept its Xtream stream URL in #113, so
        // that line already carries the password. Dropping its catch-up as well would take a
        // working feature away and remove nothing, and with Dispatcharr off it is every channel,
        // which is how this stays a no-op for everyone not using it.
        return string.IsNullOrEmpty(channel.DispatcharrUuid);
    }

    /// <summary>
    /// Counts the lines the setting put credentials back into: channels Dispatcharr matched, whose
    /// stream URL is therefore credential free, and whose catch-up template is not (GitHub #115).
    /// </summary>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="channels">The channels that were rendered.</param>
    /// <returns>How many carry credentials only because of the opt-in.</returns>
    internal static int CountCredentialedCatchupChannels(PluginConfiguration config, IEnumerable<LiveStreamInfo>? channels)
    {
        if (channels == null || !config.EnableCatchup || !config.EmitCredentialedCatchupSource)
        {
            return 0;
        }

        return channels.Count(c =>
            c.TvArchive && c.TvArchiveDuration > 0 && !string.IsNullOrEmpty(c.DispatcharrUuid));
    }

    internal static string BuildStreamUrl(PluginConfiguration config, LiveStreamInfo channel)
    {
        // GitHub #113. These playlists are served without a Jellyfin login, by design, so every
        // credential in one is handed to whoever fetches it. When Dispatcharr has told us its own
        // uuid for this channel there is a URL that needs no credentials at all, and it is
        // strictly better than restricting who may read the ones that do.
        //
        // Deliberately EffectiveDispatcharrBaseUrl and not the Xtream base: they are the same host
        // in most setups and different ones in exactly the setup DispatcharrBaseUrl exists for
        // (GitHub #83).
        if (!string.IsNullOrEmpty(channel.DispatcharrUuid))
        {
            var dispatcharrBase = ResolveDispatcharrBaseUrl(config, channel.ProviderIndex);
            if (!string.IsNullOrEmpty(dispatcharrBase))
            {
                return DispatcharrChannelMap.BuildProxyStreamUrl(dispatcharrBase, channel.DispatcharrUuid);
            }
        }

        var (baseUrl, username, password) = ResolveLiveTvProvider(config, channel.ProviderIndex);
        var extension = string.Equals(config.LiveTvOutputFormat, "ts", StringComparison.OrdinalIgnoreCase) ? "ts" : "m3u8";
        return string.Create(CultureInfo.InvariantCulture, $"{baseUrl}/live/{username}/{password}/{channel.StreamId}.{extension}");
    }

    /// <summary>
    /// Dispatcharr's base URL for one provider, which is not always the Xtream one (GitHub #83).
    /// </summary>
    /// <param name="config">Plugin configuration.</param>
    /// <param name="providerIndex">Index into the configured providers.</param>
    /// <returns>The base URL, or empty when this provider has no Dispatcharr.</returns>
    internal static string ResolveDispatcharrBaseUrl(PluginConfiguration config, int providerIndex = 0)
    {
        var p = config.Providers.ElementAtOrDefault(providerIndex) ?? config.Providers.FirstOrDefault();

        // Empty with Dispatcharr Mode off, so a uuid still cached somewhere falls back to the
        // Xtream URL instead of {xtream}/proxy/ts/stream/{uuid} (BUG-038).
        return UsesDispatcharrUrls(p) ? p!.EffectiveDispatcharrBaseUrl : string.Empty;
    }

    private static string BuildCatchupUrl(PluginConfiguration config, LiveStreamInfo channel)
    {
        // The template external IPTV clients fill in themselves. {duration} is whole minutes, not
        // seconds as the comment here used to say. Shares one definition with the URL the plugin
        // plays itself, so the two cannot drift apart against the same provider (GitHub #108).
        var (baseUrl, username, password) = ResolveLiveTvProvider(config, channel.ProviderIndex);
        return CatchupUrlBuilder.BuildTemplate(baseUrl, username, password, channel.StreamId);
    }

    // Resolves credentials for the Live TV provider. Reads Providers[0] when populated
    // (the multi-provider data model since v1.32), falling back to the legacy single-provider
    // fields for any pre-migration config still in flight. See BUG-008 in BUGS.md.
    internal static (string BaseUrl, string Username, string Password) ResolveLiveTvProvider(PluginConfiguration config, int providerIndex = 0)
    {
        var p = config.Providers.ElementAtOrDefault(providerIndex) ?? config.Providers.FirstOrDefault();
        if (p != null && !string.IsNullOrEmpty(p.BaseUrl))
        {
            return (p.BaseUrl, p.Username, p.Password);
        }

        return (config.BaseUrl, config.Username, config.Password);
    }

    internal static IEnumerable<(int Index, ProviderConfig Provider)> ResolveLiveTvProviders(PluginConfiguration config)
    {
        for (var i = 0; i < config.Providers.Count; i++)
        {
            var provider = config.Providers[i];
            if (provider.IsEnabled
                && !string.IsNullOrEmpty(provider.BaseUrl)
                && !string.IsNullOrEmpty(provider.Username))
            {
                yield return (i, provider);
            }
        }
    }

    private async Task<string> GenerateXmltvAsync(List<LiveStreamInfo> channels, PluginConfiguration config, long projectionGeneration, string baseUrl, (long Start, long End) window, bool forceProviderRefresh, CancellationToken cancellationToken, bool refreshFallbackDue = false)
    {
        var channelScope = LiveChannelScopeSignature.CreateTunerCacheSignature(config);
        if (!refreshFallbackDue)
        {
            _nextExternalLogoRefreshUtc = DateTimeOffset.MaxValue;
        }

        var sb = new StringBuilder();
        sb.AppendLine("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
        sb.AppendLine("<tv generator-info-name=\"Jellyfin Xtream Library\">");
        var channelContentInsertIndex = sb.Length;
        var externalChannelIcons = new Dictionary<string, string>(StringComparer.Ordinal);

        // Fetch EPG data if enabled
        if (config.EnableEpg)
        {
            // Build map: (provider, upstream epg_channel_id) -> our xtream_ id. Two providers can
            // reuse the same epg_channel_id for two different channels, so the provider has to be
            // part of the key: a plain EpgChannelId map would let the second provider's entry
            // silently overwrite the first, or hand one provider's programmes to the other's channel.
            var idMap = new Dictionary<(int ProviderIndex, string EpgChannelId), string>();
            foreach (var ch in channels)
            {
                if (!string.IsNullOrEmpty(ch.EpgChannelId))
                {
                    idMap[(ch.ProviderIndex, ch.EpgChannelId.ToUpperInvariant())] = XtreamTunerHost.BuildChannelId(ch.ProviderIndex, ch.StreamId);
                }
            }

            var history = new CatchupHistoryCollector(channels, config);
            var channelsWithProgrammes = new HashSet<string>(StringComparer.Ordinal);

            // Prefer upstream XMLTV (preserves category, rating, credits, icon, etc.).
            // Fall back to JSON-based fetch only if the upstream file is unavailable.
            // Fetched and parsed one provider at a time, so a <programme> can be matched against
            // idMap with the provider it actually came from, not just its bare channel id. The
            // fallback decision is tracked per provider too: one provider's XMLTV being broken or
            // empty must not be masked by another provider's programmes or recorded history padding out the total, or
            // that provider's channels would go without a guide instead of falling back.
            var passthroughCount = 0;
            var fallbackProviders = new HashSet<int>();

            // Providers whose recorded history has to be rebuilt by the fallback. Not the same set:
            // a provider whose XMLTV was read to the end but only held programmes outside the EPG
            // window still needs the fallback for its visible guide, while what it recorded is
            // complete and must be kept.
            var resetProviders = new HashSet<int>();
            if (idMap.Count > 0)
            {
                var fragments = await GetProviderXmltvFragmentsAsync(channels, config, forceProviderRefresh, cancellationToken).ConfigureAwait(false);
                if (!refreshFallbackDue && config.IncludeProgramImages && config.PreferPortraitProgramImages)
                {
                    await PortraitImages.ResolveAsync(fragments.Select(f => f.Xml), cancellationToken).ConfigureAwait(false);
                }

                var providersWithXml = new HashSet<int>();
                foreach (var (providerIndex, upstreamXml) in fragments)
                {
                    providersWithXml.Add(providerIndex);
                    var (written, recorded) = AppendUpstreamProgrammes(sb, upstreamXml, idMap, history, providerIndex, config, window, channelsWithProgrammes, cancellationToken);
                    passthroughCount += written;

                    // Nothing for the visible guide: fall back, or every channel of this provider
                    // goes without a guide. Only a read that also recorded nothing (an empty
                    // file, or a parse that failed) has history worth throwing away.
                    if (written == 0)
                    {
                        fallbackProviders.Add(providerIndex);
                        if (recorded == 0)
                        {
                            resetProviders.Add(providerIndex);
                        }
                    }
                }

                foreach (var providerIndex in channels.Select(c => c.ProviderIndex).Distinct())
                {
                    if (!providersWithXml.Contains(providerIndex))
                    {
                        fallbackProviders.Add(providerIndex);
                        resetProviders.Add(providerIndex);
                    }
                }

                if (fragments.Count > 0)
                {
                    _logger.LogInformation("Passed through {Count} programmes from upstream XMLTV", passthroughCount);
                }
            }
            else
            {
                fallbackProviders.UnionWith(channels.Select(c => c.ProviderIndex));
                resetProviders.UnionWith(fallbackProviders);
            }

            if (fallbackProviders.Count > 0)
            {
                _logger.LogInformation("Upstream XMLTV unavailable or empty for one or more providers; falling back to per-channel JSON EPG for those providers' channels");

                // A provider whose XMLTV parse failed half way may have left partial,
                // inconsistent history for its own channels: AppendUpstreamProgrammes records
                // progressively as it reads, and an XmlException does not undo what it already
                // recorded. Clear just that provider's entries before the JSON fallback rebuilds
                // them from a full, consistent fetch; other providers' recorded history is left
                // untouched, and so is a provider whose file was read in full.
                history.ResetProviders(resetProviders);
                var fallbackChannels = channels.Where(c => fallbackProviders.Contains(c.ProviderIndex)).ToList();
                var epgData = await FetchEpgDataAsync(fallbackChannels, history, config, window, forceProviderRefresh, refreshFallbackDue, cancellationToken).ConfigureAwait(false);

                foreach (var program in epgData.OrderBy(p => p.StartTimestamp))
                {
                    var startStr = FormatXmltvTime(program.StartTimestamp);
                    var stopStr = FormatXmltvTime(program.StopTimestamp);
                    var channelId = !string.IsNullOrEmpty(program.ChannelId) ? program.ChannelId : program.EpgId;

                    sb.Append(CultureInfo.InvariantCulture, $"  <programme start=\"{startStr}\" stop=\"{stopStr}\" channel=\"{EscapeXml(channelId)}\">\n");
                    sb.Append(CultureInfo.InvariantCulture, $"    <title>{EscapeXml(DecodeBase64(program.Title))}</title>\n");
                    var desc = DecodeBase64(program.Description);
                    if (!string.IsNullOrEmpty(desc))
                    {
                        sb.Append(CultureInfo.InvariantCulture, $"    <desc>{EscapeXml(desc)}</desc>\n");
                    }

                    sb.AppendLine("  </programme>");
                    channelsWithProgrammes.Add(channelId);
                }
            }

            if (!string.Equals(channelScope, LiveChannelScopeSignature.CreateTunerCacheSignature(Plugin.Instance.Configuration), StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Provider configuration or channel scope changed during EPG generation.");
            }

            if (refreshFallbackDue)
            {
                return string.Empty;
            }

            await RecordCatchupHistoryAsync(history, cancellationToken).ConfigureAwait(false);

            if (config.EnableExternalXmltvSources && config.ExternalXmltvSources.Count > 0 && channels.Count > 0)
            {
                var externalScope = LiveChannelScopeSignature.CreateEpgCacheSignature(config);
                var externalSources = await GetExternalXmltvSourcesAsync(channels, config, cancellationToken).ConfigureAwait(false);
                try
                {
                    PublishExternalXmltvState(config, externalScope, projectionGeneration, cancellationToken);
                    if (externalSources.Count > 0)
                    {
                        var mappingLookup = BuildExternalMappingChannelLookup(channels, config.Providers);
                        var iconCandidates = Plugin.WithExternalXmltvConfigurationLock(
                            () => GetExternalChannelIconFallbacks(mappingLookup, externalSources, cancellationToken));
                        ReconcileExternalChannelLogos(cancellationToken);
                        externalChannelIcons = await RefreshExternalChannelIconsAsync(iconCandidates, baseUrl, cancellationToken).ConfigureAwait(false);
                        AppendExternalXmltvProgrammes(
                            sb,
                            channels,
                            config,
                            window,
                            externalSources,
                            channelsWithProgrammes,
                            mappingLookup,
                            cancellationToken);
                    }
                }
                finally
                {
                    _externalXmltvAggregator.CleanupTemporaryDocuments(externalSources);
                }
            }
        }

        ReconcileExternalChannelLogos(cancellationToken);

        // External icons are resolved after guide collection, so insert channel definitions before the
        // programmes already collected.
        var channelDefinitions = new StringBuilder();
        int epgStride = ChannelNumbering.ComputeStride(channels);
        bool epgNumberByCategory = config.LiveTvNumberByCategory;
        foreach (var channel in channels.OrderBy(c => ChannelNumbering.Resolve(c, epgStride, epgNumberByCategory)))
        {
            var cleanName = ChannelNameCleaner.CleanChannelName(
                channel.Name,
                config.ChannelRemoveTerms,
                config.EnableChannelNameCleaning);
            var channelId = XtreamTunerHost.BuildChannelId(channel.ProviderIndex, channel.StreamId);

            channelDefinitions.Append(CultureInfo.InvariantCulture, $"  <channel id=\"{EscapeXml(channelId)}\">\n");
            channelDefinitions.Append(CultureInfo.InvariantCulture, $"    <display-name>{EscapeXml(cleanName)}</display-name>\n");
            channelDefinitions.Append(CultureInfo.InvariantCulture, $"    <display-name>{ChannelNumbering.Resolve(channel, epgStride, epgNumberByCategory)}</display-name>\n");
            var streamIcon = channel.StreamIcon;
            if (string.IsNullOrWhiteSpace(streamIcon) && externalChannelIcons.TryGetValue(channelId, out var externalIcon))
            {
                streamIcon = externalIcon;
            }

            var iconUrl = ChannelLogoResolver.ResolveDisplayUrl(streamIcon, channel.StreamId, baseUrl);
            if (!string.IsNullOrEmpty(iconUrl))
            {
                channelDefinitions.Append(CultureInfo.InvariantCulture, $"    <icon src=\"{EscapeXml(iconUrl)}\" />\n");
            }

            channelDefinitions.AppendLine("  </channel>");
        }

        sb.Insert(channelContentInsertIndex, channelDefinitions.ToString());
        sb.AppendLine("</tv>");
        return sb.ToString();
    }

    /// <summary>
    /// Fetches and aggregates external XMLTV sources into the EPG output.
    /// Only called if external sources are enabled and configured.
    /// </summary>
    private async Task<List<ExternalXmltvSourceDocument>> GetExternalXmltvSourcesAsync(
        List<LiveStreamInfo> channels,
        PluginConfiguration config,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _externalXmltvAggregator.ProcessExternalSourcesAsync(
                config.ExternalXmltvSources,
                channels,
                config.Providers,
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Source URLs may contain credentials, so do not include exception details here.
            _logger.LogError("Error processing external XMLTV sources");
            return new List<ExternalXmltvSourceDocument>();
        }
    }

    private void PublishExternalXmltvState(PluginConfiguration captured, string originalScope, long generation, CancellationToken cancellationToken)
    {
        Plugin.WithExternalXmltvConfigurationLock(() =>
        {
            lock (_catalogPublicationLock)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var current = Plugin.Instance.Configuration;
                if (generation != _catalogGeneration
                    || !string.Equals(originalScope, LiveChannelScopeSignature.CreateEpgCacheSignature(current), StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Live TV catalog or external XMLTV configuration changed during guide generation.");
                }

                for (var index = 0; index < captured.ExternalXmltvSources.Count; index++)
                {
                    var source = captured.ExternalXmltvSources[index];
                    var target = current.ExternalXmltvSources[index];
                    target.LastFetchUtc = source.LastFetchUtc;
                    target.LastParseUtc = source.LastParseUtc;
                    target.LastFetchError = source.LastFetchError;
                    target.LastParseError = source.LastParseError;
                    target.ChannelMappings = source.ChannelMappings;
                    target.AmbiguousMappings = source.AmbiguousMappings;
                    target.UnmappedChannelIds = source.UnmappedChannelIds;
                }
            }
        });
    }

    private void AppendExternalXmltvProgrammes(
        StringBuilder sb,
        List<LiveStreamInfo> channels,
        PluginConfiguration config,
        (long Start, long End) window,
        List<ExternalXmltvSourceDocument> externalSources,
        HashSet<string> channelsWithProgrammes,
        Dictionary<(string ProviderId, int StreamId), LiveStreamInfo> mappingLookup,
        CancellationToken cancellationToken)
    {
        int outputCharacters = 0;
        foreach (var document in externalSources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = document.Source;
            var mappings = new List<ExternalChannelMapping>();
            foreach (var mapping in source.ChannelMappings)
            {
                if (mappingLookup.TryGetValue((mapping.ProviderId, mapping.StreamId), out var channel)
                    && !channelsWithProgrammes.Contains(XtreamTunerHost.BuildChannelId(channel.ProviderIndex, channel.StreamId)))
                {
                    mappings.Add(mapping);
                }
            }

            if (mappings.Count == 0)
            {
                continue;
            }

            var filteredSource = new ExternalXmltvSource
            {
                SourceId = source.SourceId,
                ChannelMappings = mappings,
            };
            var sourceProgrammes = new StringBuilder();
            var appendedCharacters = _externalXmltvAggregator.AppendExternalProgrammesFromFile(
                sourceProgrammes,
                document.CacheEntry,
                filteredSource,
                channels,
                config.Providers,
                window,
                ExternalXmltvAggregator.MaxAggregatedProgrammeCharacters - outputCharacters,
                cancellationToken);

            var suppliedChannels = GetProgrammeChannelIds(sourceProgrammes.ToString());
            if (suppliedChannels.Count == 0)
            {
                continue;
            }

            sb.Append(sourceProgrammes);
            outputCharacters += appendedCharacters;
            channelsWithProgrammes.UnionWith(suppliedChannels);
        }
    }

    private static HashSet<string> GetProgrammeChannelIds(string xmlFragment)
    {
        var channelIds = new HashSet<string>(StringComparer.Ordinal);
        if (xmlFragment.Length == 0)
        {
            return channelIds;
        }

        var settings = new XmlReaderSettings
        {
            ConformanceLevel = ConformanceLevel.Fragment,
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreWhitespace = true,
        };
        using var stringReader = new StringReader(xmlFragment);
        using var reader = XmlReader.Create(stringReader, settings);
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "programme")
            {
                var channelId = reader.GetAttribute("channel");
                if (!string.IsNullOrEmpty(channelId))
                {
                    channelIds.Add(channelId);
                }
            }
        }

        return channelIds;
    }

    private void ReconcileExternalChannelLogos(CancellationToken cancellationToken)
    {
        Plugin.WithExternalXmltvConfigurationLock(() =>
        {
            var sources = Plugin.Instance.Configuration.ExternalXmltvSources;
            if (sources == null)
            {
                _logger.LogWarning("External logo cleanup deferred: incomplete source configuration");
                return;
            }

            var sourceIds = new HashSet<string>(StringComparer.Ordinal);
            var owners = new HashSet<ExternalLogoOwner>();
            foreach (var source in sources)
            {
                if (source == null || string.IsNullOrWhiteSpace(source.SourceId)
                    || !sourceIds.Add(source.SourceId) || source.ChannelMappings == null)
                {
                    _logger.LogWarning("External logo cleanup deferred: ambiguous source configuration");
                    return;
                }

                foreach (var mapping in source.ChannelMappings)
                {
                    if (mapping == null || string.IsNullOrWhiteSpace(mapping.ProviderId)
                        || string.IsNullOrWhiteSpace(mapping.ExternalChannelId) || mapping.StreamId <= 0)
                    {
                        _logger.LogWarning("External logo cleanup deferred: incomplete channel mapping");
                        return;
                    }

                    owners.Add(new ExternalLogoOwner(source.SourceId, mapping.ProviderId, mapping.StreamId, mapping.ExternalChannelId));
                }
            }

            _externalChannelLogoCache.Reconcile(owners, cancellationToken);
        });
    }

    private Dictionary<string, (string Url, TimeSpan Interval, ExternalLogoOwner Owner)> GetExternalChannelIconFallbacks(
        Dictionary<(string ProviderId, int StreamId), LiveStreamInfo> mappingLookup,
        List<ExternalXmltvSourceDocument> externalSources,
        CancellationToken cancellationToken)
    {
        var icons = new Dictionary<string, (string Url, TimeSpan Interval, ExternalLogoOwner Owner)>(StringComparer.Ordinal);
        foreach (var document in externalSources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = document.Source;
            var externalToTunerId = new Dictionary<string, (string TunerId, ExternalLogoOwner Owner)>(StringComparer.Ordinal);
            foreach (var mapping in source.ChannelMappings)
            {
                if (!mappingLookup.TryGetValue((mapping.ProviderId, mapping.StreamId), out var channel)
                    || !string.IsNullOrWhiteSpace(channel.StreamIcon))
                {
                    continue;
                }

                var tunerChannelId = XtreamTunerHost.BuildChannelId(channel.ProviderIndex, channel.StreamId);
                if (!icons.ContainsKey(tunerChannelId))
                {
                    externalToTunerId.TryAdd(mapping.ExternalChannelId, (
                        tunerChannelId,
                        new ExternalLogoOwner(source.SourceId, mapping.ProviderId, mapping.StreamId, mapping.ExternalChannelId)));
                }
            }

            if (externalToTunerId.Count == 0)
            {
                continue;
            }

            var refreshInterval = source.GetRefreshInterval(_logger);
            foreach (var xmltvChannel in document.Channels)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var externalIcon = xmltvChannel.IconUrl;
                if (!externalToTunerId.TryGetValue(xmltvChannel.ChannelId, out var target)
                    || !IsSafeExternalIconUrl(externalIcon))
                {
                    continue;
                }

                icons.TryAdd(target.TunerId, (externalIcon!, refreshInterval, target.Owner));
            }
        }

        return icons;
    }

    private async Task<Dictionary<string, string>> RefreshExternalChannelIconsAsync(
        Dictionary<string, (string Url, TimeSpan Interval, ExternalLogoOwner Owner)> candidates,
        string baseUrl,
        CancellationToken cancellationToken)
    {
        var icons = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var refreshTimes = new ConcurrentBag<DateTimeOffset>();
        var hostBreaker = new ArtworkHostBreaker();
        if (string.IsNullOrEmpty(baseUrl))
        {
            if (candidates.Count > 0)
            {
                _logger.LogWarning("Cannot serve external channel logos because the server base URL is unavailable");
            }

            return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        await Parallel.ForEachAsync(
            candidates,
            new ParallelOptions { CancellationToken = cancellationToken, MaxDegreeOfParallelism = 8 },
            async (candidate, token) =>
            {
                var logo = await _externalChannelLogoCache.RefreshAsync(candidate.Value.Url, candidate.Value.Interval, hostBreaker, candidate.Value.Owner, token).ConfigureAwait(false);
                refreshTimes.Add(_externalChannelLogoCache.NextRefreshUtc(candidate.Value.Url, candidate.Value.Interval));
                if (logo != null)
                {
                    icons[candidate.Key] = $"{baseUrl.TrimEnd('/')}/XtreamLibrary/ExternalChannelLogo/{logo.Id}";
                }
            }).ConfigureAwait(false);
        if (!refreshTimes.IsEmpty)
        {
            _nextExternalLogoRefreshUtc = refreshTimes.Min();
        }

        return new Dictionary<string, string>(icons, StringComparer.Ordinal);
    }

    /// <summary>Gets a previously downloaded external channel logo by its content identifier.</summary>
    /// <param name="id">The content identifier.</param>
    /// <returns>The cached logo, or null if it is unavailable.</returns>
    public ExternalChannelLogo? GetExternalChannelLogo(string id) => _externalChannelLogoCache.GetById(id);

    private static bool IsSafeExternalIconUrl(string? value)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            && !string.IsNullOrWhiteSpace(uri.Host)
            && string.IsNullOrEmpty(uri.UserInfo);
    }

    private Dictionary<(string ProviderId, int StreamId), LiveStreamInfo> BuildExternalMappingChannelLookup(
        List<LiveStreamInfo> channels,
        List<ProviderConfig> providerConfigs)
    {
        var providerGroups = providerConfigs
            .Select((provider, index) => (provider.ProviderId, Index: index))
            .Where(item => !string.IsNullOrWhiteSpace(item.ProviderId))
            .GroupBy(item => item.ProviderId, StringComparer.Ordinal)
            .ToList();
        var duplicateProviderIds = providerGroups
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);
        if (duplicateProviderIds.Count > 0)
        {
            _logger.LogWarning(
                "Excluded {DuplicateProviderCount} duplicate provider identities from external XMLTV mapping lookup",
                duplicateProviderIds.Count);
        }

        var providerIndexesById = providerGroups
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().Index, StringComparer.Ordinal);

        var lookup = new Dictionary<(string ProviderId, int StreamId), LiveStreamInfo>();
        int invalidProviderIndexes = 0;
        foreach (var channel in channels)
        {
            if ((uint)channel.ProviderIndex < (uint)providerConfigs.Count)
            {
                var providerId = providerConfigs[channel.ProviderIndex].ProviderId;
                if (providerIndexesById.TryGetValue(providerId, out var providerIndex)
                    && providerIndex == channel.ProviderIndex)
                {
                    lookup.TryAdd((providerId, channel.StreamId), channel);
                }
            }
            else
            {
                invalidProviderIndexes++;
            }
        }

        if (invalidProviderIndexes > 0)
        {
            _logger.LogWarning(
                "Excluded {InvalidChannelCount} channels with invalid provider indices from external XMLTV mapping lookup",
                invalidProviderIndexes);
        }

        return lookup;
    }

    /// <summary>
    /// Stores what this EPG build saw of the catch-up channels (GitHub #108).
    /// <para>
    /// Never fails the EPG: the recorded guide is an extra for catch-up browsing, and Jellyfin's
    /// own guide must not go missing because a file could not be written.
    /// </para>
    /// </summary>
    /// <param name="history">What the build collected.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task.</returns>
    private async Task RecordCatchupHistoryAsync(CatchupHistoryCollector history, CancellationToken cancellationToken)
    {
        if (!history.IsEnabled)
        {
            return;
        }

        try
        {
            await CatchupHistory.RecordAsync(history.ToPulls(), DateTimeOffset.UtcNow, sweepStaleFiles: false, cancellationToken).ConfigureAwait(false);
            await CleanupCatchupHistoryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record the catch-up guide history; the EPG itself is unaffected");
        }
    }

    /// <summary>
    /// Streams one provider's upstream XMLTV document and appends each &lt;programme&gt; whose
    /// (provider, channel) is in <paramref name="idMap"/>, rewriting its channel attribute to
    /// our xtream_ id. All other programme child elements (category, rating, credits, icon,
    /// etc.) are preserved verbatim.
    /// </summary>
    /// <returns>The programmes written to the visible EPG and the programmes recorded for
    /// catch-up history; both zero, with nothing appended, when the document could not be read
    /// to the end.</returns>
    private (int Written, int Recorded) AppendUpstreamProgrammes(
        StringBuilder sb,
        string upstreamXml,
        Dictionary<(int ProviderIndex, string EpgChannelId), string> idMap,
        CatchupHistoryCollector history,
        int providerIndex,
        PluginConfiguration config,
        (long Start, long End) window,
        HashSet<string> channelsWithProgrammes,
        CancellationToken cancellationToken)
    {
        var written = 0;
        var recordedCount = 0;
        var startLength = sb.Length;
        var kept = new ProgrammeOverlapFilter();
        var keptHistory = new ProgrammeOverlapFilter();
        var duplicates = 0;
        var invalidTimes = 0;
        var writtenChannelIds = new HashSet<string>(StringComparer.Ordinal);

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            IgnoreWhitespace = true,
            IgnoreComments = true,
        };

        try
        {
            using var stringReader = new StringReader(upstreamXml);
            using var reader = XmlReader.Create(stringReader, settings);

            reader.MoveToContent();
            while (!reader.EOF)
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (reader.NodeType != XmlNodeType.Element || reader.Name != "programme")
                {
                    reader.Read();
                    continue;
                }

                var upstreamCh = reader.GetAttribute("channel");
                if (string.IsNullOrEmpty(upstreamCh) || !idMap.TryGetValue((providerIndex, upstreamCh.ToUpperInvariant()), out var ourId))
                {
                    reader.Skip();
                    continue;
                }

                // Optional time-window filter to keep the EPG file proportional to EpgDaysToFetch.
                // A catch-up channel's programme outside the window is still read, for the
                // recorded guide, just not written: the past is exactly what that guide is for.
                var startAttr = reader.GetAttribute("start");
                var stopAttr = reader.GetAttribute("stop");
                bool hasStart = TryParseXmltvTime(startAttr, out var startUnix);
                bool hasStop = TryParseXmltvTime(stopAttr, out var stopUnix);
                if (!hasStart || !hasStop || stopUnix <= startUnix)
                {
                    invalidTimes++;
                    reader.Skip();
                    continue;
                }

                bool outsideWindow = !IsInEpgWindow(startUnix, stopUnix, window);
                bool isRecordable = history.Records(providerIndex, upstreamCh);
                if (outsideWindow && !isRecordable)
                {
                    reader.Skip();
                    continue;
                }

                XElement element;
                try
                {
                    element = (XElement)XNode.ReadFrom(reader);
                }
                catch (XmlException ex) when (reader.ReadState != ReadState.Error)
                {
                    _logger.LogDebug(ex, "Skipping malformed <programme> in upstream XMLTV");
                    continue;
                }

                // The recorded guide gets its own overlap filter: a doubled listing must not reach the
                // history twice, and a past copy read only for history must not hide the copy that
                // is still inside the window from Epg.xml.
                if (isRecordable && keptHistory.TryKeep(ourId, element.Element("title")?.Value, startUnix, stopUnix))
                {
                    history.Add(
                        providerIndex,
                        upstreamCh,
                        new CatchupHistoryEntry(
                            startUnix,
                            stopUnix,
                            element.Element("title")?.Value ?? string.Empty,
                            element.Element("desc")?.Value ?? string.Empty));
                    recordedCount++;
                }

                if (outsideWindow)
                {
                    continue;
                }

                if (!element.Elements("title").Any(title => !string.IsNullOrWhiteSpace(title.Value)))
                {
                    continue;
                }

                // A guide that merges two listings for one channel (Tivione's feed through
                // Dispatcharr carries NPO 1 twice, 15 minutes apart) would show every programme
                // twice, overlapping. Keep the first of two same-titled programmes that overlap.
                if (!kept.TryKeep(ourId, element.Element("title")?.Value, startUnix, stopUnix))
                {
                    duplicates++;
                    continue;
                }

                element.SetAttributeValue("channel", ourId);
                if (!config.IncludeProgramImages)
                {
                    // Jellyfin keeps a copy of a programme image per programme under
                    // metadata/livetv and removes it only when Refresh Guide finishes (GitHub #196).
                    // Jellyfin also reads still and backdrop images from the newer <image> element.
                    element.Elements("icon").Remove();
                    element.Elements("image").Remove();
                }
                else if (config.PreferPortraitProgramImages)
                {
                    UsePortraitIcons(element, PortraitImages);
                }

                sb.Append("  ").Append(element.ToString(SaveOptions.DisableFormatting)).Append('\n');
                written++;
                writtenChannelIds.Add(ourId);
            }
        }
        catch (XmlException ex)
        {
            // A reader that hit broken markup is in its error state for good: it does not move on
            // to the next element, so skipping one programme and carrying on would read the same
            // spot forever. The whole document goes to the fallback instead, and what was already
            // appended comes out again, or the fallback would list those programmes twice.
            _logger.LogWarning(ex, "Failed to parse upstream XMLTV; falling back to JSON EPG");
            sb.Length = startLength;
            return (0, 0);
        }

        if (invalidTimes > 0)
        {
            _logger.LogDebug("Skipped {Count} upstream programmes with invalid timestamps", invalidTimes);
        }

        if (duplicates > 0)
        {
            _logger.LogInformation(
                "Left out {Count} upstream programmes that repeat an overlapping programme with the same title on the same channel",
                duplicates);
        }

        channelsWithProgrammes.UnionWith(writtenChannelIds);
        return (written, recordedCount);
    }

    /// <summary>
    /// Points each &lt;icon&gt; of a programme at the portrait poster recorded for it, if any. A
    /// rewritten icon loses its width and height, which described the wide image.
    /// </summary>
    /// <param name="programme">The programme element.</param>
    /// <param name="resolver">The recorded answers.</param>
    internal static void UsePortraitIcons(XElement programme, PortraitProgramImageResolver resolver)
    {
        foreach (var icon in programme.Elements("icon"))
        {
            var src = icon.Attribute("src")?.Value;
            if (string.IsNullOrEmpty(src))
            {
                continue;
            }

            var portrait = resolver.Rewrite(src);
            if (!string.Equals(portrait, src, StringComparison.Ordinal))
            {
                icon.SetAttributeValue("src", portrait);
                icon.SetAttributeValue("width", null);
                icon.SetAttributeValue("height", null);
            }
        }
    }

    internal static bool TryParseXmltvTime(string? value, out long unixSeconds)
    {
        unixSeconds = 0;
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        var space = value.IndexOf(' ', StringComparison.Ordinal);
        var datePart = space >= 0 ? value.Substring(0, space) : value;
        if ((datePart.Length != 8 && datePart.Length != 12 && datePart.Length != 14)
            || datePart.Any(c => c < '0' || c > '9'))
        {
            return false;
        }

        string[] formats = { "yyyyMMddHHmmss", "yyyyMMddHHmm", "yyyyMMdd" };
        if (!DateTime.TryParseExact(datePart, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            return false;
        }

        var offset = TimeSpan.Zero;
        if (space >= 0)
        {
            var zone = value.AsSpan(space + 1);
            if ((zone.Length != 5 && zone.Length != 6)
                || (zone[0] != '+' && zone[0] != '-')
                || (zone.Length == 6 && zone[3] != ':'))
            {
                return false;
            }

            var minuteIndex = zone.Length == 6 ? 4 : 3;
            if (!char.IsAsciiDigit(zone[1]) || !char.IsAsciiDigit(zone[2])
                || !char.IsAsciiDigit(zone[minuteIndex]) || !char.IsAsciiDigit(zone[minuteIndex + 1]))
            {
                return false;
            }

            var hours = ((zone[1] - '0') * 10) + zone[2] - '0';
            var minutes = ((zone[minuteIndex] - '0') * 10) + zone[minuteIndex + 1] - '0';
            if (minutes > 59 || hours > 14 || (hours == 14 && minutes != 0))
            {
                return false;
            }

            offset = new TimeSpan(hours, minutes, 0);
            if (zone[0] == '-')
            {
                offset = -offset;
            }
        }

        try
        {
            var dto = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Unspecified), offset);
            unixSeconds = dto.ToUnixTimeSeconds();
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static bool IsInEpgWindow(long start, long stop, (long Start, long End) window)
        => stop > window.Start && start < window.End;

    /// <summary>
    /// Fetches each configured provider's upstream XMLTV, keeping them apart so a caller can
    /// still tell which provider a &lt;programme&gt; came from (needed so two providers that reuse
    /// the same EPG channel id do not get matched against each other's channels, or share
    /// catch-up history).
    /// </summary>
    private async Task<List<(int ProviderIndex, string Xml)>> GetProviderXmltvFragmentsAsync(List<LiveStreamInfo> channels, PluginConfiguration config, bool forceRefresh, CancellationToken cancellationToken)
    {
        var fragments = new List<(int ProviderIndex, string Xml)>();
        var scope = LiveChannelScopeSignature.CreateTunerCacheSignature(config);
        var providers = channels.Where(c => !string.IsNullOrEmpty(c.EpgChannelId)).Select(c => c.ProviderIndex).Distinct()
            .Select(providerIndex => (Index: providerIndex, Connection: Plugin.CreateProviderConnection(config.Providers[providerIndex])))
            .ToList();
        foreach (var (providerIndex, connectionInfo) in providers)
        {
            var xml = await _providerEpgCache.ReadXmltvAsync(
                connectionInfo,
                TimeSpan.FromHours(Math.Clamp(config.ProviderEpgRefreshHours, 1, 8760)),
                forceRefresh,
                cancellationToken).ConfigureAwait(false);
            var scopeStillCurrent = Plugin.WithExternalXmltvConfigurationLock(
                () => string.Equals(scope, LiveChannelScopeSignature.CreateTunerCacheSignature(Plugin.Instance.Configuration), StringComparison.Ordinal));
            if (!scopeStillCurrent)
            {
                throw new InvalidOperationException("Provider configuration changed during EPG generation.");
            }

            if (!string.IsNullOrEmpty(xml))
            {
                fragments.Add((providerIndex, xml));
            }
        }

        return fragments;
    }

    private async Task<List<EpgProgram>> FetchEpgDataAsync(
        List<LiveStreamInfo> channels,
        CatchupHistoryCollector history,
        PluginConfiguration config,
        (long Start, long End) window,
        bool forceRefresh,
        bool refreshDue,
        CancellationToken cancellationToken)
    {
        var allPrograms = new List<EpgProgram>();
        int failed = 0;
        using var semaphore = new SemaphoreSlim(config.EpgParallelism);

        var tasks = channels.Select(async channel =>
        {
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                // Use get_simple_data_table which returns more EPG data
                var connectionInfo = Plugin.CreateProviderConnection(config.Providers[channel.ProviderIndex]);
                var interval = TimeSpan.FromHours(Math.Clamp(config.ProviderEpgRefreshHours, 1, 8760));
                EpgListings? epgListings;
                if (refreshDue)
                {
                    var result = await _providerEpgCache.RefreshFallbackIfDueAsync(connectionInfo, channel.StreamId, interval, cancellationToken).ConfigureAwait(false);
                    epgListings = result.Listings;
                    if (!result.Successful)
                    {
                        Interlocked.Exchange(ref failed, 1);
                    }
                }
                else
                {
                    epgListings = await _providerEpgCache.ReadFallbackAsync(connectionInfo, channel.StreamId, interval, forceRefresh, cancellationToken).ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();

                if (epgListings?.Listings == null)
                {
                    return new List<EpgProgram>();
                }

                // Map channel ID to match the native tuner's xtream_ prefix
                var channelId = XtreamTunerHost.BuildChannelId(channel.ProviderIndex, channel.StreamId);
                var usablePrograms = epgListings.Listings.Where(ProviderEpgCache.IsValidProgram).ToList();

                foreach (var program in usablePrograms)
                {
                    program.ChannelId = channelId;
                }

                // Before the window filter below: what has already aired is what the recorded
                // catch-up guide is for.
                cancellationToken.ThrowIfCancellationRequested();
                history.Add(channel, usablePrograms);

                // Filter to our time range
                var visiblePrograms = usablePrograms
                    .Where(p => IsInEpgWindow(p.StartTimestamp, p.StopTimestamp, window))
                    .ToList();
                cancellationToken.ThrowIfCancellationRequested();
                return visiblePrograms;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to fetch EPG for channel {ChannelId}", channel.StreamId);
                Interlocked.Exchange(ref failed, 1);
                return new List<EpgProgram>();
            }
            finally
            {
                semaphore.Release();
            }
        });

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (refreshDue && failed != 0)
        {
            throw new HttpRequestException("One or more JSON EPG fallback refreshes failed or are temporarily deferred.");
        }

        foreach (var result in results)
        {
            allPrograms.AddRange(result);
        }

        _logger.LogInformation("Fetched {Count} EPG programs for {ChannelCount} channels", allPrograms.Count, channels.Count);
        cancellationToken.ThrowIfCancellationRequested();
        return allPrograms;
    }

    private static string FormatXmltvTime(long unixTimestamp)
    {
        var dt = DateTimeOffset.FromUnixTimeSeconds(unixTimestamp).UtcDateTime;
        return dt.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0000";
    }

    private static string EscapeXml(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return XmlText.RemoveInvalidChars(value)
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&apos;", StringComparison.Ordinal);
    }

    internal static string DecodeBase64(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(value));
        }
        catch (FormatException)
        {
            // Not base64-encoded, return as-is
            return value;
        }
    }

    /// <summary>
    /// Makes a value safe inside an M3U attribute (GitHub #123). M3U is not XML and no reader
    /// decodes entities, so escaping "&amp;" showed the entity itself in the guide and broke logo
    /// URLs with a query string. Only a double quote, which would end the attribute, and a line
    /// break, which would end the entry, need handling, and neither has an escape that survives.
    /// </summary>
    private static string EscapeAttribute(string value)
        => SingleLine(value).Replace('"', '\'');

    /// <summary>
    /// Keeps a value on one line, so it cannot split an #EXTINF entry and turn the rest of a
    /// provider's text into a line the player reads as a stream address.
    /// </summary>
    private static string SingleLine(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value
            .Replace("\r\n", " ", StringComparison.Ordinal)
            .Replace('\r', ' ')
            .Replace('\n', ' ');
    }

    /// <summary>
    /// Dispose the service and release resources.
    /// </summary>
    /// <param name="disposing">True if disposing managed resources.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            if (disposing)
            {
                _m3uLock.Dispose();
                _epgLock.Dispose();
                _snapshotLock.Dispose();
                _dueCatalogLock.Dispose();
                _providerEpgCache.Dispose();
                _catchupHistory?.Dispose();
                _portraitImages?.Dispose();
                if (_ownsExternalChannelLogoCache)
                {
                    _externalChannelLogoCache.Dispose();
                }

                if (_ownsExternalXmltvAggregator)
                {
                    _externalXmltvAggregator.Dispose();
                }

                _ownedExternalXmltvCacheStore?.Dispose();
            }

            _disposed = true;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    private sealed record SnapshotIdentity(
        DateTime StartedAt,
        string TunerScope,
        string SnapshotScope,
        IReadOnlyDictionary<int, string> ProviderFingerprints);

    private sealed record CatalogResult(LiveChannelCatalogSnapshot Snapshot, bool Refreshed);

    private sealed record DispatcharrFlightKey(
        string ProviderId,
        string CatalogKey,
        string BaseUrl,
        string Username,
        string Password,
        int RequestDelayMs,
        long ConfigurationGeneration);

    private sealed class DispatcharrFlight(
        CancellationTokenSource cancellation,
        Task<IReadOnlyList<DispatcharrChannel>?> task)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;

        public Task<IReadOnlyList<DispatcharrChannel>?> Task { get; } = task;

        public int Waiters { get; set; }
    }

    private sealed class CatalogRefreshBatch
    {
        public Dictionary<string, ExceptionDispatchInfo?> Outcomes { get; } = new(StringComparer.Ordinal);

        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class CatalogFlight(CancellationTokenSource cancellation, Task<CatalogResult> task)
    {
        public CancellationTokenSource Cancellation { get; } = cancellation;

        public Task<CatalogResult> Task { get; } = task;

        public int Waiters { get; set; }
    }
}
