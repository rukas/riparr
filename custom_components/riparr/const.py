"""Constants for the Riparr integration."""

from datetime import timedelta
from typing import Final

DOMAIN: Final = "riparr"

CONF_API_KEY: Final = "api_key"

# The Riparr status API contract this integration was written against (the status document's apiVersion).
SUPPORTED_API_VERSION: Final = 1

# The event stream pushes every change; the poll only covers a dropped stream.
POLL_INTERVAL: Final = timedelta(seconds=60)
RECONNECT_MIN_SECONDS: Final = 5
RECONNECT_MAX_SECONDS: Final = 60

# Fired on the Home Assistant bus for every lifecycle event Riparr sends.
EVENT_RIPARR: Final = "riparr_event"

# DriveDiscState values, as the API serializes them.
DRIVE_STATES: Final = [
    "no_disc",
    "reading",
    "detected",
    "scanning",
    "scanned",
    "scan_failed",
    "ripping",
    "not_responding",
    "offline",
    "disconnected",
]

# States where a drive is waiting on a person: a scan to review, a failed scan, a stuck drive.
ATTENTION_STATES: Final = {"scanned", "scan_failed", "not_responding"}

# Events about one drive, offered as device triggers on the drive's device.
DRIVE_EVENT_TYPES: Final = [
    "disc_inserted",
    "disc_identified",
    "scan_ready",
    "scan_failed",
    "drive_not_responding",
    "disc_removed",
    "rip_started",
    "rip_completed",
    "rip_failed",
    "rip_canceled",
]

# Events about Riparr as a whole, offered on the server device.
SERVER_EVENT_TYPES: Final = [
    "release_completed",
    "disk_space_low",
    "task_started",
    "task_finished",
]

# Background work on a release, as the API names it.
TASK_KINDS: Final = {
    "ai_identify": "AI suggestions",
    "contact_sheets": "Contact sheets",
    "episode_split": "Episode splitting",
    "promote": "Copying to library",
}
