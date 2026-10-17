"""The Riparr integration: disc ripping status from a Riparr server."""

from __future__ import annotations

from homeassistant.const import CONF_URL, Platform
from homeassistant.core import HomeAssistant
from homeassistant.helpers.aiohttp_client import async_get_clientsession

from .api import RiparrClient
from .const import CONF_API_KEY
from .coordinator import RiparrConfigEntry, RiparrCoordinator

PLATFORMS: list[Platform] = [Platform.BINARY_SENSOR, Platform.IMAGE, Platform.SENSOR]


async def async_setup_entry(hass: HomeAssistant, entry: RiparrConfigEntry) -> bool:
    """Connect to Riparr, create the entities, and start listening for events."""
    client = RiparrClient(
        async_get_clientsession(hass), entry.data[CONF_URL], entry.data[CONF_API_KEY]
    )
    coordinator = RiparrCoordinator(hass, entry, client)
    await coordinator.async_config_entry_first_refresh()
    entry.runtime_data = coordinator

    await hass.config_entries.async_forward_entry_setups(entry, PLATFORMS)

    # Started after the platforms so the drive devices exist when the first events arrive.
    entry.async_create_background_task(
        hass, coordinator.async_listen(), f"riparr_events_{entry.entry_id}"
    )
    return True


async def async_unload_entry(hass: HomeAssistant, entry: RiparrConfigEntry) -> bool:
    """Unload the entities; the event stream task is cancelled with the entry."""
    return await hass.config_entries.async_unload_platforms(entry, PLATFORMS)
