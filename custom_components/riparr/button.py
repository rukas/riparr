"""Buttons on each drive: rip the scanned disc, eject, scan again, cancel the rip."""

from __future__ import annotations

from collections.abc import Awaitable, Callable
from dataclasses import dataclass
from typing import Any

from homeassistant.components.button import ButtonEntity, ButtonEntityDescription
from homeassistant.core import HomeAssistant
from homeassistant.exceptions import HomeAssistantError
from homeassistant.helpers.entity_platform import AddConfigEntryEntitiesCallback

from .api import RiparrClient, RiparrError
from .coordinator import RiparrConfigEntry, RiparrCoordinator
from .entity import RiparrDriveEntity, async_track_drives

PARALLEL_UPDATES = 1


@dataclass(frozen=True, kw_only=True)
class RiparrButtonDescription(ButtonEntityDescription):
    """A drive button: when it can be pressed, and what pressing it asks Riparr to do."""

    available_fn: Callable[[dict[str, Any]], bool]
    press_fn: Callable[[RiparrClient, dict[str, Any]], Awaitable[Any]]


def _drive_free(drive: dict[str, Any]) -> bool:
    """No rip has the drive. A rip that has ejected its disc and is only uploading from a Riparr Agent
    ("discReleased") doesn't: the next disc can be scanned, ejected or ripped (that rip waits its turn)."""
    job = drive.get("job")
    return not job or bool(job.get("discReleased"))


def _job_id(drive: dict[str, Any]) -> str | None:
    return (drive.get("job") or {}).get("id")


DRIVE_BUTTONS: tuple[RiparrButtonDescription, ...] = (
    RiparrButtonDescription(
        key="rip",
        translation_key="rip",
        icon="mdi:record-circle-outline",
        available_fn=lambda d: d.get("state") == "scanned" and _drive_free(d),
        press_fn=lambda c, d: c.async_rip(d["index"]),
    ),
    RiparrButtonDescription(
        key="eject",
        translation_key="eject",
        icon="mdi:eject",
        available_fn=lambda d: d.get("state") not in ("no_disc", "offline") and _drive_free(d),
        press_fn=lambda c, d: c.async_eject(d["index"]),
    ),
    RiparrButtonDescription(
        key="scan",
        translation_key="scan",
        icon="mdi:disc-alert",
        # A drive with a rip queued can still read "scanned" until Riparr's next poll: no rescanning it.
        available_fn=lambda d: d.get("state") in ("detected", "scanned", "scan_failed") and _drive_free(d),
        press_fn=lambda c, d: c.async_scan(d["index"]),
    ),
    RiparrButtonDescription(
        key="cancel_rip",
        translation_key="cancel_rip",
        icon="mdi:cancel",
        available_fn=lambda d: _job_id(d) is not None,
        press_fn=lambda c, d: c.async_cancel_job(_job_id(d)),
    ),
)


async def async_setup_entry(
    hass: HomeAssistant,
    entry: RiparrConfigEntry,
    async_add_entities: AddConfigEntryEntitiesCallback,
) -> None:
    """Create each drive's buttons as drives appear."""
    coordinator = entry.runtime_data
    async_track_drives(
        coordinator,
        async_add_entities,
        lambda key: [RiparrDriveButton(coordinator, key, d) for d in DRIVE_BUTTONS],
    )


class RiparrDriveButton(RiparrDriveEntity, ButtonEntity):
    """A control for one drive. Unavailable while it doesn't apply (no Rip until the disc is scanned)."""

    entity_description: RiparrButtonDescription

    def __init__(
        self, coordinator: RiparrCoordinator, key: str, description: RiparrButtonDescription
    ) -> None:
        super().__init__(coordinator, key, description.key)
        self.entity_description = description

    @property
    def available(self) -> bool:
        drive = self.drive
        return super().available and drive is not None and self.entity_description.available_fn(drive)

    async def async_press(self) -> None:
        drive = self.drive
        if drive is None:
            raise HomeAssistantError("Riparr no longer reports this drive")
        await press(self.coordinator, drive, self.entity_description)


async def press(
    coordinator: RiparrCoordinator, drive: dict[str, Any], description: RiparrButtonDescription
) -> None:
    """Ask Riparr to do a button's action, showing Riparr's reason when it refuses."""
    try:
        await description.press_fn(coordinator.client, drive)
    except RiparrError as err:
        raise HomeAssistantError(str(err)) from err
    await coordinator.async_request_refresh()
