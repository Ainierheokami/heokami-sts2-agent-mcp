# heokami-sts2-agent-mcp

《杀戮尖塔 2》AI Agent 桥接 MOD —— 通过 WebSocket + [Model Context Protocol (MCP)](https://modelcontextprotocol.io/) 让 AI 模型实时读取游戏状态并操控游戏。

## 项目架构

```
项目根目录
├── Scripts/                  # C# MOD 代码（Godot 4 + .NET 9）
│   ├── Entry.cs              # MOD 入口，启动 WebSocket 服务器
│   ├── AgentActionExecutor.cs# 游戏状态采集 & 命令执行
│   ├── WebSocketManager.cs   # WebSocket 服务端（端口 57542）
│   └── Patches/              # Harmony 补丁（战斗/奖励/地图/商店等钩子）
├── python/                   # Python 客户端 & MCP 服务器
│   ├── mcp_server.py         # MCP 服务器入口
│   ├── start_mcp.py          # 快速启动脚本
│   ├── agent_client/         # 核心客户端库
│   │   ├── core.py           # 消息处理 & 动作构建
│   │   ├── runtime.py        # WebSocket 运行时
│   │   ├── protocol.py       # 协议定义 & 命令编码
│   │   ├── presenters.py     # 状态格式化输出
│   │   ├── state.py          # 状态数据模型
│   │   └── cli.py            # 终端交互客户端
│   ├── requirements.txt
│   └── pyproject.toml
└── heokami-sts2-agent-mcp.json  # MOD 元数据
```

**工作流程：**

```
游戏 (STS2) ──Harmony 补丁──▶ AgentActionExecutor ──WebSocket──▶ Python MCP Server ──MCP──▶ AI Agent
                                    ◀── 命令 ──                     ◀── Tool 调用 ──
```

## 快速开始

### 环境要求

| 依赖 | 版本 |
|---|---|
| [杀戮尖塔 2](https://store.steampowered.com/app/2868840/) | Steam 版 |
| [.NET SDK](https://dotnet.microsoft.com/download) | 9.0+ |
| [Python](https://www.python.org/downloads/) | 3.10+ |

### 第一步：编译 MOD

1. 克隆本项目：

```bash
git clone https://github.com/Ainierheokami/heokami-sts2-agent-mcp
cd heokami-sts2-agent-mcp
```

2. 修改 `.csproj` 中的游戏路径：

打开 `heokami-sts2-agent-mcp.csproj`，将 `Sts2Dir` 改为你的杀戮尖塔 2 安装目录：

```xml
<Sts2Dir>C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2</Sts2Dir>
```

3. 编译并自动部署到游戏 mods 目录：

```bash
dotnet build
```

> 编译成功后 DLL 和配置文件会自动复制到 `<游戏目录>/mods/heokami-sts2-agent-mcp/`。

### 第二步：安装 Python 依赖

```bash
cd python
pip install -r requirements.txt
```

或使用 `pyproject.toml` 安装：

```bash
pip install -e .
```

### 第三步：启动游戏 → 启动 MCP 服务器

1. **启动游戏**：打开杀戮尖塔 2，MOD 会自动加载并在 `ws://localhost:57542` 启动 WebSocket 服务器。

2. **启动 MCP 服务器**（选择一种模式）：

```bash
# HTTP 模式（推荐，适配大多数 MCP 客户端）
python start_mcp.py --mode http

# stdio 模式（适配 Claude Desktop 等 stdio 客户端）
python start_mcp.py --mode stdio
```

HTTP 模式默认在 `http://127.0.0.1:8000/mcp` 提供 MCP 端点。

## MCP 配置

### Claude Desktop / Cursor 等 MCP 客户端

**stdio 模式**配置示例（`claude_desktop_config.json`）：

```json
{
  "mcpServers": {
    "sts2-agent": {
      "command": "python",
      "args": ["mcp_server.py", "--transport", "stdio"],
      "cwd": "项目路径/python"
    }
  }
}
```

**HTTP 模式**配置示例：

```json
{
  "mcpServers": {
    "sts2-agent": {
      "url": "http://127.0.0.1:8000/mcp"
    }
  }
}
```

## MCP 工具说明

MCP 服务器暴露以下工具供 AI Agent 调用：

| 工具 | 说明 |
|---|---|
| `get_state` | 获取当前游戏完整状态快照和可用动作列表 |
| `refresh_state` | 主动请求游戏推送最新状态 |
| `send_action` | 执行一个当前可用的动作 |

**典型调用流程：**

```
1. get_state          → 读取当前状态和 actions 列表
2. 分析状态，决策动作
3. send_action        → 执行 actions[i].command
4. get_state          → 确认结果
```

## 终端交互客户端

不依赖 MCP 客户端，直接在终端与游戏交互：

```bash
cd python
python -m agent_client interactive
```

> 需要 `questionary` 依赖（已包含在 requirements.txt 中）。

## 常用命令参考

启动参数一览：

```bash
# MCP 服务器
python start_mcp.py --mode http --port 8000 --host 0.0.0.0
python start_mcp.py --mode stdio --log-level DEBUG

# 直接启动 mcp_server.py（更多控制）
python mcp_server.py --transport http --host 127.0.0.1 --port 8000 --path /mcp
python mcp_server.py --transport stdio

# 终端客户端
python -m agent_client interactive --uri ws://localhost:57542
```

## 注意事项

- 游戏必须先启动，MOD 才能提供 WebSocket 连接
- MCP 服务器默认会自动连接 `ws://localhost:57542`，可通过 `--uri` 参数修改
- 本 MOD 不影响游戏玩法（`affects_gameplay: false`），可在多人模式下使用
- 每次修改 C# 代码后需重新 `dotnet build`，然后重启游戏