"""Binary sensors: a disc in each drive, drives waiting on you, low library space, an unhealthy host."""

from __future__ import annotations

from typing import Any

from homeassistant.components.binary_sensor import (
    BinarySensorDeviceClass,
    BinarySensorEntity,
)
from homeassistant.core import HomeAssistant
from homeassistant.helpers.entity_platform import AddConfigEntryEntitiesCallback

from .const import ATTENTION_STATES
from .coordinator import RiparrConfigEntry, RiparrCoordinator
from .entity import RiparrDriveEntity, RiparrEntity, async_track_drives
from .sensor import library_label

PARALLEL_UPDATES = 0


async def async_setup_entry(
    hass: HomeAssistant,
    entry: RiparrConfigEntry,
    async_add_entities: AddConfigEntryEntitiesCallback,
) -> None:
    """Create the server's binary sensors, then each drive's as drives appear."""
    coordinator = entry.runtime_data
    entities: list[BinarySensorEntity] = [RiparrHealthSensor(coordinator), RiparrBusySensor(coordinator)]
    entities.extend(
        RiparrLowSpaceSensor(coordinator, lib["name"])
        for lib in (coordinator.data or {}).get("libraries", [])
        if lib.get("name")
    )
    async_add_entities(entities)

    async_track_drives(
        coordinator,
        async_add_entities,
        lambda key: [
            RiparrDiscInsertedSensor(coordinator, key),
            RiparrNeedsAttentionSensor(coordinator, key),
        ],
    )


class RiparrHealthSensor(RiparrEntity, BinarySensorEntity):
    """On when Riparr can't rip: MakeMKV missing or no drive found."""

    _attr_translation_key = "host_problem"
    _attr_device_class = BinarySensorDeviceClass.PROBLEM

    def __init__(self, coordinator: RiparrCoordinator) -> None:
        super().__init__(coordinator, "host_problem")

    @property
    def _health(self) -> dict[str, Any]:
        return (self.coordinator.data or {}).get("health") or {}

    @property
    def is_on(self) -> bool | None:
        healthy = self._health.get("healthy")
        return None if healthy is None else not healthy

    @property
    def extra_state_attributes(self) -> dict[str, Any]:
        health = self._health
        attrs = {"makemkv": health.get("makeMkv"), "drive_access": health.get("driveAccess")}
        # The Docker image's last MakeMKV install: which version runs now and whether a change failed.
        install = health.get("makeMkvInstall")
        if install:
            attrs["makemkv_version"] = install.get("installed")
            attrs["makemkv_install"] = install.get("result")
            attrs["makemkv_install_message"] = install.get("message")
        return attrs


class RiparrBusySensor(RiparrEntity, BinarySensorEntity):
    """On while a restart would cut something short: a rip, a disc being read, or background work."""

    _attr_translation_key = "busy"
    _attr_device_class = BinarySensorDeviceClass.RUNNING

    def __init__(self, coordinator: RiparrCoordinator) -> None:
        super().__init__(coordinator, "busy")

    @property
    def is_on(self) -> bool | None:
        return (self.coordinator.data or {}).get("busy")


class RiparrLowSpaceSensor(RiparrEntity, BinarySensorEntity):
    """On when a library root has less free space than Riparr's minimum (Output:MinFreeSpaceGb)."""

    _attr_translation_key = "library_low_space"
    _attr_device_class = BinarySensorDeviceClass.PROBLEM

    def __init__(self, coordinator: RiparrCoordinator, library: str) -> None:
        super().__init__(coordinator, f"{library}_low_space")
        self.library = library
        self._attr_translation_placeholders = {"library": library_label(library)}

    @property
    def is_on(self) -> bool | None:
        for lib in (self.coordinator.data or {}).get("libraries", []):
            if lib.get("name") == self.library:
                return lib.get("low")
        return None


class RiparrDiscInsertedSensor(RiparrDriveEntity, BinarySensorEntity):
    """On while the drive has a disc in it."""

    _attr_translation_key = "disc_inserted"

    def __init__(self, coordinator: RiparrCoordinator, key: str) -> None:
        super().__init__(coordinator, key, "disc_inserted")

    @property
    def is_on(self) -> bool | None:
        drive = self.drive
        return None if drive is None else drive.get("state") != "no_disc"


class RiparrNeedsAttentionSensor(RiparrDriveEntity, BinarySensorEntity):
    """On while the drive waits on a person: a scan to review, a failed scan, or a stuck drive."""

    _attr_translation_key = "needs_attention"
    _attr_device_class = BinarySensorDeviceClass.PROBLEM

    def __init__(self, coordinator: RiparrCoordinator, key: str) -> None:
        super().__init__(coordinator, key, "needs_attention")

    @property
    def is_on(self) -> bool | None:
        drive = self.drive
        return None if drive is None else drive.get("state") in ATTENTION_STATES

    @property
    def extra_state_attributes(self) -> dict[str, Any] | None:
        drive = self.drive
        return {"reason": drive.get("state"), "error": drive.get("error")} if drive else None
