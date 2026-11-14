"""Sensors: each drive's status, disc and rip progress; the server's queue, last rip and free space."""

from __future__ import annotations

from collections.abc import Callable
from dataclasses import dataclass
from datetime import datetime, timedelta
from typing import Any

from homeassistant.components.sensor import (
    SensorDeviceClass,
    SensorEntity,
    SensorEntityDescription,
    SensorStateClass,
)
from homeassistant.const import PERCENTAGE, UnitOfInformation
from homeassistant.core import HomeAssistant
from homeassistant.helpers.entity_platform import AddConfigEntryEntitiesCallback
from homeassistant.util import dt as dt_util

from .const import DRIVE_STATES, TASK_KINDS
from .coordinator import RiparrConfigEntry, RiparrCoordinator
from .entity import RiparrDriveEntity, RiparrEntity, async_track_drives

PARALLEL_UPDATES = 0


@dataclass(frozen=True, kw_only=True)
class RiparrSensorDescription(SensorEntityDescription):
    """A sensor's value and attributes, read from a drive's status (drive sensors) or the whole status."""

    value_fn: Callable[[dict[str, Any]], Any]
    attrs_fn: Callable[[dict[str, Any]], dict[str, Any]] | None = None


def _job_attrs(drive: dict[str, Any]) -> dict[str, Any]:
    job = drive.get("job") or {}
    return {
        "release": job.get("release"),
        "disc": job.get("disc"),
        "disc_count": job.get("discCount"),
        "titles_done": job.get("titlesDone"),
        "titles_total": job.get("titlesTotal"),
        "current_operation": job.get("currentOp"),
        "job_status": job.get("status"),
    }


def eta_timestamp(seconds: Any) -> datetime | None:
    """When a rip with this many seconds left should finish, to the nearest minute.

    Rounded because the ETA is recomputed on every push: an exact timestamp would change state every
    few seconds and fill the recorder.
    """
    if not isinstance(seconds, (int, float)):
        return None
    finish = dt_util.utcnow() + timedelta(seconds=seconds)
    rounded = finish.replace(second=0, microsecond=0)
    return rounded + timedelta(minutes=1) if finish.second >= 30 else rounded


DRIVE_SENSORS: tuple[RiparrSensorDescription, ...] = (
    RiparrSensorDescription(
        key="status",
        translation_key="drive_status",
        device_class=SensorDeviceClass.ENUM,
        options=DRIVE_STATES,
        value_fn=lambda d: d.get("state") if d.get("state") in DRIVE_STATES else None,
        attrs_fn=lambda d: {
            "error": d.get("error"),
            "alias": d.get("alias"),
            "drive_name": d.get("name"),
            "hardware_id": d.get("hardwareId"),
        },
    ),
    RiparrSensorDescription(
        key="disc",
        translation_key="disc",
        value_fn=lambda d: d.get("discLabel"),
        attrs_fn=lambda d: {
            "identified": d.get("identified"),
            "matched_by": d.get("matchedBy"),
        },
    ),
    RiparrSensorDescription(
        key="rip_progress",
        translation_key="rip_progress",
        native_unit_of_measurement=PERCENTAGE,
        state_class=SensorStateClass.MEASUREMENT,
        value_fn=lambda d: (d.get("job") or {}).get("percent"),
        attrs_fn=_job_attrs,
    ),
    RiparrSensorDescription(
        key="rip_eta",
        translation_key="rip_eta",
        device_class=SensorDeviceClass.TIMESTAMP,
        value_fn=lambda d: eta_timestamp((d.get("job") or {}).get("etaSeconds")),
    ),
)


_TASK_BYTE_FIELDS = {
    "percent": "percent",
    "bytes_done": "bytesDone",
    "bytes_total": "bytesTotal",
    "bytes_per_second": "bytesPerSecond",
    "eta_seconds": "etaSeconds",
}


def _copy_task(status: dict[str, Any]) -> dict[str, Any] | None:
    """The running promote (copy to the library), when there is one."""
    return next((t for t in status.get("tasks") or [] if t.get("kind") == "promote"), None)


def _copy_attrs(status: dict[str, Any]) -> dict[str, Any]:
    task = _copy_task(status) or {}
    rate = task.get("bytesPerSecond")
    return {
        "release": task.get("release"),
        "progress": task.get("progress"),
        "bytes_done": task.get("bytesDone"),
        "bytes_total": task.get("bytesTotal"),
        "speed_mb_s": round(rate / 1_000_000, 1) if isinstance(rate, (int, float)) else None,
        "finishes_at": eta_timestamp(task.get("etaSeconds")),
    }


def _tasks_attrs(status: dict[str, Any]) -> dict[str, Any]:
    tasks = status.get("tasks") or []
    return {
        "tasks": [
            {
                "release": t.get("release"),
                "kind": t.get("kind"),
                "task": TASK_KINDS.get(t.get("kind"), t.get("kind")),
                "progress": t.get("progress"),
                # Set only for work measured in bytes (a promote copying to the library).
                **{
                    attr: t[key]
                    for attr, key in _TASK_BYTE_FIELDS.items()
                    if t.get(key) is not None
                },
            }
            for t in tasks
        ],
        # One line per task, for a markdown card or a notification.
        "summary": "\n".join(
            f"{t.get('release') or 'A release'}: {t.get('progress') or TASK_KINDS.get(t.get('kind'), t.get('kind'))}"
            for t in tasks
        ),
    }


def _releases(key: str) -> Callable[[dict[str, Any]], Any]:
    return lambda s: (s.get("releases") or {}).get(key)


def _last_rip_attrs(status: dict[str, Any]) -> dict[str, Any]:
    last = status.get("lastRip") or {}
    return {
        "status": last.get("status"),
        "disc": last.get("disc"),
        "completed_at": last.get("completedAt"),
        "cover_url": last.get("coverUrl"),
        "error": last.get("error"),
    }


SERVER_SENSORS: tuple[RiparrSensorDescription, ...] = (
    RiparrSensorDescription(
        key="active_rips",
        translation_key="active_rips",
        state_class=SensorStateClass.MEASUREMENT,
        value_fn=lambda s: (s.get("queue") or {}).get("running"),
    ),
    RiparrSensorDescription(
        key="queued_rips",
        translation_key="queued_rips",
        state_class=SensorStateClass.MEASUREMENT,
        value_fn=lambda s: (s.get("queue") or {}).get("queued"),
    ),
    RiparrSensorDescription(
        key="background_tasks",
        translation_key="background_tasks",
        state_class=SensorStateClass.MEASUREMENT,
        value_fn=lambda s: len(s.get("tasks") or []),
        attrs_fn=_tasks_attrs,
    ),
    RiparrSensorDescription(
        key="library_copy_progress",
        translation_key="library_copy_progress",
        native_unit_of_measurement=PERCENTAGE,
        state_class=SensorStateClass.MEASUREMENT,
        value_fn=lambda s: (_copy_task(s) or {}).get("percent"),
        attrs_fn=_copy_attrs,
    ),
    RiparrSensorDescription(
        key="last_rip",
        translation_key="last_rip",
        value_fn=lambda s: (s.get("lastRip") or {}).get("release"),
        attrs_fn=_last_rip_attrs,
    ),
    RiparrSensorDescription(
        key="releases_needing_names",
        translation_key="releases_needing_names",
        state_class=SensorStateClass.MEASUREMENT,
        value_fn=_releases("needsNaming"),
    ),
    RiparrSensorDescription(
        key="releases_needing_details",
        translation_key="releases_needing_details",
        state_class=SensorStateClass.MEASUREMENT,
        value_fn=_releases("needsDetails"),
    ),
    RiparrSensorDescription(
        key="releases_ready_to_submit",
        translation_key="releases_ready_to_submit",
        state_class=SensorStateClass.MEASUREMENT,
        value_fn=_releases("readyToSubmit"),
    ),
    RiparrSensorDescription(
        key="releases_ready_to_promote",
        translation_key="releases_ready_to_promote",
        state_class=SensorStateClass.MEASUREMENT,
        value_fn=_releases("readyToPromote"),
    ),
)

# "identify" is the staging folder unmatched discs rip into, until they're named and promoted.
LIBRARY_LABELS = {"movies": "Movies", "tv": "TV", "identify": "Staging"}


def library_label(name: str) -> str:
    """Display name of a library root ("movies" → "Movies"; "agent:Laptop" → "Laptop staging")."""
    if name.startswith("agent:"):
        return f"{name.removeprefix('agent:')} staging"
    return LIBRARY_LABELS.get(name, name.title())


async def async_setup_entry(
    hass: HomeAssistant,
    entry: RiparrConfigEntry,
    async_add_entities: AddConfigEntryEntitiesCallback,
) -> None:
    """Create the server sensors, then each drive's as drives appear."""
    coordinator = entry.runtime_data
    entities: list[SensorEntity] = [
        RiparrServerSensor(coordinator, d) for d in SERVER_SENSORS
    ]
    entities.extend(
        RiparrFreeSpaceSensor(coordinator, lib["name"])
        for lib in (coordinator.data or {}).get("libraries", [])
        if lib.get("name")
    )
    entities.extend(
        RiparrUsedSpaceSensor(coordinator, lib["name"])
        for lib in (coordinator.data or {}).get("libraries", [])
        if lib.get("name") and lib.get("usedBytes") is not None
    )
    async_add_entities(entities)

    async_track_drives(
        coordinator,
        async_add_entities,
        lambda key: [RiparrDriveSensor(coordinator, key, d) for d in DRIVE_SENSORS],
    )


class RiparrServerSensor(RiparrEntity, SensorEntity):
    """A sensor about the server."""

    entity_description: RiparrSensorDescription

    def __init__(
        self, coordinator: RiparrCoordinator, description: RiparrSensorDescription
    ) -> None:
        super().__init__(coordinator, description.key)
        self.entity_description = description

    @property
    def native_value(self) -> Any:
        return self.entity_description.value_fn(self.coordinator.data or {})

    @property
    def extra_state_attributes(self) -> dict[str, Any] | None:
        fn = self.entity_description.attrs_fn
        return fn(self.coordinator.data or {}) if fn else None


class RiparrFreeSpaceSensor(RiparrEntity, SensorEntity):
    """Free space on one library root's volume."""

    _attr_translation_key = "library_free_space"
    _attr_device_class = SensorDeviceClass.DATA_SIZE
    _attr_state_class = SensorStateClass.MEASUREMENT
    _attr_native_unit_of_measurement = UnitOfInformation.BYTES
    _attr_suggested_unit_of_measurement = UnitOfInformation.GIGABYTES
    _attr_suggested_display_precision = 0

    def __init__(self, coordinator: RiparrCoordinator, library: str) -> None:
        super().__init__(coordinator, f"{library}_free_space")
        self.library = library
        self._attr_translation_placeholders = {"library": library_label(library)}

    @property
    def _lib(self) -> dict[str, Any]:
        for lib in (self.coordinator.data or {}).get("libraries", []):
            if lib.get("name") == self.library:
                return lib
        return {}

    @property
    def native_value(self) -> int | None:
        return self._lib.get("freeBytes")

    @property
    def extra_state_attributes(self) -> dict[str, Any]:
        lib = self._lib
        return {"path": lib.get("path"), "minimum_free_bytes": lib.get("minFreeBytes")}


class RiparrUsedSpaceSensor(RiparrFreeSpaceSensor):
    """How much a folder holds; Riparr reports it for the staging folder (rips waiting to be promoted)."""

    _attr_translation_key = "library_used_space"

    def __init__(self, coordinator: RiparrCoordinator, library: str) -> None:
        super().__init__(coordinator, library)
        self._attr_unique_id = f"{coordinator.config_entry.entry_id}_{library}_used_space"

    @property
    def native_value(self) -> int | None:
        return self._lib.get("usedBytes")

    @property
    def extra_state_attributes(self) -> dict[str, Any]:
        return {"path": self._lib.get("path")}


class RiparrDriveSensor(RiparrDriveEntity, SensorEntity):
    """A sensor about one drive."""

    entity_description: RiparrSensorDescription

    def __init__(
        self,
        coordinator: RiparrCoordinator,
        key: str,
        description: RiparrSensorDescription,
    ) -> None:
        super().__init__(coordinator, key, description.key)
        self.entity_description = description

    @property
    def native_value(self) -> Any:
        drive = self.drive
        return self.entity_description.value_fn(drive) if drive else None

    @property
    def extra_state_attributes(self) -> dict[str, Any] | None:
        fn = self.entity_description.attrs_fn
        drive = self.drive
        return fn(drive) if fn and drive else None
