"""Setup, entities, the event stream, and device triggers."""

from __future__ import annotations

from typing import Any

from homeassistant.components.device_automation import DeviceAutomationType
from homeassistant.config_entries import ConfigEntryState
from homeassistant.core import Event, HomeAssistant
from homeassistant.helpers import device_registry as dr, entity_registry as er
from pytest_homeassistant_custom_component.common import (
    MockConfigEntry,
    async_capture_events,
    async_get_device_automations,
)

from custom_components.riparr.api import RiparrAuthError, parse_sse
from custom_components.riparr.const import DOMAIN, EVENT_RIPARR
from custom_components.riparr.coordinator import drive_identifier, server_identifier

from .conftest import HW0, URL, FakeStream


async def _setup(hass: HomeAssistant, entry: MockConfigEntry) -> None:
    entry.add_to_hass(hass)
    assert await hass.config_entries.async_setup(entry.entry_id)
    await hass.async_block_till_done()


def _entity_id(hass: HomeAssistant, entry: MockConfigEntry, platform: str, key: str) -> str:
    entity_id = er.async_get(hass).async_get_entity_id(platform, DOMAIN, f"{entry.entry_id}_{key}")
    assert entity_id, f"no {platform} entity for {key}"
    return entity_id


def _state(hass: HomeAssistant, entry: MockConfigEntry, platform: str, key: str) -> Any:
    return hass.states.get(_entity_id(hass, entry, platform, key))


async def test_setup_creates_server_and_drive_entities(
    hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any
) -> None:
    await _setup(hass, config_entry)
    assert config_entry.state is ConfigEntryState.LOADED

    assert _state(hass, config_entry, "sensor", "drive_" + HW0 + "_status").state == "ripping"
    assert _state(hass, config_entry, "sensor", "drive_" + HW0 + "_disc").state == "Heat (1995)"
    progress = _state(hass, config_entry, "sensor", "drive_" + HW0 + "_rip_progress")
    assert progress.state == "42"
    assert progress.attributes["titles_done"] == 1
    assert _state(hass, config_entry, "sensor", "drive_" + HW0 + "_rip_eta").state not in ("unknown", "unavailable")
    assert _state(hass, config_entry, "binary_sensor", "drive_" + HW0 + "_disc_inserted").state == "on"
    assert _state(hass, config_entry, "binary_sensor", "drive_" + HW0 + "_needs_attention").state == "off"

    assert _state(hass, config_entry, "sensor", "drive_1_status").state == "scan_failed"
    assert _state(hass, config_entry, "sensor", "drive_1_rip_progress").state == "unknown"
    assert _state(hass, config_entry, "binary_sensor", "drive_1_needs_attention").state == "on"

    assert _state(hass, config_entry, "sensor", "active_rips").state == "1"
    assert _state(hass, config_entry, "sensor", "last_rip").state == "Ronin (1998)"
    assert _state(hass, config_entry, "sensor", "releases_needing_names").state == "2"
    assert float(_state(hass, config_entry, "sensor", "movies_free_space").state) == 500  # bytes shown as GB
    assert _state(hass, config_entry, "binary_sensor", "movies_low_space").state == "off"
    # The staging folder unmatched discs rip into: free space, how much it holds, and the low warning.
    assert float(_state(hass, config_entry, "sensor", "identify_free_space").state) == 80
    staging_used = _state(hass, config_entry, "sensor", "identify_used_space")
    assert float(staging_used.state) == 45
    assert staging_used.attributes["friendly_name"] == "Riparr Staging used"
    assert _state(hass, config_entry, "binary_sensor", "identify_low_space").state == "off"
    # Only folders Riparr sizes get a used sensor.
    assert (
        er.async_get(hass).async_get_entity_id("sensor", DOMAIN, f"{config_entry.entry_id}_movies_used_space") is None
    )
    assert _state(hass, config_entry, "binary_sensor", "host_problem").state == "off"
    assert _state(hass, config_entry, "binary_sensor", "busy").state == "on"
    tasks = _state(hass, config_entry, "sensor", "background_tasks")
    assert tasks.state == "2"
    assert tasks.attributes["tasks"][0]["task"] == "AI suggestions"
    assert "percent" not in tasks.attributes["tasks"][0]
    assert tasks.attributes["tasks"][1]["percent"] == 25
    assert tasks.attributes["summary"] == (
        "MYSTERY_TEAM: Asking the AI (1 of 3)\nHeat (1995): Copying file 1 of 2 (25%)"
    )
    copy = _state(hass, config_entry, "sensor", "library_copy_progress")
    assert copy.state == "25"
    assert copy.attributes["release"] == "Heat (1995)"
    assert copy.attributes["speed_mb_s"] == 100.0
    assert copy.attributes["finishes_at"] is not None
    assert _state(hass, config_entry, "image", "last_rip_cover") is not None

    # Each drive is its own device, under the server.
    devices = dr.async_get(hass)
    server = devices.async_get_device(identifiers={server_identifier(config_entry.entry_id)})
    drive = devices.async_get_device(identifiers={drive_identifier(config_entry.entry_id, HW0)})
    assert server and drive
    assert drive.via_device_id == server.id
    # Named after its alias, with what the drive reports about itself.
    assert drive.name == "Riparr drive Upstairs"
    assert (drive.manufacturer, drive.model, drive.sw_version, drive.serial_number) == (
        "ASUS",
        "BW-16D1HT",
        "3.10",
        "KZ123",
    )
    # A drive without a hardware id (older Riparr) is keyed by its position.
    assert (
        devices.async_get_device(identifiers={drive_identifier(config_entry.entry_id, "1")}).name == "Riparr drive F:"
    )


async def test_status_events_update_entities_and_add_new_drives(
    hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any, status: dict[str, Any]
) -> None:
    _, stream = mock_riparr
    stream: FakeStream
    await _setup(hass, config_entry)

    status["drives"][0]["state"] = "no_disc"
    status["drives"][0]["job"] = None
    status["drives"].append(
        {
            "index": 2,
            "name": "G:",
            "state": "reading",
            "discLabel": None,
            "identified": False,
            "matchedBy": None,
            "error": None,
            "job": None,
        }
    )
    await stream.queue.put(("status", status))
    await stream.flush(hass)

    assert _state(hass, config_entry, "sensor", "drive_" + HW0 + "_status").state == "no_disc"
    assert _state(hass, config_entry, "binary_sensor", "drive_" + HW0 + "_disc_inserted").state == "off"
    assert _state(hass, config_entry, "sensor", "drive_2_status").state == "reading"


async def test_lifecycle_events_fire_on_the_bus_with_the_drive_device(
    hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any
) -> None:
    _, stream = mock_riparr
    events: list[Event] = async_capture_events(hass, EVENT_RIPARR)
    await _setup(hass, config_entry)

    await stream.queue.put(
        (
            "rip_completed",
            {
                "type": "rip_completed",
                "at": "2026-10-16T20:30:00Z",
                "driveIndex": 0,
                "release": "Heat (1995)",
                "titlesCompleted": 3,
                "coverUrl": None,
            },
        )
    )
    await stream.queue.put(("disk_space_low", {"type": "disk_space_low", "library": "movies"}))
    await stream.queue.put(("ping", {}))
    await stream.flush(hass)

    assert [e.data["type"] for e in events] == ["rip_completed", "disk_space_low"]
    devices = dr.async_get(hass)
    drive = devices.async_get_device(identifiers={drive_identifier(config_entry.entry_id, HW0)})
    server = devices.async_get_device(identifiers={server_identifier(config_entry.entry_id)})
    assert events[0].data["device_id"] == drive.id
    assert events[0].data["titles_completed"] == 3  # camelCase payload → snake_case
    assert events[0].data["drive_name"] == "Upstairs"  # rip events only carry the position: named from the status
    assert events[0].data["release"] == "Heat (1995)"
    assert events[1].data["device_id"] == server.id


async def test_device_triggers(hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any) -> None:
    await _setup(hass, config_entry)
    devices = dr.async_get(hass)
    drive = devices.async_get_device(identifiers={drive_identifier(config_entry.entry_id, HW0)})
    server = devices.async_get_device(identifiers={server_identifier(config_entry.entry_id)})

    drive_types = {
        t["type"]
        for t in await async_get_device_automations(hass, DeviceAutomationType.TRIGGER, drive.id)
        if t["domain"] == DOMAIN
    }
    server_types = {
        t["type"]
        for t in await async_get_device_automations(hass, DeviceAutomationType.TRIGGER, server.id)
        if t["domain"] == DOMAIN
    }
    assert {"disc_inserted", "rip_completed", "scan_ready"} <= drive_types
    assert server_types == {"release_completed", "disk_space_low", "task_started", "task_finished"}


async def test_device_trigger_runs_an_automation(
    hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any
) -> None:
    from homeassistant.setup import async_setup_component

    _, stream = mock_riparr
    await _setup(hass, config_entry)
    drive = dr.async_get(hass).async_get_device(identifiers={drive_identifier(config_entry.entry_id, HW0)})
    calls = async_capture_events(hass, "riparr_test_fired")

    assert await async_setup_component(
        hass,
        "automation",
        {
            "automation": {
                "trigger": {"platform": "device", "domain": DOMAIN, "device_id": drive.id, "type": "rip_completed"},
                "action": {"event": "riparr_test_fired", "event_data": {"release": "{{ trigger.event.data.release }}"}},
            }
        },
    )
    await stream.queue.put(("rip_failed", {"driveIndex": 0, "release": "Other"}))
    await stream.queue.put(("rip_completed", {"driveIndex": 0, "release": "Heat (1995)"}))
    await stream.flush(hass)

    assert [c.data["release"] for c in calls] == ["Heat (1995)"]


async def test_refused_key_starts_reauth(hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any) -> None:
    get_status, _ = mock_riparr
    get_status.side_effect = RiparrAuthError("no")
    config_entry.add_to_hass(hass)
    await hass.config_entries.async_setup(config_entry.entry_id)
    await hass.async_block_till_done()

    assert config_entry.state is ConfigEntryState.SETUP_ERROR
    flows = hass.config_entries.flow.async_progress()
    assert any(f["context"]["source"] == "reauth" for f in flows)


async def test_unload(hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any) -> None:
    await _setup(hass, config_entry)
    assert await hass.config_entries.async_unload(config_entry.entry_id)
    assert config_entry.state is ConfigEntryState.NOT_LOADED


async def test_parse_sse() -> None:
    async def lines():
        for line in [
            b"event: status\n",
            b'data: {"a":1}\n',
            b"\n",
            b": comment\n",
            b"\n",
            b"event: ping\r\n",
            b"data: {}\r\n",
            b"\r\n",
            b'data: {"b":2}\n',
            b"\n",
        ]:
            yield line

    assert [x async for x in parse_sse(lines())] == [
        ("status", '{"a":1}'),
        ("ping", "{}"),
        ("message", '{"b":2}'),
    ]


async def test_renaming_a_drive_in_riparr_renames_its_device(
    hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any, status: dict[str, Any]
) -> None:
    _, stream = mock_riparr
    await _setup(hass, config_entry)

    status["drives"][0]["alias"] = status["drives"][0]["displayName"] = "Office"
    await stream.queue.put(("status", status))
    await stream.flush(hass)

    drive = dr.async_get(hass).async_get_device(identifiers={drive_identifier(config_entry.entry_id, HW0)})
    assert drive.name == "Riparr drive Office"


async def test_drives_set_up_by_position_move_to_their_hardware_id(
    hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any
) -> None:
    """An install from before drive aliases keeps its entity ids and device when Riparr starts sending hardware ids."""
    config_entry.add_to_hass(hass)
    entities = er.async_get(hass)
    devices = dr.async_get(hass)
    old_device = devices.async_get_or_create(
        config_entry_id=config_entry.entry_id,
        identifiers={drive_identifier(config_entry.entry_id, "0")},
        name="Riparr drive E:",
    )
    old = entities.async_get_or_create(
        "sensor",
        DOMAIN,
        f"{config_entry.entry_id}_drive_0_status",
        config_entry=config_entry,
        device_id=old_device.id,
        suggested_object_id="riparr_drive_e_status",
    )

    assert await hass.config_entries.async_setup(config_entry.entry_id)
    await hass.async_block_till_done()

    moved = entities.async_get(old.entity_id)
    assert moved.unique_id == f"{config_entry.entry_id}_drive_{HW0}_status"
    assert hass.states.get("sensor.riparr_drive_e_status").state == "ripping"
    device = devices.async_get(old_device.id)
    assert drive_identifier(config_entry.entry_id, HW0) in device.identifiers
    assert device.name == "Riparr drive Upstairs"


async def test_cover_photos_stored_on_riparr_get_its_address(
    hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any, status: dict[str, Any]
) -> None:
    # A cover photographed with Riparr comes as a path on the server; Home Assistant needs the whole URL.
    _, stream = mock_riparr
    events: list[Event] = async_capture_events(hass, EVENT_RIPARR)
    await _setup(hass, config_entry)

    status["lastRip"]["coverUrl"] = "covers/abc/front.jpg?v=1"
    await stream.queue.put(("status", status))
    await stream.queue.put(
        (
            "rip_started",
            {"type": "rip_started", "driveIndex": 0, "release": "Heat (1995)", "coverUrl": "covers/abc/front.jpg?v=1"},
        )
    )
    await stream.flush(hass)

    expected = f"{URL}/covers/abc/front.jpg?v=1"
    assert _state(hass, config_entry, "sensor", "last_rip").attributes["cover_url"] == expected
    assert events[-1].data["cover_url"] == expected


async def test_cant_rip_reports_the_docker_makemkv_install(
    hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any, status: dict[str, Any]
) -> None:
    _, stream = mock_riparr
    await _setup(hass, config_entry)
    # Outside Docker there's no install record, so no install attributes.
    assert "makemkv_version" not in _state(hass, config_entry, "binary_sensor", "host_problem").attributes

    status["health"]["makeMkvInstall"] = {
        "result": "failed",
        "requested": "9.9.9",
        "installed": "2.0.0",
        "previous": "2.0.0",
        "verified": None,
        "message": "Couldn't install MakeMKV 9.9.9: couldn't download makemkv-oss-9.9.9.tar.gz from makemkv.com. "
        "Still using MakeMKV 2.0.0.",
        "at": "2026-11-29T10:00:00Z",
    }
    await stream.queue.put(("status", status))
    await stream.flush(hass)

    problem = _state(hass, config_entry, "binary_sensor", "host_problem")
    assert problem.state == "off"  # the earlier build still rips
    assert problem.attributes["makemkv_version"] == "2.0.0"
    assert problem.attributes["makemkv_install"] == "failed"
    assert problem.attributes["makemkv_install_message"].startswith("Couldn't install MakeMKV 9.9.9")


async def test_only_drives_riparr_no_longer_reports_can_be_deleted(
    hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any
) -> None:
    """A drive that's gone for good (unplugged, or a hardware id that changed) can be deleted from its device page."""
    from custom_components.riparr import async_remove_config_entry_device

    await _setup(hass, config_entry)
    devices = dr.async_get(hass)
    entry_id = config_entry.entry_id
    server = devices.async_get_device(identifiers={server_identifier(entry_id)})
    current = devices.async_get_device(identifiers={drive_identifier(entry_id, HW0)})
    by_position = devices.async_get_device(identifiers={drive_identifier(entry_id, "1")})
    stale = devices.async_get_or_create(
        config_entry_id=entry_id,
        identifiers={drive_identifier(entry_id, "OLD-DRIVE#123")},
        name="Riparr drive Blu-ray (Top)",
    )

    assert not await async_remove_config_entry_device(hass, config_entry, server)
    assert not await async_remove_config_entry_device(hass, config_entry, current)
    assert not await async_remove_config_entry_device(hass, config_entry, by_position)
    assert await async_remove_config_entry_device(hass, config_entry, stale)
