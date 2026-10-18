"""Switch: pause the rip queue (queued rips wait; running ones carry on)."""

from __future__ import annotations

from typing import Any

from homeassistant.components.switch import SwitchEntity
from homeassistant.core import HomeAssistant
from homeassistant.exceptions import HomeAssistantError
from homeassistant.helpers.entity_platform import AddConfigEntryEntitiesCallback

from .api import RiparrError
from .coordinator import RiparrConfigEntry, RiparrCoordinator
from .entity import RiparrEntity

PARALLEL_UPDATES = 1


async def async_setup_entry(
    hass: HomeAssistant,
    entry: RiparrConfigEntry,
    async_add_entities: AddConfigEntryEntitiesCallback,
) -> None:
    """Create the pause switch."""
    async_add_entities([RiparrQueuePauseSwitch(entry.runtime_data)])


class RiparrQueuePauseSwitch(RiparrEntity, SwitchEntity):
    """On while Riparr holds queued rips. Riparr forgets it on restart, and the switch follows."""

    _attr_translation_key = "pause_queue"
    _attr_icon = "mdi:pause-circle-outline"

    def __init__(self, coordinator: RiparrCoordinator) -> None:
        super().__init__(coordinator, "pause_queue")

    @property
    def available(self) -> bool:
        # A Riparr from before the controls can't pause: it doesn't report the flag.
        queue = (self.coordinator.data or {}).get("queue") or {}
        return super().available and "paused" in queue

    @property
    def is_on(self) -> bool | None:
        queue = (self.coordinator.data or {}).get("queue") or {}
        return queue.get("paused")

    async def async_turn_on(self, **kwargs: Any) -> None:
        await self._async_set(True)

    async def async_turn_off(self, **kwargs: Any) -> None:
        await self._async_set(False)

    async def _async_set(self, paused: bool) -> None:
        try:
            await self.coordinator.client.async_set_queue_paused(paused)
        except RiparrError as err:
            raise HomeAssistantError(str(err)) from err
        await self.coordinator.async_request_refresh()
