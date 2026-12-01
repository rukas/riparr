"""Fixtures for the Riparr integration tests (pytest-homeassistant-custom-component)."""

from __future__ import annotations

from collections.abc import AsyncIterator, Generator
import copy
from pathlib import Path
import sys
from typing import Any
from unittest.mock import patch

import pytest

# The integration lives in <repo>/custom_components, one level up from these tests.
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from pytest_homeassistant_custom_component.common import MockConfigEntry

from custom_components.riparr.const import CONF_API_KEY, DOMAIN

URL = "http://riparr.test:5193"
HW0 = "BW-16D1HT#KZ123"  # drive 0's hardware id; drive 1 has none (a Riparr build before drive aliases)
KEY = "test-key"

STATUS: dict[str, Any] = {
    "apiVersion": 1,
    "version": "1.0.0",
    "health": {"makeMkv": True, "driveAccess": True, "healthy": True},
    "libraries": [
        {"name": "movies", "path": "D:\\Movies", "freeBytes": 500_000_000_000, "minFreeBytes": 0, "low": False},
        {"name": "tv", "path": "D:\\TV", "freeBytes": 500_000_000_000, "minFreeBytes": 0, "low": False},
        {
            "name": "identify",
            "path": "C:\\temp\\rips\\_identify",
            "freeBytes": 80_000_000_000,
            "minFreeBytes": 0,
            "low": False,
            "usedBytes": 45_000_000_000,
        },
    ],
    "drives": [
        {
            "index": 0,
            "name": "E:",
            "hardwareId": HW0,
            "alias": "Upstairs",
            "displayName": "Upstairs",
            "hardware": {
                "vendor": "ASUS",
                "model": "BW-16D1HT",
                "firmware": "3.10",
                "serial": "KZ123",
                "connection": "USB",
            },
            "state": "ripping",
            "discLabel": "Heat (1995)",
            "identified": True,
            "matchedBy": "disc_hash",
            "error": None,
            "job": {
                "id": "6f1c",
                "status": "running",
                "release": "Heat (1995)",
                "disc": 1,
                "discCount": 2,
                "titlesDone": 1,
                "titlesTotal": 3,
                "percent": 42,
                "currentOp": "Saving to MKV file",
                "startedAt": "2026-10-16T20:00:00Z",
                "etaSeconds": 1260,
            },
        },
        {
            "index": 1,
            "name": "F:",
            "state": "scan_failed",
            "discLabel": None,
            "identified": False,
            "matchedBy": None,
            "error": "unreadable",
            "job": None,
        },
    ],
    "queue": {"queued": 0, "running": 1, "paused": False},
    "lastRip": {
        "id": "a1",
        "release": "Ronin (1998)",
        "disc": 1,
        "status": "completed",
        "completedAt": "2026-10-16T19:00:00Z",
        "coverUrl": "https://thediscdb.com/images/ronin.jpg",
        "error": None,
    },
    "releases": {"needsNaming": 2, "needsDetails": 0, "readyToSubmit": 1, "readyToPromote": 0},
    "tasks": [
        {"releaseId": "b2", "release": "MYSTERY_TEAM", "kind": "ai_identify", "progress": "Asking the AI (1 of 3)"},
        {
            "releaseId": "c3",
            "release": "Heat (1995)",
            "kind": "promote",
            "progress": "Copying file 1 of 2 (25%)",
            "percent": 25,
            "bytesDone": 10_000_000_000,
            "bytesTotal": 40_000_000_000,
            "bytesPerSecond": 100_000_000,
            "etaSeconds": 300,
        },
    ],
    "busy": True,
}


@pytest.fixture(autouse=True)
def auto_enable_custom_integrations(enable_custom_integrations: None) -> None:
    """Load integrations from custom_components."""


@pytest.fixture
def status() -> dict[str, Any]:
    """A fresh copy of the sample status document."""
    return copy.deepcopy(STATUS)


@pytest.fixture
def config_entry() -> MockConfigEntry:
    """A Riparr config entry."""
    return MockConfigEntry(domain=DOMAIN, title="Riparr", unique_id=URL, data={"url": URL, CONF_API_KEY: KEY})


class FakeStream:
    """Stands in for Riparr's event stream: tests push (event, payload) pairs into it."""

    def __init__(self) -> None:
        import asyncio

        self.queue: asyncio.Queue[tuple[str, dict[str, Any]] | None] = asyncio.Queue()

    async def events(self) -> AsyncIterator[tuple[str, dict[str, Any]]]:
        while (item := await self.queue.get()) is not None:
            yield item
            # The consumer is back for the next item, so it has finished handling this one.
            self.queue.task_done()

    async def flush(self, hass: Any) -> None:
        """Wait until every queued event has been handled, then for whatever that set off.

        The integration reads the stream in a background task, which hass.async_block_till_done()
        does not wait for, so blocking alone can return before the events have been handled.
        """
        import asyncio

        async with asyncio.timeout(10):
            await self.queue.join()
        await hass.async_block_till_done()


@pytest.fixture
def mock_riparr(status: dict[str, Any]) -> Generator[tuple[Any, FakeStream]]:
    """Patch the client: get_status returns `status`, the event stream is a FakeStream."""
    stream = FakeStream()
    with (
        patch(
            "custom_components.riparr.api.RiparrClient.async_get_status",
            side_effect=lambda: copy.deepcopy(status),
        ) as get_status,
        patch(
            "custom_components.riparr.api.RiparrClient.async_events",
            side_effect=lambda: stream.events(),
        ),
    ):
        yield get_status, stream
