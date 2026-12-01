"""Config flow for Riparr: the server's address and its API key."""

from __future__ import annotations

from collections.abc import Mapping
import logging
from typing import Any

import voluptuous as vol

from homeassistant.config_entries import ConfigFlow, ConfigFlowResult
from homeassistant.const import CONF_URL
from homeassistant.helpers.aiohttp_client import async_get_clientsession

from .api import (
    RiparrApiDisabledError,
    RiparrAuthError,
    RiparrClient,
    RiparrConnectionError,
)
from .const import CONF_API_KEY, DOMAIN

_LOGGER = logging.getLogger(__name__)

USER_SCHEMA = vol.Schema(
    {
        vol.Required(CONF_URL): str,
        vol.Required(CONF_API_KEY): str,
    }
)
REAUTH_SCHEMA = vol.Schema({vol.Required(CONF_API_KEY): str})


def normalize_url(url: str) -> str:
    """Trim the address and add http:// when no scheme was typed ("t470p:5193")."""
    url = url.strip().rstrip("/")
    if "://" not in url:
        url = f"http://{url}"
    return url


class RiparrConfigFlow(ConfigFlow, domain=DOMAIN):
    """Set up a Riparr server."""

    VERSION = 1

    async def _async_validate(self, url: str, api_key: str) -> dict[str, str]:
        """Try the credentials; return form errors (empty when they work)."""
        client = RiparrClient(async_get_clientsession(self.hass), url, api_key)
        try:
            await client.async_get_status()
        except RiparrAuthError:
            return {"base": "invalid_auth"}
        except RiparrApiDisabledError:
            return {"base": "api_disabled"}
        except RiparrConnectionError:
            return {"base": "cannot_connect"}
        except Exception:
            _LOGGER.exception("Unexpected error checking Riparr at %s", url)
            return {"base": "unknown"}
        return {}

    async def async_step_user(
        self, user_input: dict[str, Any] | None = None
    ) -> ConfigFlowResult:
        """Ask for the address and key."""
        errors: dict[str, str] = {}
        if user_input is not None:
            url = normalize_url(user_input[CONF_URL])
            api_key = user_input[CONF_API_KEY].strip()
            await self.async_set_unique_id(url.lower())
            self._abort_if_unique_id_configured()
            errors = await self._async_validate(url, api_key)
            if not errors:
                return self.async_create_entry(
                    title="Riparr", data={CONF_URL: url, CONF_API_KEY: api_key}
                )

        return self.async_show_form(
            step_id="user",
            data_schema=self.add_suggested_values_to_schema(USER_SCHEMA, user_input),
            errors=errors,
        )

    async def async_step_reauth(
        self, entry_data: Mapping[str, Any]
    ) -> ConfigFlowResult:
        """The key stopped working (changed or cleared in Riparr's settings)."""
        return await self.async_step_reauth_confirm()

    async def async_step_reauth_confirm(
        self, user_input: dict[str, Any] | None = None
    ) -> ConfigFlowResult:
        """Ask for the new key."""
        entry = self._get_reauth_entry()
        errors: dict[str, str] = {}
        if user_input is not None:
            api_key = user_input[CONF_API_KEY].strip()
            errors = await self._async_validate(entry.data[CONF_URL], api_key)
            if not errors:
                return self.async_update_reload_and_abort(
                    entry, data_updates={CONF_API_KEY: api_key}
                )

        return self.async_show_form(
            step_id="reauth_confirm",
            data_schema=REAUTH_SCHEMA,
            errors=errors,
            description_placeholders={"url": entry.data[CONF_URL]},
        )
