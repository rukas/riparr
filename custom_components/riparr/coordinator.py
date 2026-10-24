"""Keeps Riparr's status current: an event stream for pushes, a slow poll as the fallback."""

from __future__ import annotations

import asyncio
import logging
import re
from typing import Any
from urllib.parse import urljoin

from homeassistant.config_entries import ConfigEntry
from homeassistant.core import HomeAssistant, callback
from homeassistant.exceptions import ConfigEntryAuthFailed
from homeassistant.helpers import device_registry as dr
from homeassistant.helpers.update_coordinator import DataUpdateCoordinator, UpdateFailed

from .api import RiparrApiDisabledError, RiparrAuthError, RiparrClient, RiparrError
from .const import (
    DOMAIN,
    EVENT_RIPARR,
    POLL_INTERVAL,
    RECONNECT_MAX_SECONDS,
    RECONNECT_MIN_SECONDS,
    SUPPORTED_API_VERSION,
)

_LOGGER = logging.getLogger(__name__)

type RiparrConfigEntry = ConfigEntry[RiparrCoordinator]

_CAMEL = re.compile(r"(?<!^)(?=[A-Z])")


def snake(key: str) -> str:
    """camelCase → snake_case, for event data on the Home Assistant bus."""
    return _CAMEL.sub("_", key).lower()


def server_identifier(entry_id: str) -> tuple[str, str]:
    """Device-registry identifier of the Riparr server device."""
    return (DOMAIN, entry_id)


def drive_key(drive: dict[str, Any]) -> str:
    """What identifies a drive across restarts: its hardware id, which follows the physical drive (and its
    alias) when drive letters change or USB drives are replugged. Riparr builds before drive aliases have
    none, so the drive's position is the fallback."""
    hardware_id = drive.get("hardwareId")
    return hardware_id if hardware_id else str(drive.get("index"))


def drive_identifier(entry_id: str, key: str) -> tuple[str, str]:
    """Device-registry identifier of one drive's device (see drive_key)."""
    return (DOMAIN, f"{entry_id}_drive_{key}")


def drive_display_name(drive: dict[str, Any]) -> str:
    """The drive's alias, else its platform name (drive letter or device node). A drive on a Riparr Agent gets
    its PC's name too ("D: on Laptop"), so two PCs' D: drives don't share a name."""
    name = drive.get("alias") or drive.get("displayName") or drive.get("name") or f"drive {drive.get('index')}"
    source = drive.get("source")
    if source and source != "local" and drive.get("sourceName") and not drive.get("alias"):
        return f"{name} on {drive['sourceName']}"
    return name


class RiparrCoordinator(DataUpdateCoordinator[dict[str, Any]]):
    """Holds the latest status document; listens to the event stream in the background."""

    config_entry: RiparrConfigEntry

    def __init__(
        self, hass: HomeAssistant, entry: RiparrConfigEntry, client: RiparrClient
    ) -> None:
        super().__init__(
            hass,
            _LOGGER,
            config_entry=entry,
            name=DOMAIN,
            update_interval=POLL_INTERVAL,
        )
        self.client = client
        self._warned_version = False

    async def _async_update_data(self) -> dict[str, Any]:
        try:
            status = await self.client.async_get_status()
        except RiparrAuthError as err:
            raise ConfigEntryAuthFailed("Riparr refused the API key") from err
        except RiparrApiDisabledError as err:
            raise ConfigEntryAuthFailed("Riparr's status API is off (no key set)") from err
        except RiparrError as err:
            raise UpdateFailed(f"Riparr unavailable: {err}") from err
        self._check_version(status)
        return self._with_absolute_cover(status)

    def _check_version(self, status: dict[str, Any]) -> None:
        version = status.get("apiVersion")
        if version != SUPPORTED_API_VERSION and not self._warned_version:
            self._warned_version = True
            _LOGGER.warning(
                "Riparr reports status API version %s; this integration expects %s. "
                "Some entities may be missing or wrong until both are updated",
                version,
                SUPPORTED_API_VERSION,
            )

    async def async_listen(self) -> None:
        """Run the event stream until the entry unloads, reconnecting with backoff."""
        delay = RECONNECT_MIN_SECONDS
        while True:
            try:
                connected = False
                async for event, payload in self.client.async_events():
                    if not connected:
                        connected = True
                        delay = RECONNECT_MIN_SECONDS
                        _LOGGER.debug("Connected to Riparr's event stream")
                    self._handle(event, payload)
                _LOGGER.debug("Riparr's event stream ended")
            except (RiparrAuthError, RiparrApiDisabledError):
                # The poll raises ConfigEntryAuthFailed and starts reauth; stop hammering until then.
                await self.async_request_refresh()
                return
            except RiparrError as err:
                _LOGGER.debug("Riparr's event stream dropped: %s", err)
            except asyncio.CancelledError:
                raise
            except Exception:
                _LOGGER.exception("Unexpected error in Riparr's event stream")

            # Anything missed while disconnected is picked up by a fresh poll once Riparr answers again.
            await asyncio.sleep(delay)
            delay = min(delay * 2, RECONNECT_MAX_SECONDS)
            await self.async_request_refresh()

    @callback
    def _handle(self, event: str, payload: dict[str, Any]) -> None:
        if event == "status":
            self._check_version(payload)
            self.async_set_updated_data(self._with_absolute_cover(payload))
        elif event in ("ping", "message"):
            return
        else:
            self.hass.bus.async_fire(EVENT_RIPARR, self.event_data(event, payload))

    def _with_absolute_cover(self, status: dict[str, Any]) -> dict[str, Any]:
        last = status.get("lastRip")
        if isinstance(last, dict) and last.get("coverUrl"):
            last["coverUrl"] = self.absolute_url(last["coverUrl"])
        return status

    def absolute_url(self, url: str | None) -> str | None:
        """A URL Riparr sent, made absolute: photos Riparr stores itself come as a path on the server."""
        if not url or url.startswith(("http://", "https://")):
            return url
        return urljoin(f"{self.client.url}/", url)

    @callback
    def event_data(self, event: str, payload: dict[str, Any]) -> dict[str, Any]:
        """The bus event's data: the type, the device it's about, and the payload in snake_case."""
        data: dict[str, Any] = {snake(k): v for k, v in payload.items() if k not in ("type", "at")}
        if "cover_url" in data:
            data["cover_url"] = self.absolute_url(data["cover_url"])
        data["type"] = event
        data["at"] = payload.get("at")
        data["entry_id"] = self.config_entry.entry_id

        registry = dr.async_get(self.hass)
        drive = self.drive_by_index(payload.get("driveIndex"))
        if drive is not None:
            # Rip events carry only the drive's position: name the drive for notifications.
            data.setdefault("drive_name", drive_display_name(drive))
            data.setdefault("drive_alias", drive.get("alias"))
            identifier = drive_identifier(self.config_entry.entry_id, drive_key(drive))
        else:
            identifier = server_identifier(self.config_entry.entry_id)
        device = registry.async_get_device(identifiers={identifier})
        data["device_id"] = device.id if device else None
        return data

    def drive_by_index(self, index: Any) -> dict[str, Any] | None:
        """The drive at this position in the latest status."""
        if not isinstance(index, int):
            return None
        for drive in (self.data or {}).get("drives", []):
            if drive.get("index") == index:
                return drive
        return None
