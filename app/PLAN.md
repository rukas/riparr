# Plan: Rebuild Riparr as a C# Web App (Blazor Server, Docker + local)

## Context

The current tool is a single ~1,728-line Windows-only PowerShell script (`Rip-Disc.ps1`)
that requires a UPC up front and rips **everything** it can map. It works, but:

- It's interactive via `Read-Host` (Y/N/R/S/Q prompts) — no way to pick *which* titles to keep.
- It's Windows-only (CIM drive enumeration, COM eject, `makemkvcon64.exe` path).
- There's no UI; you can't see the disc's resolved title names before committing to a rip.

The goal is a **MakeMKV-GUI-like experience**: insert a disc → scan → see a list of titles with
**proper names resolved from DiscDB** → tick the ones to keep → rip with live progress. It must run
**locally as a standalone .NET app** and **in Docker**, with the eventual primary deployment being a
**Docker container on Unraid** (Linux host with the optical drive passed through).

Decisions locked in with the user:
- **UI:** Blazor Server (C# end-to-end, SignalR progress built in).
- **Logic:** Full C# port of the PowerShell algorithms (not a PowerShell wrapper).
- **Runtime:** Standalone .NET on Windows **and** Linux Docker (Unraid app) from the same build, via a
  swappable drive/MakeMKV layer that degrades gracefully where no drive is available.

> **Two supported runtimes (no Docker-on-Windows):** (1) **native .NET on Windows** for ripping at your
> desk (real drive + `makemkvcon64.exe`), and (2) **Docker on a Linux host (Unraid)** with the optical
> drive passed through (`--device=/dev/sr0`). Docker on a Windows host is explicitly **not** a target
> (WSL2 can't see the optical drive anyway). A `NullDriveService` still exists as a safety fallback so the
> app shows a clear "no drive available" message rather than crashing if misconfigured, but no effort goes
> into a Windows-container experience.

## Solution layout

The existing PowerShell tool stays exactly where it is and keeps working — `Rip-Disc.ps1`,
`README.md`, `Tests/`, and `Output/` at the repo root are **untouched** and serve as the reference
oracle for parity. All new C# code lives in a single self-contained subdirectory `app/`:

```
C:\Source\ripper\
├── Rip-Disc.ps1            # UNCHANGED — existing tool + reference oracle
├── README.md               # UNCHANGED (add a pointer to app/ later if desired)
├── Tests/                  # UNCHANGED — existing PowerShell tests
├── Output/                 # UNCHANGED
└── app/                    # NEW — all C# code, its own solution
    ├── Riparr.sln
    ├── src/
    │   ├── Riparr.Core/            # Pure ported domain logic — no process/http/OS I/O
    │   ├── Riparr.Infrastructure/  # Real implementations of Core interfaces (process, drives, http, jobs)
    │   ├── Riparr.Web/             # ASP.NET Core host: Blazor Server UI + minimal API + SignalR
    │   └── Riparr.Cli/             # Optional thin console wrapper over Core (headless rips / testing)
    ├── tests/
    │   └── Riparr.Tests/           # xUnit — ports the existing offline unit tests
    └── Dockerfile
```

`.gitignore` gets entries for `app/**/bin`, `app/**/obj`. `Riparr.Core` is the heart and is fully
testable with no external dependencies. The
`Riparr.Infrastructure` boundary is exactly what lets the same `Riparr.Web` binary run
native-Windows, Linux-Docker, and degraded-mode-on-Windows without code changes.

## Working process: branch, sessions, and tracking

This is too large for one context window, so it's structured as a sequence of small, self-contained
**sessions** — each one bounded, independently buildable/testable, and ending in its own commit.

**Branch.** All work happens on a new branch `feature/csharp-rip-webui` cut from the current branch.
Nothing lands on `master`/`main` until you choose to merge. (Create it as the first action of Session 0.)

**Durable tracker.** A committed `app/PROGRESS.md` is the living state — a checklist of every session
(`[ ]` todo / `[~] ` in-progress / `[x]` done) plus a one-line "next up" pointer and any notes/decisions
made mid-build. It's updated and committed at the **end of every session**. The plan file
(this file) is the immutable master spec; `PROGRESS.md` + `git log` are the change history.

**Rehydrating each new session (cheap, fits a small window):** start by reading `app/PROGRESS.md` and the
relevant slice of `Rip-Disc.ps1` for that session only — never the whole codebase. Each session names the
exact PS line ranges and C# files it touches, so context stays minimal.

**One commit per session** (or a few), conventional prefix, e.g. `feat(core): port MakeMkvRobotParser`.

### Session breakdown (each ≈ one context window)

| # | Session | Touches (PS ref → new C#) | Done = |
|---|---|---|---|
| 0 | Scaffold | branch + `app/` solution, 5 projects, `PROGRESS.md`, `.gitignore` | `dotnet build` + empty `dotnet test` green |
| 1 | Models + small helpers | `Get-DurationSeconds`, `ConvertTo-DiscDbImageUrl`, `Get-ErrorHint` + DTOs | unit tests green |
| 2 | MakeMKV robot parser | `Parse-MakeMKVOutput` (576–694) | `MakeMkvRobotParserTests` green |
| 3 | Content hasher | `Calculate-DiscHash` (492–520) | known-vector test green |
| 4 | Title matcher + mapping | `Find-LocalTitleMatch`/`Get-DiscTitleMapping` (1213–1420) | `Test-TitleMapping` cases ported & green |
| 5 | Plex namer + sanitizer | `Get-OutputFileName`/`New-MappedTitle` (791–866) | naming tests green |
| 6 | Abstractions + DI + Blazor host | new interfaces, `Null*` impls, options, app boots | Blazor app runs, health page shows degraded |
| 7 | MakeMKV scan + Windows drives | `Get-MakeMKVDiscInfo` (452–468), CIM enum | real disc scan returns parsed titles |
| 8 | DiscDB + Amazon + resolver | waterfall (1106–1189), GraphQL query (302–370) | resolver returns names for a known UPC |
| 9 | **MVP: Scan/Review UI** | `ScanService` + Blazor Idle/Scanning/Review | insert disc → see resolved names + keep/skip |
| 10 | Job queue + progress parser | new queue/store/worker, `PRGV/PRGC/PRGT` parse | progress-parser tests green, worker dequeues |
| 11 | Rip execution | `Invoke-MakeMKVRip`/`Wait-FileUnlock` (890–971), metadata files | one title rips + renames correctly |
| 12 | Ripping/Done UI + cancel | Blazor progress bars, cancel, retry/skip | live single-disc rip end-to-end in UI |
| 13 | Linux drives | `LinuxDriveService` (`/dev/sr*`), platform DI | scan works on Linux |
| 14 | Dockerfile + config | multi-stage + MakeMKV bake, env-var options | container scans/rips on a Linux host |
| 15 | Unraid template | CA XML, `--device`, `PUID/PGID/UMASK` | installs + runs as Unraid app |
| 16+ | Polish | cover art, multi-disc queue, history, settings | per Phase 5 |

Sessions 0–9 deliver the MVP (named-title selection). 10–12 add ripping. 13–15 add Docker/Unraid.
Each row is a safe stopping point.

## Phase 1 — Port the core logic + tests (no I/O)

Port these pure functions from `Rip-Disc.ps1` to `Riparr.Core`, locking each down with xUnit tests
**before** any UI exists. Line references are the source-of-truth in the PS script.

| C# type (new) | Ports from `Rip-Disc.ps1` | Notes |
|---|---|---|
| `Parsing/MakeMkvRobotParser` | `Parse-MakeMKVOutput` (576–694) | CINFO/TINFO/MSG. TINFO code 11 = bytes, 10 = display string, 16 = sourceFile, etc. |
| `Hashing/DiscContentHasher` | `Calculate-DiscHash` (492–520) | MD5 over `BitConverter.GetBytes((long)size)` per file, sorted by name. **Byte-exact** — guard with a known-vector test (endianness matters). |
| `Matching/TitleMatcher` | `Find-LocalTitleMatch` + `Get-DiscTitleMapping` (1213–1420) | 4-tier matcher SourceFile→SegmentMap→Duration(±2s then ±5s)→Index, `claimed` HashSet bookkeeping, edition tagging, Generic fallback. Subtlest code; port carefully. |
| `Naming/PlexNamer` + `FileNameSanitizer` | `Get-OutputFileName` / `New-MappedTitle` (791–866) | Movie `Name (Year)`, `{edition-X}`, extras `-trailer/-deleted/-other`, TV `Show SxxExx Episode`. Sanitize `[\\/:*?"<>|]`→space. |
| `Util/DurationParser` | `Get-DurationSeconds` | H:MM:SS / MM:SS / seconds. |
| `Metadata/DiscDbImageUrlResolver` | `ConvertTo-DiscDbImageUrl` (148–156) | relative→absolute image URL. |
| `Util/ErrorHintProvider` | `Get-ErrorHint` (106–119) | error message → user-actionable hint (reused live in UI). |
| `Models/*` DTOs | release/disc/title shapes | `DiscInfo`, `LocalTitle`, `ReleaseResult` (+ `ReleaseSource` enum DiscDB/Amazon/Label), `MappedTitle`, `DiscDbRelease/Disc/Title/Item`. |

**Test port (existing → xUnit):**
- `Tests/Test-UnitHelpers.ps1` → `DurationParserTests`, `DiscDbImageUrlResolverTests`, `ErrorHintProviderTests`
- `Tests/Test-ParseMakeMKVOutput.ps1` → `MakeMkvRobotParserTests`
- `Tests/Test-TitleMapping.ps1` → `TitleMatcherTests` + `PlexNamerTests` (Rocketman movie+trailer shuffled-index case, TV S01E01, illegal-char cases)
- New: `MakeMkvProgressParserTests`, `DiscContentHasherTests`.

## Phase 2 — Scan/list UI (this is the MVP)

> **No REST API layer.** Blazor Server components run on the server and call the Core/Infrastructure
> services directly via DI (`IDriveService`, `IMakeMkvClient`, `ReleaseResolver`). Progress later flows
> over Blazor's built-in SignalR circuit. HTTP endpoints are deferred to Phase 5 and only if the optional
> `Riparr.Cli` or a future non-Blazor client needs them — they are not part of the core app.


Define the swappable boundaries in `Riparr.Core/Abstractions` and implement them in
`Riparr.Infrastructure`:

```csharp
interface IMakeMkvClient {
    Task<bool> IsAvailableAsync(CancellationToken ct);
    Task<MakeMkvScanResult> ScanDiscAsync(int driveIndex, int minLengthSec, CancellationToken ct);
    IAsyncEnumerable<RipProgress> RipTitleAsync(int driveIndex, int titleIndex, string outDir, int minLengthSec, CancellationToken ct);
}
interface IDriveService {
    Task<IReadOnlyList<OpticalDrive>> ListDrivesAsync(CancellationToken ct);
    Task<DiscStructure?> ReadDiscStructureAsync(int driveIndex, CancellationToken ct); // for hashing
    Task EjectAsync(int driveIndex, CancellationToken ct);
}
interface IDiscDbClient { /* GetByContentHash / GetByUpc / GetByAsin */ }
interface IAmazonScraper { /* UPC search -> ASIN + synthetic release */ }
```

- `MakeMkvCliClient` shells out to `makemkvcon --robot info disc:N`, feeds stdout to `MakeMkvRobotParser`.
  Executable resolved by platform (`makemkvcon64.exe` on Windows, `makemkvcon` on Linux) via options.
- `ReleaseResolver` ports the `Get-ReleaseInfo` waterfall (1106–1189): content-hash → UPC → Amazon→ASIN
  bridge/synthetic → disc label. Preserve graceful fall-through (DiscDB returns HTTP 200 on query errors;
  the **content-hash tier is known broken server-side** — keep degrading, see [[discdb-contenthash-broken]]).
- `DiscDbGraphQlClient` reuses the one parameterized `GetRelease` query (302–370) via `HttpClient`.
- `WindowsDriveService` (CIM `Win32_CDROMDrive` sorted by letter, `[SupportedOSPlatform("windows")]`,
  COM or `IOCTL_STORAGE_EJECT_MEDIA` for eject) and `NullDriveService` for degraded mode. (Linux service in Phase 4.)

**App services consumed by Blazor (via DI, no HTTP):** a `ScanService` (orchestrates
`IDriveService.ReadDiscStructureAsync` → hash → `IMakeMkvClient.ScanDiscAsync` → `ReleaseResolver` →
`TitleMatcher`) returns a `ScanResult` (titles with `localIndex, duration, displaySize, resolvedName,
itemType, suggestedKeep, matchTier` + release header with cover URL/source). A `HealthService` reports
`makeMkvAvailable`/`driveAccess`/`platform` for the degraded banner.

**Blazor UI states:** `Idle (drive list)` → `Scanning (spinner + MakeMKV log tail)` →
`Review (title grid: checkbox, resolved name, duration, size, type badge, cover art; "main only / all / none")`.
`suggestedKeep` defaults to main features + DiscDB-mapped items, suggest-skip for unmapped/short titles.

**MVP = end of Phase 2:** insert a disc and see a MakeMKV-like list of titles with DiscDB-resolved names
and smart keep/skip — the unique value, demoable on native Windows, before any ripping code.

## Phase 3 — Rip jobs + live progress (SignalR)

Replace the interactive `while`/`Read-Host` loop with a job/queue model:

- `RipJob` + `IRipJobQueue` (`System.Threading.Channels`) + `IRipJobStore` (in-memory `ConcurrentDictionary`,
  swappable for SQLite later).
- `RipJobWorker : BackgroundService` dequeues serially (single drive), iterates selected titles, calls
  `IMakeMkvClient.RipTitleAsync`, does the post-rip rename (`title00.mkv` → proper name with file-unlock
  polling, port of `Wait-FileUnlock`), writes `front.jpg` / `disc_summary.txt` / `makemkv_output.txt` /
  `title_mapping.csv`, then ejects.
- `MakeMkvProgressParser` (pure) converts `--robot --progress=-same` `PRGV/PRGC/PRGT` lines into
  `RipProgress { CurrentTitlePercent, OverallPercent, CurrentOp }`. The worker publishes updates (throttled
  ~5/sec) through an in-process notifier the Blazor `Ripping` component subscribes to (an
  `IObservable`/event or `IHubContext<RipHub>` — either rides Blazor's existing circuit, no separate API).
  Raw `MSG:` lines stream as a live log tail (AACS/dirty-disc surfacing).
- UI flow: the Blazor Review screen's "Rip selected" enqueues a `RipJob` (service call, no HTTP) →
  `Ripping (per-title + overall bars, cancel via CancellationToken → kill child process)` → `Done (file list)`.
  A persistent `Jobs` panel lists the queue. Per-title `Failed` + `ErrorHint` with retry/skip buttons
  replace the R/S/Q console prompt.

End of Phase 3 = feature-equivalent to a single-disc script run, **plus** title selection and a real UI.

## Phase 4 — Docker + Unraid

- **Multi-stage Dockerfile:** `dotnet/sdk:8.0` publishes `Riparr.Web`; runtime `dotnet/aspnet:8.0`
  (Debian) + MakeMKV. Bake `makemkvcon` in following the **`jlesage/makemkv`** precedent (MakeMKV
  beta-key + binary install). Target **linux/amd64** (MakeMKV binaries are arch-specific).
- `LinuxDriveService`: enumerate `/dev/sr*`, read mounted `BDMV/STREAM` / `VIDEO_TS` for hashing, eject via
  `CDROMEJECT` ioctl or `eject`. Platform-registered in DI:
  `IsWindows → WindowsDriveService; IsLinux → LinuxDriveService; else NullDriveService`.
- **Config via options pattern + env vars** (`appsettings.json` defaults, env overrides for Docker):
  `Riparr__MakeMkv__ExecutablePath=/usr/bin/makemkvcon`, `Riparr__Output__BasePath=/output`,
  `Riparr__MakeMkv__MinLengthSeconds`, DiscDB URLs. `EXPOSE 8080`, `VOLUME /output`.
- **Unraid:** Community-Apps template (XML) with web-UI port mapping, `/output` → a share, **device
  passthrough `--device=/dev/sr0`**, and the Unraid-standard `PUID`/`PGID`/`UMASK` env vars for file
  ownership on the output share.
- **Degraded mode (safety only):** if no drive/MakeMKV is available, DI falls back to
  `NullDriveService`/`NullMakeMkvClient` and the UI shows "No optical drive available — run natively on
  Windows or deploy on a Linux host (Unraid)." Not a Windows-Docker feature, just a graceful misconfig path.

## Phase 5 — Polish

Cover-art in UI; multi-disc queue (enqueue next scan reusing a cached `ReleaseResult` keyed by UPC/ASIN —
ports the cross-disc `releaseData` reuse); optional SQLite job history; settings page for the Options;
**optional** minimal REST endpoints (`/api/scan`, `/api/rip`, `/api/jobs`) only if the `Riparr.Cli` or a
future non-Blazor client wants them.

## Critical files

- `C:\Source\ripper\Rip-Disc.ps1` — source of truth for every ported algorithm (line refs above).
- `C:\Source\ripper\Tests\Test-TitleMapping.ps1`, `Test-UnitHelpers.ps1`, `Test-ParseMakeMKVOutput.ps1` —
  acceptance cases to port to xUnit.
- New `app/src/Riparr.Core/Abstractions/IMakeMkvClient.cs` and `IDriveService.cs` — the swappable boundary
  that enables native-Windows / Linux-Docker / degraded mode from one build.

## Verification

- **Phase 1:** `dotnet test` green; ported title-mapping/parser/naming cases pass (the matcher is the risk —
  these tests are the gate).
- **Phase 2 (MVP):** `dotnet run` on this Windows PC, insert a known disc, confirm the Blazor Review grid
  shows the same resolved names the PS script produces for the same UPC. Compare a few discs against current
  `Output/` results for parity.
- **Phase 3:** rip a single selected title; confirm live progress reaches 100%, file is renamed correctly,
  and the metadata files match the script's output layout. Test cancel mid-rip.
- **Phase 4:** build the image; on a Linux box with a drive (or Unraid) run with `--device=/dev/sr0` and
  `/output` mapped; scan + rip end-to-end and confirm output ownership respects `PUID`/`PGID`.
- Keep the existing `Rip-Disc.ps1` working throughout as the reference oracle until Phase 3 reaches parity.
