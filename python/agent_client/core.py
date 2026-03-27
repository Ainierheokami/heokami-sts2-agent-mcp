from __future__ import annotations

from typing import Any

from .presenters import format_action_result, format_combat, format_event_options, format_map, format_screen_state
from .protocol import ACTION_LABEL, NODE_TYPE_MAP, SCREEN_MAP, UI_FIRST_SCREENS, build_command_payload, extract_raw_command, format_sent_command, label_option, parse_message, strip_bbcode
from .state import ActionOption, ClientState, IncomingMessageResult


class AgentClientCore:
    def __init__(self) -> None:
        self.state = ClientState()

    def reset(self) -> None:
        self.state.reset()

    @property
    def options(self) -> list[str]:
        return self.state.menu_options

    @property
    def raw_options(self) -> list[str]:
        return self.state.raw_options

    @property
    def available_actions(self) -> list[ActionOption]:
        return self.state.available_actions

    @property
    def snapshot(self):
        return self.state.last_snapshot

    def extract_raw_command(self, action_str: str) -> str:
        return extract_raw_command(action_str)

    def build_command_payload(self, command: str) -> str:
        return build_command_payload(command)

    def format_sent_command(self, command: str) -> str:
        return format_sent_command(command)

    def handle_message(self, message: str) -> IncomingMessageResult:
        data = parse_message(message)
        return self.handle_data(data)

    def handle_data(self, data: dict[str, Any]) -> IncomingMessageResult:
        result = IncomingMessageResult()
        result.snapshot = self.state.update_snapshot(data)
        msg_type = data.get("type", "")
        screen = data.get("screen", "")

        if "available_options" in data and not (screen in UI_FIRST_SCREENS and data.get("generic_actions")):
            raw_opts = data["available_options"]
            if isinstance(raw_opts, list) and raw_opts:
                self.state.raw_options = list(raw_opts)
                base_actions = [ActionOption(label=label_option(opt), command=opt) for opt in raw_opts]
                self._apply_actions(result, base_actions)

        if msg_type == "ACTION_RESULT":
            result.printed_lines.append(format_action_result(data))
            return result

        if msg_type == "SCREEN_STATE":
            result.printed_lines.append(format_screen_state(data, label_option))
            if data.get("screen") == "CharacterSelectScreen":
                actions = []
                for char in data.get("characters", []):
                    if isinstance(char, dict) and not char.get("locked") and char.get("id"):
                        char_id = char.get("id")
                        actions.append(ActionOption(label=f"👤 选择 {char_id}", command=f"menu_select_character {char_id}"))
                actions.extend(self._generic_actions(data.get("generic_actions", [])))
                self._apply_actions(result, actions or [ActionOption(label="--刷新菜单--", command="--刷新菜单--")], include_placeholder=False)
                return result

            if data.get("generic_actions"):
                actions = [] if data.get("screen") in UI_FIRST_SCREENS else list(self.state.available_actions)
                actions = self._dedupe_actions(actions + self._generic_actions(data.get("generic_actions", [])))
                self._apply_actions(result, actions or [ActionOption(label="--刷新菜单--", command="--刷新菜单--")], include_placeholder=False)
            return result

        if msg_type == "GENERIC_UI":
            action_labels = [action.get("label", "?") for action in data.get("actions", [])]
            screen = data.get("screen", "未知")
            screen_cn = SCREEN_MAP.get(screen, screen)
            result.printed_lines.append(f"\n🖥️  {screen_cn}")
            if action_labels:
                result.printed_lines[-1] += f"\n📌 {' | '.join(action_labels)}"
            self._apply_actions(result, self._generic_actions(data.get("actions", [])))
            return result

        if msg_type == "EVENT_OPTIONS":
            result.printed_lines.append(format_event_options(data))
            actions = []
            generic_actions = data.get("generic_actions", [])
            if generic_actions:
                actions = [ActionOption(label=f"❗ {action.get('label', '')}", command=f"ui_click {action.get('id', '')}") for action in generic_actions if action.get("id") and action.get("label")]
            else:
                for opt in data.get("options", []):
                    if opt.get("locked", False):
                        continue
                    idx = opt.get("index", 0)
                    title = strip_bbcode(opt.get("title", ""))
                    actions.append(ActionOption(label=f"❗ {title}", command=f"event_choose {idx}"))
            self._apply_actions(result, actions)
            return result

        if msg_type in {"TURN_STARTED", "COMBAT_STARTED", "COMBAT_STATE_UPDATED"}:
            result.printed_lines.append(format_combat(data))
            self._apply_actions(result, self._build_combat_actions(data))
            return result

        if msg_type == "REWARDS_SCREEN":
            rewards = data.get("rewards", [])
            lines = [f"\n{'=' * 50}", "🏆 搜刮！"]
            actions = []
            if rewards:
                for reward in rewards:
                    reward_type = reward.get("type", "?")
                    desc = reward.get("description", "")
                    effect = reward.get("effect", "")
                    icon = {"Gold": "💰", "Card": "🃏", "Potion": "🧪", "Relic": "💎"}.get(reward_type, "🎁")
                    amount = f" ({reward['amount']}金币)" if "amount" in reward else ""
                    effect_str = f" - ✨ {effect}" if effect else ""
                    lines.append(f"  {icon} [{reward.get('index', 0)}] {desc}{amount}{effect_str}")
                    actions.append(ActionOption(label=f"{icon} {desc}", command=f"reward_select {reward.get('index', 0)}"))
            else:
                lines.append("  已领取完毕，可继续前进。")
            lines.append(f"{'=' * 50}")
            result.printed_lines.append("\n".join(lines))
            if rewards:
                actions.append(ActionOption(label=ACTION_LABEL["reward_take_all"], command="reward_take_all"))
            if "reward_proceed" in data.get("available_options", []):
                actions.append(ActionOption(label=ACTION_LABEL["reward_proceed"], command="reward_proceed"))
            self._apply_actions(result, actions)
            return result

        if msg_type == "TREASURE_RELIC_SCREEN":
            relics = data.get("relics", [])
            lines = [f"\n{'=' * 50}", "💎 里面的宝藏是..."]
            actions = []
            for relic in relics:
                lines.append(f"  💎 [{relic.get('index')}] {relic.get('name')} - ✨ {relic.get('effect', '')}")
                actions.append(ActionOption(label=f"领取 {relic.get('name')}", command=f"treasure_relic_select {relic.get('index', 0)}"))
            lines.append(f"{'=' * 50}")
            result.printed_lines.append("\n".join(lines))
            if "reward_proceed" in data.get("available_options", []):
                actions.append(ActionOption(label=ACTION_LABEL["reward_proceed"], command="reward_proceed"))
            self._apply_actions(result, actions)
            return result

        if msg_type == "CARD_SELECTION":
            cards = data.get("cards", [])
            available_options = data.get("available_options", [])
            title = "🃏 选择卡牌"
            if "card_confirm" in available_options:
                title += "（多选后确认）"
            lines = [f"\n{'=' * 50}", title]
            for card in cards:
                cost = card.get("cost", "?")
                desc = card.get("description", "")
                if len(desc) > 50:
                    desc = desc[:50] + "..."
                line = f"  [⚡{cost}] {card.get('name', '')} ({card.get('type', '')}) - {desc}"
                upgrade_preview = card.get("upgrade_preview")
                if isinstance(upgrade_preview, dict):
                    up_cost = upgrade_preview.get("cost", cost)
                    up_desc = strip_bbcode(upgrade_preview.get("description", ""))
                    if len(up_desc) > 50:
                        up_desc = up_desc[:50] + "..."
                    if up_desc:
                        line += f"\n      => 升级后 [⚡{up_cost}] {up_desc}"
                lines.append(line)
            lines.append(f"{'=' * 50}")
            result.printed_lines.append("\n".join(lines))
            self._apply_actions(result, self._build_card_selection_actions(data))
            return result

        if msg_type == "AUTO_INTERACT":
            result.printed_lines.append(f"🤖 [自动交互] 正在打开: {data.get('target', '未知')}...")
            return result

        if msg_type == "INFO_LOG":
            category = data.get("category", "info")
            icon = {
                "combat": "⚔️",
                "reward": "🎁",
                "event": "❗",
                "map": "🗺️",
            }.get(category, "ℹ️")
            result.printed_lines.append(f"{icon} {data.get('text', '')}")
            return result

        if msg_type == "MAP_UPDATED":
            result.printed_lines.append(format_map(data))
            self._apply_actions(result, self._build_map_actions(data))
            return result

        if msg_type == "MAP_VOTES_UPDATED":
            votes = data.get("votes", [])
            if votes:
                new_votes = {vote.get("player_id", "?"): (vote.get("col"), vote.get("row")) for vote in votes}
                changed = []
                for player_id, coord in new_votes.items():
                    if self.state.map_votes.get(player_id) != coord:
                        col, row = coord
                        if col is None or row is None:
                            changed.append(f"{player_id}: 取消路线")
                        else:
                            changed.append(f"{player_id}: 选择路线 ({col},{row})")
                self.state.map_votes = new_votes
                if changed:
                    result.printed_lines.append(f"🗺️ 队友路线更新 | {' | '.join(changed)}")
            return result

        if msg_type:
            result.printed_lines.append(f"📨 [{msg_type}]")
        return result

    def _generic_actions(self, actions: list[dict[str, Any]]) -> list[ActionOption]:
        result = []
        for action in actions:
            action_id = action.get("id", "")
            label = action.get("label", "")
            if action_id and label:
                result.append(ActionOption(label=label, command=f"ui_click {action_id}"))
        return result

    def _build_combat_actions(self, data: dict[str, Any]) -> list[ActionOption]:
        actions = []
        player = data.get("player", {})
        monsters = data.get("monsters", [])

        for card in player.get("hand", []):
            card_id = card.get("id")
            card_name = card.get("name")
            card_cost = card.get("cost", "?")
            card_type = card.get("type", "")
            card_desc = strip_bbcode(card.get("description", ""))
            if len(card_desc) > 30:
                card_desc = card_desc[:30] + "..."
            base_label = f"[⚡{card_cost}] {card_name} ({card_type}) - {card_desc}"
            if card.get("target_type") == "AnyEnemy":
                for monster in monsters:
                    label = f"{base_label} → 对象 {monster.get('id')}[HP:{monster.get('hp')}]"
                    actions.append(ActionOption(label=label, command=f"combat_play_card {card_id} {monster.get('combat_id')}"))
            else:
                actions.append(ActionOption(label=base_label, command=f"combat_play_card {card_id}"))

        for potion in player.get("potions", []):
            potion_name = potion.get("name", "未知药水")
            potion_idx = potion.get("index", 0)
            target_mode = potion.get("target_mode", "none")
            if target_mode == "enemy":
                for monster in monsters:
                    label = f"🧪 {potion_name} → 对象 {monster.get('id')}[HP:{monster.get('hp')}]"
                    actions.append(ActionOption(label=label, command=f"combat_use_potion {potion_idx} {monster.get('combat_id')}"))
            elif target_mode == "self":
                actions.append(ActionOption(label=f"🧪 {potion_name} → 自身", command=f"combat_use_potion {potion_idx}"))
            else:
                actions.append(ActionOption(label=f"🧪 {potion_name}", command=f"combat_use_potion {potion_idx}"))

        if "combat_end_turn" in data.get("available_options", []):
            actions.append(ActionOption(label=ACTION_LABEL["combat_end_turn"], command="combat_end_turn"))
        generic_actions = data.get("generic_actions", [])
        if generic_actions:
            # 过滤掉战斗中已由稳定命令处理的 generic actions（药水/打牌/结束回合）
            control_actions = []
            for action in generic_actions:
                label = action.get("label", "")
                if any(kw in label for kw in ("药", "牌", "结束回合", "取消结束")):
                    continue
                action_id = action.get("id", "")
                if action_id and label:
                    control_actions.append(ActionOption(label=label, command=f"ui_click {action_id}"))
            if control_actions:
                indexed_actions = [ActionOption(label=f"[{idx}] {action.label}", command=action.command) for idx, action in enumerate(control_actions)]
                actions = self._dedupe_actions(actions + indexed_actions)
        return actions

    def _build_card_selection_actions(self, data: dict[str, Any]) -> list[ActionOption]:
        actions = []
        cards = data.get("cards", [])
        available_options = data.get("available_options", [])
        for card in cards:
            cost = card.get("cost", "?")
            desc = card.get("description", "")
            if len(desc) > 30:
                desc = desc[:30] + "..."
            label = f"[⚡{cost}] {card.get('name', '')} ({card.get('type', '')}) - {desc}"
            actions.append(ActionOption(label=label, command=f"card_select {card.get('index', 0)}"))
        if "card_confirm" in available_options:
            actions.append(ActionOption(label=ACTION_LABEL["card_confirm"], command="card_confirm"))
        if "card_skip" in available_options:
            actions.append(ActionOption(label=ACTION_LABEL["card_skip"], command="card_skip"))

        # 从 generic_actions 中提取控制按钮（跳过/确认/返回），用 ui_click
        generic_actions = data.get("generic_actions", [])
        control_labels = {"跳过", "确认", "返回"}
        for action in generic_actions:
            label = action.get("label", "")
            action_id = action.get("id", "")
            if not action_id or not label:
                continue
            if label in control_labels:
                actions.append(ActionOption(label=label, command=f"ui_click {action_id}"))
        return actions

    def _build_map_actions(self, data: dict[str, Any]) -> list[ActionOption]:
        nodes = data.get("nodes", [])
        actions = []
        for opt in data.get("available_options", []):
            if not isinstance(opt, str):
                continue
            parts = opt.split()
            if len(parts) == 3 and parts[0] == "map_select_node":
                try:
                    col = int(parts[1])
                    row = int(parts[2])
                except ValueError:
                    actions.append(ActionOption(label=label_option(opt), command=opt))
                    continue
                node_type = "未知"
                for node in nodes:
                    if node.get("col") == col and node.get("row") == row:
                        node_type = node.get("type", "未知")
                        break
                type_cn = NODE_TYPE_MAP.get(node_type, node_type)
                actions.append(ActionOption(label=f"🗺️ {type_cn} ({col},{row})", command=opt))
            else:
                actions.append(ActionOption(label=label_option(opt), command=opt))
        if actions:
            generic_actions = data.get("generic_actions", [])
            if generic_actions:
                actions = self._dedupe_actions(actions + self._generic_actions(generic_actions))
            return actions

        actions = []
        current_loc = data.get("current_location")
        clickable_coords = []
        if current_loc is None:
            for node in nodes:
                if node.get("row") == 0:
                    clickable_coords.append((node.get("col"), node.get("row")))
        else:
            curr_col = current_loc.get("col")
            curr_row = current_loc.get("row")
            for node in nodes:
                if node.get("col") == curr_col and node.get("row") == curr_row:
                    for child in node.get("children", []):
                        clickable_coords.append((child.get("col"), child.get("row")))
                    break

        for col, row in clickable_coords:
            node_type = "未知"
            for node in nodes:
                if node.get("col") == col and node.get("row") == row:
                    node_type = node.get("type", "未知")
                    break
            type_cn = NODE_TYPE_MAP.get(node_type, node_type)
            actions.append(ActionOption(label=f"🗺️ {type_cn} ({col},{row})", command=f"map_select_node {col} {row}"))
        generic_actions = data.get("generic_actions", [])
        if generic_actions:
            actions = self._dedupe_actions(actions + self._generic_actions(generic_actions))
        return actions

    def _apply_actions(self, result: IncomingMessageResult, actions: list[ActionOption], include_placeholder: bool = True) -> None:
        filtered = [action for action in actions if action.command != "--刷新菜单--"]
        self.state.set_actions(filtered)
        result.actions = list(self.state.available_actions)
        result.options = list(self.state.menu_options)
        result.refresh_menu = True
        if include_placeholder and not filtered:
            self.state.menu_options = ["--刷新菜单--"]
            result.options = ["--刷新菜单--"]

    @staticmethod
    def _dedupe_actions(actions: list[ActionOption]) -> list[ActionOption]:
        seen = set()
        deduped = []
        for action in actions:
            key = (action.label, action.command)
            if key in seen:
                continue
            seen.add(key)
            deduped.append(action)
        return deduped
