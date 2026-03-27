from __future__ import annotations

from typing import Any

from .protocol import ACTION_LABEL, INTENT_MAP, SCREEN_MAP, UI_FIRST_SCREENS, strip_bbcode


def format_screen_state(data: dict[str, Any], label_option) -> str:
    screen = data.get("screen", "未知")
    screen_cn = SCREEN_MAP.get(screen, screen)
    opts = data.get("available_options", [])
    generic_actions = data.get("generic_actions", [])

    lines = [f"\n🖥️  {screen_cn}"]

    if screen == "CharacterSelectScreen":
        chars = data.get("characters", [])
        if chars:
            for char in chars:
                if isinstance(char, dict):
                    status = "🔒" if char.get("locked") else "✅"
                    lines.append(f"  {status} {char.get('id', '?')}")
                else:
                    lines.append(f"  ✅ {char}")
        if data.get("waiting"):
            lines.append("⏳ 已准备，等待其他玩家")

    if screen == "ModalPopup":
        lines[0] = "\n⚠️  需要确认"
        title = data.get("title", "")
        message = data.get("message", "")
        if title:
            lines.append(f"  {title}")
        if message:
            for part in str(message).splitlines():
                part = part.strip()
                if part:
                    lines.append(f"  {part}")

    if generic_actions:
        labels = [action.get("label", "?") for action in generic_actions if action.get("label")]
        if labels:
            lines.append(f"🔘 {' | '.join(labels)}")

    if screen in UI_FIRST_SCREENS and generic_actions:
        labels = [action.get("label", "?") for action in generic_actions if action.get("label")]
    else:
        labels = [label_option(opt) for opt in opts]
        if generic_actions:
            labels.extend(action.get("label", "?") for action in generic_actions if action.get("label"))
    if labels:
        lines.append(f"📌 {' | '.join(labels)}")
    return "\n".join(lines)


def format_combat(data: dict[str, Any]) -> str:
    player = data.get("player", {})
    hand = player.get("hand", [])
    potions = player.get("potions", [])
    monsters = data.get("monsters", [])
    player_powers = player.get("powers", [])
    ready_to_end_turn = player.get("ready_to_end_turn", False)

    lines = [
        f"\n{'=' * 50}",
        f"⚔️  回合 {data.get('round', '?')} | ❤️ {player.get('hp', 0)}/{player.get('max_hp', 0)} | 🛡️ {player.get('block', 0)} | ⚡ {player.get('energy', 0)}",
        f"📚 本回合已出牌: {player.get('cards_played_this_turn', 0)} | 本场已出牌: {player.get('cards_played_this_combat', 0)}",
        f"🗂️ 抽牌堆:{player.get('draw_pile_count', 0)} | 弃牌堆:{player.get('discard_pile_count', 0)} | 消耗堆:{player.get('exhaust_pile_count', 0)}",
    ]

    recent_played = player.get("recent_played_cards", [])
    if recent_played:
        lines.append(f"🃏 已出牌: {' / '.join(recent_played[:6])}")
    exhausted_cards = player.get("exhausted_cards", [])
    if exhausted_cards:
        lines.append(f"🔥 已消耗: {' / '.join(exhausted_cards[:6])}")

    player_power_text = _format_power_summary(player_powers)
    if player_power_text:
        lines.append(f"💪 {player_power_text}")
    if ready_to_end_turn:
        lines.append("⏳ 已结束回合，等待其他玩家")

    lines.append(f"\n📋 手牌 ({len(hand)}):")
    for idx, card in enumerate(hand):
        cost = card.get("cost", "?")
        desc = strip_bbcode(card.get("description", ""))
        if len(desc) > 50:
            desc = desc[:50] + "..."
        lines.append(f"  [牌{idx}] [⚡{cost}] {card.get('name', '')} ({card.get('type', '')}) - {desc}")

    if potions:
        lines.append("\n🧪 药水:")
        for idx, potion in enumerate(potions):
            desc = strip_bbcode(potion.get("description", ""))
            if len(desc) > 40:
                desc = desc[:40] + "..."
            target_mode = potion.get("target_mode", "none")
            if target_mode == "enemy":
                target_tag = " → 敌人"
            elif target_mode == "self":
                target_tag = " → 自身"
            else:
                target_tag = ""
            lines.append(f"  [药{idx}] {potion.get('name', '')}{target_tag} - {desc}")

    lines.append("\n👹 怪物:")
    for idx, monster in enumerate(monsters):
        monster_powers = monster.get("powers", [])
        intent_str = _format_intent_summary(monster)
        lines.append(f"  [怪{idx}] {monster.get('id', '?')} ❤️{monster.get('hp', 0)}/{monster.get('max_hp', 0)} 🛡️{monster.get('block', 0)}")
        lines.append(f"       意图: {intent_str}")
        monster_power_text = _format_power_summary(monster_powers)
        if monster_power_text:
            lines.append(f"       状态: {monster_power_text}")

    lines.append(f"{'=' * 50}")
    return "\n".join(lines)


def _format_power_summary(powers: list[dict[str, Any]]) -> str:
    if not powers:
        return ""

    buffs = []
    debuffs = []
    others = []
    for power in powers:
        name = strip_bbcode(str(power.get("name", ""))).strip()
        if not name:
            continue
        amount = power.get("amount")
        label = f"{name}:{amount}" if amount not in (None, "", 0) else name
        power_type = str(power.get("type", "")).lower()
        if "debuff" in power_type:
            debuffs.append(label)
        elif "buff" in power_type:
            buffs.append(label)
        else:
            others.append(label)

    parts = []
    if buffs:
        parts.append(f"✨ {' | '.join(buffs)}")
    if debuffs:
        parts.append(f"💀 {' | '.join(debuffs)}")
    if others:
        parts.append(f"🔹 {' | '.join(others)}")
    return " ; ".join(parts)


def _format_intent_summary(monster: dict[str, Any]) -> str:
    intent_parts = []
    for intent_detail in monster.get("intent_details", []):
        intent_type = intent_detail.get("type", "?")
        if "damage" in intent_detail:
            repeats = intent_detail.get("repeats", 1)
            damage = intent_detail.get("damage", 0)
            total = intent_detail.get("total_damage", damage)
            damage_text = f"🗡️{damage}x{repeats}={total}" if repeats > 1 else f"🗡️{total}"
            extras = []
            if intent_detail.get("power"):
                amount = intent_detail.get("amount")
                extras.append(f"{intent_detail.get('power')}:{amount}" if amount is not None else str(intent_detail.get("power")))
            if intent_detail.get("card"):
                amount = intent_detail.get("amount")
                extras.append(f"{intent_detail.get('card')}x{amount}" if amount is not None else str(intent_detail.get("card")))
            if extras:
                damage_text += f" + {', '.join(extras)}"
            intent_parts.append(damage_text)
            continue

        base = INTENT_MAP.get(intent_type, f"❓{intent_type}")
        extras = []
        if intent_detail.get("power"):
            amount = intent_detail.get("amount")
            extras.append(f"{intent_detail.get('power')}:{amount}" if amount is not None else str(intent_detail.get("power")))
        if intent_detail.get("card"):
            amount = intent_detail.get("amount")
            extras.append(f"{intent_detail.get('card')}x{amount}" if amount is not None else str(intent_detail.get("card")))
        if not extras and intent_detail.get("label"):
            amount = intent_detail.get("amount")
            extras.append(f"{intent_detail.get('label')}:{amount}" if amount is not None else str(intent_detail.get("label")))
        if not extras and intent_detail.get("description"):
            extras.append(strip_bbcode(str(intent_detail.get("description"))))
        if extras:
            base += f" ({', '.join(extras)})"
        intent_parts.append(base)

    return " | ".join(intent_parts) if intent_parts else str(monster.get("intent", "?"))


def format_map(data: dict[str, Any]) -> str:
    current_loc = data.get("current_location")
    nodes = data.get("nodes", [])
    loc_str = f"({current_loc['col']},{current_loc['row']})" if current_loc else "起点"
    return f"\n🗺️  地图 | 位置: {loc_str} | {len(nodes)} 个节点"


def format_action_result(data: dict[str, Any]) -> str:
    action = data.get("action", "?")
    label = ACTION_LABEL.get(action, action)
    ok = "✅" if data.get("success") else "❌"
    message = data.get("message", "")
    if not data.get("success") and action == "ui_click" and not message:
        message = "当前交互已失效，已刷新页面动作"
    return f"{ok} {label}" + (f" - {message}" if message else "")


def format_event_options(data: dict[str, Any]) -> str:
    options = data.get("options", [])
    lines = [f"\n{'=' * 50}", "❗ 事件选项"]
    for opt in options:
        idx = opt.get("index", 0)
        title = strip_bbcode(opt.get("title", ""))
        desc = strip_bbcode(opt.get("description", ""))
        locked = opt.get("locked", False)
        prefix = "🔒" if locked else "➡️"
        text = f"  {prefix} [{idx}] {title}"
        if desc:
            text += f" - {desc}"
        lines.append(text)
    lines.append(f"{'=' * 50}")
    return "\n".join(lines)
