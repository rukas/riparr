"""Image: the cover art of the last rip, for a dashboard tile."""

from __future__ import annotations

from homeassistant.components.image import ImageEntity
from homeassistant.core import HomeAssistant, callback
from homeassistant.helpers.entity_platform import AddConfigEntryEntitiesCallback
from homeassistant.util import dt as dt_util

from .coordinator import RiparrConfigEntry, RiparrCoordinator
from .entity import RiparrEntity

PARALLEL_UPDATES = 0


async def async_setup_entry(
    hass: HomeAssistant,
    entry: RiparrConfigEntry,
    async_add_entities: AddConfigEntryEntitiesCallback,
) -> None:
    """Create the cover image."""
    async_add_entities([RiparrLastRipCover(hass, entry.runtime_data)])


class RiparrLastRipCover(RiparrEntity, ImageEntity):
    """The last rip's cover. Home Assistant fetches the image from its URL (TheDiscDB, TMDB, or a photo on Riparr)."""

    _attr_translation_key = "last_rip_cover"

    def __init__(self, hass: HomeAssistant, coordinator: RiparrCoordinator) -> None:
        RiparrEntity.__init__(self, coordinator, "last_rip_cover")
        ImageEntity.__init__(self, hass)
        self._attr_image_url = self._cover_url()
        self._attr_image_last_updated = dt_util.utcnow() if self._attr_image_url else None

    def _cover_url(self) -> str | None:
        return self.coordinator.absolute_url(((self.coordinator.data or {}).get("lastRip") or {}).get("coverUrl"))

    @callback
    def _handle_coordinator_update(self) -> None:
        url = self._cover_url()
        if url != self._attr_image_url:
            self._attr_image_url = url
            self._attr_image_last_updated = dt_util.utcnow()
            # Drop the cached bytes so the next request fetches the new cover.
            self._cached_image = None
        super()._handle_coordinator_update()
