# Slay the Spire 2 MCP Python Bridge

这个目录提供 Python 侧的 MCP 服务和本地调试工具，用来连接游戏内的 WebSocket bridge，再对外暴露 MCP。

## 1. 安装依赖

在 `python/` 目录执行：

```bash
pip install -r requirements.txt
```

如果你使用虚拟环境，先激活虚拟环境再安装。

## 2. 启动前提

先确保游戏内 Mod 已启动，并且游戏侧 WebSocket bridge 已监听：

- 默认地址：`ws://localhost:57542`

如果游戏没有启动，MCP 服务虽然可以启动，但第一次调用工具时会连接不到游戏。

## 3. 快速启动

推荐直接用快速启动脚本。

### HTTP 模式

默认启动 HTTP MCP 服务，监听 `http://127.0.0.1:8000/mcp`，并使用更兼容的 SSE 流式响应模式：

```bash
python start_mcp.py
```

等价于：

```bash
python start_mcp.py --mode http --uri ws://localhost:57542 --host 127.0.0.1 --port 8000 --path /mcp
```

### stdio 模式

```bash
python start_mcp.py --mode stdio
```

## 4. 直接使用 CLI 启动

如果你不想走快速脚本，也可以直接启动 CLI。

### HTTP 模式

```bash
python mcp_server.py --uri ws://localhost:57542 --transport http --host 127.0.0.1 --port 8000 --path /mcp
```

### stdio 模式

```bash
python mcp_server.py --uri ws://localhost:57542 --transport stdio
```

## 5. 常用参数

快速脚本 `start_mcp.py` 支持：

- `--mode stdio|http`
- `--uri ws://localhost:57542`
- `--host 127.0.0.1`
- `--port 8000`
- `--path /mcp`
- `--log-level INFO`
- `--stateful`
- `--json-response / --no-json-response`

服务入口 `mcp_server.py` 支持：

- `--transport stdio|http|streamable-http|sse`
- `--uri ws://localhost:57542`
- `--host 127.0.0.1`
- `--port 8000`
- `--path /mcp`
- `--log-level INFO`
- `--stateless-http / --no-stateless-http`
- `--json-response / --no-json-response`

示例：

```bash
python start_mcp.py --mode http --port 9000 --path /sts2/mcp
```

这时客户端连接地址是：

```text
http://127.0.0.1:9000/sts2/mcp
```

如果你的客户端明确要求“同步 HTTP POST 直接返回 JSON-RPC”，再显式开启：

```bash
python mcp_server.py --transport http --json-response
```

## 6. 客户端连接示例

### Claude Code

```bash
claude mcp add --transport http sts2-agent http://127.0.0.1:8000/mcp
```

### Python MCP Client

```python
import asyncio

from mcp import ClientSession
from mcp.client.streamable_http import streamable_http_client


async def main():
    async with streamable_http_client("http://127.0.0.1:8000/mcp") as (
        read_stream,
        write_stream,
        _,
    ):
        async with ClientSession(read_stream, write_stream) as session:
            await session.initialize()

            tools = await session.list_tools()
            print([tool.name for tool in tools.tools])

            result = await session.call_tool("get_state", arguments={})
            print(result)


if __name__ == "__main__":
    asyncio.run(main())
```

## 7. 当前暴露的 MCP 工具

服务当前提供这些工具：

- `get_state`
- `refresh_state`
- `send_action`

推荐调用顺序：

1. 先调用 `get_state` 获取当前界面、原始状态和可用动作。
2. 执行动作时使用 `send_action`。
3. `send_action` 默认会在动作后自动等待下一次状态更新，但返回值只包含最小结果：`ok` 和 `message`。
4. 动作执行后如果还需要最新按钮和状态，显式再次调用 `get_state`。
5. 如果客户端怀疑状态没有及时推送，可以调用 `refresh_state` 主动要求 Mod 立即推送当前状态。

说明：

- `get_state` 默认会自动尝试连接游戏 bridge。
- `get_state` 在首次连接后会短暂等待第一帧状态推送，减少刚连上就读到空快照的情况。
- `has_snapshot=false` 表示当前还没有收到任何有效游戏快照。
- `snapshot_stale=true` 表示 websocket 已连上，但当前仍然没有有效快照，通常说明需要再次 `refresh_state` 或检查游戏侧是否真的进入了可识别界面。

### `send_action` 参数约定

`send_action` 只认两类目标：

- `command`
  传精确命令串，也就是 `get_state` / `list_actions` 里 action 的 `command` 字段。
- `label`
  传精确显示文本，也就是 `get_state` / `list_actions` 里 action 的 `label` 字段。

兼容别名：

- `action_command` 等同于 `command`
- `action_label` 等同于 `label`

优先推荐：

- 先调用 `get_state`
- 从返回的 `actions` 数组里直接复制 `command`
- 再把这个值原样传给 `send_action.command`

正确示例：

```json
{"command": "reward_proceed"}
```

```json
{"command": "map_select_node 0 6"}
```

```json
{"command": "ui_click 380"}
```

```json
{"label": "返回"}
```

```json
{"action_command": "reward_proceed"}
```

错误示例：

```json
{"action_command": "\"返回\""}
```

上面这个错误在于：

- 值 `"返回"` 实际是 `label`，不是 `command`
- 还额外包了一层引号，工具会把它当成普通字符串内容，而不是动作

如果你要按文字点击“返回”，应写成：

```json
{"label": "返回"}
```

如果你要按命令执行，则应写成类似：

```json
{"command": "ui_click 12"}
```

`send_action` 的返回示例：

```json
{"ok": true, "message": "执行成功"}
```

```json
{"ok": false, "message": "未找到可执行的目标控件"}
```

## 8. 排查

### `ModuleNotFoundError: No module named 'mcp'`

没有安装依赖，执行：

```bash
pip install -r requirements.txt
```

### 工具调用时报连接失败

通常是游戏没启动，或者游戏侧 WebSocket bridge 不在 `ws://localhost:57542`。

可以改成：

```bash
python start_mcp.py --uri ws://localhost:57542
```

### HTTP 客户端连不上

确认你连接的是完整路径，而不是只连端口：

```text
http://127.0.0.1:8000/mcp
```
