from __future__ import annotations

import argparse
import asyncio
import json
import os
import sys
from contextlib import suppress
from typing import Any

import websockets

from .core import AgentClientCore


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description="Slay the Spire 2 agent client CLI")
    parser.add_argument("--uri", default="ws://localhost:57542", help="WebSocket server URI")

    subparsers = parser.add_subparsers(dest="command", required=True)

    interactive_parser = subparsers.add_parser("interactive", help="Run terminal interactive client")
    interactive_parser.add_argument("--reconnect-delay", type=float, default=5.0, help="Reconnect delay in seconds")

    jsonl_parser = subparsers.add_parser("jsonl", help="Run stdio JSONL bridge for MCP/server integration")
    jsonl_parser.add_argument("--emit-text", action="store_true", help="Include formatted text in event output")

    encode_parser = subparsers.add_parser("encode", help="Encode a command into websocket payload JSON")
    encode_parser.add_argument("command_text", help="Raw command text")

    return parser


def serialize_result(result) -> dict[str, Any]:
    payload: dict[str, Any] = {
        "type": "event",
        "refresh_menu": result.refresh_menu,
        "options": result.options,
        "actions": [{"label": action.label, "command": action.command} for action in result.actions],
    }
    if result.snapshot is not None:
        payload["snapshot"] = {
            "message_type": result.snapshot.message_type,
            "screen": result.snapshot.screen,
            "summary": result.snapshot.summary,
            "raw_data": result.snapshot.raw_data,
        }
    if result.printed_lines:
        payload["printed_lines"] = result.printed_lines
    return payload


async def run_interactive(uri: str, reconnect_delay: float) -> int:
    try:
        import questionary
    except ModuleNotFoundError as exc:
        raise RuntimeError("interactive mode requires questionary to be installed") from exc

    core = AgentClientCore()
    global_state = {"menu_refresh": None}

    async def receive_messages(websocket) -> None:
        try:
            async for message in websocket:
                try:
                    result = core.handle_message(message)
                    for line in result.printed_lines:
                        print(line)
                    if result.refresh_menu and global_state["menu_refresh"]:
                        global_state["menu_refresh"].set()
                except Exception as exc:
                    print(f"[异常] {exc}")
        except websockets.exceptions.ConnectionClosed:
            pass

    async def process_and_send(websocket, command: str) -> None:
        try:
            payload = core.build_command_payload(command)
            await websocket.send(payload)
            print(core.format_sent_command(command))
        except Exception as exc:
            print(f"❌ 发送异常: {exc}")

    async def interactive_loop(websocket) -> None:
        refresh_event = asyncio.Event()
        global_state["menu_refresh"] = refresh_event

        while True:
            try:
                await asyncio.sleep(0.3)
                if websocket.closed:
                    break

                refresh_event.clear()
                choices = core.options + ["--手动输入命令--", "--刷新菜单--", "--退出客户端--"]

                prompt_task = asyncio.create_task(questionary.select("请选择:", choices=choices).ask_async())
                refresh_task = asyncio.create_task(refresh_event.wait())

                done, pending = await asyncio.wait([prompt_task, refresh_task], return_when=asyncio.FIRST_COMPLETED)
                for task in pending:
                    task.cancel()
                    with suppress(asyncio.CancelledError, Exception):
                        await task

                if refresh_task in done:
                    print("\r\033[K⤴️ 菜单已刷新", flush=True)
                    continue

                action = prompt_task.result()
                if action == "--退出客户端--" or action is None:
                    os._exit(0)
                if action == "--刷新菜单--":
                    continue
                if action == "--手动输入命令--":
                    command = await questionary.text("输入命令> ").ask_async()
                    if command:
                        await process_and_send(websocket, command)
                    continue

                raw_cmd = core.extract_raw_command(action)
                if "<" in raw_cmd:
                    base_action = raw_cmd.split()[0]
                    command = await questionary.text(f"输入参数 ({base_action})> ").ask_async()
                    if command:
                        if not command.startswith(base_action):
                            command = f"{base_action} {command}"
                        await process_and_send(websocket, command)
                else:
                    await process_and_send(websocket, raw_cmd)
            except websockets.exceptions.ConnectionClosed:
                break
            except asyncio.CancelledError:
                break
            except Exception as exc:
                print(f"❌ 异常: {exc}")
                await asyncio.sleep(1)

    while True:
        print(f"\n🔌 正在连接 {uri} ...")
        try:
            async with websockets.connect(uri, ping_interval=None) as websocket:
                print("✅ 已连接！等待游戏状态...\n")
                recv_task = asyncio.create_task(receive_messages(websocket))
                send_task = asyncio.create_task(interactive_loop(websocket))
                done, pending = await asyncio.wait([recv_task, send_task], return_when=asyncio.FIRST_COMPLETED)
                for task in pending:
                    task.cancel()
                print("\n🔌 连接断开。")
        except ConnectionRefusedError:
            print("❌ 连接被拒绝，游戏未启动。")
        except Exception as exc:
            print(f"❌ 连接异常: {exc}")
        print(f"⏳ {reconnect_delay:g}秒后重连...\n")
        await asyncio.sleep(reconnect_delay)


async def run_jsonl(uri: str, emit_text: bool) -> int:
    core = AgentClientCore()
    loop = asyncio.get_running_loop()
    stop_event = asyncio.Event()

    def emit(payload: dict[str, Any]) -> None:
        if not emit_text:
            payload = dict(payload)
            payload.pop("printed_lines", None)
        sys.stdout.write(json.dumps(payload, ensure_ascii=False) + "\n")
        sys.stdout.flush()

    async with websockets.connect(uri, ping_interval=None) as websocket:
        emit({"type": "status", "status": "connected", "uri": uri})

        async def ws_reader() -> None:
            try:
                async for message in websocket:
                    result = core.handle_message(message)
                    emit(serialize_result(result))
            except websockets.exceptions.ConnectionClosed:
                pass
            finally:
                stop_event.set()

        async def stdin_reader() -> None:
            while not stop_event.is_set():
                line = await loop.run_in_executor(None, sys.stdin.readline)
                if line == "":
                    stop_event.set()
                    break

                line = line.strip()
                if not line:
                    continue

                try:
                    request = json.loads(line)
                except json.JSONDecodeError as exc:
                    emit({"type": "error", "message": f"invalid json: {exc}"})
                    continue

                req_type = request.get("type")
                if req_type == "send":
                    command = request.get("command", "")
                    try:
                        payload = core.build_command_payload(command)
                        await websocket.send(payload)
                        emit({"type": "ack", "command": command, "payload": json.loads(payload)})
                    except Exception as exc:
                        emit({"type": "error", "message": str(exc), "command": command})
                elif req_type == "state":
                    emit(
                        {
                            "type": "state",
                            "snapshot": {
                                "message_type": core.snapshot.message_type,
                                "screen": core.snapshot.screen,
                                "summary": core.snapshot.summary,
                                "raw_data": core.snapshot.raw_data,
                            },
                            "actions": [{"label": action.label, "command": action.command} for action in core.available_actions],
                            "options": core.options,
                        }
                    )
                elif req_type == "quit":
                    stop_event.set()
                    break
                else:
                    emit({"type": "error", "message": f"unknown request type: {req_type}"})

        reader_task = asyncio.create_task(ws_reader())
        stdin_task = asyncio.create_task(stdin_reader())
        await stop_event.wait()
        for task in (reader_task, stdin_task):
            task.cancel()
            with suppress(asyncio.CancelledError):
                await task

    emit({"type": "status", "status": "disconnected"})
    return 0

def main(argv: list[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)

    if args.command == "encode":
        core = AgentClientCore()
        print(core.build_command_payload(args.command_text))
        return 0

    if args.command == "interactive":
        try:
            return asyncio.run(run_interactive(args.uri, args.reconnect_delay))
        except KeyboardInterrupt:
            print("\n已退出。")
            return 0

    if args.command == "jsonl":
        try:
            return asyncio.run(run_jsonl(args.uri, args.emit_text))
        except KeyboardInterrupt:
            return 0

    parser.error(f"unsupported command: {args.command}")
    return 2


if __name__ == "__main__":
    raise SystemExit(main())
