# Full Parity Matrix (qBitrr -> Torrentarr)

This matrix preserves the baseline parity audit against upstream qBitrr master commit **`329e604e4e8512b1e32ba86e61920e1ae1e07a65`** (schema **5.14.6**). At that baseline, `SettingsConfig.ConfigVersion` defaulted to **6.15.2**; `ConfigurationLoader.ExpectedConfigVersion` was **6.15.2**, with **6.14.6** retained as the stalled-delay migration cutoff.

## Parity claim policy

Use this file for the pinned baseline findings. Current [tracker protection](../configuration/seeding.md) removes the dead-message bypass and direct dead-tracker deletion path. A strict latest-main parity claim is only defensible when **no** file row is `partial` and **no** support row is `missing`. Rows marked `intentional-divergence` document architectural differences with equivalent user-facing outcomes.

**Contributors:** upstream pin, test matrices, OpenAPI diffs, and internal checklists are in [contributor-reference.md](contributor-reference.md) (not needed for end users; see [overview.md](overview.md)). Path-level feature coverage and known drift vs this file’s `full` rows: [full-parity-path-report.md](full-parity-path-report.md).

Status values:

- `full`: behavior and contract are implemented and verified.
- `partial`: implementation exists but differs or lacks full verification.
- `missing`: no equivalent behavior exists yet.
- `intentional-divergence`: implementation differs by design and must prove identical user-facing outcomes.

## Runtime Package Coverage (`qBitrr/qBitrr`)

| qBitrr file | Torrentarr equivalent | Status | Required actions |
| --- | --- | --- | --- |
| `qBitrr/__init__.py` | `src/Torrentarr.Host/Program.cs`, assembly metadata | full | Version metadata via `/web/meta`; `UpdateService` reports `patched_version` semantics. |
| `qBitrr/main.py` | `src/Torrentarr.Host/Program.cs`, `WorkerProcessSupervisor.cs`, `src/Torrentarr.Workers/Program.cs`, `QBitCategoryWorkerManager.cs`, `PeriodicWalCheckpointService.cs` | full | Core orchestration plus 5.12.9 periodic **checkpoint + health + repair**. Forked Python session sharing does not apply (.NET isolated clients). |
| `qBitrr/arss/` (`arr_base.py`, `torrent_*.py`, `search_handlers.py`, `db_update_handlers.py`, `db_queries.py`, `request_providers.py`, `placeholder_arr.py`, type modules, `manager.py`, `factory.py`, `qbit_side_effects.py`) | `ArrWorkerService`, `TorrentProcessor`, `ArrSyncService`, `SearchExecutor`, `ArrMediaService`, `ArrImportService`, `OverseerrRequestFetcher` | full | Independent torrent/search tasks within each supervised Arr worker process (not pathos OS forks). `SearchMissing` gates missing searches and request marking; configured upgrade/unmet searches can run independently. Explicit `loop_completed` resets `Searched` and `Upgrade`. Lidarr `QualityMet` from `percentOfTracks` + cutoff/`upgradeAllowed`. Import completion waits for Arr confirmation. Multi-instance routing via `torrent.QBitInstanceName`. **Evidence:** [`ActiveWorkerSearchTests`](https://github.com/Feramance/Torrentarr/blob/master/tests/Torrentarr.Infrastructure.Tests/Services/ActiveWorkerSearchTests.cs), [`TorrentProcessorTests`](https://github.com/Feramance/Torrentarr/blob/master/tests/Torrentarr.Infrastructure.Tests/Services/TorrentProcessorTests.cs). |
| `qBitrr/config_reload_policy.py` | `ConfigReloader` | full | Hot-reload from disk; dependent services (including Arr workers) restart on change. |
| `qBitrr/process_lifecycle.py` | `WorkerProcessSupervisor`, `WorkerHeartbeat` | full | User-facing restart limits match qBitrr; implemented by supervising and restarting isolated OS worker processes. |
| `qBitrr/quality_profile_helpers.py` | `QualityProfileSwitcherService` | full | Temp profiles on Radarr, Sonarr, Lidarr, and Readarr. |
| `qBitrr/radarr_availability.py` | `MinimumAvailabilityCheck` | full | Radarr cinema/digital/physical/announced windows. |
| `qBitrr/qbit_seeding_config.py` | `SeedingLimitMerge`, per-instance `CategorySeeding` / `Trackers` | full | `-1` merge only when no source sets a positive limit. |
| `qBitrr/arr_client.py` | `ApiClients/Arr/*.cs` | full | Radarr/Sonarr/Lidarr/Readarr HTTP clients. |
| `qBitrr/qbit_category_manager.py` | `QBitCategoryWorkerManager.cs`, `SeedingService.cs`, `CategoryRoutingHelper.cs` | full | **Evidence:** qBit-only `ManagedCategories` workers; `MatchSubcategories`; rate limits via `ApplySeedingLimitsAsync`; [`CategoryRoutingHelperTests`](https://github.com/Feramance/Torrentarr/blob/master/tests/Torrentarr.Core.Tests/Configuration/CategoryRoutingHelperTests.cs). |
| `qBitrr/arr_tracker_index.py` | `SeedingService.cs` queue-sort tracker priority | full | Tracker priority sort in `SeedingService` + Host `ProcessTorrentPolicyAsync`. |
| `qBitrr/config.py` | `TorrentarrConfig.cs`, `ConfigurationLoader.cs` | full | Key-by-key TOML parity including `MatchSubcategories`; `UrlBase`, `BehindHttpsProxy`, env aliases; hot reload restarts workers on Host. |
| `qBitrr/gen_config.py` | `ConfigurationLoader.GenerateDefaultConfig()` | full | Defaults include `UrlBase`, `ConfigVersion = 6.15.2`, `AutoUpdateChannel`, `[Readarr-*]`. |
| `qBitrr/config_version.py` | `ConfigurationLoader.ValidateConfigVersion()` | full | `ExpectedConfigVersion = 6.15.2`; migration on load. |
| `qBitrr/env_config.py` | `ConfigurationLoader` env overrides | full | `TORRENTARR_*` + `QBITRR_*` aliases including `WEBUI_URL_BASE`, `SETUP_TOKEN`. |
| `qBitrr/duration_config.py` | `DurationParser.cs` | full | Integer and fractional TOML durations (`1.5`, `1.5h`). **Evidence:** [`DurationParserTests`](https://github.com/Feramance/Torrentarr/blob/master/tests/Torrentarr.Core.Tests/Configuration/DurationParserTests.cs). |
| `qBitrr/database.py` | `TorrentarrDbContext`, `DatabaseHealthService` | full | WAL mode, startup repair, integrity checks. |
| `qBitrr/tables.py` | EF models, `TorrentarrDbContext`, `ManualSqliteMigrations` | full | Includes Readarr `bookfilesmodel` / `authorfilesmodel` / `bookqueuemodel` on new **and** existing DBs. **Evidence:** [`SchemaParityTests.cs`](https://github.com/Feramance/Torrentarr/blob/master/tests/Torrentarr.Infrastructure.Tests/Database/SchemaParityTests.cs), [`ManualSqliteMigrationsTests.cs`](https://github.com/Feramance/Torrentarr/blob/master/tests/Torrentarr.Infrastructure.Tests/Database/ManualSqliteMigrationsTests.cs). |
| `qBitrr/db_lock.py` | EF/SQLite WAL, `DatabaseRetryExtensions.cs`, `SqliteWriteRetry`, `DatabaseHealthService` | intentional-divergence | Separate worker processes + WAL + scoped `DbContext` replace cross-process file lock; bounded retries and database health monitoring preserve failed work for retry while workers remain independently supervised. |
| `qBitrr/db_recovery.py` | `DatabaseHealthService`, Host `--repair-database`, `PeriodicWalCheckpointService` | full | Integrity + VACUUM + `RepairAsync` via SQLite backup; periodic WAL checkpoint every 5 minutes on Host. |
| `qBitrr/search_activity_store.py` | `SearchActivity` model, worker services | full | Search activity persisted and exposed via processes API. |
| `qBitrr/webui.py` | Host/WebUI `Program.cs`, `webui/src`, `docs/assets/openapi.json` | full | SPA reloads after UrlBase-sensitive saves; Arr catalog corruption returns 503 and triggers repair; empty-state waits for first load; qBit category groups start collapsed. OpenAPI is generated from the pinned qBitrr baseline. |
| `qBitrr/auto_update.py` | `UpdateService`, `AutoUpdateBackgroundService` | full | `AutoUpdateChannel` (`latest`/`stable`/`nightly`); source-build apply disabled. |
| `qBitrr/pyarr_compat.py` | `ApiClients/Arr/*.cs`, `HttpRetryHelper.cs` | full | Radarr/Sonarr/Lidarr/Readarr clients with normalized responses and retry policies. |
| `qBitrr/ffprobe.py` | `MediaValidationService.cs`, durable content scans and post-import cleanup | intentional-divergence | Probe completed native media once per incarnation and retain evidence; after `Downloaded*Scan`, `Torrent.AutoDelete` can use confirmed no-valid-content results for protected cleanup. Missing probe evidence remains unknown; ebooks/comics do not require probing. Host DI + optional `FFprobeAutoUpdate`. |
| `qBitrr/versioning.py` | Host metadata + `UpdateService` | full | `/web/meta`, release check caching. |
| `qBitrr/bundled_data.py` | Host `wwwroot`, embedded defaults | full | SPA build output served from Host. |
| `qBitrr/home_path.py` | `ConfigurationLoader.GetDefaultConfigPath()` | full | Config search order + `GetDataDirectoryPath()`. |
| `qBitrr/logger.py` | Serilog in Host/WebUI/Workers | full | Structured logging with process metadata. |
| `qBitrr/errors.py` | Exception types across projects | full | HTTP error contracts on API endpoints. |
| `qBitrr/utils.py` | Core/Infrastructure helpers, `HttpRetryHelper.cs` | full | `with_retry` parity on Arr/qBit HTTP; helpers (`CategoryPathHelper`, `CategoryRoutingHelper`, `UrlBaseHelper`, `ConfigValidationHelper`). |
| `qBitrr/catalog_rollups.py` (5.12.0) | `CatalogRollupService.cs` | full | **Evidence:** [`CatalogRollupServiceTests`](https://github.com/Feramance/Torrentarr/blob/master/tests/Torrentarr.Infrastructure.Tests/Services/CatalogRollupServiceTests.cs); wired into `/web|api/arr`, Radarr/Sonarr/Lidarr/Readarr list endpoints. |
| `qBitrr/category_paths.py` (5.12.0) | `CategoryPathHelper.cs`, `ConfigValidationHelper.cs` | full | **Evidence:** [`CategoryPathHelperTests`](https://github.com/Feramance/Torrentarr/blob/master/tests/Torrentarr.Core.Tests/Configuration/CategoryPathHelperTests.cs), [`ConfigValidationHelperTests`](https://github.com/Feramance/Torrentarr/blob/master/tests/Torrentarr.Core.Tests/Configuration/ConfigValidationHelperTests.cs); wired into torrent/category matching + config save validation. |

## Support / Ops / Packaging Coverage

| qBitrr file | Torrentarr equivalent | Status | Required actions |
| --- | --- | --- | --- |
| `scripts/repair_database.py` | Host `--repair-database`, `DatabaseHealthService` | full | Operator repair via Host CLI + WebUI health. |
| `scripts/repair_database_targeted.py` | Host `--repair-database`, `DatabaseHealthService.RepairAsync` | intentional-divergence | Same user outcome (recover a corrupt catalog) via SQLite backup-restore; table-scoped Python script is not cloned. See [contributor-reference.md](contributor-reference.md#targeted-database-repair). |
| `scripts/backup_database.py` | Host `--backup-database [dest]`, `DatabaseHealthService.BackupAsync` | full | Online SQLite backup + `quick_check`. |
| `scripts/rebuild_and_deploy.py` | `build.sh`, CI, Docker | full | `build.sh` + GitHub Actions matrix. |
| `.github/scripts/update_releases.py` | Release workflow | intentional-divergence | **Evidence:** [Support scripts and CI](contributor-reference.md#support-scripts-and-ci). |
| `.github/autofix/auto_fix.py` | No direct equivalent | intentional-divergence | Documented CI policy divergence. |
| `setup.py` | `.csproj` + Docker | intentional-divergence | .NET publish + container images. |

## Latest-Main Delta Audit (5.12.4 -> 5.12.10)

| Upstream delta | Torrentarr status | Notes |
| --- | --- | --- |
| `5.12.5` multi-instance delete retry / recheck routing | full | Deletes/rechecks use `GetClient(torrent.QBitInstanceName)`. A failed delete leaves the torrent in qBit so the next loop retries the owning instance. Missing owning client is a no-op (does not fall back to another instance). |
| `5.12.5` WebUI UrlBase cache refresh | full | Torrentarr already reloads the SPA after UrlBase-sensitive config saves in `webui/src/App.tsx`. |
| `5.12.6` multi-instance delete/pause routing and queue scoping | full | Pause/delete/recheck and Arr queue work are scoped by `QBitInstanceName` / Arr instance name. No shared default client. |
| `5.12.6` pause/resume placeholder queue initialization | intentional-divergence | Torrentarr does not mirror qBitrr's placeholder queue dictionaries; it routes directly through per-torrent `QBitInstanceName`. |
| `5.12.7` mark imported only after successful Arr scan | full | Fixed in `TorrentProcessor` by delaying `Imported = true` until `IArrImportService.IsImportedAsync()` confirms the item has left Arr's queue, with regression coverage in `TorrentProcessorTests`. |
| `5.12.8` placeholder pause/resume queues follow-up | intentional-divergence | Same reasoning as `5.12.6`; no equivalent dictionary layer exists in Torrentarr. |
| `5.12.9` further fixes | full | Periodic DB maintain (checkpoint + health + repair), Arr catalog 503 on corruption, Host `--backup-database`. Cross-process `db_lock` wrapping is architecture-only. |
| `5.12.10` qBit session sharing across forked workers | intentional-divergence | qBitrr fix addresses forked Python workers. Torrentarr uses separate .NET clients/caches rather than inherited fork state, so the exact bug class does not apply. |

## Latest-Main Delta Audit (5.12.11 -> 5.14.4)

| Upstream delta | Torrentarr status | Notes |
| --- | --- | --- |
| `5.12.11` metadata stalled / DB recovery (#497) | full | Existing `TorrentProcessor` stalled handling + `DatabaseHealthService`; no extra user-facing delta vs Torrentarr 6.12.4. |
| `5.12.12` qBit init recovery | full | Host orchestrator and Workers retry failed qBit instances; WebUI stays up. |
| `5.12.12` Overseerr TV TMDB for release-date lookup | full | Overseerr `GET /api/v1/tv/{tmdbId}` and `GET /api/v1/movie/{tmdbId}` gate unreleased requests (qBitrr `request_providers.py`). **Evidence:** [`OverseerrRequestFetcherTests`](https://github.com/Feramance/Torrentarr/blob/master/tests/Torrentarr.Infrastructure.Tests/Services/OverseerrRequestFetcherTests.cs). |
| `5.13.0` `AutoUpdateChannel` | full | `latest` / `stable` / `nightly`; nightly is check-only; source/`dotnet run` never applies binaries. |
| `5.13.0` fractional duration parse | full | TOML floats and `1.5h`-style suffixes. |
| `5.13` Lidarr LIVE / year-search isolation (#516, #528) | full | Candidate loop failures are isolated so one Arr type cannot kill the worker. |
| `5.13.0` WebUI empty-state / collapsed qBit categories | full | Catalog/process/qBit views start in a loading state (no empty flash); qBit categories are grouped per instance and collapsed by default. |
| `5.14.0` Readarr | full | Config, client, DB tables (manual migration on existing files), sync/import/search/profiles, catalog UI (authors + books, no tracks). |
| `5.14.0` Remove `GroupSonarr` / `GroupLidarr` | full | Migration strips the keys; catalogs always browse as series/artist rows. **Evidence:** [`ConfigurationLoaderTests.Load_Migration_RemovesObsoleteGroupSonarrAndGroupLidarr`](https://github.com/Feramance/Torrentarr/blob/master/tests/Torrentarr.Core.Tests/Configuration/ConfigurationLoaderTests.cs). |
| `5.14.0` Pathos dedicated-qBit-client gate | intentional-divergence | Python multiprocessing concern; Torrentarr workers already isolate qBit clients. |
| `5.14.1`–`5.14.3` Readarr allowlist / audiobook save (#550) | full | Type-aware defaults; ebook-only default expansion; WebUI save keeps `.m4b`/`.flac`. |
| `5.14.2` tracker `-1` merge with Arr/CategorySeeding | full | Unlimited only when no source sets a positive limit. **Evidence:** [`SeedingLimitMergeTests`](https://github.com/Feramance/Torrentarr/blob/master/tests/Torrentarr.Infrastructure.Tests/Services/SeedingLimitMergeTests.cs). |
| `5.14.4` stalledUP MaxSeedingTime clock (#559) | full | Torrentarr uses a persisted client/identity-scoped idle clock and native `seeding_time` first; observed interruptions reset the idle clock, not a worker restart or failed read. HnR uses independent fresh tracker rules; intentional departure from qBitrr process-lifetime behavior. **Evidence:** [`SeedingServiceTests`](https://github.com/Feramance/Torrentarr/blob/master/tests/Torrentarr.Infrastructure.Tests/Services/SeedingServiceTests.cs), [`StalledUploadTrackerTests`](https://github.com/Feramance/Torrentarr/blob/master/tests/Torrentarr.Infrastructure.Tests/Services/StalledUploadTrackerTests.cs). |
| `5.14.4` Sonarr episode HTTP skip/backoff (#558) | full | Per-series 4xx/5xx skip; transport abort; all-fail rethrow on ingest; prune fail-closed if any episode fetch fails. **Evidence:** [`ArrClientResponseTests`](https://github.com/Feramance/Torrentarr/blob/master/tests/Torrentarr.Infrastructure.Tests/ApiClients/ArrClientResponseTests.cs), [`ArrSeriesEpisodeFetchTests`](https://github.com/Feramance/Torrentarr/blob/master/tests/Torrentarr.Infrastructure.Tests/Services/ArrSeriesEpisodeFetchTests.cs). |
| `5.14.5-1` enforce file allowlist before Arr import (#593) | full | Completed torrents are inspected before new imports, priority failures retry, AutoDelete removes only disallowed files referenced by the torrent, and HnR protects all-excluded deletion. **Evidence:** `TorrentProcessorImportAllowlistTests`. |
| `5.14.5` generated config schema | full | The 124-field C# registry drives both schema aliases and the generated TypeScript inventory; generation has a clean-check mode. **Evidence:** `ConfigSchemaBuilderTests`, `configFieldsGenerated.test.ts`. |
| Docker `stable` / `latest` / `nightly` image channels | full | Releases publish `:latest` and `v{version}` (including `-N` build tags). `:stable` is patch/minor/major only. Weekly `release_type=build` does not move `:stable`. Master (non-release) commits publish `:nightly`. |
| `SkipTLSVerify` on Arr/qBit/Ombi/Overseerr | full | Parsed/saved on every qBit and Arr section plus Ombi/Overseerr; applied to RestSharp and HttpClient. |

## Critical Functional Parity Hotspots

- **HnR dead-tracker (#412):** bare `"not found"` removed; `TrackerMessageIndicatesDead` unit tests.
- **Auth bootstrap (5.12.2):** setup token required on first password set (`WebUIAuthHelpers`, LoginPage setup field).
- **UrlBase:** config + `UsePathBase` + cookie path + frontend `urlBase.ts`.
- **Catalog rollups (5.12.0):** `available = monitored AND has_file`; 5s TTL cache.
- **Lidarr artists + thumbnails (5.12.0):** `ArrCatalogEndpoints` + `ArrThumbnailService` + frontend API client.
- **Readarr authors + books (5.14.0):** `ArrCatalogEndpoints` + `ReadarrView` (no track table).
- **OpenAPI drift guard:** release CI is pinned to qBitrr `v5.14.6-1`; a separate scheduled workflow audits `master` and uploads its report.
- **Config schema:** Torrentarr model default and expected version `6.15.2`; stalled-delay migration cutoff `6.14.6`; this audit targets qBitrr master `329e604` / schema `5.14.6`.
- **Latest-main follow-up:** import-completion confirmation, multi-instance routing, SkipTLSVerify, Overseerr release-date gating, Docker channels, 5.12.9 DB maintenance, 5.14 catalog grouping (always series/artist rows), SearchMissing gating, explicit `loop_completed`, Lidarr quality cutoff, post-import FFprobe AutoDelete cleanup, and independent dual loops inside worker processes are implemented. Remaining `intentional-divergence` rows are architecture or packaging only (fork sessions, pathos, Python `db_lock`, placeholder defaultdicts, targeted repair script, `setup.py` / CI autofix).
