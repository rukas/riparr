"""Actions on a drive (riparr.rip, riparr.eject, riparr.scan, riparr.cancel_rip), for automations and blueprints.

They take the drive's device rather than a button entity, so an automation can act on the device a
riparr_event names (its `device_id`), such as ripping from an actionable phone notification.
"""

from __future__ import annotations

from typing import Any

import voluptuous as vol

from homeassistant.config_entries import ConfigEntryState
from homeassistant.core import HomeAssistant, ServiceCall
from homeassistant.exceptions import ServiceValidationError
from homeassistant.helpers import config_validation as cv, device_registry as dr

from .button import DRIVE_BUTTONS, press
from .const import DOMAIN
from .coordinator import RiparrCoordinator, drive_identifier, drive_key

SCHEMA = vol.Schema({vol.Required("device_id"): cv.string})

# Action name → the drive button it presses.
ACTIONS = {"rip": "rip", "eject": "eject", "scan": "scan", "cancel_rip": "cancel_rip"}


def _drive_for_device(hass: HomeAssistant, device_id: str) -> tuple[RiparrCoordinator, dict[str, Any]]:
    """The loaded Riparr entry and the drive (in its latest status) that a drive device stands for."""
    device = dr.async_get(hass).async_get(device_id)
    if device is None:
        raise ServiceValidationError(f"No device {device_id}")
    for entry_id in device.config_entries:
        entry = hass.config_entries.async_get_entry(entry_id)
        if entry is None or entry.domain != DOMAIN or entry.state is not ConfigEntryState.LOADED:
            continue
        coordinator: RiparrCoordinator = entry.runtime_data
        for drive in (coordinator.data or {}).get("drives", []):
            if drive_identifier(entry_id, drive_key(drive)) in device.identifiers:
                return coordinator, drive
    raise ServiceValidationError(f"{device.name_by_user or device.name} isn't a Riparr drive Riparr reports now")


def async_setup_services(hass: HomeAssistant) -> None:
    """Register the drive actions (once, for every Riparr entry)."""
    descriptions = {d.key: d for d in DRIVE_BUTTONS}

    for action, button_key in ACTIONS.items():

        async def _handle(call: ServiceCall, button_key: str = button_key) -> None:
            coordinator, drive = _drive_for_device(hass, call.data["device_id"])
            description = descriptions[button_key]
            if button_key == "cancel_rip" and not description.available_fn(drive):
                raise ServiceValidationError("That drive isn't ripping")
            await press(coordinator, drive, description)

        hass.services.async_register(DOMAIN, action, _handle, schema=SCHEMA)
