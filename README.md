# Riparr

[![Latest release](https://img.shields.io/github/v/release/rukas/riparr?sort=semver)](https://github.com/rukas/riparr/releases/latest)
[![Build](https://github.com/rukas/riparr/actions/workflows/dotnet.yml/badge.svg?branch=main)](https://github.com/rukas/riparr/actions/workflows/dotnet.yml)
[![Docker image](https://github.com/rukas/riparr/actions/workflows/docker.yml/badge.svg?branch=main)](https://github.com/rukas/riparr/pkgs/container/riparr)
[![License: GPL v3](https://img.shields.io/github/license/rukas/riparr)](LICENSE)
[![HACS: custom repository](https://img.shields.io/badge/HACS-custom%20repository-41BDF5)](custom_components/riparr/README.md)
[![Unraid: Community Apps](https://img.shields.io/badge/Unraid-Community%20Apps-F15A2C)](https://github.com/rukas/unraid-templates)

Riparr rips your Blu-rays, DVDs and 4K UHD discs and files them into your Plex or Jellyfin
library with the right names. Put a disc in, check what it found, and press Rip.

It uses [MakeMKV](https://www.makemkv.com/) to do the ripping and
[TheDiscDB](https://thediscdb.com/) to work out what's on the disc: which title is the
movie, which are the extras, and which episode is which. It runs in Docker on a NAS or home
server (there's an Unraid template), or straight on Windows or Linux.

![Riparr's home page: a card for each drive with the disc it recognised, a rip in progress, and the library of finished rips](docs/images/home.png)

## What it does

- Recognises discs on its own by looking them up in TheDiscDB, from the disc itself or the
  UPC on the box
- Names files with templates you can change. The defaults match what Plex and Jellyfin
  expect, box sets and multi-disc releases included
- Rips from several drives at once, including drives on another PC using the Riparr Agent
- Keeps only the audio and subtitle languages you want
- Helps you name discs TheDiscDB doesn't know yet, with screenshots, menu text, a TMDB
  search and optional AI suggestions, and lets you add them to TheDiscDB afterwards
- Works on your phone, and installs there like an app: scan a barcode in a shop to see if
  you already own something
- Keeps a wish list of discs you want, and can sync it from your Plex Watchlist and check it
  against your Plex library
- Connects to [Home Assistant](custom_components/riparr/README.md) for progress and
  notifications

Before anything rips, you get this screen, with the name each file will get:

![The review screen for a recognised disc: the release, its discs, and each title with the file name it will get](docs/images/review.png)

It works on a phone too:

<p align="center">
  <img src="docs/images/phone-home.png" width="300" alt="Riparr on a phone: the drive cards and an active rip">
</p>

## What you need

- A Blu-ray or DVD drive. For 4K UHD discs it has to be one MakeMKV can read UHDs with (see
  MakeMKV's forum for which drives work).
- A machine to run Riparr on: Docker on an x86-64 NAS or server (Unraid works well), or
  Windows or Linux with .NET 10.
- Room for staging. A single 4K film can be 50 GB or more while it waits to be named.

## Install with Docker

The image doesn't include MakeMKV, because MakeMKV's licence doesn't allow it to be
redistributed. Instead, the container downloads MakeMKV from makemkv.com and builds it the
first time it starts. This takes a few minutes and only happens again when the MakeMKV
version changes (a Riparr update, or `MAKEMKV_VERSION` below). You have to accept the [MakeMKV EULA](https://www.makemkv.com/eula/)
by setting `MAKEMKV_ACCEPT_EULA=yes`. The container won't start without it.

**On Unraid**, go to the **Docker** tab, add Riparr's template repository
`https://github.com/rukas/unraid-templates` under **Template repositories** and save.
Then go to **Docker → Add Container**, pick **riparr** from the template list, check the
folders, set **Accept MakeMKV EULA** to `yes`, and apply. The **Optical drive** field passes
`/dev/sr0` (`ls /dev/sr*` lists your drives). **Optical drive (SCSI generic)** passes the
node MakeMKV actually reads the disc through. It isn't always `/dev/sg0`, because hard disks
get `sg` nodes too: run `ls /sys/block/sr0/device/scsi_generic` on the server and use the name
it prints. If the server has no drive because they're all on Riparr Agents, click **Remove**
next to both fields.

**Anywhere else**, with your optical drive at `/dev/sr0` and its SCSI generic node at `/dev/sg0`
(MakeMKV reads the disc through the `sg` node; `ls /sys/block/sr0/device/scsi_generic` prints
the right one, which isn't always `sg0`):

```bash
docker run -d --name riparr \
  --device=/dev/sr0 \
  --device=/dev/sg0 \
  -p 5193:5193 \
  -v /path/to/config:/config \
  -v /path/to/movies:/movies \
  -v /path/to/tv:/tv \
  -v /path/to/identify:/identify \
  -e PUID=99 -e PGID=100 -e UMASK=022 \
  -e MAKEMKV_ACCEPT_EULA=yes \
  ghcr.io/rukas/riparr:latest
```

Then open `http://<your-server>:5193`.

| Folder | What goes there |
|---|---|
| `/config` | Riparr's settings and history, plus the MakeMKV build. Map it to a folder that's kept, or you'll lose your settings when the container is recreated. |
| `/movies`, `/tv` | Your existing movie and TV library folders, the ones Plex or Jellyfin watch. |
| `/identify` | Staging for discs that need naming before they go into the library. |

`PUID` and `PGID` set who owns the ripped files (99 and 100 are Unraid's defaults).

**MakeMKV key:** without one, MakeMKV runs in trial mode. Set `MAKEMKV_KEY` to your own key,
or to `BETA` to use the free beta key MakeMKV publishes on its forum.

**MakeMKV version:** each image comes with a tested MakeMKV version. To use a different one,
set `MAKEMKV_VERSION` (for example `1.18.1`) and restart the container. Leave it blank to go
back to the default. On the next start Riparr downloads that version, checks it against
makemkv.com's published checksums and builds it. If anything goes wrong, the version you already
had keeps working. Either way, Riparr tells you what happened when you next open it, and
*Settings → MakeMKV* shows which version is running.

Everything else is set on the Settings page in the app. The book icon at the top of Riparr
opens its guide, which covers each setting, phone setup and troubleshooting.

**Settings as environment variables:** most settings can also be set with a variable, like
`-e PLEX_TOKEN=...` or `-e AI_MODEL=...`. A variable wins over the Settings page and locks that
field there. A variable left blank counts as unset.

<details>
<summary>All the variables</summary>

| Variable | Long name |
|---|---|
| `AGENTS_ENABLED` | `Riparr__Agents__Enabled` |
| `USE_LOCAL_DRIVES` | `Riparr__Drives__Local` |
| `MIN_TITLE_SECONDS` | `Riparr__MakeMkv__MinLengthSeconds` |
| `MIN_FREE_SPACE_GB` | `Riparr__Output__MinFreeSpaceGb` |
| `SKIP_COVER_IMAGE` | `Riparr__Output__SkipCoverImageCopy` |
| `WATCH_DRIVES` | `Riparr__Monitor__Enabled` |
| `DRIVE_POLL_SECONDS` | `Riparr__Monitor__PollSeconds` |
| `AUTO_SCAN` | `Riparr__Monitor__AutoScan` |
| `KEEP_ALL_LANGUAGES` | `Riparr__Tracks__SelectAllLanguages` |
| `AUDIO_LANGUAGES` | `Riparr__Tracks__PreferredAudioLanguages` |
| `KEEP_UNTAGGED_AUDIO` | `Riparr__Tracks__KeepUnknownLanguageAudio` |
| `SUBTITLE_MODE` | `Riparr__Tracks__SubtitleMode` |
| `SUBTITLE_LANGUAGES` | `Riparr__Tracks__PreferredSubtitleLanguages` |
| `MOVIE_FOLDER_FORMAT` | `Riparr__Naming__MovieFolderFormat` |
| `MOVIE_FILE_FORMAT` | `Riparr__Naming__MovieFileFormat` |
| `SERIES_FOLDER_FORMAT` | `Riparr__Naming__SeriesFolderFormat` |
| `SEASON_FOLDER_FORMAT` | `Riparr__Naming__SeasonFolderFormat` |
| `EPISODE_FILE_FORMAT` | `Riparr__Naming__EpisodeFileFormat` |
| `FEATURE_PLAYLIST_GRAPH` | `Riparr__Features__PlaylistGraph` |
| `FEATURE_DISC_HINTS` | `Riparr__Features__DiscHints` |
| `FEATURE_CONTACT_SHEETS` | `Riparr__Features__ContactSheets` |
| `FEATURE_DIALOGUE_SAMPLES` | `Riparr__Features__DialogueSamples` |
| `FEATURE_ONE_PASS_RIPPING` | `Riparr__Features__OnePassRipping` |
| `FEATURE_EPISODE_SPLITTING` | `Riparr__Features__EpisodeSplitting` |
| `DISCDB_API_URL` | `Riparr__DiscDb__ApiUrl` |
| `DISCDB_IMAGE_URL` | `Riparr__DiscDb__ImageBaseUrl` |
| `DISCDB_RECHECK` | `Riparr__DiscDb__RecheckEnabled` |
| `DISCDB_RECHECK_HOURS` | `Riparr__DiscDb__RecheckIntervalHours` |
| `DISCDB_CONTRIBUTE_URL` | `Riparr__Contribution__BaseUrl` |
| `DISCDB_AUTH_COOKIE` | `Riparr__Contribution__AuthCookie` |
| `DISCDB_COOKIE_SYNC_TOKEN` | `Riparr__Contribution__CookieSyncToken` |
| `TMDB_TOKEN` | `Riparr__Tmdb__ApiReadAccessToken` |
| `TMDB_API_URL` | `Riparr__Tmdb__ApiBaseUrl` |
| `TMDB_IMAGE_URL` | `Riparr__Tmdb__ImageBaseUrl` |
| `PLEX_URL` | `Riparr__Plex__BaseUrl` |
| `PLEX_TOKEN` | `Riparr__Plex__Token` |
| `PLEX_REFRESH_MINUTES` | `Riparr__Plex__RefreshMinutes` |
| `PLEX_DISCOVER_URL` | `Riparr__Plex__DiscoverBaseUrl` |
| `UPCITEMDB_API_KEY` | `Riparr__UpcItemDb__ApiKey` |
| `UPCITEMDB_KEY_TYPE` | `Riparr__UpcItemDb__KeyType` |
| `UPCITEMDB_URL` | `Riparr__UpcItemDb__BaseUrl` |
| `USE_PLEX_WATCHLIST` | `Riparr__WishList__UsePlexWatchlist` |
| `REMOVE_OWNED_FROM_WATCHLIST` | `Riparr__WishList__RemoveFromPlexWatchlistWhenOwned` |
| `AI_ENABLED` | `Riparr__Ai__Enabled` |
| `AI_PROVIDER` | `Riparr__Ai__Provider` |
| `AI_BASE_URL` | `Riparr__Ai__BaseUrl` |
| `AI_API_KEY` | `Riparr__Ai__ApiKey` |
| `AI_MODEL` | `Riparr__Ai__Model` |
| `AI_REASONING_EFFORT` | `Riparr__Ai__ReasoningEffort` |
| `AI_REQUESTS_PER_MINUTE` | `Riparr__Ai__RequestsPerMinute` |
| `AI_AUTO_SUGGEST` | `Riparr__Ai__AutoSuggest` |
| `AI_AUTO_APPLY_CONFIDENCE` | `Riparr__Ai__AutoApplyConfidence` |
| `SPEECH_MODEL` | `Riparr__Ai__SpeechModel` |
| `STATUS_API_KEY` | `Riparr__Api__Key` |
| `AUTH_METHOD` | `Riparr__Auth__Method` |
| `AUTH_SKIP_LOCAL` | `Riparr__Auth__SkipForLocalAddresses` |
| `TRUSTED_PROXIES` | `Riparr__Auth__TrustedProxies` |

</details>

**Updating:** pull the new image and recreate the container (on Unraid, **Apply Update**).
Your settings in `/config` carry over. `:latest` is the newest release, and `:edge` follows the
main branch if you want to try changes before they're released.

## Sign-in, and keeping it on your home network

The first time you open Riparr it asks you to choose a username and password. Once that's set,
its pages ask for them, so nobody else on your network can start rips, eject discs or read your
settings. You can skip it if only you can reach the machine, and turn it on later in
**Settings → Sign-in**. If you've been running Riparr since before it had a sign-in, it stays off
until you set it up there.

Home Assistant, Riparr Agents and the browser extension keep using their own keys, whether
sign-in is on or not. VLC can't sign in, so the ▶ playlist and the copied stream address carry a
link that opens just that one rip, for 30 days. Covers Home Assistant shows work the same way.
Changing the password ends all of these links.

**Don't want a password at home?** Turn on **Don't ask on my home network** in Settings → Sign-in.
Phones and computers on your home network (addresses like 192.168.x.x) get straight in, and
anywhere else still has to sign in.

Check the address Riparr shows under that switch first. If it isn't your own device's address,
leave the switch off: some Docker setups (Docker Desktop, for one) make every visitor look like
`172.17.0.1`, so people from outside would get in without a password too.

**Behind a reverse proxy** (Nginx Proxy Manager, SWAG, Traefik)? Put the proxy's address, or its
Docker network such as `172.18.0.0/16`, in **Trusted reverse proxies** (or `TRUSTED_PROXIES`).
Without it, Riparr sees every visitor as the proxy. That counts as your home network, and one
person's wrong passwords would lock everyone out.

**Sign in with Plex:** in Settings → Sign-in, link your Plex account, and the sign-in page offers
**Sign in with Plex** as well as the password. You can let other Plex accounts in by username or
email (one they've confirmed with Plex). Everyone who signs in can do everything; Riparr has no limited accounts.

**Forgot the password?** Restart Riparr with `AUTH_METHOD=None`. That turns sign-in off, so you
can remove the account in **Settings → Sign-in** and set up a new one. Then take the variable
away again.

Even with a password, don't forward Riparr's port to the internet. To use it on your phone away
from home, connect over a VPN such as WireGuard or Tailscale.

## Run it on Windows or Linux without Docker

First install [MakeMKV](https://www.makemkv.com/). Riparr doesn't include it. The downloads below
include everything else, so you don't need to install .NET.

**Windows:** download the `win-x64.msi` from the
[latest release](https://github.com/rukas/riparr/releases/latest) and run it. Riparr installs as a
Windows service that starts with your PC, and the installer opens port 5193 in Windows Firewall for
your home network. Open `http://localhost:5193`, or `http://<this-pc>:5193` from your phone, and set
your library folders in Settings. There's also a Riparr shortcut in the Start menu.

Settings and history are kept in `C:\ProgramData\Riparr\data`. Uninstalling or upgrading keeps
them. To upgrade, run the newer MSI. If the service crashes, Windows restarts it after a minute.

A few settings aren't on the Settings page because Riparr only reads them when it starts, like
turning on agents (see [Use drives on another PC](#use-drives-on-another-pc)). Put those in
`C:\ProgramData\Riparr\data\appsettings.json`, then restart the Riparr service. Upgrades leave that
file alone. For example:

```json
{ "Riparr": { "Agents": { "Enabled": true } } }
```

The service runs as the Local System account. It can't see mapped drive letters like `Z:`, so give
a NAS library folder as a network path (`\\nas\media\Movies`). On a home network the service
reaches the NAS as a guest. If your share needs a login, open Services, find Riparr, and on the
Log On tab set it to run as your own Windows account.

**Without installing:** on Windows, download the `win-x64.zip`. On Linux, download the
`linux-x64.tar.gz`. Unpack it and run:

```bash
# Windows
.\Riparr.Web.exe --urls http://0.0.0.0:5193

# Linux
./Riparr.Web --urls http://0.0.0.0:5193
```

Riparr keeps its settings and history in the `data` folder next to `Riparr.Web`. Keep that folder
when you update to a new release.

**Checking a download:** the Windows downloads aren't code-signed, so Windows may warn that it
doesn't recognise them the first time you run one. Choose **More info**, then **Run anyway**.
Each release has a `SHA256SUMS` file listing the hash of every download.
GitHub also records that each download was built from this repo by its release workflow. With the
[GitHub CLI](https://cli.github.com/) you can check that yourself, for example:

```bash
gh attestation verify riparr-0.2.0-win-x64.msi -R rukas/riparr
```

The same works for the Docker image: `gh attestation verify oci://ghcr.io/rukas/riparr:latest -R rukas/riparr`.

You can also build it yourself with the [.NET 10 SDK](https://dotnet.microsoft.com/): `git clone`
this repo and run `dotnet run --project app/src/Riparr.Web`.

## Use drives on another PC

If your drives aren't in the machine that runs Riparr (say Riparr runs on Unraid and the drives are
in a Windows laptop), install the Riparr Agent on the PC with the drives. Its drives then show up in
Riparr next to any the server has, and you scan, review and rip them from Riparr as usual. The agent
rips each disc on that PC and uploads the files to the server, which puts them in your library.

1. Turn agents on in Riparr: set `AGENTS_ENABLED=true` (on Unraid, **Riparr Agents** in the
   template). If the server has no drives of its own, also set `USE_LOCAL_DRIVES=false` (on
   Unraid, **Use this server's drives**) and leave out `--device` (on Unraid, remove **Optical
   drive**). The server then doesn't need
   MakeMKV, or `MAKEMKV_ACCEPT_EULA`.
2. In Riparr, open Settings → Agents, type a name for the PC (e.g. Laptop) and press
   **Add an agent**. It shows the server address and a token. The token is only shown once.
3. On the PC with the drives, install [MakeMKV](https://www.makemkv.com/) and run `RiparrAgent.exe`
   from the [latest release](https://github.com/rukas/riparr/releases/latest). Paste the address
   and token into its Settings, press **Test connection**, then **Save**. Tick **Start Riparr Agent
   when I sign in to Windows** so it's always there.

Once it connects, it shows up under Settings → Agents:

![Settings → Agents in Riparr, with one connected agent and its two drives](docs/images/agents.png)

The agent sits in the tray. Its window shows each drive's disc with a bar for the rip and upload,
how much room is left on the PC for rips, and a button to open Riparr. It follows Windows' light or
dark mode:

![The Riparr Agent window on the PC with the drives: connected to the server, one drive ripping](docs/images/agent-window.png)

It uses that PC's own MakeMKV and licence key, keeps the PC awake while it works, and won't fill
the PC's disk: set how much space to keep free in its Settings. It's meant for your home network,
not for use over the internet.

## Optional: naming help from AI

Under Settings → AI you can pick Gemini, OpenAI, or **Custom** for any OpenAI-compatible server
you run yourself, such as [Ollama](https://ollama.com) (`http://<host>:11434/v1/`, no API key).
Riparr sends the model each title's screenshots and details, so the model has to accept images.

Gemini Flash works best. Local models on an 8 GB graphics card weren't good enough in testing:
`gemma3:4b` runs but gets most names wrong, and Qwen's vision models run out of memory. Plan on
more than 8 GB of VRAM if you want to run the model yourself.

## Help and status

Riparr is young (0.1) and made by one person. If something doesn't work, check the guide's
troubleshooting section first, then open an issue on
[GitHub Issues](https://github.com/rukas/riparr/issues).

## Credits

- [MakeMKV](https://www.makemkv.com/) does the ripping.
- Disc information comes from [TheDiscDB](https://thediscdb.com/).
- This product uses the TMDB API but is not endorsed or certified by
  [TMDB](https://www.themoviedb.org/).
- Barcode lookups for wish-list items use [UPCitemdb](https://www.upcitemdb.com/).
- Riparr isn't affiliated with MakeMKV, Plex, Jellyfin or Home Assistant.

## Disclaimer

Riparr is meant for making backups of discs you own, where the law where you live allows it.
It isn't meant for piracy or copyright infringement, and you're responsible for making sure
your use of Riparr is legal where you are.

## Privacy

Riparr has no analytics or telemetry, and nothing is sent to the project. It talks to these
services so it can do its job:

- [TheDiscDB](https://thediscdb.com/), to recognise a disc from its file sizes or barcode. When you
  choose to contribute a disc, Riparr sends that disc's details there under your TheDiscDB account.
- [TMDB](https://www.themoviedb.org/), to look up titles and posters.
- [UPCitemdb](https://www.upcitemdb.com/), to name a barcode TheDiscDB doesn't know.
- [Plex](https://www.plex.tv/), only if you sign in to Plex in Riparr, to read your watchlist and
  library.
- The AI service you pick under Settings → AI, only if you turn it on. It gets the screenshots and
  details of the disc you're naming. See [Gemini](https://policies.google.com/privacy) and
  [OpenAI](https://openai.com/policies/privacy-policy/), or your own server.
- [makemkv.com](https://www.makemkv.com/), from the Docker image only, to download MakeMKV.

The remote drive agent only talks to the Riparr server you point it at. Each service has its own
privacy policy, linked above.

## Development

The app is a .NET 10 Blazor Server solution in `app/`:

```
app/src/Riparr.Core/            matching, naming, hashing, releases
app/src/Riparr.Infrastructure/  MakeMKV, TheDiscDB, TMDB and Plex clients, drives, jobs, storage
app/src/Riparr.Web/             the web app
app/src/Riparr.Agent.Core/      the Riparr Agent's engine: hub connection, rips, uploads
app/src/Riparr.Agent/           the Riparr Agent for Windows (tray app)
app/tests/Riparr.Tests/         tests
app/tools/Riparr.Eval/          run the naming pipeline on a disc without the UI
app/tools/Riparr.Migrate/       move a data folder to a new host (riparr-migrate)
custom_components/riparr/       Home Assistant integration
ha_tests/                       Home Assistant integration tests
blueprints/                     Home Assistant blueprints
extension/                      Browser extension: TheDiscDB cookie sync, Amazon helper
docs/images/                    README screenshots
```

```bash
dotnet build app/Riparr.slnx
dotnet test  app/Riparr.slnx
```

To build the Docker image yourself: `docker build -t riparr -f app/Dockerfile .`.

To build the Riparr Agent as one `RiparrAgent.exe` (no .NET install needed on the PC):

```bash
dotnet publish app/src/Riparr.Agent -c Release -r win-x64
```

It ends up in `app/src/Riparr.Agent/bin/Release/net10.0-windows/win-x64/publish/`.
`RiparrAgent.exe --mock` runs it on pretend drives, to try it without a disc.

## License

GPLv3. See [LICENSE](LICENSE).
