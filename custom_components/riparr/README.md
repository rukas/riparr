# Riparr for Home Assistant

Shows Riparr's drives, rip progress and finished rips in Home Assistant, fires an event at each
step (disc inserted, scan ready, rip finished, …) for automations, and lets you rip, eject, rescan,
cancel and pause the queue from Home Assistant, including from a phone notification.

[Riparr](../../README.md) rips Blu-rays, DVDs and 4K UHD discs with MakeMKV and files them into your
Plex or Jellyfin library. You need Riparr running somewhere Home Assistant can reach, and Home
Assistant 2026.8 or later.

## Install

1. In Riparr: **Settings → Home Assistant → Generate a key**. The status API stays off until a key is set.
2. Install the integration, then restart Home Assistant. Either:
   - **With HACS:** open HACS, choose **⋮ → Custom repositories**, add `https://github.com/rukas/riparr`
     with the type **Integration**, then find **Riparr** in HACS and download it.
   - **By hand:** copy the `custom_components/riparr` folder into Home Assistant's
     `/config/custom_components/`.
3. **Settings → Devices & services → Add integration → Riparr.** Enter Riparr's address (where its web
   page opens: `http://<your-server>:5193` in Docker, or `http://<your-pc>:5193` when it runs straight
   on Windows or Linux with `--urls http://0.0.0.0:5193`) and the key.

The key lets Home Assistant start and cancel rips and eject discs, so keep it as private as a
password. You can generate a new one in Riparr at any time, and Home Assistant will ask for it.

Home Assistant keeps a connection open to Riparr's event stream, so changes show up within a couple
of seconds. If the connection drops, it reconnects and polls once a minute in the meantime.

## What you get

<p>
  <img src="../../docs/images/ha-server.png" width="380" alt="The Riparr device in Home Assistant: the pause switch and the server's sensors">
  <img src="../../docs/images/ha-drive.png" width="300" alt="A Riparr drive device in Home Assistant: its Rip, Eject, Scan and Cancel buttons and its sensors">
</p>

**Riparr** (the server device)

| Entity | What it shows |
|---|---|
| Active rips, Queued rips | How many rips are running or waiting for their drive |
| Last rip | The latest finished rip's name; its status, disc, finish time, cover and any error as attributes |
| Last rip cover | The cover art of the last rip, for a picture card |
| Movies free space, TV free space | Free space on each library's disk |
| Staging free space, Staging used | Free space on the identify staging folder (where discs not in TheDiscDB rip to), and how much is sitting in it waiting to be named and promoted |
| Movies / TV / Staging space low | On when free space drops below the minimum in *Settings → Library* (never, if that's 0) |
| Can't rip | On when MakeMKV is missing or Riparr sees no drive. In Docker, the `makemkv_version`, `makemkv_install` (installed, updated, unchanged or failed) and `makemkv_install_message` attributes show what the last restart did about MakeMKV |
| Busy | On while a restart would cut something short: a rip queued or running, a disc being read, or background work below |
| Background tasks | How many release jobs are running: AI suggestions, contact sheets, episode splitting, copying to the library. The `tasks` attribute lists each with its progress; `summary` has one line per task |
| Releases needing names, Releases needing details, Releases ready to submit, Releases ready to promote | Ripped releases waiting on you in Riparr |
| Pause rip queue (switch) | On holds queued rips (they stay Queued until it's turned off); rips already running carry on. Riparr's Rips page shows it's paused, with a Resume button. A Riparr restart resumes the queue |

**Riparr drive E:** (one device per optical drive)

Each drive's device is named after the alias you give it in Riparr (the drive's settings on the scan page),
or its drive letter when it has none, and follows a rename. Drives are tracked by hardware id, so a drive
keeps its entities when its letter changes or USB drives are replugged. The device shows the drive's make,
model, firmware and serial.
A drive Riparr no longer sees can be deleted from its device page (⋮ → Delete).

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

When Riparr finishes scanning a disc, this blueprint sends a phone notification with **Rip** and
**Eject** buttons, and tapping one does it. Options: only notify for discs found in TheDiscDB, and how
long the buttons stay live.

[![Open your Home Assistant instance and show the blueprint import dialog with this blueprint pre-filled.](https://my.home-assistant.io/badges/blueprint_import.svg)](https://my.home-assistant.io/redirect/blueprint_import/?blueprint_url=https%3A%2F%2Fgithub.com%2Frukas%2Friparr%2Fblob%2Fmain%2Fblueprints%2Fautomation%2Friparr%2Fdisc_ready_notification.yaml)

Or import it from **Settings → Automations & scenes → Blueprints → Import blueprint** with this URL:

```
https://github.com/rukas/riparr/blob/main/blueprints/automation/riparr/disc_ready_notification.yaml
```

You can also copy [`disc_ready_notification.yaml`](../../blueprints/automation/riparr/disc_ready_notification.yaml)
to `/config/blueprints/automation/riparr/` and reload automations. Then **Create automation** from the
blueprint and pick your phone.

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

Change `notify.mobile_app_your_phone` to your own phone's notify action, and the drive and speaker
entities to yours.

Phone notification with the cover when a rip finishes, and a Plex refresh so it shows up right away:

```yaml
alias: "Riparr: rip finished"
triggers:
  - trigger: event
    event_type: riparr_event
    event_data:
      type: rip_completed
actions:
  - action: notify.mobile_app_your_phone
    data:
      title: "Rip finished"
      message: >-
        {{ trigger.event.data.release }}
        {% if trigger.event.data.disc_count > 1 %}(disc {{ trigger.event.data.disc }} of {{ trigger.event.data.disc_count }}){% endif %}
        · {{ (trigger.event.data.duration_seconds / 60) | round }} min
      data:
        image: "{{ trigger.event.data.cover_url }}"
  - action: plex.refresh_library
    data:
      server_name: My Plex Server    # your Plex server's name
      library_name: Movies
```

A stuck drive or a failed scan, as a high-priority notification:

```yaml
alias: "Riparr: drive needs help"
triggers:
  - trigger: event
    event_type: riparr_event
    event_data: { type: scan_failed }
  - trigger: event
    event_type: riparr_event
    event_data: { type: drive_not_responding }
actions:
  - action: notify.mobile_app_your_phone
    data:
      title: "Riparr: {{ trigger.event.data.drive_name }} needs help"
      message: "{{ trigger.event.data.error or 'The drive stopped responding. Eject the disc.' }}"
      data:
        priority: high
        ttl: 0
```

Announce the next disc of a box set on the living-room speaker:

```yaml
alias: "Riparr: next disc"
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
      media_player_entity_id: media_player.living_room
      message: >-
        Disc {{ trigger.event.data.disc }} of {{ trigger.event.data.release }} is done.
        Put in disc {{ trigger.event.data.disc + 1 }}.
```

A reminder when a disc has sat waiting for review for ten minutes:

```yaml
alias: "Riparr: disc waiting"
triggers:
  - trigger: state
    entity_id: binary_sensor.riparr_drive_e_needs_attention
    to: "on"
    for: { minutes: 10 }
actions:
  - action: notify.mobile_app_your_phone
    data:
      message: "{{ states('sensor.riparr_drive_e_disc') }} is waiting for review in Riparr."
```

A notification when AI suggestions are ready to review:

```yaml
alias: "Riparr: AI suggestions ready"
triggers:
  - trigger: event
    event_type: riparr_event
    event_data: { type: task_finished, kind: ai_identify }
actions:
  - action: notify.mobile_app_your_phone
    data:
      message: "AI suggestions are ready for {{ trigger.event.data.release }}."
```
