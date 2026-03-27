from __future__ import annotations

import argparse
import os
import subprocess
import sys
from pathlib import Path


DEFAULT_WS_URI = "ws://localhost:57542"
DEFAULT_HTTP_HOST = "127.0.0.1"
DEFAULT_HTTP_PORT = 8000
DEFAULT_HTTP_PATH = "/mcp"


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Quick launcher for the Slay the Spire 2 MCP server"
    )
    parser.add_argument(
        "--mode",
        choices=["stdio", "http"],
        default="http",
        help="Transport mode to launch",
    )
    parser.add_argument(
        "--uri",
        default=DEFAULT_WS_URI,
        help="Game WebSocket bridge URI",
    )
    parser.add_argument(
        "--host",
        default=DEFAULT_HTTP_HOST,
        help="HTTP bind host when mode=http",
    )
    parser.add_argument(
        "--port",
        type=int,
        default=DEFAULT_HTTP_PORT,
        help="HTTP bind port when mode=http",
    )
    parser.add_argument(
        "--path",
        default=DEFAULT_HTTP_PATH,
        help="HTTP mount path when mode=http",
    )
    parser.add_argument(
        "--log-level",
        default="INFO",
        help="MCP log level",
    )
    parser.add_argument(
        "--stateful",
        action="store_true",
        help="Disable stateless HTTP mode",
    )
    parser.add_argument(
        "--json-response",
        action=argparse.BooleanOptionalAction,
        default=False,
        help="Use synchronous JSON HTTP responses instead of SSE streaming responses",
    )
    return parser


def main(argv: list[str] | None = None) -> int:
    args = build_parser().parse_args(argv)

    python_dir = Path(__file__).resolve().parent
    env = os.environ.copy()
    env["PYTHONPATH"] = str(python_dir) + os.pathsep + env.get("PYTHONPATH", "")

    command = [
        sys.executable,
        str(python_dir / "mcp_server.py"),
        "--uri",
        args.uri,
        "--log-level",
        args.log_level,
    ]

    if args.mode == "http":
        command.extend(
            [
                "--transport",
                "http",
                "--host",
                args.host,
                "--port",
                str(args.port),
                "--path",
                args.path,
            ]
        )
    else:
        command.extend(["--transport", "stdio"])

    if args.stateful:
        command.append("--no-stateless-http")
    if args.json_response:
        command.append("--json-response")
    else:
        command.append("--no-json-response")

    endpoint = f"http://{args.host}:{args.port}{args.path}" if args.mode == "http" else "stdio"
    print(f"Starting MCP server: mode={args.mode}, game_uri={args.uri}, endpoint={endpoint}")
    print("Press Ctrl+C to stop.")

    try:
        return subprocess.call(command, cwd=python_dir, env=env)
    except KeyboardInterrupt:
        return 0


if __name__ == "__main__":
    raise SystemExit(main())
