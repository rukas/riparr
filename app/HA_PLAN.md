# Home Assistant integration — plan

Goal: Riparr shows up in Home Assistant as a device with live sensors and fires HA events at key
moments, so automations can notify phones, announce on speakers and refresh Plex. Built in two
halves: a **status API in Riparr** and a **HACS custom integration** (`riparr`) that reads it.
This first version is **read-only**; controls come after (see "Later phases").

## Where things stand today

- Riparr has no JSON status API. The only HTTP endpoints are `/media/...` (preview streams and
  contact sheets) and `/contribution/cookie`. The Blazor pages read services directly.
- **Drives** — `DriveMonitor.GetStatuses()` returns `DriveStatus` (index, name, `DriveDiscState`,
  `MatchLabel`, `Scan`, `Error`) and raises `DriveMonitor.Changed` on every transition.
- **Rip jobs** — `IRipJobStore.GetAll()` returns `RipJob` (status, `Progress`, titles, release
  info, `CompletedAt`). There is **no change event**: `RipJobWorker` changes `Status`/`Progress`
  in place and the UI polls.
- **Releases** — `IReleaseStore.GetAllAsync()`; `Release.Status`, `AllTitlesNamed`, `AllSubmitted`.
- **Health** — `HealthService.GetStatusAsync()` (MakeMKV present, drive access, ffmpeg).
- **Disk space** — `Io/DiskSpace` and `Output.MinFreeSpaceGb`.
- **No authentication** anywhere in the app.

## Part 1 — Riparr status API (built)

Built on `feature/home-assistant`: `Riparr.Core/Status/*`, `Riparr.Infrastructure/Status/*`,
`Riparr.Web/Endpoints/StatusEndpoints.cs`, the worker hooks in `RipJobWorker`, and a **Home Assistant**
tab in Settings with the key field and a "Generate a key" button. Tests are in `StatusApiTests` and
`RipJobWorkerTests.PublishesRipStartedAndCompletedEvents`. Where it differs from the design below:
- The endpoints were checked live against a mock instance, not with `WebApplicationFactory` (the test
  project doesn't reference the web host). The key check is unit-tested through `ApiKeyCheck`.
- `apiVersion` (the contract version, 1) was added, because Riparr has no build version yet
  (`version` reads 1.0.0, and the top bar's `v0.0.0-dev` is a placeholder).
- Free space is a `libraries` list (movies and TV roots) instead of a single `output`.
- The stream sends a `ping` event after 30 s with nothing else to send.

### 1.1 Snapshot endpoint

`GET /api/v1/status` returns one JSON document that holds everything HA polls:

```jsonc
{
  "apiVersion": 1,
  "version": "1.0.0",
  "health": { "makeMkv": true, "driveAccess": true, "healthy": true },
  "libraries": [                  // both roots listed even when they share a volume
    { "name": "movies", "path": "D:\\Movies", "freeBytes": 812345678901, "minFreeBytes": 50000000000, "low": false },
    { "name": "tv", "path": "D:\\TV", "freeBytes": 812345678901, "minFreeBytes": 50000000000, "low": false }
  ],
  "drives": [
    {
      "index": 0, "name": "BD-RE ASUS BW-16D1HT",
      "state": "ripping",            // DriveDiscState, snake_case
      "discLabel": "The Matrix (1999)", // MatchLabel ?? scan disc name
      "identified": true,
      "matchedBy": "disc_hash",       // disc_hash | upc | suggestion | null
      "error": null,
      "job": {                        // the drive's active (queued/running) job, else null
        "id": "…", "status": "running", "release": "The Matrix (1999)",
        "disc": 1, "discCount": 2,
        "titlesDone": 1, "titlesTotal": 3,
        "percent": 42,               // overall %, see 1.4
        "currentOp": "Saving to MKV file",
        "startedAt": "…", "etaSeconds": 1260
      }
    }
  ],
  "queue": { "queued": 1, "running": 1 },
  "lastRip": { "id": "…", "release": "Heat (1995)", "disc": 1, "status": "completed", "completedAt": "…", "coverUrl": "…", "error": null },
  "releases": { "needsNaming": 2, "needsDetails": 0, "readyToSubmit": 1, "readyToPromote": 0 }
}
```

- Built by a new `StatusSnapshotService` (Infrastructure) from the services above, so the endpoint
  and the event stream share one composer. The DTOs are records in `Riparr.Core/Status/`.
- Enums are serialized as snake_case strings. They are part of the contract: the HA integration's
  `options` lists for enum sensors are built from them, so a new state is an API version bump.

### 1.2 Event stream (push)

`GET /api/v1/events` is a Server-Sent Events stream. HA keeps one connection open, which gives
instant updates without polling every few seconds.

- `event: status` — the full snapshot, sent on connect and whenever it changes. Changes are
  coalesced to at most one every 2 s, so rip progress doesn't flood HA.
- Lifecycle events, one per occurrence, each carrying `driveIndex`, `release`, `disc` and
  `jobId` where they apply:

| Event | When |
|---|---|
| `disc_inserted` | drive leaves `no_disc` |
| `disc_identified` | `MatchLabel` set (hash, UPC or suggestion) — includes `matchedBy` |
| `scan_ready` | drive reaches `scanned`: waiting for review in the UI |
| `scan_failed` | drive reaches `scan_failed` — includes `error` |
| `drive_not_responding` | drive reaches `not_responding` |
| `disc_removed` | drive returns to `no_disc` |
| `rip_started` | job goes to `running` |
| `rip_completed` | job `completed` — includes `outputDirectory`, `titles`, `durationSeconds`, `coverUrl` |
| `rip_failed` | job `failed` — includes `error` |
| `rip_canceled` | job `canceled` |
| `release_completed` | every disc of a multi-disc release is ripped |
| `disk_space_low` | free space drops below `MinFreeSpaceGb` |

- Plumbing: a new singleton `RiparrEventHub` (Infrastructure) with `Publish(RiparrEvent)` and an
  `IAsyncEnumerable` subscription per SSE client (bounded `Channel`, oldest dropped).
  - Drive events: diff the previous vs current `DriveStatus` list inside a `DriveMonitor.Changed`
    handler.
  - Job events: `RipJobWorker` calls the hub at its existing status transitions (lines ~77, 85,
    133–146 today). Add `RipJob.StartedAt` for ETA and duration.
  - Release completion: from the worker's release write-back.
- **Snapshot** changes come from the same hooks plus a 2 s progress tick while any job is running
  (progress updates are too frequent to publish one by one).

### 1.3 Authentication

New setting `Api:Key` (settings page and `Riparr__Api__Key` env var). When set, `/api/v1/*`
requires the `X-Api-Key` header (constant-time compare); when empty, the API is **off** (404), so
nobody gets a surprise open endpoint after updating. The settings page gets a "Generate" button
and shows the key once. The Blazor UI stays unauthenticated as it is today.

### 1.4 Progress and ETA

`percent` is the job's overall progress:
- **One-pass jobs** (`OnePass`): MakeMKV's `OverallPercent` once `IsSaving`, else 0.
- **Per-title jobs**: `(titlesDone + CurrentTitlePercent/100) / titlesTotal`, weighted by title
  `Size` when every size is known.
- `etaSeconds`: elapsed save time ÷ fraction done, minus elapsed; null below 3% (too noisy).

### 1.5 Tests (Riparr.Tests)

- Snapshot composer: mapping of each `DriveDiscState`, active-job matching per drive, counts.
- Progress/ETA math for one-pass, per-title, size-weighted, and early-progress null.
- Drive-diff event generation (each transition → expected event, no duplicates on repeat polls).
- Endpoint tests via `WebApplicationFactory`: 404 with no key set, 401 for a wrong key, 200 + shape
  for the right key; SSE sends a `status` event on connect.

## Part 2 — HACS integration (`custom_components/riparr`) (built)

Built as designed below, except zeroconf discovery (2.1, optional) was left out. Usage and example
automations: `custom_components/riparr/README.md`. Tests: `ha_tests/` (15, pytest-homeassistant-custom-component).
- **Run them on Linux** (Home Assistant doesn't run on Windows):
  `pip install -r ha_tests/requirements.txt && pytest ha_tests` from the repo root.
- **On this Windows machine** they ran against HA 2026.2 (the newest that supports Python 3.13), using
  local-only stubs for `fcntl`/`resource` and a pytest plugin that skips HA's socket block. None of
  that is in the repo. HA 2026.8 itself was not tested.
- **Checked live:** the client against a mock Riparr (auth error, status, SSE parsing). The drive-event
  bridge is covered by `DriveMonitorTests.Status_bridge_publishes_insert_identify_scan_and_removal`,
  because the mock drive can't eject.

Lives in this repo at the root (`custom_components/riparr/` + `hacs.json`) so the API and the
integration change together; it can move to its own repo later if HACS validation pushes for it.
Python, targets HA **2026.8** (the user's version) and newer.

### 2.1 Setup

- **Config flow**: host URL (e.g. `http://t470p.local:5039`) + API key; validates with
  `GET /api/v1/status`. Reauth flow on 401.
- **Zeroconf** discovery (optional, phase 2b): Riparr advertises `_riparr._tcp` so HA offers to
  add it. Skipped if mDNS from the Docker/Unraid host is awkward.
- One **device** for the Riparr server, plus a **sub-device per drive** (`via_device`) so each drive
  gets its own card and area.

### 2.2 Data flow

- A `DataUpdateCoordinator` holds the latest snapshot. A background task keeps the SSE
  connection open (aiohttp, reconnect with backoff) and pushes each `status` event into the
  coordinator with `async_set_updated_data`.
- Fallback poll of `/api/v1/status` every 60 s, and immediately after reconnect, so a missed event
  never leaves stale state.
- Entities go `unavailable` when the stream has been down and the poll fails (e.g. the laptop is
  asleep).

### 2.3 Entities

Per drive (sub-device):

| Entity | Type | Value / attributes |
|---|---|---|
| Status | `sensor` (enum) | `no_disc`, `reading`, `detected`, `scanning`, `scanned`, `scan_failed`, `ripping`, `not_responding` |
| Disc | `sensor` | disc label; attrs `identified`, `matched_by`, `error` |
| Rip progress | `sensor` (%) | `percent`; attrs `release`, `disc`/`disc_count`, `titles_done`/`titles_total`, `current_op` |
| Rip ETA | `sensor` (timestamp) | now + `etaSeconds`, so dashboards show "in 21 min" |
| Disc inserted | `binary_sensor` | on unless `no_disc` |
| Needs attention | `binary_sensor` (problem) | on for `scanned` (waiting for review), `scan_failed`, `not_responding` |

Server device:

| Entity | Type | Value |
|---|---|---|
| Active rips / Queued rips | `sensor` | counts |
| Last rip | `sensor` | release name; attrs status, completed_at, cover_url |
| Last rip cover | `image` | cover art of the last rip, for a dashboard tile |
| Free space | `sensor` (data size, GB) | output volume free space |
| Low disk space | `binary_sensor` (problem) | `output.low` |
| Healthy | `binary_sensor` (problem, inverted) | MakeMKV + drive access |
| Releases needing names / ready to submit | `sensor` | counts (diagnostic category) |

### 2.4 Events on the HA bus

Every lifecycle event from 1.2 is re-fired as `riparr_event` with `type` set to the event name and
the payload as data, plus `device_id` of the drive. Also exposed as **device triggers** ("Riparr
drive 0: rip completed"), so automations can be built in the UI without typing YAML.

### 2.5 Integration tests

`pytest-homeassistant-custom-component`: config flow (good key, bad key, unreachable), entity
values from a fixture snapshot, SSE event → `riparr_event` fired, unavailable on disconnect.

### 2.6 Starter automations (docs, not code)

Shipped as examples in the integration README, set up for this house:
- **Rip finished** → notification to both Pixels with the cover art, and `plex.refresh_library`
  (or a Plex scan of the target section) so it appears right away.
- **Disc stuck / scan failed** → high-priority phone notification.
- **Multi-disc release** → TTS on the Front Room AVR "Disc 2 of 4 done — insert disc 3".
- **Disc waiting for review** for more than 10 minutes → nudge notification.

## Later phases (controls)

Not in the first version; listed so the API leaves room for them.
- `POST /api/v1/drives/{i}/eject`, `/rescan`, `POST /api/v1/jobs/{id}/cancel` → HA `button`s.
- `POST /api/v1/drives/{i}/rip` — rip with defaults, only for DiscDB-identified discs → a button
  plus **actionable phone notifications** ("Heat (1995) detected — Rip it / Ignore").
- `text` entity per drive to type a UPC (`DriveMonitor.MatchUpcAsync`).
- `switch` to pause the queue (e.g. while Plex is playing, since the laptop is on Wi-Fi).
- HA **repairs** for low disk space and an unhealthy host.

## Order of work

1. Core DTOs + `StatusSnapshotService` + progress/ETA, with tests.
2. `Api:Key` setting and `/api/v1/status`, with endpoint tests.
3. `RiparrEventHub`, worker/monitor hooks, `/api/v1/events`, with tests.
4. Integration skeleton: manifest, config flow, coordinator with polling only.
5. SSE listener + entities + `riparr_event` + device triggers.
6. Install on the real HA (copy into `/config/custom_components` or add the repo to HACS as a
   custom repository) against the real Riparr instance; write README + starter automations.
