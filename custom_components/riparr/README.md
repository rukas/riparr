# Riparr for Home Assistant

Shows Riparr's drives, rip progress and finished rips in Home Assistant, fires an event at each
step (disc inserted, scan ready, rip finished, …) for automations, and lets you rip, eject, rescan,
cancel and pause the queue from Home Assistant, including from a phone notification.

## Install

1. In Riparr: **Settings → Home Assistant → Generate a key**. The status API stays off until a key is set.
2. Copy `custom_components/riparr` into Home Assistant's `/config/custom_components/`, or add this
   repository to HACS as a custom repository (category: Integration). Restart Home Assistant.
3. **Settings → Devices & services → Add integration → Riparr.** Enter Riparr's address (where its web
   page opens, e.g. `http://192.168.1.50:5039`) and the key.

Home Assistant keeps a connection open to Riparr's event stream, so changes show up within a couple
of seconds. If the connection drops, it reconnects and polls once a minute in the meantime. If the key
changes in Riparr, Home Assistant asks for the new one.

## What you get

**Riparr** (the server device)

| Entity | What it shows |
|---|---|
| Active rips, Queued rips | How many rips are running or waiting for their drive |
| Last rip | The latest finished rip's name; its status, disc, finish time, cover and any error as attributes |
| Last rip cover | The cover art of the last rip, for a picture card |
| Movies free space, TV free space | Free space on each library's disk |
| Staging free space, Staging used | Free space on the identify staging folder (where discs not in TheDiscDB rip to), and how much is sitting in it waiting to be named and promoted |
| Movies / TV / Staging space low | On below Riparr's minimum free space (*Settings → Library*; never on while that's 0) |
| Can't rip | On when MakeMKV is missing or Riparr sees no drive |
| Busy | On while a restart would cut something short: a rip queued or running, a disc being read, or background work below |
| Background tasks | How many release jobs are running: AI suggestions, contact sheets, episode splitting, copying to the library. The `tasks` attribute lists each with its progress; `summary` has one line per task |
| Releases needing names / details, ready to submit / promote | Ripped releases waiting on you in Riparr |
| Pause rip queue (switch) | On holds queued rips (they stay Queued until it's turned off); rips already running carry on. Riparr's Rips page shows it's paused, with a Resume button. A Riparr restart resumes the queue |

**Riparr drive Upstairs** (one device per optical drive)

Each drive's device is named after the alias you give it in Riparr (the drive's settings on the scan page),
or its drive letter when it has none, and follows a rename. Drives are tracked by hardware id, so a drive
keeps its entities when its letter changes or USB drives are replugged. The device shows the drive's make,
model, firmware and serial.

| Entity | What it shows |
|---|---|
| Status | No disc, Reading disc, Disc detected, Scanning, Ready to review, Scan failed, Ripping, Not responding |
| Disc | The disc's name once identified (else its label); how it was identified as an attribute |
| Rip progress | Percent of the whole rip; release, disc, titles done and the current step as attributes |
| Rip finishes | When the rip should finish, to the minute |
| Disc inserted | On while a disc is in the drive |
| Needs attention | On while the drive waits on you: a scan to review, a failed scan, or a stuck drive |
| Rip (button) | Rips the scanned disc with Riparr's defaults: what the Review screen would rip if you opened it and pressed Rip. Discs not in TheDiscDB rip to staging for naming, as they would from Riparr. Available once the disc is scanned |
| Eject (button) | Ejects the disc. Not while the drive is ripping |
| Scan disc (button) | Scans the disc again (after a failed scan, or to refresh it) |
| Cancel rip (button) | Cancels the drive's queued or running rip |

When Riparr refuses (no space left, the library folder is missing, the drive is busy), the button shows
Riparr's reason as an error.

## Actions

`riparr.rip`, `riparr.eject`, `riparr.scan` and `riparr.cancel_rip` do the same as the buttons for a
drive device (`device_id`). They're there for automations, which usually know the drive from an event's
`device_id`:

```yaml
action: riparr.rip
data:
  device_id: "{{ trigger.event.data.device_id }}"
```

## Blueprint: rip from a phone notification

`blueprints/automation/riparr/disc_ready_notification.yaml` (in this repository): when Riparr finishes
scanning a disc, it sends a phone notification with **Rip** and **Eject** buttons, and tapping one does it.
Options: only notify for discs found in TheDiscDB, and how long the buttons stay live.

Import it from **Settings → Automations & scenes → Blueprints → Import blueprint** with the file's URL on
GitHub, or copy it to `/config/blueprints/automation/riparr/` and reload automations. Then
**Create automation** from it and pick your phone.

## Events

Every step fires `riparr_event` on the Home Assistant bus. The data has `type`, `device_id` (the drive's
device, or the server's), `entry_id`, `at` and the details below. Each type is also a **device
trigger**: in the automation editor pick *Device → Riparr drive E: → Rip completed*.

| `type` | Device | Details |
|---|---|---|
| `disc_inserted`, `disc_removed` | drive | `drive_index`, `drive_name` (the alias, else the letter), `drive_alias`, `hardware_id`, `disc_label` |
| `disc_identified` | drive | as above, plus `matched_by` (`disc_hash`, `upc`, `suggestion`) |
| `scan_ready` | drive | the scan finished; the disc is ready to review in Riparr |
| `scan_failed` | drive | plus `error` |
| `drive_not_responding` | drive | Windows is stuck on the disc |
| `rip_started` | drive | `job_id`, `release`, `disc`, `disc_count`, `identified`, `cover_url` |
| `rip_completed`, `rip_canceled` | drive | as above, plus `output_directory`, `titles_completed`, `titles_total`, `duration_seconds` |
| `rip_failed` | drive | as above, plus `error` |
| `release_completed` | server | every disc of a multi-disc release is ripped: `release`, `disc_count`, `cover_url` |
| `disk_space_low` | server | `library`, `path`, `free_bytes`, `min_free_bytes` |
| `task_started`, `task_finished` | server | `release_id`, `release`, `kind` (`ai_identify`, `contact_sheets`, `episode_split`, `promote`); finished adds `duration_seconds` |

## Example automations

Phone notification with the cover when a rip finishes, and a Plex refresh so it shows up right away:

```yaml
alias: Riparr – rip finished
triggers:
  - trigger: event
    event_type: riparr_event
    event_data:
      type: rip_completed
actions:
  - action: notify.mobile_app_pixel_10_pro
    data:
      title: "Rip finished"
      message: >-
        {{ trigger.event.data.release }}
        {% if trigger.event.data.disc_count > 1 %}(disc {{ trigger.event.data.disc }} of {{ trigger.event.data.disc_count }}){% endif %}
        – {{ (trigger.event.data.duration_seconds / 60) | round }} min
      data:
        image: "{{ trigger.event.data.cover_url }}"
  - action: plex.refresh_library
    data:
      server_name: Deer Creek Manor   # your Plex server's name
      library_name: Movies
```

A stuck drive or a failed scan, as a high-priority notification:

```yaml
alias: Riparr – drive needs help
triggers:
  - trigger: event
    event_type: riparr_event
    event_data: { type: scan_failed }
  - trigger: event
    event_type: riparr_event
    event_data: { type: drive_not_responding }
actions:
  - action: notify.mobile_app_pixel_10_pro
    data:
      title: "Riparr: {{ trigger.event.data.drive_name }} needs help"
      message: "{{ trigger.event.data.error or 'The drive stopped responding. Eject the disc.' }}"
      data:
        priority: high
        ttl: 0
```

Announce the next disc of a box set on the living-room speaker:

```yaml
alias: Riparr – next disc
triggers:
  - trigger: event
    event_type: riparr_event
    event_data: { type: rip_completed }
conditions:
  - "{{ trigger.event.data.disc_count > 1 and trigger.event.data.disc < trigger.event.data.disc_count }}"
actions:
  - action: tts.speak
    target:
      entity_id: tts.home_assistant_cloud
    data:
      media_player_entity_id: media_player.front_room_avr
      message: >-
        Disc {{ trigger.event.data.disc }} of {{ trigger.event.data.release }} is done.
        Put in disc {{ trigger.event.data.disc + 1 }}.
```

A reminder when a disc has sat waiting for review for ten minutes:

```yaml
alias: Riparr – disc waiting
triggers:
  - trigger: state
    entity_id: binary_sensor.riparr_drive_e_needs_attention
    to: "on"
    for: { minutes: 10 }
actions:
  - action: notify.mobile_app_pixel_10_pro
    data:
      message: "{{ states('sensor.riparr_drive_e_disc') }} is waiting for review in Riparr."
```

A notification when AI suggestions are ready to review:

```yaml
alias: Riparr – AI suggestions ready
triggers:
  - trigger: event
    event_type: riparr_event
    event_data: { type: task_finished, kind: ai_identify }
actions:
  - action: notify.mobile_app_pixel_10_pro
    data:
      message: "AI suggestions are ready for {{ trigger.event.data.release }}."
```
