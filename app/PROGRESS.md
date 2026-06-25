# Ripper C# rebuild — progress tracker

Living state for the multi-session port of the PowerShell ripper to a C# Blazor Server app.
Master spec: [PLAN.md](PLAN.md). Update + commit this file at the **end of every session**.

- Branch: `feature/csharp-rip-webui` (off `master`)
- SDK: .NET 10 (`net10.0`). `dotnet` lives at `C:\Program Files\dotnet` (not on PATH in fresh shells —
  prepend it: `$env:Path = "$env:ProgramFiles\dotnet;$env:Path"`).
- Solution file is `app/Ripper.slnx` (new XML format). Build/test with the `.slnx` path.
- NuGet: `nuget.org` source was added manually (machine had none); restore needs network
  (run those commands with the sandbox disabled).

## Next up

**Session 6 — Abstractions + DI + Blazor host.** Define the swappable boundaries in
`Ripper.Core/Abstractions` (`IMakeMkvClient`, `IDriveService`, `IDiscDbClient`, `IAmazonScraper`)
+ `Null*` degraded-mode impls in `Ripper.Infrastructure`, options pattern, and a `HealthService`.
Wire DI in `Ripper.Web` and add a health page that shows degraded when no drive/MakeMKV is present.
**Done = Blazor app boots and the health page reports degraded.** (First session that makes the web
app meaningfully ripper-related.)

## Session log

| # | Session | Status | Notes |
|---|---|---|---|
| 0 | Scaffold | [x] | branch, `app/` slnx + 5 projects (Core, Infrastructure, Web=Blazor Server, Cli, Tests=xUnit), refs wired, `Directory.Build.props`, build + test green |
| 1 | Models + small helpers | [x] | DTOs (`DiscInfo`/`LocalTitle`/`ReleaseResult`+`ReleaseSource`/`MappedTitle`/`DiscDb*`), helpers (`DurationParser`/`DiscDbImageUrlResolver`/`ErrorHintProvider`); `Test-UnitHelpers.ps1` ported → 23 tests green |
| 2 | MakeMKV robot parser | [x] | `MakeMkvRobotParser.Parse` (CINFO/TINFO/MSG → `DiscInfo`); `Test-ParseMakeMKVOutput.ps1` ported + dedup/info-filter/empty cases → 27 tests green |
| 3 | Content hasher | [x] | `DiscContentHasher.ComputeHash` (MD5 over Int64-LE sizes, name-sorted) + `DiscFile` record; known-vectors captured from PS oracle → 31 tests green |
| 4 | Title matcher | [x] | `TitleMatcher.FindMatch` 4-tier waterfall (SourceFile→SegmentMap→Duration→Index) + `TitleMatch` record + `claimed` bookkeeping; verified vs PS oracle; 9 matcher tests → 40 green. `Get-DiscTitleMapping` orchestrator moved to S5 (depends on namer) |
| 5 | Plex namer + sanitizer + mapping | [x] | `FileNameSanitizer`, `PlexNamer.GetOutputFileName`, `ResolutionRanker` (rank + combo-pack detection), `TitleMapper.GetDiscTitleMapping` (2-pass match, policy as param, generic fallback); full `Test-TitleMapping.ps1` ported → 51 green |
| 6 | Abstractions + DI + Blazor host | [ ] | |
| 7 | MakeMKV scan + Windows drives | [ ] | |
| 8 | DiscDB + Amazon + resolver | [ ] | |
| 9 | MVP: Scan/Review UI | [ ] | |
| 10 | Job queue + progress parser | [ ] | |
| 11 | Rip execution | [ ] | |
| 12 | Ripping/Done UI + cancel | [ ] | |
| 13 | Linux drives | [ ] | |
| 14 | Dockerfile + config | [ ] | |
| 15 | Unraid template | [ ] | |
| 16+ | Polish | [ ] | |

## Decisions / notes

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
