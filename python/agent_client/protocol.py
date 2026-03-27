from __future__ import annotations

import json
import re
from typing import Any


INTENT_MAP = {
    "Attack": "🗡️攻击",
    "Defend": "🛡️防御",
    "Buff": "✨增益",
    "Debuff": "💀减益",
    "DebuffStrong": "💀强减益",
    "Heal": "💚治疗",
    "Escape": "🏃逃跑",
    "Summon": "📢召唤",
    "Stun": "💫眩晕",
    "Sleep": "😴睡眠",
    "Hidden": "❓未知",
    "Unknown": "❓未知",
    "StatusCard": "📜状态牌",
    "CardDebuff": "📜诅咒牌",
    "DeathBlow": "💀致命一击",
}

SCREEN_MAP = {
    "MainMenu": "主菜单",
    "SingleplayerSubmenu": "单人模式",
    "MultiplayerSubmenu": "多人模式",
    "CharacterSelectScreen": "角色选择",
    "ModalPopup": "确认弹窗",
    "SettingsSubmenu": "设置",
    "NDeathScreen": "死亡结算",
    "DeathScreen": "死亡结算",
    "NGameOverScreen": "游戏结束",
    "GameOverScreen": "游戏结束",
    "RunEndScreen": "结算界面",
    "TreasureRoom": "💰 宝箱房",
    "MerchantRoom": "🛒 商店房",
    "TreasureRelicScreen": "💎 宝箱遗物选择",
}

UI_FIRST_SCREENS = {
    "MainMenu",
    "SingleplayerSubmenu",
    "MultiplayerSubmenu",
    "ModalPopup",
    "CharacterSelectScreen",
}

ACTION_LABEL = {
    "menu_singleplayer": "🎮 单人模式",
    "menu_multiplayer": "👥 多人模式",
    "menu_continue": "▶️ 继续游戏",
    "menu_abandon_run": "🗑️ 放弃存档",
    "menu_compendium": "📖 图鉴",
    "menu_timeline": "📅 时间线",
    "menu_settings": "⚙️ 设置",
    "menu_quit": "🚪 退出游戏",
    "menu_choose_standard": "🎯 标准模式",
    "menu_choose_daily": "📅 每日挑战",
    "menu_choose_custom": "🧩 自定模式",
    "menu_abandon": "🗑️ 放弃房间",
    "menu_embark": "🚀 出发！",
    "menu_unready": "↩️ 取消准备",
    "menu_back": "⬅️ 返回",
    "menu_host": "🏠 创建房间",
    "menu_join": "🔗 加入房间",
    "menu_load": "📂 读取存档",
    "menu_confirm_yes": "✅ 确认",
    "menu_confirm_no": "❌ 取消",
    "combat_end_turn": "⏭️ 结束回合",
    "combat_use_potion": "🧪 使用药水",
    "reward_proceed": "⏭️ 跳过/继续",
    "card_skip": "⏭️ 跳过选牌",
    "card_confirm": "✅ 确认选牌",
    "reward_take_all": "🎁 全部领取",
    "treasure_relic_select": "💎 选择遗物",
}

NODE_TYPE_MAP = {
    "Monster": "👹怪物",
    "Elite": "💀精英",
    "RestSite": "🏕️篝火",
    "Merchant": "🛒商店",
    "Treasure": "💰宝箱",
    "Unknown": "❓未知",
    "Event": "❗事件",
    "Boss": "👑Boss",
}


def parse_message(message: str) -> dict[str, Any]:
    return json.loads(message)


def strip_bbcode(text: str) -> str:
    return re.sub(r"\[.*?\]", "", text).strip()


def label_option(opt: str) -> str:
    if opt in ACTION_LABEL:
        return ACTION_LABEL[opt]
    if opt.startswith("menu_select_character "):
        char_id = opt.split(" ", 1)[1]
        return f"👤 选择 {char_id}"
    return opt


def extract_raw_command(action_str: str) -> str:
    match = re.search(r"\[([^\]]+)\]$", action_str)
    if match:
        return match.group(1)
    return action_str


def build_command_payload(command: str) -> str:
    if command.startswith("{"):
        json.loads(command)
        return command

    parts = command.split()
    if not parts:
        raise ValueError("empty command")

    action = parts[0]
    payload: dict[str, Any] = {"action": action}

    if action == "combat_play_card" and len(parts) >= 2:
        payload["card_id"] = parts[1]
        if len(parts) >= 3:
            payload["target_id"] = int(parts[2])
    elif action == "combat_use_potion" and len(parts) >= 2:
        payload["potion_index"] = int(parts[1])
        if len(parts) >= 3:
            payload["target_id"] = int(parts[2])
    elif action == "ui_click" and len(parts) >= 2:
        payload["action_id"] = parts[1]
    elif action == "menu_select_character" and len(parts) >= 2:
        payload["char_id"] = parts[1]
    elif action == "map_select_node" and len(parts) >= 3:
        payload["col"] = int(parts[1])
        payload["row"] = int(parts[2])
    elif action == "event_choose" and len(parts) >= 2:
        payload["index"] = int(parts[1])
    elif action == "shop_purchase" and len(parts) >= 3:
        payload["shop_type"] = parts[1]
        payload["index"] = int(parts[2])
    elif action in {"reward_select", "treasure_relic_select", "card_select"} and len(parts) >= 2:
        payload["index"] = int(parts[1])

    return json.dumps(payload)


def format_sent_command(command: str) -> str:
    parts = command.split()
    action = parts[0] if parts else command
    label = ACTION_LABEL.get(action, action)
    extra = " ".join(parts[1:])
    return f"📤 {label} {extra}".strip()
