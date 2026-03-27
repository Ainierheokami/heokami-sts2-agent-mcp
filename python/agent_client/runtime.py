from __future__ import annotations

import asyncio
import logging
from contextlib import suppress
from dataclasses import dataclass
from typing import Any

import websockets

from .core import AgentClientCore

logger = logging.getLogger("sts2-agent.runtime")


@dataclass
class RuntimeStatus:
    connected: bool
    uri: str
    version: int
    last_error: str | None = None


class AgentRuntime:
    def __init__(self, uri: str = "ws://localhost:57542") -> None:
        self.uri = uri
        self.core = AgentClientCore()
        self._websocket = None
        self._reader_task: asyncio.Task | None = None
        self._version = 0
        self._last_error: str | None = None
        self._update_condition = asyncio.Condition()

    @property
    def connected(self) -> bool:
        return self._websocket is not None and not self._websocket.closed

    @property
    def version(self) -> int:
        return self._version

    @property
    def last_error(self) -> str | None:
        return self._last_error

    async def connect(self, uri: str | None = None) -> RuntimeStatus:
        if uri is not None:
            self.uri = uri

        if self.connected:
            logger.info("connect skipped: already connected uri=%s version=%s", self.uri, self._version)
            return self.status()

        self._last_error = None
        self._reset_cached_state("before_connect")
        try:
            logger.info("connecting websocket uri=%s", self.uri)
            self._websocket = await websockets.connect(self.uri, ping_interval=None)
            self._reader_task = asyncio.create_task(self._reader_loop())
            logger.info("websocket connected uri=%s", self.uri)
            return self.status()
        except Exception as exc:
            self._last_error = str(exc)
            logger.exception("websocket connect failed uri=%s error=%s", self.uri, exc)
            raise

    async def disconnect(self) -> RuntimeStatus:
        if self._reader_task is not None:
            self._reader_task.cancel()
            with suppress(asyncio.CancelledError):
                await self._reader_task
            self._reader_task = None

        if self._websocket is not None:
            with suppress(Exception):
                await self._websocket.close()
            self._websocket = None

        self._reset_cached_state("disconnect")
        logger.info("websocket disconnected uri=%s", self.uri)

        return self.status()

    async def ensure_connected(self) -> RuntimeStatus:
        if not self.connected:
            await self.connect()
        return self.status()

    async def ensure_ready(self, timeout: float = 1.0) -> RuntimeStatus:
        was_connected = self.connected
        await self.ensure_connected()

        # On a fresh websocket connection the game pushes current state
        # asynchronously. Wait briefly for the first snapshot so read-oriented
        # MCP tools do not immediately return an empty placeholder state.
        if not was_connected and not self.has_snapshot():
            with suppress(asyncio.TimeoutError):
                await self.wait_for_update(since_version=0, timeout=timeout)

        return self.status()

    def has_snapshot(self) -> bool:
        snapshot = self.core.snapshot
        return bool(snapshot.message_type) or snapshot.screen is not None or bool(self.core.available_actions)

    def snapshot_stale(self) -> bool:
        return self.connected and not self.has_snapshot()

    async def request_state(self, timeout: float = 1.0) -> dict[str, Any]:
        await self.ensure_connected()
        baseline = self._version
        payload = self.core.build_command_payload("refresh_state")
        logger.info("request_state send baseline=%s payload=%s", baseline, payload)
        await self._websocket.send(payload)

        with suppress(asyncio.TimeoutError):
            await self.wait_for_update(since_version=baseline, timeout=timeout)

        state = self.get_state()
        logger.info("request_state result %s", self._state_brief(state))
        return state

    async def send_command(self, command: str) -> dict[str, Any]:
        await self.ensure_connected()
        payload = self.core.build_command_payload(command)
        logger.info("send_command command=%s payload=%s baseline=%s", command, payload, self._version)
        await self._websocket.send(payload)
        return {
            "ok": True,
            "command": command,
            "payload": payload,
            "version": self._version,
        }

    def status(self) -> RuntimeStatus:
        return RuntimeStatus(
            connected=self.connected,
            uri=self.uri,
            version=self._version,
            last_error=self._last_error,
        )

    def get_state(self) -> dict[str, Any]:
        snapshot = self.core.snapshot
        return {
            "connected": self.connected,
            "uri": self.uri,
            "version": self._version,
            "last_error": self._last_error,
            "has_snapshot": self.has_snapshot(),
            "snapshot_stale": self.snapshot_stale(),
            "snapshot": {
                "message_type": snapshot.message_type,
                "screen": snapshot.screen,
                "summary": snapshot.summary,
                "raw_data": snapshot.raw_data,
            },
            "actions": [
                {"label": action.label, "command": action.command}
                for action in self.core.available_actions
            ],
            "options": self.core.options,
        }

    def list_actions(self) -> list[dict[str, str]]:
        return [
            {"label": action.label, "command": action.command}
            for action in self.core.available_actions
        ]

    async def wait_for_update(self, since_version: int | None = None, timeout: float = 30.0) -> dict[str, Any]:
        baseline = self._version if since_version is None else since_version

        async def _wait() -> None:
            async with self._update_condition:
                while self._version <= baseline:
                    await self._update_condition.wait()

        logger.debug("wait_for_update begin baseline=%s timeout=%s", baseline, timeout)
        await asyncio.wait_for(_wait(), timeout=timeout)
        state = self.get_state()
        logger.info("wait_for_update end baseline=%s new_version=%s %s", baseline, self._version, self._state_brief(state))
        return state

    async def send_action(
        self,
        command: str | None = None,
        label: str | None = None,
        wait_for_update: bool = True,
        timeout: float = 5.0,
    ) -> dict[str, Any]:
        if command is None and label is None:
            raise ValueError("command or label is required")

        selected_command = command
        if selected_command is None:
            for action in self.core.available_actions:
                if action.label == label:
                    selected_command = action.command
                    break

        if selected_command is None:
            raise ValueError(f"action not found: {label}")

        baseline = self._version
        result = await self.send_command(selected_command)
        result["resolved_command"] = selected_command
        result["waited_for_update"] = wait_for_update

        if wait_for_update:
            try:
                state = await self.wait_for_update(since_version=baseline, timeout=timeout)
                result["update_received"] = True
                result["state"] = state
            except asyncio.TimeoutError:
                result["update_received"] = False
                result["state"] = self.get_state()
        else:
            result["update_received"] = False
            result["state"] = self.get_state()

        logger.info(
            "send_action result command=%s waited=%s update_received=%s %s",
            selected_command,
            wait_for_update,
            result.get("update_received"),
            self._state_brief(result["state"]),
        )
        return result

    async def _reader_loop(self) -> None:
        try:
            async for message in self._websocket:
                result = self.core.handle_message(message)
                async with self._update_condition:
                    self._version += 1
                    logger.info(
                        "message received version=%s type=%s screen=%s actions=%s",
                        self._version,
                        result.snapshot.message_type if result.snapshot else "",
                        result.snapshot.screen if result.snapshot else None,
                        len(self.core.available_actions),
                    )
                    self._update_condition.notify_all()
        except asyncio.CancelledError:
            raise
        except Exception as exc:
            self._last_error = str(exc)
            logger.warning("reader loop error uri=%s error=%s", self.uri, exc)
        finally:
            if self._websocket is not None:
                with suppress(Exception):
                    await self._websocket.close()
            self._websocket = None
            self._reset_cached_state("reader_loop_finally")
            async with self._update_condition:
                self._update_condition.notify_all()

    def _reset_cached_state(self, reason: str) -> None:
        previous = self._state_brief(self.get_state()) if self.core.snapshot.message_type or self.core.snapshot.screen or self.core.available_actions else "state=empty"
        self.core.reset()
        self._version = 0
        logger.info("runtime cache reset reason=%s previous=%s", reason, previous)

    def _state_brief(self, state: dict[str, Any] | None = None) -> str:
        payload = self.get_state() if state is None else state
        snapshot = payload.get("snapshot", {}) or {}
        return (
            f"connected={payload.get('connected')} version={payload.get('version')} "
            f"has_snapshot={payload.get('has_snapshot')} screen={snapshot.get('screen')} "
            f"type={snapshot.get('message_type')} actions={len(payload.get('actions', []))}"
        )
