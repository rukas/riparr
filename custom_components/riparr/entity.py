"""Base entities: one device for the Riparr server, one per optical drive."""

from __future__ import annotations

from collections.abc import Callable, Iterable
from typing import Any

from homeassistant.core import callback
from homeassistant.helpers.device_registry import DeviceInfo
from homeassistant.helpers.entity import Entity
from homeassistant.helpers.update_coordinator import CoordinatorEntity

from .coordinator import (
    RiparrCoordinator,
    drive_display_name,
    drive_identifier,
    drive_key,
    server_identifier,
)


def server_device_info(coordinator: RiparrCoordinator) -> DeviceInfo:
    """The Riparr server device."""
    data = coordinator.data or {}
    return DeviceInfo(
        identifiers={server_identifier(coordinator.config_entry.entry_id)},
        name="Riparr",
        manufacturer="Riparr",
        model="Disc ripping server",
        sw_version=data.get("version"),
        configuration_url=coordinator.client.url,
    )


class RiparrEntity(CoordinatorEntity[RiparrCoordinator]):
    """An entity about the Riparr server as a whole."""

    _attr_has_entity_name = True

    def __init__(self, coordinator: RiparrCoordinator, key: str) -> None:
        super().__init__(coordinator)
        self._attr_unique_id = f"{coordinator.config_entry.entry_id}_{key}"
        self._attr_device_info = server_device_info(coordinator)


def drive_device_info(entry_id: str, drive: dict[str, Any]) -> DeviceInfo:
    """One drive's device: named after its alias, with what the drive reports about itself."""
    hardware = drive.get("hardware") or {}
    return DeviceInfo(
        identifiers={drive_identifier(entry_id, drive_key(drive))},
        name=f"Riparr drive {drive_display_name(drive)}",
        manufacturer=hardware.get("vendor") or "Riparr",
        model=hardware.get("model") or "Optical drive",
        sw_version=hardware.get("firmware"),
        serial_number=hardware.get("serial"),
        via_device=server_identifier(entry_id),
    )


class RiparrDriveEntity(CoordinatorEntity[RiparrCoordinator]):
    """An entity about one optical drive, on that drive's own device. The drive is found by its key (hardware
    id), not its position, so it stays the same drive when letters change or drives are replugged."""

    _attr_has_entity_name = True

    def __init__(self, coordinator: RiparrCoordinator, key: str, suffix: str) -> None:
        super().__init__(coordinator)
        self.key = key
        entry_id = coordinator.config_entry.entry_id
        self._attr_unique_id = f"{entry_id}_drive_{key}_{suffix}"
        self._attr_device_info = drive_device_info(entry_id, self.drive or {"index": key})

    @property
    def drive(self) -> dict[str, Any] | None:
        """This drive in the latest status, or None when it's gone (a USB drive unplugged)."""
        for drive in (self.coordinator.data or {}).get("drives", []):
            if drive_key(drive) == self.key:
                return drive
        return None

    @property
    def available(self) -> bool:
        return super().available and self.drive is not None


@callback
def async_track_drives(
    coordinator: RiparrCoordinator,
    add_entities: Callable[[Iterable[Entity]], None],
    make: Callable[[str], Iterable[Entity]],
) -> None:
    """Add a drive's entities now for every drive Riparr reports, and later for drives that appear."""
    known: set[str] = set()

    @callback
    def _add_new() -> None:
        entities: list[Entity] = []
        for drive in (coordinator.data or {}).get("drives", []):
            key = drive_key(drive)
            if key not in known:
                known.add(key)
                entities.extend(make(key))
        if entities:
            add_entities(entities)

    _add_new()
    coordinator.config_entry.async_on_unload(coordinator.async_add_listener(_add_new))
