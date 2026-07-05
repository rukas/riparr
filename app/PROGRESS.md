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

**Session 28 (Audio/subtitle track selection) is complete + hardware-verified.** Build (0 warnings) +
315 tests green; verified end-to-end on a real "Project X" Blu-ray. **Real-hardware testing forced a
redesign:** the original exact-per-track selection strings (ordinal `N`/`!N` tokens) select *nothing* on
real MakeMKV — the `N` token isn't a positional selector, and derived streams (audio cores, forced subs)
aren't independently addressable via the CLI at all. makemkvcon's selection string is **type + language**
granular only (arbitrary per-track is a MakeMKV-GUI-only capability). Per the user's decision, track
selection is now **by language**: pick which audio/subtitle languages to keep; every track of a kept
language comes along. Proven on hardware: `-sel:all,+sel:video,+sel:attachment,+sel:(audio&(eng))` keeps
English audio + drops foreign, `(eng|por)` OR keeps both. Future optional work:
REST endpoints, richer TV handling, auth, an optional one-time importer from the old
`riparr-history.db`/`riparr-contributions.db` into `riparr-releases.db`, and (from S26) an optional
plain-http stream URL variant if VLC's self-signed-cert prompt annoys under https deployments.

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
| 20 | Contribute to TheDiscDB (UI) | [x] |
| 21 | Resumable contribution drafts | [x] | Rethought contribution workflow: scan → persist durable SQLite draft → rip-to-identify (title-number filenames in `_identify/` staging) → name titles on `/contributions` page after watching → submit hand-off. `ContributionDraft`/`ContributionDraftDisc`/`ContributionDraftTitle` models; `IContributionDraftStore`+`SqliteContributionDraftStore` (mirrors history store); `ContributionPlanBuilder.BuildFromDraft`; `RipJobFactory.Create(identifyMode:true)`; `SessionState` wired to store (upsert on StartContributionAsync, write identify paths on rip completion, LoadDraftForSubmissionAsync for Contributions page); Review grid "Identify?" checkbox + "Rip to identify" button; new `/contributions` page (list + inline disc/title editor + submit → navigates to ContributionPanel). 153 tests green | Assisted hand-off (no API key — keys are admin-only): app automates the one **anonymous** step (POST raw log to `/api/contribute/{cid}/discs/{did}/logs`) and hands create/identify to the user's logged-in browser with copy-ready values. `ContributionOptions.BaseUrl`; enriched `ScanResult` (Upc/Asin/Region/Locale/ReleaseTitle/Slug) + `ScanTitle` (Season/Episode); `IDiscDbContributionClient`+`DiscDbContributionClient`; `ContributionLogTarget` (parse pasted URL/ids); `ContributionPlanBuilder` (+`ContributionPlan`/`ContributionItem`, discNN-summary text). UI: "Scan to contribute" (Idle, no-rip), "Contribute to TheDiscDB" (Review + Done), `ContributionPanel` 4-step stepper. **Multi-disc:** `ContributionDiscNumber` + "Add another disc" loop (re-scan next disc into the same contribution; step 1 collapses after disc 1; multi-disc hint when `DiscCount > 1`). **Live UPC check:** Idle UPC field debounce-queries `IDiscDbClient.GetByUpcAsync`; if the release already exists, "Scan to contribute" is greyed out. Step-1 fields mirror TheDiscDB's form order (incl. Release Date + Release Slug). **Contribute Review grid** reuses the rip Review table but, in contribute mode, makes **DiscDB name** the editable column (→ `DiscDbNameOverride`, fed into the plan) and drops the Destination + Match columns. New tests → 133 green; pages 200 live |
| 22 | Two-track rip flow + unified Release | [x] | Rethought the rip flow around **match status** as the primary fork, and unified storage into one persistent `Release` entity. **Track A (matched DiscDB):** confident, rip-only, authoritative disc count, multi-disc checklist, no contribute. **Track B (unmatched):** largest-title default-kept, editable names, explicit "part of a set" toggle (shared folder), contribute after ripping. Removed the no-rip "Scan to contribute" mode + `ContributeOnly`. New `Riparr.Core.Releases` (`Release`/`ReleaseDisc`/`ReleaseTitle`) + `IReleaseStore`/`SqliteReleaseStore` (`riparr-releases.db`) is the single system of record — rip history + contributions are now views of it; **deleted** `IRipHistoryStore`/`SqliteRipHistoryStore`, `RipHistory*`, `IContributionDraftStore`/`SqliteContributionDraftStore`, `ContributionDraft*`, and `DiscMetadataWriter` (no more on-disk `makemkv_output.txt`/`disc_summary.txt`/`title_mapping.csv`; cover `front.jpg` kept). New pure `RipSetPlanner.AssignDiscNumber` fixes the always-disc-0 bug; `RipJobFactory` slimmed to a dumb builder taking authoritative `RipJobContext` (kills the count-clobber bug). Worker writes rip results back onto the `Release`. 167 tests green |
| 23 | Release-store hardening + rip-now-contribute-later | [x] | Fixed the 10 verified S22 review findings + 2 UX changes. **Single write owner:** new `IReleaseStore.UpdateAsync(id, mutate)` does an atomic read-modify-write serialized by a `SemaphoreSlim` (store); every mutation of an *existing* release (worker `RecordReleaseAsync`, `SessionState.EnqueueAsync`/`UploadContributionLogsAsync`/scan-merge, `Contributions.SaveReleaseAsync`) now re-applies just its intent onto the fresh copy so a stale whole-row upsert can't clobber the worker's rip writes; `UpsertAsync` is create-only. **Scan-merge extracted** to pure `Riparr.Core.Releases.ReleaseScanMerger` (`CanAccept` hint check + `Merge`): foreign disc no longer merged into the carried release (fork unless known-disc / both-unidentified / matching identity); identified re-scan now *overwrites* identity (DiscDB authoritative) while unidentified stays first-write-wins; re-scan preserves the user's saved naming (DiscDbName/Type/Season/Episode/Included/OutputFileName) + keeps the existing disc number. **Naming lifecycle:** `SyncReviewStateToDisc` no longer stamps `DiscDbName` (naming happens on /contributions). **Worker:** cancel normalizes Running/Queued titles → Canceled (no stuck "Ripping"); `ApplyRipResults` gains a `discNumber` fallback + `ScanService` synthesizes a `mkv:`-prefixed structure pseudo-hash when the on-disc hash is empty (rip results no longer dropped / discs duplicated). **Rip enqueue:** identify mode folded into `RipJobContext.IdentifyMode`+`RipJob.IdentifyMode` (retry re-enqueues in the same mode; dead `_identifyMode` removed); set-folder name sanitized via `FileNameSanitizer.SanitizePathSegment`. **UX:** removed both scan-page "Contribute to TheDiscDB" buttons + `StartContributionAsync`; added a "Done scanning" button + "name from the Contributions tab" hint; renamed "Add another disc to this release". **Cleanup:** deleted `ContributionPlanBuilder.Build(ScanResult,…)` + dead `RipJob.RawMakeMkvOutput`; `MockMakeMkvClient` uses `DurationParser`; extracted `EnterContribution`. New tests: `ReleaseScanMergerTests`, structure-hash + `UpdateAsync` + `ApplyRipResults`-fallback tests. |
| 24 | Six UX/bug fixes | [x] | (1) Rip status shows per-title **Length + Size** (`RipJobTitle.Duration`/`DisplaySize` populated by `RipJobFactory`; columns on Home ripping table + Rips details). (2) **Per-disc subfolders** for multi-disc sets: unidentified/identify rips of a set (`DiscNumber` + set toggle or `DiscCount>1`) go to `…/Set Folder/Disc NN/`, fixing the cross-disc `Title_00 (2).mkv` collision; matched rips stay flat (library layout). (3) **DVD-as-Blu-ray fix + full format detection**: `ScanResult.DiscFormat` falls back to the physical `DiscStructure.MediaType`, and `DiscStructureReader` now reads the `BDMV/index.bdmv` 8-byte header — `INDX0300` (BDMV spec v3, UHD-only) → new `DiscMediaType.UhdBluRay` → "4K UHD" — so all three formats (DVD/BD/UHD) are detected definitively; Review screen gains a Track-B **Disc format** select (`SessionState.DiscFormat`, applied on enqueue). `ReleaseScanMerger`: a *detected* format always wins on (re-)scan (corrects stale wrong guesses stored by older builds); the saved value (incl. user corrections) survives only when detection was unavailable. (4) Contributions page: **disc name input + format select** per disc (merged via `MergeUserEdits`). (5) Contributions page: **Remove/Restore per title** (soft `Included` flip, excluded rows greyed/disabled, submit requires ≥1 included title). (6) Removed the template About link from `MainLayout`. 186 tests green; verified live in mock mode (2-disc set → Disc 01/Disc 02, format override persisted, rename/remove persisted across reload) |
| 25 | TheDiscDb slug conventions | [x] | Slug defaults now follow [TheDiscDb discussion #59](https://github.com/orgs/TheDiscDb/discussions/59): release slug `year-disctype-countrycode` (e.g. `2010-bd-us`), disc slug `disctype-sXXdYY` for TV (e.g. `bd-s01d01`), with `bd`/`4k`/`dvd` codes (`ContributionPlanBuilder.FormatCode`/`BuildDiscSlug`/`BuildReleaseSlug`/`DiscSeason`). **Slug semantics changed to "stored = DiscDB-provided or user-entered; blank = derive default at plan-build time"**: the three `Slugify(format)` auto-writes (merger, `SessionState` enqueue, Contributions save) are gone; legacy bare-format slugs (`blu-ray`/`4k-uhd`/`dvd`) are normalized to blank on merge + page load (`IsLegacyAutoSlug`). Country comes from the locale region subtag or 2-letter region code — unknowable for new contributions, so the common default is `{year}-{code}` and the field is editable. Matched discs now carry DiscDB's real disc slug (`slug` added to the GraphQL disc selection — verified present via live introspection — + `DiscDbDisc.Slug` + `ScanResult.DiscSlug`). Contributions page: **Release slug + per-disc Slug inputs** (placeholder shows the derived default live, e.g. season entry flips it to `dvd-s01d01`; save normalizes via `Slugify`, blank persists null). **In-UI documentation + advisory validation:** collapsed `<details>` "TheDiscDB naming conventions" block on /contributions (slug shapes, format codes, link to discussion #59; one muted line until expanded); `IsConventionReleaseSlug`/`IsConventionDiscSlug` (Core, regex) drive **warn-only** feedback — `border-warning` + hint text/⚠ tooltip on unconventional non-blank slugs (never blocks: the site accepts any slug); ContributionPanel step 1 links the conventions. **Title naming conventions** (derived from the live catalogue via GraphQL — Blade Runner/BvS/LotR/Kingdom of Heaven/Band of Brothers): main feature = exact movie title, multiple cuts append the cut in parens (`Kingdom of Heaven (Director's Cut)`, `… (Theatrical)`, `… (Extended Edition)`); TV episode = bare episode title (Season/Episode fields carry the numbers); extras = Title Case disc-menu name — documented in the same details block, and the per-title Name input gets a **Type-aware placeholder + tooltip** (`NamePlaceholder`/`NameHint`). **Type select realigned to the catalogue's itemType vocabulary** (~4.5k titles sampled: MainMovie/Episode/Extra/DeletedScene/Trailer/Featurette/Interview/Short/Other): our invented `TVEpisode` → `Episode` (normalized on page load), `BehindTheScenes` dropped (0 upstream uses; unknown stored values keep a fallback option). **Movie vs TV (`Release.MediaType`)**: DiscDB matches carry authoritative `MediaItem.Type`; Amazon/label-resolved releases get a narrow title heuristic (`MediaTypeDetector.GuessFromTitle` — season/series/miniseries/`S\d\d` markers, underscore-normalized for volume labels; deliberately conservative so movie box sets don't mis-tag); user-correctable via a **Movie / TV series select** on /contributions (identity rules: identified overwrites, unidentified first-write-wins). `Release.IsSeries` falls back to "any title has a season" for pre-MediaType rows (and the page seeds the select from that on load). **Season/Episode columns + the Episode type option render only for TV releases** (a stored Episode type keeps its fallback option), and the sXXdYY disc-slug form is gated on `IsSeries` — a movie disc with stray Season values still defaults to `bd`/`bd-d02`. Store: additive `MediaType TEXT` column with try/catch ALTER migration (+ old-schema-DB test). **Multi-cut edition fix (Plex `{edition-…}` tags):** the old TitleMapper edition branch keyed on empty `ItemType` (a PS-era data shape the GraphQL API never produces), so a matched disc with two cuts (both `MainMovie`, e.g. This Is 40 theatrical+unrated) rendered identical filenames → " (2)" collision, no edition tags. New `EditionExtractor.FromTitleName` lifts the community convention's parenthetical (`"This Is 40 (Unrated)"` vs media title, punctuation-loose compare for DiscDB's colon-stripped names) into the `{Edition}` token → `This Is 40 (2012) {edition-Unrated}.mkv` with the movie title kept clean; the bare-titled cut stays untagged (Plex default edition — no "Theatrical" guessing); resolution tagging (`{edition-4K}`) is the fallback. `SanitizeEdition` modernized: spaces survive (Plex shows edition text verbatim; all-underscore form belonged to the old underscore scheme), braces stripped. UI callouts: conventions block explains the contribution `(Cut)` never leaks into library filenames; Settings naming help documents both `{Edition}` sources. Settings naming split into **Movies / TV series subsections, each with its own live preview box** (shared token help stays at the section top). 259 tests green (extractor + sanitizer theories, two-cut mapping end-to-end). 229 tests green (new: FormatCode/BuildDiscSlug/BuildReleaseSlug/DiscSeason + convention-validator theories, legacy-slug + DiscDB-slug merge cases); click-verified live in mock mode (placeholders, persistence round-trip, clear-restores-default, warnings appear/clear) |
| 26 | Play in VLC | [x] | Completed rips are playable in VLC, local or LAN. New `MediaEndpoints` (Riparr.Web/Endpoints): `GET /api/media/{releaseId:guid}/{disc:int}/{title:int}` streams the .mkv via `Results.File(..., enableRangeProcessing: true)` (VLC seeks by byte-range; zero buffering — flat memory streaming a 19.5 GB file, 3.5 ms seek to an 18 GB offset), and `…/playlist.m3u` returns a one-line M3U (absolute URL from `Request.Scheme`/`Host`, so it carries whatever host the browser used) as an `attachment` — clicking downloads it and the OS opens VLC. Titles resolved by id/disc-number/title-index through `IReleaseStore.GetAsync` (no client paths → no traversal); 404 unless Completed + `OutputPath` exists on disk (deleted/imported files 404 cleanly, verified vs a vacated UNC share). UI is a shared `MediaLinks` component (Components/Pages): compact ▶ (m3u anchor, `data-enhance-nav="false"` so Blazor doesn't intercept the download) + ⧉ copy-URL (`Nav.BaseUri` + clipboard JS interop, readonly-input fallback when the clipboard API is unavailable) icons right after the file name — on **/contributions** per ripped title (the watch-to-identify flow is where playback matters most) and on the Rips details rows. The component renders nothing until a `File.Exists` check passes (run via `Task.Run` off the circuit thread — unreachable UNC paths block — and re-checked only when the path changes, since Rips re-renders every second), so moved/imported rips never show dead links. `/api/media` group carries `SkipStatusCodePagesAttribute` so API 404s stay plain 404s for VLC instead of re-executing into the Blazor Not Found HTML page. Live-verified against a real 19.47 GB BD rip (206 + Content-Range, playlist body, plain-404 paths, icons on both pages). 259 tests green. **Gotcha rediscovered:** `data/riparr-settings.json` loads last and beats CLI args — launch.json's `--Riparr:Mock:Enabled=true` was silently overridden to real mode |
| 27 | Promote to library + split output roots | [x] | **Three output roots replace `Output.BasePath`**: `Output.MoviesPath`/`SeriesPath` (the folders Plex watches; default `Output/Movies`/`Output/TV`, Docker `/movies`/`/tv`) + `Output.IdentifyPath` (identify staging; default `Output/_identify`, Docker `/identify`). Routing lives in the caller now (`SessionState.ResolveOutputRoot`, CLI same): identify → staging root, matched → movie/TV root by `IsSeries`; `RipJobFactory` no longer injects an `_identify` prefix. **Library roots are never auto-created** — rip enqueue, promote, and the CLI refuse with "library folder not found" (Settings shows an inline warning); staging auto-creates. Settings page has the three fields; Dockerfile/entrypoint/unraid template updated to the three mounts. **Track B is identify-only**: the unmatched Review's regular "Rip" button + `RipToIdentifyAsync` are gone (one "Rip (N)" button; `EnqueueAsync` derives `identifyMode = !Identified`, so retry stays in mode by construction); the editable per-title Name column dropped (naming happens on /contributions) — unnamed files can never land in the Plex roots. **Promote to library** (/contributions, per release, all-or-nothing, independent of TheDiscDB submission): pure `PromotionPlanner` (Core/Promotion) builds staged→library moves via `MediaNamer` from synthetic DiscDB shapes (user-corrected Title/Year/MediaType recompute `MediaFolder`; `"Episode"`→`"episode"` type map; `EditionExtractor` lifts the "(Cut)" convention into `{edition-…}`; intra-plan " (N)" dedup for multi-disc flat-merge; blockers: unnamed included titles, Series Episode without S/E, blank title; excluded titles' staged files → cleanup; already-in-library titles drop out → idempotent re-runs; legacy `{Base}/_identify` paths still count as staged). `PromotionService` (Infra/Promotion, DI singleton, mock-mode friendly) replans from the store, moves behind `Task.Run` (`NonColliding` + `CreateDirectory` merge into existing library folders; per-move try/catch keeps partial progress), persists via `UpdateAsync` (moved titles' `OutputPath` always; `OutputDirectory`/`PromotedAt` only on full success — a partial run must keep finding leftovers via staging), carries one `front.jpg` over, and deletes staged leftovers + empty dirs only on full success (every delete vetted by the planner's staged-path guard). Skipped-missing sources count as success (deleted file can't block forever; MediaLinks/endpoints already 404 dead paths). New persisted `Release.PromotedAt` (additive `ALTER` migration like MediaType; append-at-end column order). UI: per-release "Promote to library" button (render-time pure plan gates it; tooltip = problems; live destination preview from the bound edits), spinner, success/error alerts, header "Promoted" badge replaces the button. `MediaNamer.ExtraTypeMap` gained Featurette/Interview/Short. 283 tests green (planner, service incl. partial-failure/re-run/merge/missing-root, extra-suffix theories); live-verified in mock mode end-to-end (single Rip button → staged rip → name → refuse-on-missing-root → promote → file at `Movies/Mission Impossible (1996)/…`, staging emptied, play link 200 on the new path, Promoted badge, migration ran against the pre-existing DB) |
| 28 | Audio/subtitle **language** selection | [x] | Per-title audio/subtitle **language** picker + settings defaults, keeping the DiscDB best-of-both. **(Redesigned mid-session after real-hardware testing — see the decision note; the original per-track/ordinal approach was proven not to work.)** **Parse:** `MakeMkvRobotParser` reads `SINFO` stream lines (apdefs.h codes 1/2/3/4/6/7/14/19/**22**/30/40) into `LocalTrack` (on `LocalTitle.Tracks`), flag-bit helpers `IsCommentary`/`IsDescriptiveAudio`/`IsDerivedStream`/`HasEmbeddedCore`/`IsForcedSubtitle`. **Defaults:** `TrackSelectionOptions` (preferred audio langs, keep-unknown-lang; `SubtitleMode` None/Preferred/All + preferred sub langs) → pure `TrackSelector.SelectDefault` → `TrackLanguageSelection` (audio + subtitle language sets; video implicit; safety: keep the first present audio language if none preferred match). **Selection string:** pure `SelectionStringBuilder.Build(tracks, audioLangs, subLangs)` → `-sel:all,+sel:video,+sel:attachment,+sel:(audio&(eng|jpn)),+sel:(subtitle&(eng))` (`nolang` for untagged; null when no parsed tracks). Plus `Summarize` → "Audio: eng — Subtitles: eng". **Apply at rip time:** `MakeMkvSelectionSettings` writes `app_DefaultSelectionString` (Linux `~/.MakeMKV/settings.conf` via pure `MakeMkvSettingsFile.Upsert`; Windows `HKCU\Software\MakeMKV`) just before spawning and **restores the prior value in `finally`** (shared-box GUI settings untouched; registry confirmed clean after real rips). `IMakeMkvClient.RipTitleAsync` gains optional `selectionRule`; `RipJobTitle.SelectionRule`+`TrackSummary` flow factory→worker; `TrackSummary` persists on `Release.ApplyRipResults` + survives re-scan (`ReleaseScanMerger`). **UI:** `ScanTitle.Tracks` (merged `LocalTrack` + DiscDB `tracks` names — matched commentary shows "Commentary by …" — + per-track `Lang`/`LangDisplay`); `SessionState.AudioLangKeep`/`SubLangKeep` seeded per scan; `Home.razor` both review tables get a per-title ▸ expander → `TrackPicker` (per-language checkboxes, each language listing its tracks read-only with muted disc-flag markers commentary/descriptive/core/forced + DiscDB name; video always-kept note; per-title "select all"/"reset to defaults", collapsed "audio eng · subs eng"; whole-disc "Select all tracks"); Settings "Track selection" section; Docs subsection + settings row; Rips page shows the summary. `Microsoft.Win32.Registry` is in the .NET 10 framework (no package). Docker entrypoint pre-creates `/app/.MakeMKV` + exports `HOME`. New tests (SINFO parse, TrackSelector language matrix, SelectionStringBuilder language clauses/OR/nolang/null, settings.conf upsert, factory pass-through, ApplyRipResults+merger TrackSummary) → **315 green**. **Hardware-verified** on a real "Project X" BD via a new `Riparr.Cli seltest` harness (rips a title applying a rule, then ffprobe): `eng` → 1 eng audio + Portuguese subs dropped; `eng,por` → eng audio + por subs kept; registry rule restored clean after each. Mock-mode UI re-checked (per-language checkboxes seeded eng-on/fra-off, each language lists its tracks incl. the commentary/core, toggle updates the collapsed "audio eng, fra · subs eng" label). |
| 21+ | Polish (more) | [ ] | REST endpoints (declined), richer TV handling, auth — all optional |

## Decisions / notes

- 2026-07-04 (S28 redesign): **makemkvcon can only select tracks by type + language, not per-track —
  proven on real hardware, so track selection is by language.** The first cut compiled the Review
  checkboxes into "exact" selection strings using MakeMKV's ordinal `N` token
  (`+sel:(audio&eng&2&!3)`). Real rips of a "Project X" BD + ffprobe showed this **selects nothing**:
  the `N` token is not a positional selector (it's selection-count-relative, so from a `-sel:all` base
  it never matches), and **derived streams — audio cores and forced subtitles — aren't independently
  addressable via the CLI at all** (`+sel:subtitle` returned only the 6 parent subs of 12; the `forced`
  token added nothing). The MakeMKV **GUI** does arbitrary per-track selection through its API, a lever
  `makemkvcon` doesn't expose. What *does* work (ffprobe-confirmed): `+sel:(audio&(eng))` keeps English
  audio and drops foreign; `(eng|por)` OR keeps both; `subtitle&(eng)` filters subs by language. **User
  chose the language/type-only model** over an mkvmerge post-pass. So selection is now audio/subtitle
  **language** sets: every track of a kept language comes along (commentary, cores, forced subs
  included); within-language picking is documented as a GUI-only capability. The removed toggles
  (commentary/descriptive/core-dup/stereo, `SubtitleMode.ForcedOnly`) were cut because makemkvcon can't
  execute them. Lesson: **mock mode validated the UI/plumbing but could never catch this — only a real
  makemkvcon rip could**; the `seltest` CLI harness (kept) is how to re-verify grammar assumptions.
- 2026-07-04 (S28): **Track selection rides on MakeMKV's `app_DefaultSelectionString`, set per-title just
  before each rip and restored after.** Key facts + decisions: (1) `makemkvcon` has **no per-track CLI
  flag** and `--profile=x.mmcp.xml` is deprecated/unreliable
  ([forum t=31833](https://forum.makemkv.com/forum/viewtopic.php?t=31833)); the only reliable lever is the
  default selection string, read at process start from `~/.MakeMKV/settings.conf` (Linux) or
  `HKCU\Software\MakeMKV` (Windows). Riparr rips serially (one title/process), so `MakeMkvCliClient`
  snapshots the current value, writes the exact per-title rule, then **restores it in `finally`** — a
  MakeMKV GUI on the same box keeps its configured rule, and a crash mid-rip doesn't strand a foreign
  rule. Best-effort: a settings-write failure lets the rip proceed with MakeMKV's own defaults.
  (2) **[SUPERSEDED — see the S28 redesign note above.]** The first design used the selection grammar's
  ordinal `N` token for exact per-track selection (`+sel:(audio&eng&2&!3)`). Real-hardware testing proved
  the `N` token doesn't select positionally and derived streams aren't CLI-addressable, so selection is
  now by **language** (`+sel:(audio&(eng|jpn))`, `+sel:(subtitle&(eng))`; `nolang` for untagged). (3) The
  SINFO stream attributes (commentary/core/forced flag bits, codec,
  channels, language) were already in every raw log but unparsed — parsing them locally means **track
  data needs no DiscDB match**; DiscDB's catalogued `tracks` (already fetched) only *enrich* the UI with
  human names (e.g. a commentary the disc doesn't label). So the feature is the requested best-of-both:
  MakeMKV-style checkboxes seeded by settings defaults, DiscDB names when matched, contribution
  unaffected (the server re-parses the raw log). (4) `Microsoft.Win32.Registry` is part of the **.NET 10
  shared framework** — no NuGet package (the 5.0.0 ref tripped NU1510 and was removed). Docker: the
  runtime user's `$HOME` (=`/app`) needs a writable `.MakeMKV`, so `docker-entrypoint.sh` pre-creates +
  chowns it and exports `HOME`.
- 2026-07-04: **UPC is now required to scan.** Riparr is built around TheDiscDB, so the scan form
  (`Home.razor`) no longer treats the UPC as optional: the field is marked required (`*`), shows a
  Bootstrap `is-invalid` state + feedback once non-empty-but-invalid, and the "Scan disc" button is
  disabled until a valid 12/13-digit barcode is entered (`UpcValid`). `SessionState.BeginScan` also
  guards defensively (empty UPC → `Phase.Error`) so a scan can never start without one. **Track B is
  unchanged** — a valid UPC that isn't in TheDiscDB still falls through to the unidentified/identify
  flow (that's how new releases get contributed). CLI unchanged: `mvp`/`rip` already require a UPC;
  `scan`/`gen-mock` are raw/dev-capture tools where a UPC is intentionally optional.
- 2026-07-03 (S27): **Files reach the Plex-watched folders exactly two ways: a matched Track-A rip, or an
  explicit Promote of named identify rips.** Product decisions captured from the user: (1) `Output.BasePath`
  is gone — `MoviesPath` + `SeriesPath` are the real library roots Plex watches and `IdentifyPath` is a
  separate temp staging setting; the library roots must pre-exist (existence is checked before every write
  path; roots are never auto-created so a typo'd Settings path can't silently grow a library Plex never
  sees). (2) **Track B lost its regular rip mode** — every unmatched rip is an identify rip, funneling the
  user through /contributions (name after watching → optional contribute → promote). (3) **Promote to
  library** is per-release all-or-nothing, independent of TheDiscDB submission, and on full success deletes
  excluded titles' staged files + empty staging dirs. Implementation invariants worth keeping: promotion
  state is the persisted `Release.PromotedAt` (path-sniffing can't tell "promoted" from "never staged");
  `disc.OutputDirectory` is repointed only on *full* success so a partial run's leftovers stay reachable
  through staging on re-run; the planner is pure (Core) with an injectable file-exists probe so the same
  code gates the button at render time and plans the real run.
- 2026-07-01 (S23): **One write owner for the `Release` aggregate; scan-merge is pure + testable; identify
  mode rides on the job context; contribution naming/submission is a Contributions-tab action.** Four decisions
  worth remembering: (1) **`IReleaseStore.UpdateAsync(id, mutate)`** is the only sanctioned way to change an
  *existing* release — an atomic read-modify-write serialized by a single `SemaphoreSlim` in `SqliteReleaseStore`
  (single-process app, so that's sufficient). Every owner (rip worker, `SessionState`, the Contributions page)
  now re-reads the freshest copy and re-applies *only its own intent* (locating the disc by content hash, copying
  only its fields), instead of persisting a whole in-memory copy that could erase another owner's writes. This is
  the root fix for the "worker's rip results silently erased" class of bug — `UpsertAsync` is now create-only.
  (2) The scan→release merge moved out of `SessionState` into pure `Riparr.Core.Releases.ReleaseScanMerger`
  (`CanAccept` + `Merge`) so it's unit-testable; the carried `CurrentRelease` is only a **hint** (accepted only for
  a known-disc re-scan, two-unidentified "add another disc", or a matching-identity match — else fork), an
  identified scan is **authoritative** over identity (overwrites, so a matched re-scan corrects an earlier
  unmatched guess), and a re-scan **preserves the user's saved naming + the existing disc number**. (3) Identify
  mode is a property of the rip (`RipJobContext.IdentifyMode` → `RipJob.IdentifyMode`), not a `SessionState`
  side-channel field — so a retry re-enqueues in the same mode and never writes an identify rip into the real
  library. (4) The scan page is scan/rip only: the "Contribute to TheDiscDB" buttons + `StartContributionAsync`
  are gone; a freshly ripped unmatched release reads "Needs naming" on /contributions (because `DiscDbName` is no
  longer stamped from the rip name) until the user actually names titles there and submits per-disc. Also: an
  unreadable disc structure (empty content hash) now falls back to a `mkv:`-prefixed structure pseudo-hash
  (`DiscContentHasher.ComputeStructureHash`) so rip write-back still finds the disc and a re-scan doesn't duplicate it.
- 2026-06-28 (S22): **Match status is the primary fork; one `Release` entity is the system of record.**
  The flow had grown confusing because two multi-disc mechanisms ran at once (DiscDB-driven `DiscCount`
  vs a manual `_sessionReleaseKey`/`_sessionDiscNumber` override + history back-patch) and metadata was
  scattered across three homes (on-disk files, the history DB, the contributions DB). Decisions captured
  from the user: (1) **Track A (matched)** is rip-only with an authoritative disc count + checklist and
  **no contribute**; **Track B (unmatched)** default-keeps the largest title, allows editable names, and
  groups multi-disc only via an explicit **"part of a set"** toggle that shares one folder. (2) The no-rip
  **"Scan to contribute" mode is removed** — you can't name an unknown disc's titles without ripping +
  watching, so contributing is always a Track-B-after-rip action. (3) Storage unified into a persistent
  **`Release`** aggregate (`Riparr.Core.Releases`, `riparr-releases.db`) that owns the raw log + parsed
  structure; **rip history and contributions are views of it**, and the old two stores + models +
  `DiscMetadataWriter` were deleted. (4) **No disc metadata files** are written anymore (raw log lives on
  the `Release`); the cover `front.jpg` is kept as artwork. Disc-number assignment moved to a pure,
  unit-tested `RipSetPlanner.AssignDiscNumber` (content-hash slot → lowest free catalogue slot → next
  sequential), fixing the old "every disc maps to catalogue index 0" bug; `RipJobFactory` is now a dumb
  builder taking an authoritative `RipJobContext`, so a matched set's `DiscCount` is never clobbered.
  Existing `riparr-history.db`/`riparr-contributions.db` are NOT auto-migrated (dev test data; an importer
  is optional future work). SessionState is the orchestration (not unit-tested — `Riparr.Tests` doesn't
  reference Web), so the two-track logic is covered via `MockScanPipelineTests` (`ScanService`) +
  `RipSetPlannerTests` + `SqliteReleaseStoreTests` + the page-200 smoke test.
- 2026-06-26 (S20): **Contribute-to-TheDiscDB uses an assisted hand-off, not a direct API submission.**
  TheDiscDB *does* have a contribution API (GraphQL `…/graphql/contributions` + REST log upload), but
  every mutation requires an authenticated session and **API keys are admin-only** (`GenerateApiKey` is
  `[Authorize("Admin")]`). The *only* anonymous endpoint is the disc-log upload
  (`POST /api/contribute/{cid}/discs/{did}/logs`, text/plain — verified in TheDiscDb/web
  `ContributionEndpoints.cs`). So the app does the local work + automates the log POST, and the user
  does create/identify in their logged-in browser. **No SINFO/track parsing or `discNN.json`** — the
  server re-parses the uploaded log for tracks + hash. The user pastes the upload-page URL (or ids)
  back; `ContributionLogTarget.TryParse` accepts the logs/identify URL or two bare ids. If TheDiscDB
  ever issues the user a contribute-scoped API key, the full GraphQL flow (`CreateContribution` →
  `CreateDisc` → `AddItemToDisc`) could be automated on top of this — left as future work.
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
