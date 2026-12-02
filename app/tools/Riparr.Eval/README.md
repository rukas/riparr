# riparr-eval

Runs Riparr's disc analysis and AI naming against any disc - the same code the app runs (MakeMKV
robot parser, disc hints, playlist graph, contact sheets, subtitle/speech sampling, AI identifier,
TheDiscDB title matching) - without the web UI or its database. Each run writes:

- `report.md` - titles with their length, authoring label / DVD menu button, playlist role, the AI's
  proposal and the truth, plus scores.
- `report.json` - everything above plus the full debug trace: every stage-A observation (what the
  vision model saw and read, including dialogue) and the exact stage-B input the naming model got.
  Hand this file to an AI (or a person) to work out why a title was named wrong.
- `sheets/` - the contact sheets and subtitle strips that were sent.

## Build

```bash
dotnet build app/tools/Riparr.Eval
```

Run with `dotnet run --project app/tools/Riparr.Eval -- <command> …` or the built `riparr-eval` executable.

## 1. Capture a disc (once, while it's in the drive)

```bash
riparr-eval capture --drive 1 --root E:\ --out fixtures/my-disc
```

Saves `robot.min20.txt` / `robot.min0.txt` (MakeMKV's scan, drive serials scrubbed), `files.tsv` (the
disc's file list, for its TheDiscDB content hash) and `hints.json` (Blu-ray metadata + BD-J strings,
or the DVD title table and menu buttons). After that the disc isn't needed again.

## 2. Rip it

Rip the titles you want to test with Riparr's identify flow (names like `title07 (0_02_14, 1 seg).mkv`)
or MakeMKV directly (`Disc Name_t07.mkv`). Either naming maps back to MakeMKV's title numbers.

## 3. Run

Deterministic analysis only (no AI, no network):

```bash
riparr-eval run --rips "C:\rips\My Disc" --fixture fixtures/my-disc --title "My Movie" --year 2019 --out out/my-disc
```

With the AI, scored against TheDiscDB (when the disc is catalogued there):

```bash
riparr-eval run --rips "C:\rips\My Disc" --fixture fixtures/my-disc --title "My Movie" --year 2019 --ai --discdb --out out/my-disc
```

A TV disc, matching episodes against TMDB (needs `Riparr__Tmdb__ApiReadAccessToken`):

```bash
riparr-eval run --rips "C:\rips\Show S1D1" --fixture fixtures/show-s1d1 --title "The Show" --type Series --tmdb-id 1234 --season 1 --ai --out out/show
```

### Options

| Option | Meaning |
|---|---|
| `--rips DIR` | Folder of ripped `.mkv` files. |
| `--sheets DIR` | Contact sheets from an earlier run's `sheets` folder, for titles with no rip (re-run the AI after deleting the rips). |
| `--fixture DIR` / `--robot FILE` / `--root PATH` | Disc inputs: a capture folder, just the robot output, or the mounted disc itself. |
| `--title`, `--year`, `--type Movie\|Series` | What the release is (as the user would set it in Riparr). |
| `--tmdb-id ID`, `--season N` | TV: fetch that season's episodes for matching. |
| `--subs` | Sample subtitles for every title (default: only when the disc looks episodic or `--type Series`). |
| `--speech-model base.en` | Whisper fallback for titles without subtitles (downloads the model once). |
| `--ai` | Run AI identification. Key: `Riparr__Ai__ApiKey` or `GEMINI_API_KEY`. |
| `--provider`, `--model`, `--effort`, `--rpm`, `--base-url` | AI overrides (same meaning as Settings → AI). |
| `--discdb` / `--discdb-upc UPC` / `--disc N` | Score against TheDiscDB, found by content hash or UPC. |
| `--truth FILE` | Score against your own answers: `[{"index":7,"type":"Trailer","name":"Teaser"}]`. |
| `--ffmpeg PATH` | ffmpeg (default: PATH). |
| `--out DIR` | Where the report goes. |

### Scoring

- **Type match** counts the extras family (Extra, Featurette, Interview, Scene, Short, Other) as one
  kind, because TheDiscDB contributors file the same making-of differently.
- **Keep match** expects titles TheDiscDB doesn't catalogue to be proposed as not-kept (menus, logos,
  play-alls, other films' trailers).
- **Name similarity** is word overlap between the proposed and catalogued names (0-1).
