from __future__ import annotations

from dataclasses import dataclass, field
from typing import Any


@dataclass(frozen=True)
class ActionOption:
    label: str
    command: str


@dataclass
class AgentSnapshot:
    message_type: str = ""
    screen: str | None = None
    summary: dict[str, Any] = field(default_factory=dict)
    raw_data: dict[str, Any] = field(default_factory=dict)


@dataclass
class IncomingMessageResult:
    printed_lines: list[str] = field(default_factory=list)
    options: list[str] | None = None
    actions: list[ActionOption] = field(default_factory=list)
    refresh_menu: bool = False
    snapshot: AgentSnapshot | None = None


@dataclass
class ClientState:
    menu_options: list[str] = field(default_factory=lambda: ["--刷新菜单--"])
    available_actions: list[ActionOption] = field(default_factory=list)
    raw_options: list[str] = field(default_factory=list)
    map_votes: dict[str, tuple[Any, Any]] = field(default_factory=dict)
    last_snapshot: AgentSnapshot = field(default_factory=AgentSnapshot)

    def set_actions(self, actions: list[ActionOption]) -> None:
        self.available_actions = list(actions)
        self.menu_options = [f"{action.label} [{action.command}]" for action in actions] or ["--刷新菜单--"]

    def reset(self) -> None:
        self.menu_options = ["--刷新菜单--"]
        self.available_actions = []
        self.raw_options = []
        self.map_votes = {}
        self.last_snapshot = AgentSnapshot()

    def update_snapshot(self, data: dict[str, Any]) -> AgentSnapshot:
        snapshot = AgentSnapshot(
            message_type=data.get("type", ""),
            screen=data.get("screen"),
            summary=build_snapshot_summary(data),
            raw_data=data,
        )
        self.last_snapshot = snapshot
        return snapshot


def build_snapshot_summary(data: dict[str, Any]) -> dict[str, Any]:
    msg_type = data.get("type", "")
    summary: dict[str, Any] = {"message_type": msg_type}

    screen = data.get("screen")
    if screen is not None:
        summary["screen"] = screen

    if msg_type in {"TURN_STARTED", "COMBAT_STARTED", "COMBAT_STATE_UPDATED"}:
        player = data.get("player", {})
        summary["combat"] = {
            "round": data.get("round"),
            "player_hp": player.get("hp"),
            "player_max_hp": player.get("max_hp"),
            "block": player.get("block"),
            "energy": player.get("energy"),
            "hand_count": len(player.get("hand", [])),
            "monster_count": len(data.get("monsters", [])),
            "available_options": data.get("available_options", []),
        }
    elif msg_type == "MAP_UPDATED":
        current_location = data.get("current_location")
        summary["map"] = {
            "current_location": current_location,
            "node_count": len(data.get("nodes", [])),
        }
    elif msg_type == "REWARDS_SCREEN":
        summary["rewards"] = {
            "count": len(data.get("rewards", [])),
            "types": [reward.get("type") for reward in data.get("rewards", [])],
        }
    elif msg_type == "CARD_SELECTION":
        summary["card_selection"] = {
            "count": len(data.get("cards", [])),
            "available_options": data.get("available_options", []),
        }
    elif msg_type == "EVENT_OPTIONS":
        summary["event"] = {
            "option_count": len(data.get("options", [])),
            "locked_count": sum(1 for option in data.get("options", []) if option.get("locked")),
        }

    return summary
