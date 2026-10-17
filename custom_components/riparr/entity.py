"""Base entities: one device for the Riparr server, one per optical drive."""

from __future__ import annotations

from collections.abc import Callable, Iterable
from typing import Any

from homeassistant.core import callback
from homeassistant.helpers.device_registry import DeviceInfo
from homeassistant.helpers.entity import Entity
from homeassistant.helpers.update_coordinator import CoordinatorEntity

from .coordinator import RiparrCoordinator, drive_identifier, server_identifier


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


class RiparrDriveEntity(CoordinatorEntity[RiparrCoordinator]):
    """An entity about one optical drive, on that drive's own device."""

    _attr_has_entity_name = True

    def __init__(self, coordinator: RiparrCoordinator, index: int, key: str) -> None:
        super().__init__(coordinator)
        self.index = index
        entry_id = coordinator.config_entry.entry_id
        self._attr_unique_id = f"{entry_id}_drive_{index}_{key}"
        drive = self.drive or {}
        self._attr_device_info = DeviceInfo(
            identifiers={drive_identifier(entry_id, index)},
            name=f"Riparr drive {drive.get('name') or index}",
            manufacturer="Riparr",
            model="Optical drive",
            via_device=server_identifier(entry_id),
        )

    @property
    def drive(self) -> dict[str, Any] | None:
        """This drive in the latest status, or None when it's gone (a USB drive unplugged)."""
        for drive in (self.coordinator.data or {}).get("drives", []):
            if drive.get("index") == self.index:
                return drive
        return None

    @property
    def available(self) -> bool:
        return super().available and self.drive is not None


@callback
def async_track_drives(
    coordinator: RiparrCoordinator,
    add_entities: Callable[[Iterable[Entity]], None],
    make: Callable[[int], Iterable[Entity]],
) -> None:
    """Add a drive's entities now for every drive Riparr reports, and later for drives that appear."""
    known: set[int] = set()

    @callback
    def _add_new() -> None:
        entities: list[Entity] = []
        for drive in (coordinator.data or {}).get("drives", []):
            index = drive.get("index")
            if isinstance(index, int) and index not in known:
                known.add(index)
                entities.extend(make(index))
        if entities:
            add_entities(entities)

    _add_new()
    coordinator.config_entry.async_on_unload(coordinator.async_add_listener(_add_new))
