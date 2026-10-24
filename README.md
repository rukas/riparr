# Riparr

Riparr rips your Blu-rays, DVDs and 4K UHD discs and files them into your Plex or Jellyfin
library with the right names. Put a disc in, check what it found, and press Rip.

It uses [MakeMKV](https://www.makemkv.com/) to do the ripping and
[TheDiscDB](https://thediscdb.com/) to work out what's on the disc: which title is the
movie, which are the extras, and which episode is which. It runs in Docker on a NAS or home
server (there's an Unraid template), or straight on Windows or Linux.

## What it does

- **Spots discs as you insert them.** Each drive gets its own card on the home page, and with
  several drives you can rip several discs at once.
- **Recognises most discs without any typing.** Riparr fingerprints the disc and looks it up
  on TheDiscDB. If that doesn't find it, type or scan the UPC from the box. Discs that still
  aren't found are checked again in the background, in case someone adds them later.
- **Names files the way Plex and Jellyfin expect**, e.g. `Movie (Year)/` and
  `Show (Year)/Season 01/`, including multi-disc sets, box sets and Plex edition tags. You can
  change the naming templates in Settings.
- **Keeps only the languages you want.** Choose which audio and subtitle languages to keep, or
  keep them all.
- **Helps with discs TheDiscDB doesn't know.** Riparr rips them to a staging folder and shows
  you what it can find: the disc's own title labels, DVD menu text, and a sheet of screenshots
  for every title. You can play any title in VLC with one click. If you like, an AI model
  (Gemini, OpenAI, or one you run yourself) suggests names for you to check. Discs with several
  episodes in one title can be split into separate episodes. Nothing reaches your library until
  you've named it and pressed Promote.
- **Lets you add discs to TheDiscDB**, so the next person with that disc gets it recognised
  automatically. Riparr fills in the details from your rip, including box photos taken with
  your phone. A small [browser extension](extension/README.md) keeps you signed in to
  TheDiscDB so contributions go through automatically.
- **Works from your phone.** Sign in with Plex, then scan a barcode in a shop to see whether
  you already own that film or whether the disc would be an upgrade. You can keep a wish list
  too, and import your Plex Watchlist into it.
- **Connects to Home Assistant.** A [custom integration](custom_components/riparr/README.md)
  shows rip progress and lets you rip, eject or pause from Home Assistant, including from a
  phone notification.

## Install with Docker

You need a machine with an optical drive that Docker can see (usually `/dev/sr0`).

The image doesn't include MakeMKV, because MakeMKV's licence doesn't allow it to be
redistributed. Instead, the container downloads MakeMKV from makemkv.com and builds it the
first time it starts. This takes a few minutes and only happens again when MakeMKV is updated.
You have to accept the [MakeMKV EULA](https://www.makemkv.com/eula/) by setting
`MAKEMKV_ACCEPT_EULA=yes`; the container won't start without it.

Build the image:

```bash
docker build -t riparr -f app/Dockerfile app
```

Run it:

```bash
docker run -d --name riparr \
  --device=/dev/sr0 \
  -p 8080:8080 \
  -v /path/to/config:/config \
  -v /path/to/movies:/movies \
  -v /path/to/tv:/tv \
  -v /path/to/identify:/identify \
  -e PUID=99 -e PGID=100 -e UMASK=022 \
  -e MAKEMKV_ACCEPT_EULA=yes \
  riparr
```

Then open `http://<your-server>:8080`.

| Folder | What goes there |
|---|---|
| `/config` | Riparr's settings and history, plus the MakeMKV build. Map it to a folder that's kept, or you'll lose your settings when the container is recreated. |
| `/movies`, `/tv` | Your existing movie and TV library folders, the ones Plex or Jellyfin watch. |
| `/identify` | Staging for discs that need naming before they go into the library. |

`PUID` and `PGID` set who owns the ripped files (99 and 100 are Unraid's defaults).

**MakeMKV key:** without one, MakeMKV runs in trial mode. Set `MAKEMKV_KEY` to your own key,
or to `BETA` to use the free beta key MakeMKV publishes on its forum.

**Unraid:** add the template at [`app/unraid/riparr.xml`](app/unraid/riparr.xml). It sets up
the drive, the folders and the settings above.

Everything else is set on the Settings page in the app.

## Run it on Windows or Linux without Docker

Install [MakeMKV](https://www.makemkv.com/) and the [.NET 10 SDK](https://dotnet.microsoft.com/),
then from the repository folder:

```bash
dotnet run --project app/src/Riparr.Web
```

Open the address it prints (usually `http://localhost:5039`) and set your library folders in
Settings.

## Optional: naming help from AI

Under Settings → AI you can pick Gemini, OpenAI, or **Custom** for any OpenAI-compatible server
you run yourself, such as [Ollama](https://ollama.com) (`http://<host>:11434/v1/`, no API key).
Riparr sends the model each title's screenshots and details, so the model has to accept images.

Gemini Flash works best. Local models on an 8 GB graphics card weren't good enough in our tests:
`gemma3:4b` runs but gets most names wrong, and Qwen's vision models run out of memory. Plan on
more than 8 GB of VRAM if you want to run the model yourself.

## Credits

- [MakeMKV](https://www.makemkv.com/) does the ripping. Riparr isn't affiliated with MakeMKV.
- Disc information comes from [TheDiscDB](https://thediscdb.com/).
- This product uses the TMDB API but is not endorsed or certified by
  [TMDB](https://www.themoviedb.org/).
- Barcode lookups for wish-list items use [UPCitemdb](https://www.upcitemdb.com/).
- Riparr isn't affiliated with Plex, Jellyfin or Home Assistant.

## Disclaimer

Riparr is meant for making backups of discs you own, where the law where you live allows it.
We don't condone piracy or copyright infringement, and you're responsible for making sure your
use of Riparr is legal where you are.

## Development

The app is a .NET 10 Blazor Server solution in `app/`:

```
app/src/Riparr.Core/            matching, naming, hashing, releases
app/src/Riparr.Infrastructure/  MakeMKV, TheDiscDB, TMDB and Plex clients, drives, jobs, storage
app/src/Riparr.Web/             the web app
app/tests/Riparr.Tests/         tests
app/tools/Riparr.Eval/          run the naming pipeline on a disc without the UI
custom_components/riparr/       Home Assistant integration
extension/                      TheDiscDB cookie-sync browser extension
```

```bash
dotnet build app/Riparr.slnx
dotnet test  app/Riparr.slnx
```

## License

GPLv3. See [LICENSE](LICENSE).
