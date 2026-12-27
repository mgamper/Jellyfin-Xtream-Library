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
  - `POST /api/accounts/token/` - JWT login (username/password → access + refresh tokens)
  - `POST /api/accounts/token/refresh/` - Refresh expired access token
  - `GET /api/vod/movies/{id}/` - Movie detail (UUID for proxy URLs)
  - `GET /api/vod/movies/{id}/providers/` - All stream relations per movie
- Token management: connection-bound sessions isolate tokens by normalized server URL and credentials.
  Compatible sessions from the same client share in-flight login and refresh work.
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

Playlist and guide endpoints require at least one enabled provider with a non-empty base URL and username, using the same eligibility rule as Live TV projection. An unusable first provider does not block eligible later providers; no eligible provider produces a 400 response.

`LiveTvService` generates the M3U playlist and XMLTV EPG and feeds the native tuner (`XtreamTunerHost`). It tags each channel with its Xtream category so Jellyfin can group channels: the M3U emits `group-title` and the native tuner sets `ChannelInfo.ChannelGroup`. The category id-to-name map comes from `GetCategoryNameMapAsync` (backed by `XtreamClient.GetLiveCategoryAsync`) and is best-effort — a failed category fetch leaves channels ungrouped rather than breaking playlist/tuner output.

M3U `tvg-id`, XMLTV `<channel id>`, and XMLTV `<programme channel>` use the canonical `BuildChannelId(providerIndex, streamId)` value. Upstream `EpgChannelId` is used only to map provider XMLTV programmes to that canonical ID. This intentionally changes existing M3U `tvg-id` values; external clients or mappings that depend on the old upstream ID or stream-ID fallback may need updating. The normal and Catch-up-only playlists use the same identity for each projected channel. Canonical playlist and guide IDs remain provider-index-qualified and follow the current provider order.

Native Tuner `ChannelInfo.Id` is separate: `xtuner2_<identity-digest>_<streamId>`, where the digest is derived from the stable ProviderId and credential-qualified catalog fingerprint, independent of provider order. `ChannelInfo.TunerChannelId` carries the unchanged canonical `BuildChannelId` for Jellyfin's EPG lookup fallback. This prevents a stale tuner ID from being reinterpreted as another provider after reorder, removal, or credential replacement. Legacy positional `xtream_` and number-only `hdhr_` IDs are rejected; the latter was a plugin-specific path and has no provider identity. This changes Jellyfin's persistent channel identity and requires a tuner/guide refresh; the plugin does not migrate Jellyfin database records. Channel favorites may need to be restored, and one-off or series recording timers must be checked and recreated as needed. In particular, Jellyfin may cancel pending child recordings for channel-restricted series timers after a channel ID change. No safe automatic mapping from the old positional IDs exists.

All three output paths use `LiveChannelScopeFilter` for the same mode, category, adult, and stream-ID rules. Persisted channel snapshots are renderable only when their version-3 signature matches the normalized selection, filters, channel overrides, and active provider identities. When the scope changes, the current selection is projected from the raw catalog rather than requiring a provider download. M3U, XMLTV, and native-tuner in-memory caches include the relevant scope signature; M3U additionally accounts for output format and Dispatcharr settings, and the tuner includes its category-numbering and category-tag options. The snapshot remains a filtered render snapshot, not a provider-wide Live TV catalog.

Snapshot-producing projections use a captured configuration and catalog generation. Publication checks both again while holding the configuration and catalog-publication locks, so a newer catalog or incompatible configuration update through the plugin's configuration lock cannot be overwritten by a stale projection. Direct configuration mutations outside that lock are not serialized by it.

The provider-wide raw Live TV listing is persisted separately by `LiveChannelCatalogStore`, at `xtream-library/live-tv-catalog/provider-{providerKey}/catalog.json` below Jellyfin's data directory. Format version 1 stores categories and every channel from `get_live_categories` and `get_live_streams`, before any channel filters or output enrichment. Category entries retain `CategoryId`, `CategoryName`, and nullable `ParentId`; channel entries retain the listing fields (`StreamId`, `Name`, `Num`, `StreamType`, `StreamIcon`, `EpgChannelId`, `Added`, `CategoryId`, all `CategoryIds`, `CustomSid`, `TvArchive`, `TvArchiveDuration`, `DirectSource`, `IsAdult`, and any `StreamStats` included in the Xtream listing). No credentials, Dispatcharr enrichment results, EPG programmes, catch-up history, rendered names, or scope decisions are stored. Credential-bearing icon/direct-source values are omitted.

The catalog storage key is a credential-derived digest independent of provider position. It separates accounts even when their base URL and username match, and changes when the password changes. A digest is not password protection; restrict access to the data directory. Legacy raw catalogs do not record which password produced them and cannot safely be rebound to current credentials. They are retained but are not used as credential-qualified raw catalogs. Until a new catalog is fetched, an existing renderable filtered snapshot can still serve its exact matching scope without a provider request; changing that scope requires a compatible raw catalog or a provider fetch.

A compatible catalog remains usable after the M3U output-cache window expires. Channel, playlist, and guide reads do not initiate a refresh solely because of age; the existing library sync refreshes each catalog only when it is at least 24 hours old, and a missing compatible catalog is fetched when needed. The task's configured schedule determines when a due refresh actually runs; no additional trigger is installed. Concurrent refresh callers share the provider operation, and one cancelled waiter does not cancel other waiters. Failed refreshes leave the old catalog or matching filtered projection available to ordinary reads. An empty channel or category response cannot replace existing catalog or projection data, even if an account legitimately has no categories; such a refresh reports failure rather than risking data loss. A provider HTTP 403 pauses further catalog attempts for the M3U-cache duration, clamped to 1-60 minutes; automatic retries after other refresh failures are deferred for five minutes in the running process. The store writes to a same-directory temporary file before atomic replacement.

When a manual catalog refresh overlaps a scheduled batch, it waits for the batch and reuses its credential-qualified provider results, including failures, rather than immediately repeating those requests. Providers skipped as fresh are still forced by the manual refresh; a later independent manual refresh remains a forced refresh.

All output paths project from the same provider-qualified local data. When only some raw catalogs are available, a compatible filtered snapshot supplies only the missing providers, not providers with newer catalogs. Publishing a refreshed catalog advances the output generation even if another provider later fails; M3U, Catch-up, tuner, and rendered-guide caches then rebuild from the resulting projection. After a restart the persisted catalogs remain authoritative.

Catch-up history and Jellyfin Catch-up item IDs use a versioned identity derived from the stable provider ID and credential-qualified catalog fingerprint, independently of provider order. Browsing and playback retain the same captured provider connection throughout each operation and reject stale identities. Playback projects only the item's owning provider through the shared visibility rules, so an unavailable unrelated provider cannot block it. Legacy positional item IDs cannot establish their original account and are rejected; legacy history files are not automatically attributed or migrated. This ID change may affect existing cached items and watched-state associations. The identity digest is not password protection; restrict access to Jellyfin's data directory and database.

The Catch-up identity change intentionally breaks source and binary compatibility. CatchupItemId.ForChannel(int providerIndex, int streamId), ForDay(int providerIndex, int streamId, int daysAgo), and ForProgramme(int providerIndex, int streamId, long startUnix, long stopUnix) now take string providerKey instead of int providerIndex. CatchupItemRef(CatchupItemKind Kind, int ProviderIndex, int StreamId, int DaysAgo, long StartUnix, long StopUnix) changes to string ProviderKey in that component and property. CatchupEpgCache.GetProgrammesAsync(int providerIndex, string providerKey, int streamId, int ttlMinutes, CancellationToken) and GetClockAsync(int providerIndex, string providerKey, DateTimeOffset atUtc, int manualShiftMinutes, CancellationToken) each add a ConnectionInfo connection parameter after providerKey. No positional-index compatibility overloads are provided: an index cannot safely recover the identity and credentials captured for an in-flight operation, so such overloads would restore the provider-reorder and cross-account race. Callers must pass the provider-qualified identity and the connection captured with the projection.

External implementations of `IDispatcharrClient` must implement the new `ForConnection` method, returning a session bound to the supplied server and credentials; recompile consumers against the new interface. Its existing `GetChannelsAsync` contract cannot distinguish an empty listing from a failed request, so for external implementations an empty result conservatively retains existing mappings. The built-in client distinguishes failures from successful empty listings and clears mappings only for the latter. Compatible concurrent listing requests share an in-flight operation, not a persistent cache; cancelling one waiter leaves other waiters running.

The elevated Live TV category and channel discovery endpoints now require the selected eligible provider's unique `providerId` query parameter; channel discovery also requires `categoryId`. Missing, disabled, or ambiguous provider IDs return 400, and a configuration change during discovery returns 409. API consumers must select an ID from the current configuration, handle those responses, and retry after reloading the configuration; there is no provider-zero fallback. Existing global numeric filter settings are not migrated or made provider-specific.

History cleanup runs opportunistically at startup, sync, guide recording and Catch-up browsing or playback, without provider requests. Each pass examines at most 100 directory entries. For an active account with a fresh matching raw catalog, entries are retained using the channel's archive duration and configured Catch-up days; active accounts without a usable catalog are left alone. Legacy, removed-account and unmatched-channel history uses the 30-day local-calendar horizon. Future and unexpired entries remain. Cleanup validates canonical names, version and programme fields, avoids symlinks, coordinates with the history writer, and atomically replaces pruned files. Unknown, malformed, oversized and temporary files are preserved. Cleanup assumes one Jellyfin process owns the data directory; it cannot progress while the server is stopped or no cleanup opportunity occurs.

Provider XMLTV programmes are stored separately from rendered guides under `xtream-library/provider-epg-cache`, using credential-qualified provider identities and the validated, bounded XMLTV disk store. Normal guide builds reuse compatible data across scope and catalog changes and restarts, including stale data; when no data exists they may attempt initial acquisition. The existing sync task refreshes eligible provider XMLTV and targeted JSON fallback using the independent `ProviderEpgRefreshHours` setting, which defaults to 24 hours, and processes enabled external XMLTV sources according to their own intervals. The existing Live TV cache refresh button requests a provider refresh on the next guide build, not immediately. Invalid, empty, truncated, or reduced-coverage responses do not replace a usable prior document. Targeted JSON fallback has a separate provider/channel-qualified persistent cache; normal guide builds reuse it or make a controlled initial request when needed. Failed provider attempts retain last-known-good data and suppress ordinary retries until the next due time. Provider XMLTV still takes precedence over JSON and external XMLTV; external source caching and matching remain independent.

Replacement quota accounting permits a same-provider XMLTV update when the final retained cache fits, without evicting other providers' data. Guide and tuner projections capture their provider configuration together with the channel scope and verify scope and catalog generation before publication.

Rendered guide cache reads are revalidated against the current scope and catalog generation; rejected builds retain the previous cached guide and its logo refresh deadline. External XMLTV mapping updates are published only while their projection's scope and catalog generation are current.

Both initial and replacement provider XMLTV require at least one programme with a nonblank title, valid channel and time range. A partially valid document can be cached if it passes the existing coverage check; individual titleless programmes are omitted from the normal guide. If no usable provider programme is written for the current guide window, the existing provider-level JSON fallback applies.

JSON fallback programmes likewise need a positive start, a later stop, timestamps representable by the XMLTV date formatter, and a meaningful decoded title. Invalid entries are discarded without discarding valid entries in the same response; an entirely unusable response cannot replace last-known-good data or advance its success time. Previously cached entries are checked when read. If a channel has no usable provider programme, external XMLTV can fill it.

Live TV, EPG, and configured-provider VOD/Series requests carry a snapshot of that provider's delay, retry, timeout, and sync-parallelism settings. Their active HTTP attempts share a bounded per-provider gate and a host-wide request-start gate; the provider queue accepts at most 400 waiting requests and bounds slot waiting by the provider timeout. A 429 establishes a host-wide cooldown, honoring valid `Retry-After` values up to one hour. A request is not retried when the requested delay exceeds the 60-second retry ceiling. This also applies to VOD/Series requests, which previously ignored that header. The connection-test endpoint accepts arbitrary credentials and does not use this provider budget. Debug logs distinguish local tuner/guide requests, catalog cache hits, coalescing, and individual provider HTTP attempts.

Host spacing accounts for the arriving request's delay as well as the preceding dispatch and any cooldown. A timed-out attempt releases its provider slot before retry backoff. Dispatcharr authentication is shared only by compatible connection identities and is cancelled when its last waiting caller leaves.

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

### Catalog completeness and orphan cleanup

Movie and series cleanup uses a versioned baseline under
`xtream-library/.catalog-completeness` in Jellyfin's data directory. It records distinct
provider item IDs, selected categories, and known episode IDs by stable provider identity and
content type. Its configuration fingerprint contains no plaintext credentials or URLs, but is
credential-derived and is not password protection; restrict access to the data directory.

The first successful observation of a comparable configuration establishes a baseline without
deleting orphans. Failed, empty, corrupt, incomplete, or incompatible observations do not
authorize cleanup. Against an accepted baseline, more than 10% missing identities blocks cleanup;
additions do not offset removals. Exactly 10% is allowed. Known episode identities survive smart
skips, and no extra provider requests are made for this check. Existing ownership, selection,
deletion-ratio, and ten-file safeguards still apply.

The Xtream API does not provide an authoritative completeness marker, so the 10% rule is a
heuristic, not proof that a catalog is complete. A staged baseline is committed only after a
successful sync; it does not roll back STRM or sidecar mutations already made if a sync is
interrupted or a later operation fails.

### Recoverable provider synchronization

Each provider sync starts a provider-qualified journal below
`xtream-library/.transactions`. The journal records a stable ProviderId, generation,
planned/applied replace, delete and move operations, backup locations, and commit state.
It also captures existing provider-owned STRM files and sidecars in provider library roots.
Journal and backup files use restricted filesystem permissions where the host supports
Unix mode bits. Credential-bearing URLs never appear in journal JSON.

STRM replacements and NFO writes stage temporary files before publication. Deletions move
the existing file to the journal backup before commit; MovieRoleLedger moves and promotions
use the same journal primitives. Existing provider-owned files and sidecars are backed up
before provider mutations. The transaction commits only after normal provider completion;
thrown exceptions and cancellation trigger startup/recovery rollback processing.

At startup, incomplete journals are validated and rolled back repeatedly and
idempotently. Recovered and committed journals are not repeated. Unknown foreign files,
unknown external changes and ambiguity between providers are preserved. Recovery can
require manual intervention for integrity or filesystem failures and never silently
deletes recovery backups.

Provider snapshots and the catalog completeness baseline are separate publication
boundaries. A failed or interrupted provider run does not advance a baseline or publish
a successful snapshot. Incomplete category runs may retain the previous/successful
snapshot as carry-forward evidence and keep successfully listed category writes.

This mechanism is provider-scoped, but it is not a claim of complete transaction safety
for every plugin side effect. Artwork downloads, directory deletion, Live-TV catalog
publication and unrelated metadata caches have independent existing atomicity behavior
and are outside the STRM/NFO operation journal. It does not provide a two-phase commit
across the plugin's complete filesystem state.

### Partial synchronization state

Provider sync is independent per provider. A successful provider commits its own
catalog baseline and recovery journal. A different provider can remain Partial
without undoing the successful provider.

A provider journal has these persisted states:
`Pending`, `Applying`, `Partial`, `Committed`, `RollingBack`, `Recovered`, and
`ManualRecoveryRequired`.

Each operation has `Planned`, `Applying`, `Applied`, or `NoMutation` phase state.
The journal records operation category keys, before/after hashes, backup hashes,
and completed/failed category sets. Startup recovery processes Partial journals,
preserves verified completed-category operations, reconciles crash windows, and
marks failed or ambiguous state for manual recovery.

Incomplete providers save explicitly incomplete/partial snapshot state and do not
advance the trusted complete catalog baseline. Unread category timestamps remain
preserved in incomplete snapshots and are cleared after a later complete run.

Provider-owned NFO sidecars carry a provider ownership marker and are deleted only
when that marker matches the stable provider ID. Unknown and foreign NFO/thumbnail
files remain untouched.

Failed and incomplete provider transactions do not publish committed journal state.
Successful provider state commits backups only after the provider snapshot and catalog
baseline are accepted. An incomplete category run is marked partial and preserves
successful category writes while retaining an incomplete snapshot outside valid
incremental loading. Partial and manual-recovery journals are not repeated as successful
transactions.

Rollback requires verified backup identity and refuses to overwrite external
modifications. Missing, corrupt or structurally invalid backups keep recovery in
manual-intervention state. Provider-owned episode and folder sidecars use the same
recoverable deletion primitive as STRM files. Cross-provider and unknown files remain
outside provider-owned capture.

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
