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

**Session 1 — Models + small helpers.** Port `Get-DurationSeconds`, `ConvertTo-DiscDbImageUrl`,
`Get-ErrorHint` and the core DTOs into `Ripper.Core`; port `Test-UnitHelpers.ps1` cases to xUnit.

## Session log

| # | Session | Status | Notes |
|---|---|---|---|
| 0 | Scaffold | [x] | branch, `app/` slnx + 5 projects (Core, Infrastructure, Web=Blazor Server, Cli, Tests=xUnit), refs wired, `Directory.Build.props`, build + test green |
| 1 | Models + small helpers | [ ] | |
| 2 | MakeMKV robot parser | [ ] | |
| 3 | Content hasher | [ ] | |
| 4 | Title matcher + mapping | [ ] | |
| 5 | Plex namer + sanitizer | [ ] | |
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
