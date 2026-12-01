"""Drive buttons, the pause switch, the riparr.* actions, and the disc-ready notification blueprint."""

from __future__ import annotations

from pathlib import Path
from typing import Any
from unittest.mock import AsyncMock, patch

import pytest

from homeassistant.components.blueprint import models
from homeassistant.core import HomeAssistant
from homeassistant.exceptions import HomeAssistantError, ServiceValidationError
from homeassistant.helpers import device_registry as dr, entity_registry as er
from homeassistant.util.yaml import load_yaml
from pytest_homeassistant_custom_component.common import MockConfigEntry

from custom_components.riparr.api import RiparrRequestError
from custom_components.riparr.const import DOMAIN
from custom_components.riparr.coordinator import drive_identifier

from .conftest import HW0

CLIENT = "custom_components.riparr.api.RiparrClient"
BLUEPRINT = Path(__file__).resolve().parents[1] / "blueprints/automation/riparr/disc_ready_notification.yaml"


async def _setup(hass: HomeAssistant, entry: MockConfigEntry) -> None:
    entry.add_to_hass(hass)
    assert await hass.config_entries.async_setup(entry.entry_id)
    await hass.async_block_till_done()


def _entity_id(hass: HomeAssistant, entry: MockConfigEntry, platform: str, key: str) -> str:
    entity_id = er.async_get(hass).async_get_entity_id(platform, DOMAIN, f"{entry.entry_id}_{key}")
    assert entity_id, f"no {platform} entity for {key}"
    return entity_id


async def test_buttons_are_only_available_when_they_apply(
    hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any
) -> None:
    await _setup(hass, config_entry)

    def state(drive: str, key: str) -> str:
        return hass.states.get(_entity_id(hass, config_entry, "button", f"drive_{drive}_{key}")).state

    # Drive 0 is ripping: only Cancel applies.
    assert state(HW0, "cancel_rip") != "unavailable"
    assert state(HW0, "rip") == "unavailable"
    assert state(HW0, "eject") == "unavailable"
    # Drive 0 reads "ripping"; a drive whose rip is only queued may still read "scanned": no Scan either way.
    assert state(HW0, "scan") == "unavailable"
    # Drive 1's scan failed: scan again or eject, nothing to rip or cancel.
    assert state("1", "scan") != "unavailable"
    assert state("1", "eject") != "unavailable"
    assert state("1", "rip") == "unavailable"
    assert state("1", "cancel_rip") == "unavailable"


async def test_rip_button_rips_the_scanned_disc(
    hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any, status: dict[str, Any]
) -> None:
    status["drives"][1]["state"] = "scanned"
    await _setup(hass, config_entry)

    with patch(f"{CLIENT}.async_rip", AsyncMock(return_value={"jobId": "j1"})) as rip:
        await hass.services.async_call(
            "button", "press", {"entity_id": _entity_id(hass, config_entry, "button", "drive_1_rip")}, blocking=True
        )
    rip.assert_awaited_once_with(1)


async def test_a_refused_press_shows_riparrs_reason(
    hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any
) -> None:
    await _setup(hass, config_entry)

    with (
        patch(
            f"{CLIENT}.async_eject",
            AsyncMock(side_effect=RiparrRequestError("F: is ripping: cancel the rip to eject.")),
        ),
        pytest.raises(HomeAssistantError, match="cancel the rip to eject"),
    ):
        await hass.services.async_call(
            "button", "press", {"entity_id": _entity_id(hass, config_entry, "button", "drive_1_eject")}, blocking=True
        )


async def test_cancel_button_cancels_the_drives_job(
    hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any
) -> None:
    await _setup(hass, config_entry)

    with patch(f"{CLIENT}.async_cancel_job", AsyncMock()) as cancel:
        await hass.services.async_call(
            "button",
            "press",
            {"entity_id": _entity_id(hass, config_entry, "button", f"drive_{HW0}_cancel_rip")},
            blocking=True,
        )
    cancel.assert_awaited_once_with("6f1c")


async def test_pause_switch(
    hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any, status: dict[str, Any]
) -> None:
    await _setup(hass, config_entry)
    switch = _entity_id(hass, config_entry, "switch", "pause_queue")
    assert hass.states.get(switch).state == "off"

    with patch(f"{CLIENT}.async_set_queue_paused", AsyncMock()) as set_paused:
        status["queue"]["paused"] = True  # what the refresh after the call will read
        await hass.services.async_call("switch", "turn_on", {"entity_id": switch}, blocking=True)
        await hass.async_block_till_done()
    set_paused.assert_awaited_once_with(True)
    assert hass.states.get(switch).state == "on"


async def test_actions_act_on_the_drive_device(
    hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any
) -> None:
    await _setup(hass, config_entry)
    devices = dr.async_get(hass)
    drive = devices.async_get_device(identifiers={drive_identifier(config_entry.entry_id, "1")})
    server = devices.async_get_device(identifiers={(DOMAIN, config_entry.entry_id)})

    with patch(f"{CLIENT}.async_eject", AsyncMock()) as eject:
        await hass.services.async_call(DOMAIN, "eject", {"device_id": drive.id}, blocking=True)
    eject.assert_awaited_once_with(1)

    with patch(f"{CLIENT}.async_scan", AsyncMock()) as scan:
        await hass.services.async_call(DOMAIN, "scan", {"device_id": drive.id}, blocking=True)
    scan.assert_awaited_once_with(1)

    with pytest.raises(ServiceValidationError):
        await hass.services.async_call(DOMAIN, "rip", {"device_id": server.id}, blocking=True)
    with pytest.raises(ServiceValidationError, match="isn't ripping"):
        await hass.services.async_call(DOMAIN, "cancel_rip", {"device_id": drive.id}, blocking=True)


async def test_blueprint_is_valid(hass: HomeAssistant) -> None:
    """The disc-ready blueprint loads, and an automation made from it passes HA's automation validation."""
    from homeassistant.components.automation.config import (
        AUTOMATION_BLUEPRINT_SCHEMA,
        async_validate_config_item,
    )
    from homeassistant.setup import async_setup_component

    assert await async_setup_component(hass, "automation", {})
    blueprint = models.Blueprint(load_yaml(BLUEPRINT), expected_domain="automation", schema=AUTOMATION_BLUEPRINT_SCHEMA)
    inputs = models.BlueprintInputs(
        blueprint,
        {
            "use_blueprint": {
                "path": "riparr/disc_ready_notification.yaml",
                "input": {"notify_device": "phone-device-id"},
            }
        },
    )
    config = inputs.async_substitute()
    assert config["triggers"][0]["event_data"] == {"type": "scan_ready"}

    # The phone step is a mobile_app device action; that integration can't load in the test environment
    # (it needs libturbojpeg), so validate everything else with the step as a plain notify call.
    notify = config["actions"][0]
    assert (notify["domain"], notify["type"], notify["device_id"]) == ("mobile_app", "notify", "phone-device-id")
    assert [a["title"] for a in notify["data"]["actions"]] == ["Rip", "Eject"]
    config["actions"][0] = {"action": "notify.notify", "data": {"message": notify["message"], "data": notify["data"]}}

    validated = await async_validate_config_item(hass, "riparr_disc_ready", {"id": "x", "alias": "x", **config})
    assert validated is not None
    assert getattr(validated, "validation_failed", False) is False


async def test_a_drive_whose_rip_is_only_uploading_is_free_again(
    hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any, status: dict[str, Any]
) -> None:
    # Drive 0's rip has read every title and ejected; it's uploading from a Riparr Agent, and a new disc is in.
    status["drives"][0]["state"] = "scanned"
    status["drives"][0]["job"]["discReleased"] = True
    await _setup(hass, config_entry)

    def state(key: str) -> str:
        return hass.states.get(_entity_id(hass, config_entry, "button", f"drive_{HW0}_{key}")).state

    assert state("eject") != "unavailable"
    assert state("scan") != "unavailable"
    assert state("rip") != "unavailable"
    # The uploading rip can still be canceled.
    assert state("cancel_rip") != "unavailable"


async def test_nothing_can_be_done_with_an_offline_agents_drive(
    hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any, status: dict[str, Any]
) -> None:
    status["drives"][1]["state"] = "offline"
    await _setup(hass, config_entry)

    for key in ("eject", "scan", "rip", "cancel_rip"):
        entity = hass.states.get(_entity_id(hass, config_entry, "button", f"drive_1_{key}"))
        assert entity.state == "unavailable", key


async def test_an_agent_drive_is_named_after_its_pc(
    hass: HomeAssistant, config_entry: MockConfigEntry, mock_riparr: Any, status: dict[str, Any]
) -> None:
    status["drives"][1].update({"source": "a1b2", "sourceName": "Laptop"})
    await _setup(hass, config_entry)

    devices = dr.async_get(hass)
    agent_drive = devices.async_get_device(identifiers={drive_identifier(config_entry.entry_id, "1")})
    assert agent_drive is not None
    assert agent_drive.name == f"Riparr drive {status['drives'][1]['name']} on Laptop"
