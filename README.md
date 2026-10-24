# Riparr — automated disc ripper with DiscDB naming

A .NET 10 **Blazor Server** web app that rips Blu-ray, DVD, and 4K UHD discs with
[MakeMKV](https://www.makemkv.com/) and names the output from
[TheDiscDB](https://thediscdb.com/) metadata, falling back to Amazon and the disc label.
It ships as a Docker image with MakeMKV baked in and is designed to run headless on a
NAS/homelab (an Unraid Community-Apps template is included).

## Features

- **Web UI** — scan a disc, review the suggested titles and naming, keep/skip per title,
  then rip in the background with live progress. History of past rips is browsable.
- **Robust metadata lookup** (waterfall): disc **content hash** → **DiscDB** by UPC/ASIN →
  **Amazon** scrape (title/year/cover art) → **disc label** fallback.
- **Library-friendly naming** — Sonarr/Radarr-style templates produce a flat library layout
  (`Movie (Year)/…`, `Show (Year)/Season NN/…`) with multi-disc set subfolders and Plex
  `{edition-…}` tags for multiple cuts. Templates are editable on the Settings page.
- **Track selection by language** — pick which audio/subtitle languages to keep; every track
  of a kept language is included.
- **Contribute to TheDiscDB** — a guided flow to rip-to-identify unmatched discs and hand off
  a contribution to your logged-in browser.
- **Help naming unknown discs** — for discs TheDiscDB doesn't know: play-alls and duplicate
  playlists are detected and unticked, the disc's own authoring labels and DVD menu buttons are
  shown, ripped titles get contact sheets, and (optional) an AI model — Gemini, OpenAI, or a local
  OpenAI-compatible server — suggests names from that evidence, which you review before saving.
- **Cross-platform drives** — Windows (CIM enumeration) and Linux (`/dev/sr*`) optical drives,
  with disc eject.

## Repository layout

```
app/                     # the entire application (.NET 10 solution: Riparr.slnx)
  src/Riparr.Core/         # domain: models, matching, naming, hashing, releases
  src/Riparr.Infrastructure/  # MakeMKV, DiscDB/Amazon clients, drives, jobs, storage
  src/Riparr.Web/          # Blazor Server UI (the deployable app)
  tests/Riparr.Tests/      # xUnit test suite
  tools/Riparr.Eval/       # riparr-eval: run the naming pipeline on any disc without the UI
  Dockerfile               # 3-stage build; MakeMKV compiled headless into the image
  unraid/riparr.xml        # Unraid Community-Apps template
```

## Running locally

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/) and MakeMKV installed (for live
disc access; the app also has a mock mode).

```bash
dotnet run --project app/src/Riparr.Web
```

Then open the printed URL (default `http://localhost:5039`). Build and test the whole
solution with:

```bash
dotnet build app/Riparr.slnx
dotnet test  app/Riparr.slnx
```

## Running in Docker

The image bundles a headless MakeMKV build, so no host MakeMKV install is needed. Build with
the `app/` directory as context, targeting `linux/amd64` (MakeMKV ships arch-specific binaries):

```bash
docker build -t riparr -f app/Dockerfile app
```

Run it with an optical drive passed through and library volumes mapped:

```bash
docker run -d --name riparr \
  --device=/dev/sr0 \
  -p 8080:8080 \
  -v /path/to/movies:/movies \
  -v /path/to/tv:/tv \
  -v /path/to/identify:/identify \
  -e PUID=99 -e PGID=100 -e UMASK=022 \
  riparr
```

The UI is served on port `8080`. Configuration is via `Riparr__*` environment variables
(or the in-app Settings page, which persists overrides). For Unraid, add the template at
`app/unraid/riparr.xml`.

## Drives on another PC (Riparr Agent)

Riparr can run on a server (the Docker container on Unraid) while the Blu-ray and DVD drives stay in a
Windows PC. A small **Riparr Agent** on that PC owns its drives and MakeMKV; the server does everything else.
Discs are scanned and ripped on the PC, and each finished title is uploaded straight into the server's
library. The server's own drives (if any) and every agent's drives sit side by side on the drive board. The
design is in [app/REMOTE_AGENT_PLAN.md](app/REMOTE_AGENT_PLAN.md).

1. **Turn agents on in the server:** `Riparr__Agents__Enabled=true` (in the Unraid template: *Riparr Agents*).
   If the server has no drives of its own, also set `Riparr__Drives__Local=false` and drop `--device`.
2. **Pair the PC:** Settings › Agents › *Add an agent* shows the server address and a token, once.
3. **Install the agent on the PC:** build it with

   ```powershell
   dotnet publish app/src/Riparr.Agent -c Release -r win-x64
   ```

   and run `RiparrAgent.exe`. It opens on Settings: paste the address and token (*Test connection* checks
   them), and set this PC's MakeMKV path and licence key if they aren't MakeMKV's defaults. The key is the
   same one the MakeMKV app on that PC uses; the server's MakeMKV keeps its own. Tick *Start Riparr Agent when
   I sign in* and it lives in the tray from then on.

The agent runs as the signed-in Windows user (MakeMKV keeps its key and settings in that user's registry),
keeps the PC awake while it works, and won't start or continue a rip that would leave less than its
*Keep free* amount on its staging drive. `RiparrAgent.exe --mock` runs it on Riparr's mock drives, to try
it without a disc.

**Moving an existing Windows install to the server:** the databases store Windows paths. Stop Riparr, then
run from PowerShell (Git Bash mangles the leading `\\`):

```powershell
dotnet run --project app/tools/Riparr.Migrate -- --data <old data folder> --out <new appdata folder> `
  --map "\\192.168.1.125\makemkv\riparr\Movies=/movies" --map "\\192.168.1.125\makemkv\riparr\TV=/tv" `
  --map "C:\Temp\rips\_identify=/identify"
```

It copies the folder (the original is untouched), rewrites the paths, and lists any Windows paths no `--map`
covered. Drive names, board order and Home Assistant entities carry over: drives keep their hardware ids.

## AI naming with a local model

Settings → AI → Provider **Custom** points Riparr at any OpenAI-compatible server, such as
[Ollama](https://ollama.com) (base URL `http://<host>:11434/v1/`, no API key, reasoning effort
blank). Riparr doesn't run the model itself; it calls a server you run.

The model must accept images (Riparr sends each title's contact sheet) and support
JSON-schema output. In practice, naming a whole disc well takes a model larger than a
consumer 8 GB GPU can hold with vision enabled, so **Gemini Flash is the recommended
provider**. What we've tested:

| Model | Hardware | Result |
|---|---|---|
| `gemma3:4b` (Ollama) | GTX 1080, 8 GB | Runs (~3–5 s per contact sheet), but the names aren't usable: it missed the main feature, labelled extras as the movie or as episodes, named titles after the disc label, and scored nearly everything at confidence 1.0 |
| `qwen2.5vl:7b` (Ollama) | GTX 1080, 8 GB | Text works; every image request fails: the vision encoder reserves ~5 GB on top of the model (`cudaMalloc failed: out of memory`) |
| `qwen3-vl:8b` (Ollama) | GTX 1080, 8 GB | Same as qwen2.5vl (~6.2 GB worst-case vision reservation); `OLLAMA_FLASH_ATTENTION=1` and smaller images don't help |

Treat ~8 GB of VRAM as below the minimum for local naming. Qwen vision models need more VRAM
than the 1080's 8 GB (exactly how much is untested), and gemma3:4b fits but is too weak to be
useful. Two Ollama notes: Pascal cards (GTX 10-series) need NVIDIA driver branch 580 or older;
and if `OLLAMA_CONTEXT_LENGTH` isn't applied (`ollama ps` still shows 4096), create a model
variant with a larger `num_ctx` and point Riparr at that.

## How it works

1. **Content-hash lookup** — hashes the disc structure to find an exact DiscDB match.
   > TheDiscDB's public GraphQL API currently errors on content-hash queries server-side, so
   > the app falls through to the UPC/Amazon tiers until that upstream issue is fixed.
2. **DiscDB UPC/ASIN lookup** — queries DiscDB by UPC, and by the ASIN found via Amazon.
3. **Amazon fallback** — scrapes title, year, format, and cover art when DiscDB has no entry.
4. **Disc label fallback** — uses the volume label when all online lookups fail.

## License

This project is licensed under the GNU General Public License v3.0 (GPLv3). See the [LICENSE](LICENSE) file for details.

### Disclaimer

Riparr is intended to be used only for creating legal backups of optical media you physically own, where permitted by local laws. The developers of Riparr do not condone piracy or copyright infringement. You are solely responsible for ensuring your use of this software complies with the laws in your country.
