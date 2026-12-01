"""The Riparr integration: disc ripping status from a Riparr server."""

from __future__ import annotations

from homeassistant.const import CONF_URL, Platform
from homeassistant.core import HomeAssistant, callback
from homeassistant.helpers import config_validation as cv, device_registry as dr, entity_registry as er
from homeassistant.helpers.aiohttp_client import async_get_clientsession
from homeassistant.helpers.typing import ConfigType

from .api import RiparrClient
from .const import CONF_API_KEY, DOMAIN
from .coordinator import (
    RiparrConfigEntry,
    RiparrCoordinator,
    drive_display_name,
    drive_identifier,
    drive_key,
    server_identifier,
)
from .services import async_setup_services

PLATFORMS: list[Platform] = [
    Platform.BINARY_SENSOR,
    Platform.BUTTON,
    Platform.IMAGE,
    Platform.SENSOR,
    Platform.SWITCH,
]

CONFIG_SCHEMA = cv.config_entry_only_config_schema(DOMAIN)


async def async_setup(hass: HomeAssistant, config: ConfigType) -> bool:
    """Register the drive actions (riparr.rip and friends), shared by every Riparr entry."""
    async_setup_services(hass)
    return True


async def async_setup_entry(hass: HomeAssistant, entry: RiparrConfigEntry) -> bool:
    """Connect to Riparr, create the entities, and start listening for events."""
    client = RiparrClient(
        async_get_clientsession(hass), entry.data[CONF_URL], entry.data[CONF_API_KEY]
    )
    coordinator = RiparrCoordinator(hass, entry, client)
    await coordinator.async_config_entry_first_refresh()
    entry.runtime_data = coordinator

    _migrate_drives_to_hardware_ids(hass, entry, coordinator)

    await hass.config_entries.async_forward_entry_setups(entry, PLATFORMS)

    _sync_drive_devices(hass, entry, coordinator)
    entry.async_on_unload(
        coordinator.async_add_listener(lambda: _sync_drive_devices(hass, entry, coordinator))
    )

    # Started after the platforms so the drive devices exist when the first events arrive.
    entry.async_create_background_task(
        hass, coordinator.async_listen(), f"riparr_events_{entry.entry_id}"
    )
    return True


async def async_unload_entry(hass: HomeAssistant, entry: RiparrConfigEntry) -> bool:
    """Unload the entities; the event stream task is cancelled with the entry."""
    return await hass.config_entries.async_unload_platforms(entry, PLATFORMS)


async def async_remove_config_entry_device(
    hass: HomeAssistant, entry: RiparrConfigEntry, device_entry: dr.DeviceEntry
) -> bool:
    """Let a drive Riparr no longer reports be deleted; the server and current drives stay."""
    entry_id = entry.entry_id
    kept = {server_identifier(entry_id)}
    coordinator: RiparrCoordinator | None = getattr(entry, "runtime_data", None)
    if coordinator is not None:
        kept |= {
            drive_identifier(entry_id, drive_key(drive))
            for drive in (coordinator.data or {}).get("drives", [])
        }
    return not (device_entry.identifiers & kept)


@callback
def _migrate_drives_to_hardware_ids(
    hass: HomeAssistant, entry: RiparrConfigEntry, coordinator: RiparrCoordinator
) -> None:
    """Move drives set up by position onto their hardware id, keeping their entity ids and devices.

    Before drive aliases, drives were keyed by their position in Riparr's list, which changes when USB drives
    are replugged. Riparr now reports a hardware id that follows the physical drive; the drive at each
    position today takes over the entities and device made for that position.
    """
    entities = er.async_get(hass)
    devices = dr.async_get(hass)
    entry_id = entry.entry_id
    for drive in (coordinator.data or {}).get("drives", []):
        old_key, new_key = str(drive.get("index")), drive_key(drive)
        if old_key == new_key:
            continue
        old_prefix, new_prefix = f"{entry_id}_drive_{old_key}_", f"{entry_id}_drive_{new_key}_"
        for entity in er.async_entries_for_config_entry(entities, entry_id):
            if not entity.unique_id.startswith(old_prefix):
                continue
            new_unique_id = new_prefix + entity.unique_id.removeprefix(old_prefix)
            if entities.async_get_entity_id(entity.domain, entity.platform, new_unique_id) is None:
                entities.async_update_entity(entity.entity_id, new_unique_id=new_unique_id)
        device = devices.async_get_device(identifiers={drive_identifier(entry_id, old_key)})
        if device is not None and devices.async_get_device(
            identifiers={drive_identifier(entry_id, new_key)}
        ) is None:
            devices.async_update_device(
                device.id, new_identifiers={drive_identifier(entry_id, new_key)}
            )


@callback
def _sync_drive_devices(
    hass: HomeAssistant, entry: RiparrConfigEntry, coordinator: RiparrCoordinator
) -> None:
    """Keep each drive's device name on its alias when it's renamed in Riparr.

    A name the user gave the device in Home Assistant (name_by_user) is left alone; it shows instead.
    """
    devices = dr.async_get(hass)
    for drive in (coordinator.data or {}).get("drives", []):
        device = devices.async_get_device(
            identifiers={drive_identifier(entry.entry_id, drive_key(drive))}
        )
        name = f"Riparr drive {drive_display_name(drive)}"
        if device is not None and device.name != name:
            devices.async_update_device(device.id, name=name)
