# Library search, UPC scanner and cover photos — plan

Goal: answer "do I already have this?" from a phone while shopping for used Blu-rays/DVDs. Search
Riparr and Plex by title, UPC or ASIN, scan a UPC with the phone camera, and see which formats are
already owned. Also let the phone add front and back cover photos to a release.

All four phases are built on `feature/library-search` (one branch). What changed from the original plan is
noted per phase.

## Where things stood

- **Releases** — `IReleaseStore` (SQLite, one row per release). `Release` carries `MediaTitle`, `Year`,
  `Upc`, `Asin`, `TmdbId`, `MediaType`, `CoverUrl`, and per-disc `ReleaseDisc.Format`
  ("Blu-ray" / "4K UHD" / "DVD"). `FindByReleaseAsync(upc, asin)` existed; there was no title search.
  `UpcCode` already compared 12-digit UPC-A and 13-digit EAN forms.
- **TheDiscDB** — `IDiscDbClient.GetByUpcAsync` identifies a product from a UPC (title, TMDB id, discs).
- **Covers** — only a **front** cover, inlined as a `data:` URI on `Release.CoverUrl` (5 MB cap) by the
  contribution editor. `StatusComposer` put that into the status API's `lastRip`, so an uploaded cover sent a
  multi-MB data URI to Home Assistant on every status read.
- **No Plex integration.** No authentication in the app.

## Remote access (decided)

The phone reaches Riparr over the user's **WireGuard VPN on the UniFi gateway**. Riparr is never exposed to
the internet — it has no login.

Live camera access needs a secure context (`https://` or `localhost`); plain `http://<lan-ip>:port` blocks
`getUserMedia`. WireGuard gives no certificate, so:

- **Plain HTTP (works today)** — Scan is a one-tap "take a photo" input; Riparr reads the barcode from the
  photo on the server.
- **HTTPS (optional, later)** — a hostname pointing at Riparr's LAN IP (DuckDNS or an owned domain), a Let's
  Encrypt certificate via the DNS-01 challenge, and a reverse proxy on Unraid (Nginx Proxy Manager, SWAG or
  Caddy) with WebSockets on. A local DNS record on the UniFi gateway covers DNS-rebinding filters. No code
  change: the scanner switches to the live viewfinder when `window.isSecureContext` is true.

Both are written up on the Docs page ("Search, barcodes & box photos").

## Phase 1 — Plex client and library index (built)

- **Settings → Plex** — `Plex:BaseUrl`, `Plex:Token`, `Plex:RefreshMinutes` (default 10), with a "Read the
  library now" button. Empty address/token = Plex left out of the search.
- **Sign in with Plex** (as Overseerr/Tautulli) — `PlexAccountClient`: plex.tv PIN (`/api/v2/pins`), Plex's sign-in
  page in a popup opened by the click itself (`wwwroot/js/plex-auth.js`, a link if it's blocked), poll the PIN for
  the token, list servers (`/api/v2/resources`), then try each server's LAN http address, its plex.direct https
  name and direct remote addresses (never relays) until one reads the library. Saves token + address; a shared
  server's own token is used. `Plex:ClientId` is made once so Plex lists Riparr as one device.
  *Changed:* there's no token field — sign-in is the way in (an env var still works); the address field stays,
  filled in by sign-in, for servers that report an address Riparr can't reach (Docker bridge networking).
  "Sign out" forgets the token.
- **`IPlexClient` / `PlexClient`** (`Riparr.Infrastructure/Plex`) — `X-Plex-Token` header (never in the URL),
  JSON. Reads `/library/sections`, then each movie/show section's `all?includeGuids=1` in pages of 1000;
  `allLeaves` for a show's seasons and episode resolutions; `/photo/:/transcode` for small posters.
- **`PlexLibraryIndex`** — in-memory, keyed by TMDB id and folded title (`TitleKey`). A failed refresh keeps
  the last good copy. `PlexLibraryWorker` refreshes on start, on the interval, and straight away when the
  address or token changes. Show detail is cached until the next refresh.
- **Formats** — `MediaFormats` puts disc formats and Plex resolutions on one scale: SD (DVD) < HD (Blu-ray,
  720p/1080p) < 4K.
- **Health flyout** — a Plex row (counts, or the error).
- Posters are fetched through Riparr (`/api/plex/thumb/{ratingKey}`) so the token never reaches the browser.

## Phase 2 — Search (built)

- Magnifier in the top bar → `/search?q=…` (the query is in the address, so Back and bookmarks work). A web
  manifest makes "Add to Home Screen" open the search full-screen.
- `LibraryQuery` classifies the box: barcode-length digits → UPC/EAN, `B0…` → ASIN, else a title with an
  optional trailing year. If a title + year finds nothing, it retries with the number as part of the title
  ("Blade Runner 2049").
- `LibrarySearchService` merges Riparr releases (box sets answer for each movie in them) and Plex items into
  one hit per title, by TMDB id or folded title + year (±1).
- A UPC/ASIN is first looked up in TheDiscDB (every UPC form) to learn what the product is; failing that, a
  Riparr release with that code stands in. The product card shows its formats.
- **Verdict** — Have it / Upgrade (the product's best format beats the best owned) / Not in your library.
  *Changed:* the "Partly" (missing TV seasons) verdict was dropped; shows list their seasons and episode
  counts instead.
- Notes explain what couldn't be checked (Plex not set up or unreachable, TheDiscDB unreachable, unknown
  barcode).

## Phase 3 — UPC scanner (built)

- `BarcodeScanner` component next to the search box.
- **Photo** (any page): the button is an `InputFile` with `capture="environment"`; the browser scales the
  photo to 2000 px, and `ZxingBarcodeDecoder` reads UPC-A/UPC-E/EAN-13/EAN-8 on the server.
- **Live** (secure pages): `wwwroot/js/barcode-scanner.js` opens the rear camera. With the browser's own
  `BarcodeDetector` (Android Chrome) codes are read in the page; otherwise (iPhone) a frame is sent every
  half second and read on the server like a photo. *Changed:* no zxing-wasm is vendored — the server-side
  reader covers browsers without `BarcodeDetector`.
- If the camera can't be opened, the button falls back to taking a photo.
- The same scanner (`Compact`, icon-only, viewfinder over the page) sits beside the editor's UPC box and fills it.
- *Changed:* images are decoded with **SkiaSharp** (MIT). ImageSharp 4 needs a Six Labors licence key for
  Release builds (and every ImageSharp 3.x has open advisories), so it was dropped. The Docker image gets
  Skia's native library from `SkiaSharp.NativeAssets.Linux.NoDependencies`.

## Phase 4 — Front and back cover photos (built)

- `Release.BackCoverUrl` (new `BackCoverUrl` column, added like the earlier ones).
- `ICoverStore` / `FileCoverStore` — `{DataPath}/covers/{releaseId}/front.jpg|back.jpg`, turned upright from
  EXIF, scaled to ≤ 2000 px, re-encoded as JPEG (no EXIF/location kept). Addresses are
  `covers/{id}/{side}.jpg?v={stamp}`, served by `/covers/{id}/{file}` with long caching.
- `CoverMaintenanceWorker` (start-up) moves existing `data:` covers into files and deletes cover folders of
  releases that no longer exist. The status API (`CoverUrls.ForApi`) never sends a `data:` image; Home
  Assistant turns Riparr's relative cover paths into full URLs (`RiparrCoordinator.absolute_url`).
- `/release/{id}/photos` — phone page with a card per side (Take photo / Choose image / Remove).
- The contribution editor gains a back-cover row and saves uploads to the cover store. Each side has **Take
  photo** (`capture="environment"`, opens the phone camera) and **Upload image**. A photo saved on one device
  appears at once wherever the release is open (`ICoverStore.Announce` → `Changed`). *Changed:* the QR code
  for handing off to a phone was dropped — the user runs the web app on the phone directly.
- A back photo is read for a barcode: it fills an empty UPC, and a different UPC is only offered, never
  overwritten.
- Contributions upload both images under one `storageId`: `/api/contribute/images/{front|back}/upload/{id}`
  and `frontImageUrl` / `backImageUrl` = `{storageId}/{side}.jpg` (checked against TheDiscDB's
  `ContributionEndpoints.cs` and `CreateContribution.cs`).
- The rip worker copies a stored front cover into the rip folder as before.

## Verification

- Unit tests: `LibraryLogicTests`, `PlexClientTests`, `LibrarySearchServiceTests`, `CoverStoreTests` (incl.
  EXIF orientation, inline-cover migration, barcode reading at 0° and 90°). Full suite green.
- Mock-mode browser check against a fake Plex server: title/TV/UPC search, phone layout, photo page upload,
  back-photo barcode → UPC offer, live update of the open editor, Settings → Plex.
- **Not verified:** a real phone camera (the browser pane blocks the camera), a real Plex server, a live
  TheDiscDB contribution with a back image, the Docker image build, and `ha_tests` (needs MSVC build tools on
  Windows to install).

## Open questions

- Plex Pass webhooks (`library.new`) could refresh the index instantly; polling is enough for now.
- Perspective correction for box photos shot at an angle (needs OpenCV) — only if rectangle crops aren't enough.
- A "Bought it" action that ticks a wish-list entry off at the till; an offline copy of the wish list on the phone.

## Follow-ups (#55–#58, branch `feature/wishlist-upc-crop`)

- **UPCitemdb (#55)** — `IUpcLookupClient` / `UpcItemDbClient`: a UPC TheDiscDB doesn't know is named by UPCitemdb
  (free trial endpoint, or `UpcItemDb:ApiKey` for the paid `/v1` one). Hits and misses are cached per UPC in
  `riparr-releases.db` (`upc_lookups`; misses re-asked after 30 days); a 429 / `TOO_FAST` / `EXCEED_LIMIT` holds
  further calls until `X-RateLimit-Reset` and shows "UPC lookup unavailable", never blocking. `TitleHints` takes a
  listing title apart (title, disc formats, seasons, year) and drops shop noise. Used by the Contributions editor
  (search TMDB for the cleaned title; use the formats as the release title) and by `/search` for unknown barcodes.
- **Wish list (#56)** — `WishItem` (movie, or show + seasons; format Any / Blu-ray or better / 4K only; note; max
  price) in `riparr-releases.db` (`wishlist`). `WishList.Check` gives the search verdict **On your wish list**, which
  outranks the others, calls out a wrong format and says which wanted seasons a set covers or which are owned.
  `WishListService` ticks entries off from Plex and ripped/promoted releases (`WishListWorker`: after Plex/Watchlist
  refreshes, list changes, and every 5 minutes); "Whole series" expands to TMDB's seasons minus owned ones; an undone
  tick isn't re-ticked. `/wishlist`: TMDB add, filters, edit, Got/Undo, and import from pasted text or Google
  Takeout Keep `.json` with confirmation of uncertain matches.
- **Plex Watchlist (#57)** — `PlexWatchlistClient` reads Discover's `library/sections/watchlist/all` (and an item's
  `library/metadata/{key}` when the list leaves its ids out) with `Plex:AccountToken`, now kept at sign-in (older
  sign-ins fall back to the server token). `PlexWatchlist` caches it in SQLite (`plex_watchlist`) and refreshes with
  the library; a show gets its TMDB season list. Items merge into the wish list with a Plex badge; editing or ticking
  one saves a local override (same id), which wins. Settings → Plex: use the Watchlist (off by default), remove items
  once got (off by default); Health shows the last sync.
- **Crop box photos (#58)** — `CoverPhotoInput` + `wwwroot/js/cover-crop.js` (Cropper.js 1.6.2, MIT, vendored in
  `wwwroot/lib/cropperjs`): after Take photo / Choose image the photo is drawn upright (EXIF applied), shown full
  screen with a crop box (big handles, pinch/scroll zoom, Reset) that starts on the box when it stands out from a
  plain background, and only the crop (≤ 2400 px) is uploaded. The back's barcode is read from the whole photo. Used
  by `CoverCapture` (photo page) and the editor's Take photo; the scanner, search and the editor's Upload image keep
  the no-crop path.
