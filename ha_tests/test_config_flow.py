"""Setup and reauth flows."""

from __future__ import annotations

from unittest.mock import patch

import pytest

from homeassistant import config_entries
from homeassistant.core import HomeAssistant
from homeassistant.data_entry_flow import FlowResultType
from pytest_homeassistant_custom_component.common import MockConfigEntry

from custom_components.riparr.api import (
    RiparrApiDisabledError,
    RiparrAuthError,
    RiparrConnectionError,
)
from custom_components.riparr.const import CONF_API_KEY, DOMAIN

from .conftest import KEY, URL

GET_STATUS = "custom_components.riparr.config_flow.RiparrClient.async_get_status"


async def test_user_flow_creates_entry(hass: HomeAssistant) -> None:
    result = await hass.config_entries.flow.async_init(
        DOMAIN, context={"source": config_entries.SOURCE_USER}
    )
    assert result["type"] is FlowResultType.FORM

    with (
        patch(GET_STATUS, return_value={"apiVersion": 1}),
        patch("custom_components.riparr.async_setup_entry", return_value=True),
    ):
        result = await hass.config_entries.flow.async_configure(
            result["flow_id"], {"url": "riparr.test:5039/", CONF_API_KEY: f" {KEY} "}
        )

    assert result["type"] is FlowResultType.CREATE_ENTRY
    # No scheme typed: http:// added, trailing slash and whitespace trimmed.
    assert result["data"] == {"url": URL, CONF_API_KEY: KEY}


@pytest.mark.parametrize(
    ("error", "expected"),
    [
        (RiparrAuthError("no"), "invalid_auth"),
        (RiparrApiDisabledError("off"), "api_disabled"),
        (RiparrConnectionError("down"), "cannot_connect"),
        (RuntimeError("boom"), "unknown"),
    ],
)
async def test_user_flow_errors(hass: HomeAssistant, error: Exception, expected: str) -> None:
    result = await hass.config_entries.flow.async_init(
        DOMAIN, context={"source": config_entries.SOURCE_USER}
    )
    with patch(GET_STATUS, side_effect=error):
        result = await hass.config_entries.flow.async_configure(
            result["flow_id"], {"url": URL, CONF_API_KEY: KEY}
        )
    assert result["type"] is FlowResultType.FORM
    assert result["errors"] == {"base": expected}


async def test_user_flow_aborts_when_already_set_up(
    hass: HomeAssistant, config_entry: MockConfigEntry
) -> None:
    config_entry.add_to_hass(hass)
    result = await hass.config_entries.flow.async_init(
        DOMAIN, context={"source": config_entries.SOURCE_USER}
    )
    result = await hass.config_entries.flow.async_configure(
        result["flow_id"], {"url": URL, CONF_API_KEY: KEY}
    )
    assert result["type"] is FlowResultType.ABORT
    assert result["reason"] == "already_configured"


async def test_reauth_updates_the_key(hass: HomeAssistant, config_entry: MockConfigEntry) -> None:
    config_entry.add_to_hass(hass)
    result = await config_entry.start_reauth_flow(hass)
    assert result["step_id"] == "reauth_confirm"

    with (
        patch(GET_STATUS, return_value={"apiVersion": 1}),
        patch("custom_components.riparr.async_setup_entry", return_value=True),
    ):
        result = await hass.config_entries.flow.async_configure(
            result["flow_id"], {CONF_API_KEY: "new-key"}
        )

    assert result["type"] is FlowResultType.ABORT
    assert result["reason"] == "reauth_successful"
    assert config_entry.data[CONF_API_KEY] == "new-key"
