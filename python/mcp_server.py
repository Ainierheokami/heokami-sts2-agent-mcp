from __future__ import annotations

import argparse
import logging
import os
import sys
from typing import Any

from agent_client.runtime import AgentRuntime


logging.basicConfig(
    level=os.environ.get("MCP_LOG_LEVEL", "INFO"),
    stream=sys.stderr,
    format="%(asctime)s %(levelname)s %(name)s: %(message)s",
)
logger = logging.getLogger("sts2-agent-mcp")

DEFAULT_URI = os.environ.get("STS2_AGENT_URI", "ws://localhost:57542")
DEFAULT_TRANSPORT = os.environ.get("MCP_TRANSPORT", "stdio")
DEFAULT_HOST = os.environ.get("MCP_HOST", "127.0.0.1")
DEFAULT_PORT = int(os.environ.get("MCP_PORT", "8000"))
DEFAULT_PATH = os.environ.get("MCP_PATH", "/mcp")
DEFAULT_STATELESS_HTTP = os.environ.get("MCP_STATELESS_HTTP", "1").lower() not in {"0", "false", "no", "off"}
DEFAULT_JSON_RESPONSE = os.environ.get("MCP_JSON_RESPONSE", "0").lower() not in {"0", "false", "no", "off"}


def _build_fastmcp() -> Any:
    from mcp.server.fastmcp import FastMCP

    kwargs: dict[str, Any] = {}
    if DEFAULT_TRANSPORT in {"http", "streamable-http"}:
        kwargs["stateless_http"] = DEFAULT_STATELESS_HTTP
        kwargs["json_response"] = DEFAULT_JSON_RESPONSE
        kwargs["streamable_http_path"] = DEFAULT_PATH

    try:
        server = FastMCP("sts2-agent", **kwargs)
    except TypeError:
        kwargs.pop("streamable_http_path", None)
        server = FastMCP("sts2-agent", **kwargs)

    if DEFAULT_TRANSPORT in {"http", "streamable-http"}:
        _configure_streamable_http_path(server, DEFAULT_PATH)

    return server


def _configure_streamable_http_path(server: Any, path: str) -> None:
    settings = getattr(server, "settings", None)
    if settings is None:
        return

    if hasattr(settings, "streamable_http_path"):
        settings.streamable_http_path = path
    elif hasattr(settings, "mount_path"):
        settings.mount_path = path


def _configure_http_runtime(server: Any, path: str, stateless_http: bool, json_response: bool) -> None:
    settings = getattr(server, "settings", None)
    if settings is None:
        return

    _configure_streamable_http_path(server, path)
    if hasattr(settings, "stateless_http"):
        settings.stateless_http = stateless_http
    if hasattr(settings, "json_response"):
        settings.json_response = json_response


def _configure_server_network(server: Any, host: str, port: int, path: str, stateless_http: bool, json_response: bool) -> None:
    settings = getattr(server, "settings", None)
    if settings is None:
        return

    if hasattr(settings, "host"):
        settings.host = host
    if hasattr(settings, "port"):
        settings.port = port

    _configure_http_runtime(server, path, stateless_http, json_response)


runtime = AgentRuntime(DEFAULT_URI)


def _serialize_status() -> dict[str, Any]:
    status = runtime.status()
    return {
        "connected": status.connected,
        "uri": status.uri,
        "version": status.version,
        "last_error": status.last_error,
    }


def _state_brief(state: dict[str, Any]) -> str:
    snapshot = state.get("snapshot", {}) or {}
    return (
        f"connected={state.get('connected')} version={state.get('version')} "
        f"has_snapshot={state.get('has_snapshot')} stale={state.get('snapshot_stale')} "
        f"screen={snapshot.get('screen')} type={snapshot.get('message_type')} "
        f"actions={len(state.get('actions', []))}"
    )


def _compact_action_result(result: dict[str, Any]) -> dict[str, Any]:
    state = result.get("state", {}) or {}
    snapshot = state.get("snapshot", {}) or {}
    raw_data = snapshot.get("raw_data", {}) or {}

    if isinstance(raw_data, dict) and raw_data.get("type") == "ACTION_RESULT":
        ok = bool(raw_data.get("success"))
        message = str(raw_data.get("message") or "")
        if ok and not message:
            message = "执行成功"
        return {
            "ok": ok,
            "message": message,
        }

    return {
        "ok": bool(result.get("ok")),
        "message": "已发送动作，等待游戏响应" if bool(result.get("ok")) else "发送动作超时，此现象正常，通常代表游戏正处于动画播放或回合结算中。切勿无脑重试，请使用 get_state() 或 refresh_state() 等待并检查最新状态！"
    }


async def connect(uri: str | None = None) -> dict[str, Any]:
    """Connect to the Slay the Spire 2 websocket bridge.

    Use this when the game is already running and you want to establish or switch
    the backend websocket connection before reading state or sending actions.
    Returns connection status after the attempt.
    """
    status = await runtime.connect(uri)
    logger.info("tool connect uri=%s connected=%s version=%s", status.uri, status.connected, status.version)
    return {
        "connected": status.connected,
        "uri": status.uri,
        "version": status.version,
        "last_error": status.last_error,
    }


async def disconnect() -> dict[str, Any]:
    """Disconnect from the game websocket bridge.

    Use this to close the current backend websocket connection without stopping
    the MCP server itself. Returns the final disconnected status.
    """
    status = await runtime.disconnect()
    logger.info("tool disconnect uri=%s connected=%s version=%s", status.uri, status.connected, status.version)
    return {
        "connected": status.connected,
        "uri": status.uri,
        "version": status.version,
        "last_error": status.last_error,
    }


async def get_state(auto_connect: bool = True) -> dict[str, Any]:
    """Return the full latest game snapshot and currently available actions.

    This is the primary read method for agents. It auto-connects by default,
    fetches a fresh snapshot when needed, and returns connection metadata,
    structured screen data, and the currently available actions.
    """
    logger.info("tool get_state auto_connect=%s", auto_connect)
    if auto_connect:
        await runtime.ensure_ready()
        if not runtime.has_snapshot():
            state = await runtime.request_state()
            logger.info("tool get_state via request_state %s", _state_brief(state))
            return state
    state = runtime.get_state()
    logger.info("tool get_state return %s", _state_brief(state))
    return state


async def list_actions(auto_connect: bool = True) -> list[dict[str, str]]:
    """List the exact actions currently available to the player.

    Each item contains a human-readable label and the exact command string that
    can be executed.

    Use this as the source of truth before calling send_action.
    Preferred workflow:
    1. Read actions from get_state or list_actions.
    2. Copy one actions[i].command value exactly as-is.
    3. Pass that exact string to send_action(command=...).

    Do not rewrite, translate, summarize, or add quotes around the command.
    If auto_connect is true, the MCP server will connect to the game bridge
    first when needed.
    """
    if auto_connect:
        await runtime.ensure_ready()
        if not runtime.has_snapshot():
            await runtime.request_state()
    return runtime.list_actions()


async def refresh_state(auto_connect: bool = True, timeout: float = 1.0) -> dict[str, Any]:
    """Actively ask the mod to push the current game state immediately.

    Use this when the client wants to force a fresh snapshot from the running
    game instead of waiting for passive updates. Returns the latest full state
    after requesting the push, or the best available state if the refresh times
    out.
    """
    logger.info("tool refresh_state auto_connect=%s timeout=%s", auto_connect, timeout)
    if auto_connect:
        await runtime.ensure_connected()
    state = await runtime.request_state(timeout=timeout)
    logger.info("tool refresh_state return %s", _state_brief(state))
    return state


async def send_action(
    command: str | None = None,
    action_command: str | None = None,
    label: str | None = None,
    action_label: str | None = None,
    auto_connect: bool = True,
    wait_for_update: bool = True,
    timeout: float = 5.0,
) -> dict[str, Any]:
    """Execute one currently available action and return only a compact result.

    Primary write tool.

    Strong preference:
    - Use command, not label.
    - Read the current actions from get_state or list_actions.
    - Copy one actions[i].command value exactly as-is.
    - Pass that exact string to command.

    Valid parameters:
    - command: exact command string from actions[i].command
    - label: exact text from actions[i].label, only if you intentionally want
      label matching instead of command matching

    Compatibility aliases:
    - action_command == command
    - action_label == label

    Rules:
    - Do not invent a command from visible text on screen.
    - Do not put a label into command/action_command.
    - Do not add extra quotes inside the value.
    - If actions are available, prefer command over label.

    Correct examples:
    - command="reward_proceed"
    - command="map_select_node 0 6"
    - command="ui_click 380"
    - label="返回"

    Wrong examples:
    - action_command="\"返回\""      # label passed to command field, plus extra quotes
    - command="返回"                  # visible text is not necessarily a command
    - command="点击返回"              # invented command

    By default this waits for the next game update.

    Return shape is intentionally minimal:
    - ok: whether the action succeeded
    - message: success/failure text only

    ⚠️ IMPORTANT ⚠️:
    If `ok` is false and the message mentions a timeout, DO NOT immediately retry the same command. 
    It usually means the game is playing a long animation (like turning cards, dealing damage, or ending turn). 
    You MUST call `get_state` or `refresh_state` to let the game stabilize and check the new state!

    The tool does not return refreshed state, action lists, button ids, or
    snapshots. After calling send_action, call get_state again if you need the
    latest actions.
    """
    if command is None:
        command = action_command
    if label is None:
        label = action_label

    logger.info(
        "tool send_action command=%s label=%s auto_connect=%s wait_for_update=%s timeout=%s",
        command,
        label,
        auto_connect,
        wait_for_update,
        timeout,
    )
    if auto_connect:
        await runtime.ensure_connected()
    result = await runtime.send_action(
        command=command,
        label=label,
        wait_for_update=wait_for_update,
        timeout=timeout,
    )
    logger.info("tool send_action return resolved=%s ok=%s", result.get("resolved_command"), _compact_action_result(result).get("ok"))
    return _compact_action_result(result)


def _create_mcp_server() -> Any:
    server = _build_fastmcp()
    for tool in (
        get_state,
        refresh_state,
        send_action,
    ):
        server.tool()(tool)
    return server


def run_server(
    transport: str = DEFAULT_TRANSPORT,
    host: str = DEFAULT_HOST,
    port: int = DEFAULT_PORT,
    path: str = DEFAULT_PATH,
    stateless_http: bool = DEFAULT_STATELESS_HTTP,
    json_response: bool = DEFAULT_JSON_RESPONSE,
) -> int:
    normalized_transport = "streamable-http" if transport == "http" else transport
    mcp = _create_mcp_server()

    if normalized_transport == "streamable-http":
        _configure_server_network(mcp, host, port, path, stateless_http, json_response)
        logger.info(
            "Starting MCP server on HTTP, default uri=%s, endpoint=http://%s:%s%s, stateless=%s, json_response=%s",
            DEFAULT_URI,
            host,
            port,
            path,
            stateless_http,
            json_response,
        )

        for kwargs in (
            {"transport": normalized_transport},
            {"transport": normalized_transport, "host": host, "port": port, "path": path},
            {"transport": normalized_transport, "host": host, "port": port, "mount_path": path},
            {"transport": normalized_transport, "host": host, "port": port},
        ):
            try:
                mcp.run(**kwargs)
                return 0
            except TypeError:
                continue

        raise RuntimeError("Installed mcp package does not support HTTP transport arguments expected by this project")

    logger.info("Starting MCP server on %s, default uri=%s", normalized_transport, DEFAULT_URI)
    mcp.run(transport=normalized_transport)
    return 0


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Run the Slay the Spire 2 MCP server")
    parser.add_argument("--uri", default=DEFAULT_URI, help="Game WebSocket bridge URI")
    parser.add_argument(
        "--transport",
        choices=["stdio", "http", "streamable-http", "sse"],
        default=DEFAULT_TRANSPORT,
        help="MCP transport to serve",
    )
    parser.add_argument("--host", default=DEFAULT_HOST, help="HTTP bind host for http/sse transport")
    parser.add_argument("--port", type=int, default=DEFAULT_PORT, help="HTTP bind port for http/sse transport")
    parser.add_argument("--path", default=DEFAULT_PATH, help="HTTP mount path for streamable HTTP transport")
    parser.add_argument("--log-level", default=os.environ.get("MCP_LOG_LEVEL", "INFO"), help="Override MCP_LOG_LEVEL")
    parser.add_argument(
        "--stateless-http",
        action=argparse.BooleanOptionalAction,
        default=DEFAULT_STATELESS_HTTP,
        help="Enable stateless HTTP mode for streamable HTTP transport",
    )
    parser.add_argument(
        "--json-response",
        action=argparse.BooleanOptionalAction,
        default=DEFAULT_JSON_RESPONSE,
        help="Prefer JSON responses for streamable HTTP transport",
    )
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)

    os.environ["STS2_AGENT_URI"] = args.uri
    os.environ["MCP_TRANSPORT"] = args.transport
    os.environ["MCP_HOST"] = args.host
    os.environ["MCP_PORT"] = str(args.port)
    os.environ["MCP_PATH"] = args.path
    os.environ["MCP_LOG_LEVEL"] = args.log_level
    os.environ["MCP_STATELESS_HTTP"] = "1" if args.stateless_http else "0"
    os.environ["MCP_JSON_RESPONSE"] = "1" if args.json_response else "0"
    runtime.uri = args.uri
    logger.setLevel(args.log_level.upper())

    return run_server(
        transport=args.transport,
        host=args.host,
        port=args.port,
        path=args.path,
        stateless_http=args.stateless_http,
        json_response=args.json_response,
    )


if __name__ == "__main__":
    raise SystemExit(main())
