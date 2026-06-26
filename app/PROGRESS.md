# Riparr C# rebuild — progress tracker

Living state for the multi-session port of the PowerShell ripper to a C# Blazor Server app.
Master spec: [PLAN.md](PLAN.md). Update + commit this file at the **end of every session**.

- Branch: `feature/csharp-rip-webui` (off `master`)
- SDK: .NET 10 (`net10.0`). `dotnet` lives at `C:\Program Files\dotnet` (not on PATH in fresh shells —
  prepend it: `$env:Path = "$env:ProgramFiles\dotnet;$env:Path"`).
- Solution file is `app/Riparr.slnx` (new XML format). Build/test with the `.slnx` path.
- NuGet: `nuget.org` source was added manually (machine had none); restore needs network
  (run those commands with the sandbox disabled).

## Next up

**Phase 5 (Polish) — the three picked items are done (S16 settings, S17 SQLite history, S18 multi-disc
cache).** Cover-art-in-UI was already present (Review); REST endpoints were declined. The C# rebuild now
covers Phases 1–5; remaining ideas are optional (REST API, richer TV handling, auth).

**Session 19 added Sonarr/Radarr-style naming** — editable token templates + a flat Plex/Jellyfin
library layout + a per-title destination override in the Review grid.

**Before first real Docker build:** bump `MAKEMKV_VERSION` in `app/Dockerfile` to the current MakeMKV
release, and replace the placeholder repo/icon URLs in `app/unraid/riparr.xml` with the published image.

## Session log

| # | Session | Status | Notes |
|---|---|---|---|
| 0 | Scaffold | [x] | branch, `app/` slnx + 5 projects (Core, Infrastructure, Web=Blazor Server, Cli, Tests=xUnit), refs wired, `Directory.Build.props`, build + test green |
| 1 | Models + small helpers | [x] | DTOs (`DiscInfo`/`LocalTitle`/`ReleaseResult`+`ReleaseSource`/`MappedTitle`/`DiscDb*`), helpers (`DurationParser`/`DiscDbImageUrlResolver`/`ErrorHintProvider`); `Test-UnitHelpers.ps1` ported → 23 tests green |
| 2 | MakeMKV robot parser | [x] | `MakeMkvRobotParser.Parse` (CINFO/TINFO/MSG → `DiscInfo`); `Test-ParseMakeMKVOutput.ps1` ported + dedup/info-filter/empty cases → 27 tests green |
| 3 | Content hasher | [x] | `DiscContentHasher.ComputeHash` (MD5 over Int64-LE sizes, name-sorted) + `DiscFile` record; known-vectors captured from PS oracle → 31 tests green |
| 4 | Title matcher | [x] | `TitleMatcher.FindMatch` 4-tier waterfall (SourceFile→SegmentMap→Duration→Index) + `TitleMatch` record + `claimed` bookkeeping; verified vs PS oracle; 9 matcher tests → 40 green. `Get-DiscTitleMapping` orchestrator moved to S5 (depends on namer) |
| 5 | Plex namer + sanitizer + mapping | [x] | `FileNameSanitizer`, `PlexNamer.GetOutputFileName`, `ResolutionRanker` (rank + combo-pack detection), `TitleMapper.GetDiscTitleMapping` (2-pass match, policy as param, generic fallback); full `Test-TitleMapping.ps1` ported → 51 green |
| 6 | Abstractions + DI + Blazor host | [x] | 4 abstractions (`IMakeMkvClient`/`IDriveService`/`IDiscDbClient`/`IAmazonScraper`) + models (`OpticalDrive`/`DiscStructure`/`MakeMkvScanResult`/`RipProgress`/`AmazonMetadata`), `RiparrOptions`, `Null*` impls + `HealthService`, DI extension, `/health` page; app boots → health page shows **degraded** (verified live, 200) |
| 7 | MakeMKV scan + Windows drives | [x] | `MakeMkvCliClient` (shell out + robot parse, exe resolve), `WindowsDriveService` (CIM enum, BDMV/VIDEO_TS read, IOCTL eject), platform DI (Windows→real, else Null), `Riparr.Cli scan` harness; **live-verified**: real path ran end-to-end (drive enumerated, scan→parse, 0 titles on empty drive) |
| 8 | DiscDB + Amazon + resolver | [x] | `DiscDbGraphQlClient` (GetRelease query, by hash/UPC/ASIN), `AmazonScraper`, `ReleaseResolver` waterfall + HttpClient DI + `Riparr.Cli resolve`; **live-verified**: UPC 032429244482 → DiscDb "10 Cloverfield Lane (2016)", 2 discs/72 titles. 6 resolver tests → 57 green |
| 9 | **MVP: Scan/Review UI** | [x] | `ScanService` (hash→scan→resolve→map→merge) + `ScanResult`/`ScanTitle` DTOs; `MappedTitle.MatchTier` added; Blazor `/` Idle→Scanning→Review (drive+UPC, title grid, keep/skip, cover); `Riparr.Cli mvp`. **Live-verified**: real Willy Wonka BD + UPC 883929692606 → main feature + 2 extras + trailer resolved & suggested-keep. 59 green |
| 10 | Job queue + progress parser | [x] | `MakeMkvProgressParser` (PRGC/PRGV → `RipProgress`, stateful), `RipJob`/`RipJobTitle`/`RipJobStatus`, `IRipJobQueue`+`ChannelRipJobQueue`, `IRipJobStore`+`InMemoryRipJobStore`, `RipJobWorker : BackgroundService` (serial dequeue, per-title status); 11 tests → 70 green; app boots with worker idling |
| 11 | Rip execution | [x] | `MakeMkvCliClient.RipTitleAsync` (mkv + stream progress via parser), worker rename (`FileUnlocker`, collision-safe) + metadata (`DiscMetadataWriter`: summary/raw/csv) + `front.jpg` + eject; `OutputPathBuilder`, `RipJobFactory`; `Riparr.Cli rip`. **Live-verified**: ripped Willy Wonka trailer → `Trailer-trailer.mkv` (100MB) + all metadata. 76 green |
| 12 | Ripping/Done UI + cancel | [x] | Review "Rip selected" → `RipJobFactory`+queue; Blazor Ripping state (overall+current progress bars, per-title status, cancel via `RipJob.Cancellation`), Done (file list), Retry failed + `ErrorHint`; `/jobs` panel. Worker links per-job CTS. Pages render (200); rip pipeline proven via CLI. 76 green |
| 13 | Linux drives | [x] | `LinuxDriveService` (`/dev/sr*` numeric-ordered, mount via `/proc/mounts`, `CDROMEJECT` ioctl + `eject` fallback), shared `DiscStructureReader` (case-insensitive ext match) used by Win+Linux, `LinuxMountTable` parser (octal-escape aware); platform DI `IsLinux → LinuxDriveService`+`MakeMkvCliClient`; 7 pure tests → 83 green. Real Linux check deferred to Docker session |
| 14 | Dockerfile + config | [x] | 3-stage `app/Dockerfile` (sdk:10.0 publish → makemkv build on aspnet:10.0 base → aspnet:10.0 runtime); MakeMKV oss+bin compiled `--disable-gui`, libs copied + `ldconfig`; `docker-entrypoint.sh` (PUID/PGID/UMASK via gosu, chown /output, grant `/dev/sr*`); env config (`Riparr__*`, `ASPNETCORE_URLS=:8080`), `EXPOSE 8080`, `VOLUME /output`, `.dockerignore`. Build/run unverified on this Windows box — real check on Linux host |
| 15 | Unraid template | [x] | `app/unraid/riparr.xml` CA template: WebUI port 8080, `/output`→`/mnt/user/Media` share, `--device=/dev/sr0` passthrough via `ExtraParams`, `PUID`/`PGID`/`UMASK` + optional `MinLengthSeconds` vars. XML well-formed. Placeholder repo/icon URLs to swap on publish. **Phase 4 complete** |
| 16 | Settings page (Polish) | [x] | `/settings` Blazor page edits `RiparrOptions` (MakeMKV path/min-length, output base, DiscDB URLs); `SettingsService` writes `data/riparr-settings.json` registered as the highest-precedence **reloadable** config source; consumers switched `IOptions`→`IOptionsMonitor` so saves apply live. Live-verified (page 200, form renders). 83 green |
| 17 | SQLite job history (Polish) | [x] | `IRipHistoryStore`+`SqliteRipHistoryStore` (Microsoft.Data.Sqlite, `data/riparr-history.db`, one row/job, titles as JSON); worker records each finished job (best-effort); `RipHistoryEntry`/`RipHistoryTitle` flat snapshot; `/history` page (expandable titles). New `RiparrOptions.DataPath` (default `data`). CLI fixed (`AddOptions<>` so `IOptionsMonitor` resolves). 3 store tests → 86 green; `/history` 200 + DB created live |
| 18 | Multi-disc queue + cache (Polish) | [x] | `IReleaseCache`+`InMemoryReleaseCache` (keyed by lookup-UPC + release UPC/ASIN); `ReleaseResolver` consults/populates it (`ResolveUncachedAsync` split out) so the next disc of a set reuses disc 1's release (no re-query); `ScanResult.DiscCount`; Review shows "Disc set: N — matched #i"; Done screen "Scan next disc" affordance. **No auto cross-disc dedup** (unsafe for insert-one-disc-at-a-time, per S9). 3 tests → 89 green; all pages 200 live |
| 19 | Sonarr/Radarr naming | [x] | Token engine (`NamingTemplateEngine`: tokens, `:00` padding, optional groups) + `NamingOptions` (editable formats) + `MediaNamer` (flat library layout `Movie (Year)/…`, `Show (Year)/Season NN/…`, inline extras); retired `PlexNamer`; `OutputPathBuilder`→media folder, worker creates season sub-dirs. Settings form + live preview; Review grid shows DiscDB name **and** editable template destination (per-title override, sanitized, `/`-aware). 108 green |
| 20+ | Polish (more) | [ ] | REST endpoints (declined), richer TV handling, auth — all optional |

## Decisions / notes

- 2026-06-26: **Renamed the project Ripper → Riparr** (Sonarr/Radarr `-arr` convention). Bulk rebrand of
  the C# app: namespaces/dirs/projects `Riparr.*`, solution `Riparr.slnx`, class `RiparrOptions`, config
  section `Riparr` + env prefix `Riparr__`, data files `riparr-settings.json`/`riparr-history.db`, docker
  image/Linux user/repo URLs `riparr`, `app/unraid/riparr.xml`. The legacy PowerShell oracle
  (`Rip-Disc.ps1`, `Tests/`, `ripper.log`) and the root `README.md` (which documents that PS tool) were
  **left untouched** on purpose; the `C:\Source\ripper` disk-path references in docs were preserved (the
  repo folder itself wasn't renamed). Build green (5/5 projects), 113 tests pass. Heads-up: the name
  collides with the unrelated `ConnySjoblom/riparr` GitHub repo — kept anyway per the user.
- 2026-06-25: SDK is .NET 10 (LTS) rather than the plan's original net8.0 — newer LTS for a fresh project.
- 2026-06-25: Solution uses `.slnx`; default `dotnet new sln` on .NET 10 produces it.
- Existing `Rip-Disc.ps1` + `Tests/` at repo root stay untouched as the parity oracle.
- 2026-06-25 (S1): Helpers are pure `static` classes (`DurationParser.ToSeconds`,
  `DiscDbImageUrlResolver.Resolve`, `ErrorHintProvider.GetHint`). DiscDB image base URL is a
  `const` for now; will move to options when config lands (Session 14).
- 2026-06-25 (S1): DiscDB GraphQL shapes (`DiscDbMediaItem/Release/Disc/Title/Item/Track`) are
  strongly typed and reused for the synthetic Amazon/Label releases (props nullable/settable so
  both JSON deserialization and synthetic construction work). `ReleaseResult.ImageUrl` is settable
  (Amazon bridge backfills it).
- 2026-06-25 (S4): Split Session 4/5 by dependency. `Get-DiscTitleMapping` calls `New-MappedTitle`
  → `Get-OutputFileName` (the namer), so only the standalone matcher (`Find-LocalTitleMatch`)
  landed in S4; the mapping orchestrator + resolution-dedup helpers moved to S5 with the namer so
  the full `Test-TitleMapping.ps1` can be ported end-to-end there. (Plan's S4 line range was
  approximate.)
- 2026-06-25 (S5): The interactive `Resolve-MainFeaturePolicy` (Read-Host) is UI-layer, not ported.
  The resolution-dedup policy + max-rank are passed into `TitleMapper.GetDiscTitleMapping` as
  parameters (`MainFeaturePolicy?`, `int`) instead of side-channel fields on the release object;
  `ResolutionRanker.DetectMainFeatureDuplication` supplies the max-rank. The scan/UI layer
  (Session 9) will detect → resolve policy → call the mapper per disc.
- 2026-06-25 (S6): Infrastructure now references `Microsoft.Extensions.DependencyInjection.Abstractions`
  10.0.0 (for the `AddRiparrInfrastructure` DI extension). Options are bound by the host
  (`Program.cs`), keeping Infra package-light; Session 7's real impls will add
  `Microsoft.Extensions.Options` for `IOptions<RiparrOptions>`. DI registers `Null*` for all four
  abstractions in degraded mode.
- 2026-06-25 (S6): **Build/run gotcha** — `dotnet test app/Riparr.slnx` builds Core+Infra+Tests but
  NOT `Riparr.Web` (Tests don't reference Web). Always `dotnet build app/src/Riparr.Web` before
  `dotnet run --no-build`, or run without `--no-build`. Also: `dotnet run` spawns a child app
  process; `Stop-Process` on the launcher PID can orphan it — kill the PID listening on the port.
- 2026-06-25 (S7): Infra added `System.Management` (CIM `Win32_CDROMDrive`) + `Microsoft.Extensions.Options`.
  Eject uses `IOCTL_STORAGE_EJECT_MEDIA` P/Invoke (no COM). `WindowsDriveService` is
  `[SupportedOSPlatform("windows")]`; registered only under `OperatingSystem.IsWindows()`. Drive
  index = position after sort-by-letter (assumed == MakeMKV `disc:N`, as in the PS script).
- 2026-06-25 (S7): `MakeMkvCliClient.RipTitleAsync` throws `NotImplementedException` until Session 11.
- 2026-06-25 (S7): `Riparr.Cli` now has a real `scan [driveIndex]` command (manual `ServiceCollection`
  + `Options.Create`, no Hosting) — the planned headless harness; used to live-verify the scan path.
  Test box: MakeMKV 1.18.2 at the default path, Pioneer BD-RW at D:.
- 2026-06-25 (S8): **DiscDB JSON gotchas** (cost a debug cycle) — (1) DiscDB returns `id` as Int64,
  so `DiscDb*.Id` changed `string?` → `long?`; (2) DiscDB returns title-level `season`/`episode` as
  *strings* (often `""`), which broke `int?` deserialization — added lenient `int?`/`long?` JSON
  converters in `DiscDb/LenientNumericConverters.cs`, registered in the client's `JsonOptions`. The
  swallow-and-degrade `catch` hid both as "not found" → resolver fell through to Amazon; surface
  exceptions when debugging the resolver.
- 2026-06-25 (S8): `IDiscDbClient`/`IAmazonScraper` registered via `AddHttpClient` (typed clients,
  30s timeout; browser UA on the Amazon client). `NullDiscDbClient`/`NullAmazonScraper` are now
  unused by DI but kept for tests/degraded scenarios. Content-hash tier confirmed still degrades;
  UPC tier works live. `Get-ReleaseInfo`'s unused `$ASIN` param was dropped from `ResolveAsync`.
- 2026-06-25 (S8): `Riparr.Cli resolve <UPC>` added. Verified against UPCs harvested live from the
  DiscDB API (e.g. 032429244482, 786936795271).
- 2026-06-25 (S9): **Single-disc scan applies NO cross-disc dedup policy.** Defaulting to HighestOnly
  wrongly dropped the inserted Blu-ray's main feature because the release also has a UHD disc
  (higher rank). The dedup is correct only when ripping a whole multi-disc release at once → moved to
  the Phase 5 multi-disc queue. `ScanService` calls `GetDiscTitleMapping` with no policy.
  `ResolutionRanker` stays unused by the scan path for now (kept for the queue).
- 2026-06-25 (S9): Disc→DiscDB-disc selection works via the **contentHash field comparison** inside
  `GetDiscTitleMapping` (local hash vs each release disc's stored `contentHash`) — this is a *local*
  compare, distinct from the broken server-side content-hash *query*. Live: matched BD disc index 1
  of the Willy Wonka release even though `discIndex` arg was 0.
- 2026-06-25 (S9): Added `MappedTitle.MatchTier` (threaded `TitleMatch.Tier` through
  `NewMappedTitle`) for the Review grid. `ScanResult`/`ScanTitle` DTOs in Core. Removed the template
  `Counter`/`Weather` pages; `/` is now the Scan page, nav = Scan + Health. `Riparr.Cli mvp <UPC>`
  runs the exact `ScanService` the UI uses.
- 2026-06-25 (S10): The PS script never parsed `PRGV/PRGC/PRGT` (progress just streamed to console),
  so `MakeMkvProgressParser` is new, built from the robot format: `PRGV:current,total,max` →
  percentages (guard max=0), `PRGC:code,id,"name"` → current-op. The worker is wired to consume
  `IMakeMkvClient.RipTitleAsync` (still NotImplemented until S11); S11's real `RipTitleAsync` is what
  feeds stdout through the parser. Infra added Hosting.Abstractions + Logging.Abstractions.
  Worker registered via `AddHostedService` — idles on the empty channel; UI enqueue is Session 12.
- 2026-06-25 (S11): `RipTitleAsync` streams `makemkvcon ... mkv` stdout through `MakeMkvProgressParser`
  (async iterator, drains stderr, kills on cancel, throws on non-zero exit). The worker owns the
  post-rip rename ("newest *.mkv" → resolved name, `FileUnlocker` polling, collision-safe via
  `OutputPathBuilder.NonColliding` — note: PS *skipped* on collision; we append " (N)" to avoid
  leaving `title00.mkv`) + metadata (`DiscMetadataWriter`) + `front.jpg` (via `IHttpClientFactory`) +
  best-effort eject. `RipJob` carries `RawMakeMkvOutput`/`CoverUrl`/`DiscInfo`; `ScanResult` gained
  `DiscInfo`+`RawMakeMkvOutput` so `RipJobFactory` can build a complete job from one scan.
  `FileNameSanitizer.SanitizePathSegment` (illegal→`_`, keeps spaces) for folder names.
  `Riparr.Cli rip <UPC> <title>` starts the hosted worker + enqueues; verified a real 100MB rip.
- 2026-06-25 (S12): `RipJob.Cancellation` (CTS) linked with the worker's stopping token; UI Cancel →
  `RipTitleAsync` token cancels → child process killed. Home.razor adds Ripping/Done states (progress
  bars poll `IRipJobStore` every 500ms via a background task + `InvokeAsync(StateHasChanged)`; the
  component is `IDisposable` to stop polling). `/jobs` page auto-refreshes. UI rendering verified via
  HTTP (pages 200); the end-to-end rip path itself is the CLI-proven backend (browser click-through
  not automatable here — browsers are read-tier for computer-use). **Phase 3 complete.**
- 2026-06-25 (S18): `IReleaseCache` (singleton `InMemoryReleaseCache`) indexes a resolved release under
  the lookup UPC **and** the release's own UPC/ASIN (ASIN case-insensitive); `ReleaseResolver` gained an
  **optional** `IReleaseCache? cache = null` 4th ctor arg (keeps the 6 existing resolver-test call sites
  compiling) — checks the cache first, caches any non-null result, with the prior body moved to
  `ResolveUncachedAsync`. So scanning disc 2 of a set with the same UPC is a cache hit (no DiscDB/Amazon
  re-query) and each disc still maps against the same disc list via `TitleMapper`'s contentHash compare.
  **Deliberately NO automatic cross-disc main-feature dedup:** the plan listed it here, but S9 established
  it's only safe when ripping a whole release at once — this UI inserts/rips one disc at a time, so
  HighestOnly would wrongly drop a lower-res disc's main feature. Left to manual keep/skip. UI: added
  `ScanResult.DiscCount`; Review header shows "Disc set: N discs — matched #i"; the Done screen shows a
  "Scan next disc" button + hint when `DiscCount > 1` (both it and "Scan another" call `Reset`, which
  preserves the typed UPC, so the re-scan hits the cache).
- 2026-06-25 (S17): History is **separate from the live job store** — `RipJob` is a runtime object
  (owns a `CancellationTokenSource`, mutating `Progress`), so `IRipHistoryStore` persists a flat
  `RipHistoryEntry` snapshot (titles serialized to a JSON column) keyed by job id (`INSERT OR REPLACE`).
  `InMemoryRipJobStore` still backs the live queue; the worker calls `history.RecordAsync(job)` once a
  job reaches terminal state (best-effort, wrapped in try/catch). `SqliteRipHistoryStore` uses
  **Microsoft.Data.Sqlite** (no EF Core), opens a connection per call, DB at
  `{DataPath}/riparr-history.db`. New `RiparrOptions.DataPath` (default `data`, resolved via
  `Path.GetFullPath`) is the shared app-state dir (also where S16's settings file lives); set
  `Riparr__DataPath=/config` + map a volume to persist in Docker. **CLI fix:** S16 made infra need
  `IOptionsMonitor`, but the CLI registered only `IOptions` (`Options.Create`) → would fail at runtime;
  switched it to `services.AddOptions<RiparrOptions>()` which wires IOptions+IOptionsMonitor+Snapshot.
  Gotcha: `EnsureSchema()` must call `conn.Open()` (the async paths use `OpenAsync`; the sync ctor path
  didn't) — caught by the new tests. **Known warning:** NU1903 on `SQLitePCLRaw.lib.e_sqlite3` 2.1.11 —
  that's the latest published version (nothing to bump to); surface is a local-only history DB.
- 2026-06-25 (S16): Settings persistence uses a **writable overrides file** `data/riparr-settings.json`
  (`SettingsService.ResolvePath`), added in `Program.cs` via `AddJsonFile(reloadOnChange: true)` as the
  **last/highest-precedence** source — so the UI is authoritative over appsettings + env (intentional
  for a personal app; in Docker map a volume to `/app/data` to persist). Saving writes
  `{ "Riparr": <options> }` and `reloadOnChange` triggers `IOptionsMonitor`. Switched all option
  consumers from `IOptions` (ctor snapshot) to `IOptionsMonitor` reading `.CurrentValue` at use:
  `MakeMkvCliClient`, `ScanService`, `RipJobWorker`, `DiscDbGraphQlClient`, `SessionState` (output base
  now resolved per-enqueue). Tests build these directly, so added `TestOptionsMonitor.Of(...)` helper.
  Razor gotcha: a page named `Settings.razor` can't `@inject SettingsService Settings` (member ==
  enclosing type) → injected as `SettingsSvc`. `app/**/data/` gitignored. Live-verified page renders 200.
- 2026-06-25 (S15): `app/unraid/riparr.xml` is a standard CA `<Container version="2">` template.
  Device passthrough goes in `ExtraParams` (`--device=/dev/sr0`) rather than a `Type="Device"` config
  — simplest CA form; change the node if the host's drive isn't `sr0`. `Privileged=false` (the
  entrypoint only needs the device + group access, not full privilege). `/output` defaults to the
  `/mnt/user/Media` share; PUID/PGID default to Unraid's 99:100 (nobody:users). Repo/Registry/Support/
  Project/Icon/TemplateURL are **placeholders** (`github.com/rukas/riparr`, no git remote set yet) —
  swap them when the image is published. Icon PNG referenced but not committed. **Phase 4 done.**
- 2026-06-25 (S14): **Docker build context = `app/`** (`docker build -f app/Dockerfile app`), targets
  **linux/amd64** only (MakeMKV binaries are arch-specific). 3 stages: (1) `sdk:10.0` restores the Web
  graph only (Core+Infra; Cli/Tests excluded) and `dotnet publish`; (2) **MakeMKV builder is based on
  the same `aspnet:10.0` image** as the runtime — deliberate, so `makemkvcon`'s linked lib versions
  (ssl/expat/avcodec) match what apt installs at runtime; oss compiled `--disable-gui` (headless, no
  Qt), bin's `make install` pre-accepts the EULA via `tmp/eula_accepted`; (3) runtime copies
  `makemkvcon` + `libmakemkv.so*`/`libdriveio.so*` + `/usr/share/MakeMKV`, runs `ldconfig`, installs
  `libavcodec-extra`/`libssl3`/`libexpat1`/`eject`/`gosu`. `MAKEMKV_VERSION` is an `ARG` (default
  `1.18.1`) — **bump to the current MakeMKV version on first real build** (download URL is
  makemkv.com/download/makemkv-{oss,bin}-VERSION.tar.gz). No code change needed for config: ASP.NET's
  default env-var provider already binds `Riparr__MakeMkv__ExecutablePath=/usr/bin/makemkvcon` +
  `Riparr__Output__BasePath=/output`. `docker-entrypoint.sh` creates a user/group at PUID:PGID
  (Unraid default 99:100), `umask`, chowns `/output`, grants the runtime user rw on `/dev/sr*`, then
  `exec gosu` into `dotnet Riparr.Web.dll`. **Unverified on this Windows box** (no Docker + MakeMKV
  EULA/network) — first real build happens on the Linux/Unraid host, same as the plan expects.
- 2026-06-25 (S13): `WindowsDriveService`'s disc-structure read was extracted to a shared
  `DiscStructureReader.ReadFromRoot(root)` (Infra/Drives) so Windows (root = drive letter) and Linux
  (root = mount point) probe identically; it now matches extensions **case-insensitively** (Linux FS
  is case-sensitive, so a literal `*.VOB` glob would miss lowercased files) — a superset of the prior
  Windows behavior. `LinuxDriveService` is `[SupportedOSPlatform("linux")]`, registered only under
  `OperatingSystem.IsLinux()`. Drive enumeration globs `/dev/sr\d+`, **orders by the numeric suffix**
  (so `sr10` sorts after `sr2`, not lexically) → index = MakeMKV `disc:N`; description read
  best-effort from `/sys/block/srN/device/model`. Hashing needs the disc **mounted**:
  `LinuxMountTable.FindMountPoint` parses `/proc/mounts` (handles `\040`-style octal escapes, last
  mount wins) → `DiscStructureReader`; unmounted disc → null (degrades to non-hash resolution, same
  as a missing structure). Eject = `CDROMEJECT` (0x5309) ioctl via libc P/Invoke, falling back to the
  `eject` command — best-effort/silent like the Windows IOCTL path. Only the pure parts are unit-
  tested here; `/dev` enumeration + ioctl need a real Linux host (Session 14 Docker).
- 2026-06-25 (fix): Scan/rip flow state was component-local in `Home.razor`, so navigating to `/jobs`
  mid-scan disposed the component and lost the scan (and the scan ran on the component too). Moved it
  to a **circuit-scoped `SessionState`** service (`Riparr.Web/Services`) that runs the scan
  fire-and-forget and raises `Changed`; `Home`/`Jobs` subscribe. Survives navigation; `/jobs` shows a
  "scanning…" banner. Also: `.gitignore` `Output/*`→`Output/` so the web app's `app/src/Riparr.Web/Output`
  rips are ignored (they confirmed the UI rip works end-to-end).
