# Architecture

This document describes the architecture of the Jellyfin Xtream Library plugin.

## Overview

The plugin syncs content from an Xtream-compatible IPTV provider to Jellyfin's native library system using STRM files. This approach allows Jellyfin to treat streaming content as regular media files, enabling full metadata support and universal client compatibility.

```
┌─────────────────┐     ┌──────────────────┐     ┌─────────────────┐
│  Xtream API     │────▶│  Xtream Library  │────▶│  STRM Files     │
│  (Provider)     │     │  Plugin          │     │  (File System)  │
└─────────────────┘     └──────────────────┘     └─────────────────┘
                                                         │
                                                         ▼
                                                 ┌─────────────────┐
                                                 │  Jellyfin       │
                                                 │  Libraries      │
                                                 └─────────────────┘
```

## Project Structure

```
Jellyfin.Xtream.Library/
├── Api/                        # REST API controllers
│   └── SyncController.cs       # Manual sync & status endpoints
├── Client/                     # API clients
│   ├── IXtreamClient.cs        # Xtream client interface
│   ├── XtreamClient.cs         # Xtream HTTP client implementation
│   ├── IDispatcharrClient.cs   # Dispatcharr REST API interface
│   ├── DispatcharrClient.cs    # Dispatcharr JWT-authenticated client
│   ├── ConnectionInfo.cs       # Connection credentials wrapper
│   ├── Models/                 # API response models
│   │   ├── Category.cs
│   │   ├── Episode.cs
│   │   ├── Series.cs
│   │   ├── StreamInfo.cs       # VOD stream info
│   │   ├── DispatcharrTokenResponse.cs  # Dispatcharr REST API models
│   │   └── ...
│   └── *Converter.cs           # JSON converters for API quirks
├── Service/
│   ├── StrmSyncService.cs      # Core sync logic
│   ├── BetaChannelManager.cs   # Pure decision logic for beta repo entry
│   └── BetaChannelManager.HostedService.cs  # IHostedService wiring
├── Tasks/
│   └── SyncLibraryTask.cs      # Scheduled task wrapper
├── Configuration/
│   └── Web/                    # Embedded web UI (config.html/js)
├── Plugin.cs                   # Plugin entry point
├── PluginConfiguration.cs      # Configuration model
└── PluginServiceRegistrator.cs # DI registration
```

## Component Responsibilities

### Plugin.cs
- Plugin entry point implementing `BasePlugin<PluginConfiguration>`
- Provides singleton `Instance` access
- Exposes `ConnectionInfo` wrapper from configuration
- Registers embedded web pages for configuration UI

### PluginConfiguration.cs
- Persisted configuration model
- Provider credentials (BaseUrl, Username, Password)
- Sync options (LibraryPath, SyncMovies, SyncSeries)
- Category selection (SelectedVodCategoryIds, SelectedSeriesCategoryIds) and per-item exclusions (ExcludedVodStreamIds, ExcludedSeriesIds) — per-provider on ProviderConfig
- Behavior settings (SyncInterval, TriggerLibraryScan, CleanupOrphans)
- Updates (UseBetaChannel — opt-in for pre-release versions)

### PluginServiceRegistrator.cs
- Registers services with Jellyfin's DI container:
  - `IXtreamClient` → `XtreamClient` (HttpClient)
  - `IDispatcharrClient` → `DispatcharrClient` (HttpClient)
  - `StrmSyncService` (Singleton)
  - `IScheduledTask` → `SyncLibraryTask` (Singleton)
  - `BetaChannelManager` (IHostedService)

### BetaChannelManager
- Two-file partial class split for testability:
  - `BetaChannelManager.cs` holds pure decision logic — `ComputeNextRepositories` (append or remove the beta `RepositoryInfo` based on `UseBetaChannel`) and `StructurallyEqual` (Name+Url+Enabled triple comparison). No DI, no I/O, no `Plugin.Instance` access — covered by 13 unit tests.
  - `BetaChannelManager.HostedService.cs` wires the pure logic to `IServerConfigurationManager`. `StartAsync` performs an initial reconcile and subscribes to `Plugin.Instance.ConfigurationChanged`; `StopAsync` unsubscribes. `Sync()` mutates `ServerConfiguration.PluginRepositories` and calls `SaveConfiguration()`, with `IOException`/`UnauthorizedAccessException` caught and rolled back in-memory so a transient disk error never leaves runtime state divergent from `system.xml`.
- The beta manifest URL (`https://firestaerter3.github.io/jellyfin-plugin-repo/manifest-dev.json`) is matched URL-only and case-insensitively, so a user-renamed entry is treated as the beta entry and not duplicated.

### XtreamClient
- HTTP client for Xtream API communication
- Endpoints:
  - `GetUserAndServerInfoAsync` - Authentication/connection test
  - `GetVodCategoryAsync` / `GetVodStreamsByCategoryAsync` - Movies
  - `GetSeriesCategoryAsync` / `GetSeriesByCategoryAsync` - Series list
  - `GetSeriesStreamsBySeriesAsync` - Episode details
- Custom JSON converters handle API inconsistencies:
  - `StringBoolConverter` - "1"/"0" to boolean
  - `SingularToListConverter` - Single value or array
  - `OnlyObjectConverter` - Ignore non-object responses

### DispatcharrClient
- JWT-authenticated HTTP client for Dispatcharr's REST API
- Used when `EnableDispatcharrMode` is configured
- Endpoints:
  - `POST /api/token/` - JWT login (username/password → access + refresh tokens)
  - `POST /api/token/refresh/` - Refresh expired access token
  - `GET /api/vod/movies/{id}/` - Movie detail (UUID for proxy URLs)
  - `GET /api/vod/movies/{id}/providers/` - All stream relations per movie
- Token management: caches access token, refreshes before 5-min expiry
- Graceful degradation: returns null/empty on failure, sync falls back to standard mode

### StrmSyncService
Core synchronization logic:

1. **Movie Sync** (`SyncMoviesAsync`)
   - Fetches VOD categories
   - For each stream, creates folder structure: `Movies/{Name} ({Year})/`
   - Writes STRM file with streaming URL
   - Tracks processed stream IDs to skip duplicates across categories

2. **Series Sync** (`SyncSeriesAsync` → `SyncSingleSeriesAsync`)
   - Loads the provider-specific lightweight series catalog
   - Fetches the listings for all provider categories in configured category batches, refreshing catalog titles, covers, and category IDs
   - Completes provider-wide SeriesId/category aggregation before applying the selected import scope
   - Keeps previous catalog entries for categories whose listing request failed; a successful empty listing removes that category's old memberships
   - Applies series catalog rules before requesting episode details
   - Requests episode details only for series that continue through the import pipeline
   - Persists the refreshed provider-wide catalog atomically; category selection affects imports, not catalog freshness
   - Creates folder structure: `Series/{Name} ({Year})/Season N/`
   - Writes episode STRM files with format: `{Show} - S{NN}E{NN} - {Title}.strm`

3. **Orphan Cleanup** (optional)
   - Collects existing STRM files before sync
   - After sync, deletes files not in synced set
   - Removes empty parent directories

4. **Movie Versions** (see [MOVIE_VERSIONS.md](MOVIE_VERSIONS.md))
   - `ExtractVersionLabel` - Extracts codec/quality/source tags as version label
   - `BuildMovieStrmFileName` - Constructs STRM filename with optional version suffix
   - Multiple quality variants (e.g., default, HEVC, 4K) create separate STRMs in the same folder
   - Jellyfin natively detects these and shows a version picker during playback

5. **Utility Methods**
   - `SanitizeFileName` - Removes invalid chars, codec/quality tags, collapses underscores
   - `ExtractYear` - Parses year from title like "Movie (2024)"
   - `BuildEpisodeFileName` - Formats episode filename with padding
   - `TruncateFileNameToFsLimit` - Caps STRM filenames at 255 UTF-8 bytes (Linux NAME_MAX), preserving the `.strm` extension and respecting multi-byte character boundaries
   - `CleanupEmptyDirectories` - Recursive empty dir removal

### SyncController
REST API for manual operations:

| Endpoint | Method | Description |
|----------|--------|-------------|
| `/XtreamLibrary/Sync` | POST | Trigger manual sync |
| `/XtreamLibrary/Status` | GET | Get last sync result |
| `/XtreamLibrary/TestConnection` | POST | Verify provider connection |
| `/XtreamLibrary/Categories/Vod` | GET | Fetch VOD categories from provider |
| `/XtreamLibrary/Categories/Series` | GET | Fetch Series categories from provider |
| `/XtreamLibrary/Streams/Vod` | GET | Fetch movies in a VOD category (for per-item selection UI) |
| `/XtreamLibrary/Series/List` | GET | Fetch series in a Series category (for per-item selection UI) |
| `/XtreamLibrary/ChannelLogo/{streamId}` | GET | Serve a local-path channel override logo (anonymous) |

Most endpoints require admin authorization (`RequiresElevation` policy). The Live TV playlist/EPG endpoints (`LiveTv.m3u`, `Epg.xml`, `Catchup.m3u`) and `ChannelLogo/{streamId}` are anonymous so external players and the server's own image fetcher can reach them; Jellyfin's M3U tuner and XMLTV fetcher send no Jellyfin credentials, so requiring auth would break them. **The consequence is that the playlist endpoints hand out the Xtream username and password without a login**, because `LiveTvService.BuildStreamUrl` interpolates them into every stream line and the Xtream protocol has no token form. Jellyfin treated the equivalent gap in its own `LiveTvController` as a bug ([jellyfin#5415](https://github.com/jellyfin/jellyfin/issues/5415), resolved in 10.8.9); see the Security Note in the README for what mitigates it here. `ChannelLogo` resolves a local-path channel override logo (via `ChannelLogoResolver`) and serves the file; the request carries only a stream ID, so no filesystem path is taken from the caller.

`LiveTvService` generates the M3U playlist and XMLTV EPG and feeds the native tuner (`XtreamTunerHost`). It tags each channel with its Xtream category so Jellyfin can group channels: the M3U emits `group-title` and the native tuner sets `ChannelInfo.ChannelGroup`. The category id-to-name map comes from `GetCategoryNameMapAsync` (backed by `XtreamClient.GetLiveCategoryAsync`) and is best-effort — a failed category fetch leaves channels ungrouped rather than breaking playlist/tuner output.

All three output paths now use `LiveChannelScopeFilter` for the same mode, category, adult, and stream-ID rules. The provider fetch strategy still avoids unnecessary category requests where possible, then applies this filter to the returned data; snapshot rendering reapplies the same rules. Persisted channel snapshots are renderable only when their version-3 signature matches the normalized selection, filters, channel overrides, and active provider identities, so a change that could widen or alter the saved result fetches a fresh channel set. M3U, XMLTV, and native-tuner in-memory caches include the relevant scope signature; M3U additionally accounts for output format and Dispatcharr settings, and the tuner includes its category-numbering and category-tag options. The snapshot remains a filtered render snapshot, not a provider-wide Live TV catalog.

The provider-wide raw Live TV listing is persisted separately by `LiveChannelCatalogStore`, at `xtream-library/live-tv-catalog/provider-{providerKey}/catalog.json` below Jellyfin's data directory. Format version 1 stores categories and every channel from `get_live_categories` and `get_live_streams`, before any channel filters or output enrichment. Category entries retain `CategoryId`, `CategoryName`, and nullable `ParentId`; channel entries retain the listing fields (`StreamId`, `Name`, `Num`, `StreamType`, `StreamIcon`, `EpgChannelId`, `Added`, `CategoryId`, all `CategoryIds`, `CustomSid`, `TvArchive`, `TvArchiveDuration`, `DirectSource`, `IsAdult`, and any `StreamStats` included in the Xtream listing). No credentials, Dispatcharr enrichment results, EPG programmes, catch-up history, rendered names, or scope decisions are stored. Credential-bearing icon/direct-source values are omitted.

`ProviderKey` is the lowercase 64-character SHA-256 digest of the same `BaseUrl|Username` identity material used by the existing Live TV provider fingerprints. It excludes the provider's array position and password, does not expose the URL or username, and keeps equal stream/category IDs isolated between distinct provider accounts. Catalog refresh uses the existing `M3UCacheMinutes` window: a stored catalog is reusable only while its timestamp is within that window and not in the future. A missing, invalid, unsupported-version, or expired file is not served as stale; the service fetches both provider listings, atomically saves the complete catalog, and only then creates the scoped projection. Successful refresh replaces just that provider's file. Per-provider refresh locks coalesce concurrent output requests, while the store serializes file access and writes to a same-directory temporary file before atomic replacement. Cancellation propagates and cannot be converted into an empty catalog. A failed provider refresh leaves its old file intact but does not use it as current data; other providers use separate keys and files.

The complete pipeline is:

```
Xtream listing
    -> provider-wide raw LiveChannelCatalogSnapshot (persisted, version 1)
    -> LiveChannelScopeFilter
    -> Channel Overrides
    -> ProviderIndex
    -> Dispatcharr enrichment
    -> M3U / XMLTV / Native Tuner / Catch-up
```

`LiveChannelSnapshot` remains the separate, filtered, scope-signed render snapshot at `live-tv-channels.json`; it is not reinterpreted as or replaced by the raw catalog. The catalog does not request XMLTV, `get_simple_data_table`, or per-channel details. The `LiveChannelCatalogStore` singleton and its `ILiveChannelCatalogStore` interface are registered through `PluginServiceRegistrator`.

### SyncLibraryTask
Jellyfin scheduled task wrapper:
- Implements `IScheduledTask` for dashboard visibility
- Configurable interval from `SyncIntervalMinutes` setting
- Delegates to `StrmSyncService.SyncAsync()`

## Data Flow

### Sync Process

```
1. Trigger (Scheduled Task or API)
         │
         ▼
2. StrmSyncService.SyncAsync()
         │
         ├──▶ Collect existing STRM files (if CleanupOrphans)
         │
         ├──▶ SyncMoviesAsync()
         │      │
         │      ├─▶ XtreamClient.GetVodCategoryAsync()
         │      │
         │      ├─▶ Filter categories by SelectedVodCategoryIds (if not empty)
         │      │
         │      └─▶ For each selected category:
         │           └─▶ XtreamClient.GetVodStreamsByCategoryAsync()
         │                └─▶ Skip streams in ExcludedVodStreamIds (ContentExclusionFilter)
         │                └─▶ Create folder + Write STRM file
         │
         ├──▶ SyncSeriesAsync()
         │      │
         │      ├─▶ XtreamClient.GetSeriesCategoryAsync()
         │      │
         │      ├─▶ Fetch all provider category listings in configured batches
         │      │    └─▶ Refresh provider SeriesCatalogSnapshot from listing fields
         │      │    └─▶ Aggregate complete CategoryIds by SeriesId
         │      │
         │      ├─▶ Filter categories by SelectedSeriesCategoryIds (if not empty)
         │      │
         │      ├─▶ Select each SeriesId once from selected-category memberships
         │      │    └─▶ Skip series in ExcludedSeriesIds (ContentExclusionFilter)
         │      │    └─▶ Apply Series catalog rules using all provider CategoryIds
         │      │    └─▶ For each included series:
         │      │         └─▶ XtreamClient.GetSeriesStreamsBySeriesAsync()
         │      │              └─▶ Create season folders + Write STRM files
         │      │
         │      └─▶ Persist provider-specific SeriesCatalogSnapshot
         │
         ├──▶ Delete orphaned files (if CleanupOrphans)
         │
         └──▶ Trigger Jellyfin library scan (if TriggerLibraryScan)
```

### STRM File Format

STRM files contain a single line with the streaming URL:

```
{BaseUrl}/movie/{Username}/{Password}/{StreamId}.{Extension}
{BaseUrl}/series/{Username}/{Password}/{EpisodeId}.{Extension}
```

## Dependencies

### Jellyfin Framework
- `Jellyfin.Controller` - Plugin infrastructure, library manager
- `Jellyfin.Model` - Configuration, task interfaces
- `Microsoft.AspNetCore.App` - Web API controllers

### Third-Party
- `Newtonsoft.Json` - JSON serialization (required for Xtream API quirks)

## Thread Safety

- `XtreamClient` uses shared `HttpClient` (thread-safe)
- `StrmSyncService` maintains no mutable state between syncs
- `LastSyncResult` property provides read-only access to last result
- File operations are sequential within each sync

## Error Handling

- Individual stream/episode failures are logged but don't abort sync
- `SyncResult.Errors` counter tracks failures
- `SyncResult.Error` contains exception message for complete failures
- API returns 500 with error details on sync failure

## Extension Points

1. **Additional Content Types**: Add methods for Live TV channels
2. **Metadata Extraction**: Parse provider metadata to NFO files
3. **Selective Sync**: Filter by category/genre/year
4. **Progress Reporting**: Detailed progress during long syncs
