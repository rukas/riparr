"""Client for Riparr's status API (/api/v1/status and the /api/v1/events stream)."""

from __future__ import annotations

from collections.abc import AsyncIterator
import json
from typing import Any

import aiohttp

API_KEY_HEADER = "X-Api-Key"


class RiparrError(Exception):
    """Base error talking to Riparr."""


class RiparrConnectionError(RiparrError):
    """Riparr can't be reached, or answered with something unexpected."""


class RiparrAuthError(RiparrError):
    """The API key was refused (401)."""


class RiparrApiDisabledError(RiparrError):
    """The status API is off: no key is set in Riparr's settings (404)."""


class RiparrClient:
    """Talks to one Riparr server."""

    def __init__(self, session: aiohttp.ClientSession, url: str, api_key: str) -> None:
        self._session = session
        self._url = url.rstrip("/")
        self._headers = {API_KEY_HEADER: api_key}

    @property
    def url(self) -> str:
        """The server's base URL."""
        return self._url

    async def async_get_status(self) -> dict[str, Any]:
        """Fetch the status document."""
        try:
            async with self._session.get(
                f"{self._url}/api/v1/status",
                headers=self._headers,
                timeout=aiohttp.ClientTimeout(total=15),
            ) as resp:
                _raise_for_status(resp)
                return await resp.json(content_type=None)
        except RiparrError:
            raise
        except (aiohttp.ClientError, TimeoutError, ValueError) as err:
            raise RiparrConnectionError(str(err) or type(err).__name__) from err

    async def async_events(self) -> AsyncIterator[tuple[str, dict[str, Any]]]:
        """Yield (event name, payload) from the event stream until it ends or fails.

        The stream has no overall timeout; Riparr sends a ping at least every 30 seconds, so a read that
        waits longer than 90 seconds means the connection is dead.
        """
        try:
            async with self._session.get(
                f"{self._url}/api/v1/events",
                headers={**self._headers, "Accept": "text/event-stream"},
                timeout=aiohttp.ClientTimeout(total=None, sock_connect=15, sock_read=90),
            ) as resp:
                _raise_for_status(resp)
                async for event, data in parse_sse(resp.content):
                    try:
                        payload = json.loads(data) if data else {}
                    except ValueError:
                        continue
                    if isinstance(payload, dict):
                        yield event, payload
        except RiparrError:
            raise
        except (aiohttp.ClientError, TimeoutError) as err:
            raise RiparrConnectionError(str(err) or type(err).__name__) from err


async def parse_sse(lines: AsyncIterator[bytes]) -> AsyncIterator[tuple[str, str]]:
    """Parse a Server-Sent Events byte stream into (event, data) pairs.

    Only what Riparr sends is handled: `event:` and `data:` fields, with a blank line ending each event.
    Comments and other fields are ignored.
    """
    event = "message"
    data: list[str] = []
    async for raw in lines:
        line = raw.decode("utf-8").rstrip("\r\n")
        if not line:
            if data:
                yield event, "\n".join(data)
            event, data = "message", []
            continue
        if line.startswith(":"):
            continue
        field, _, value = line.partition(":")
        value = value.removeprefix(" ")
        if field == "event":
            event = value
        elif field == "data":
            data.append(value)


def _raise_for_status(resp: aiohttp.ClientResponse) -> None:
    if resp.status == 401:
        raise RiparrAuthError("API key refused")
    if resp.status == 404:
        raise RiparrApiDisabledError("Status API is off in Riparr")
    if resp.status >= 400:
        raise RiparrConnectionError(f"HTTP {resp.status}")
