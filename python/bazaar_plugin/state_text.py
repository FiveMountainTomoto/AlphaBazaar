"""The state plugin's snapshot -> text (or enriched JSON) for a language model.

    python3 state_text.py                      # the latest snapshot
    python3 state_text.py --watch              # print again whenever the game updates
    python3 state_text.py --json               # snapshot with card names and descriptions filled in
    python3 state_text.py --file states.jsonl --line -1   # a recorded snapshot, offline

Card template ids resolve against the newest GameData under .cache/live_*/.
"""
import argparse
import glob
import json
import os
import re
import sqlite3
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
CACHE = os.path.join(HERE, "..", "..", ".cache")
# BAZAAR_GAME points every plugin tool at another install (the demo: .../common/The Bazaar Demo).
GAME = os.environ.get("BAZAAR_GAME") or os.path.expanduser("~/Library/Application Support/Steam/steamapps/common/The Bazaar")
STATE = os.path.join(GAME, "BepInEx", "bazaar_state", "state.json")

PAGES = {
    "Choice": "选择本小时去哪",
    "Encounter": "遭遇（商店／事件）",
    "Combat": "打怪",
    "PVPCombat": "PvP 对战",
    "Loot": "战利品",
    "LevelUp": "升级奖励",
    "Pedestal": "台座",
    "NewRun": "开局",
    "EndRunVictory": "本局结束（胜）",
    "EndRunDefeat": "本局结束（负）",
    "Shutdown": "结束",
}
TIERS = {"Bronze": "铜", "Silver": "银", "Gold": "金", "Diamond": "钻", "Legendary": "传奇"}
SIZES = {"Small": "小", "Medium": "中", "Large": "大"}

# The attribute an action's number comes from when the action names none itself.
ACTION_ATTRIBUTE = {
    "TActionPlayerDamage": "DamageAmount",
    "TActionCardCharge": "ChargeAmount",
    "TActionPlayerBurnApply": "BurnApplyAmount",
    "TActionCardHaste": "HasteAmount",
    "TActionPlayerShieldApply": "ShieldApplyAmount",
    "TActionCardSlow": "SlowAmount",
    "TActionPlayerPoisonApply": "PoisonApplyAmount",
    "TActionPlayerRegenApply": "RegenApplyAmount",
    "TActionCardFreeze": "FreezeAmount",
    "TActionPlayerHeal": "HealAmount",
    "TActionPlayerRageApply": "RageApplyAmount",
    "TActionPlayerTempoApply": "TempoApplyAmount",
    "TActionCardReload": "ReloadAmount",
    "TActionPlayerBurnRemove": "BurnRemoveAmount",
    "TActionPlayerPoisonRemove": "PoisonRemoveAmount",
}
MILLISECONDS = {"HasteAmount", "SlowAmount", "FreezeAmount", "ChargeAmount", "CooldownMax"}
TIER_ORDER = ["Bronze", "Silver", "Gold", "Diamond", "Legendary"]
PLAYER_MAIN = ["Health", "HealthMax", "Gold", "Income", "Level", "Experience", "Prestige"]


def latest_gamedata() -> str:
    found = sorted(glob.glob(os.path.join(CACHE, "live_*", "GameData.db")))
    if not found:
        sys.exit("no GameData under .cache/live_*/")
    return found[-1]


class Templates:
    """GameData card templates, loaded on demand by id."""

    def __init__(self, path: str):
        self.db = sqlite3.connect(f"file:{path}?mode=ro", uri=True)
        self.cache: dict[str, dict | None] = {}

    def get(self, template_id: str | None) -> dict | None:
        if not template_id:
            return None
        if template_id not in self.cache:
            row = self.db.execute("SELECT Data FROM cards WHERE Id = ?", (template_id,)).fetchone()
            self.cache[template_id] = json.loads(row[0]) if row else None
        return self.cache[template_id]


def title(template: dict | None, fallback: str | None) -> str:
    if not template:
        return fallback or "?"
    return (((template.get("Localization") or {}).get("Title") or {}).get("Text")) or template["InternalName"]


def _number(value: float, attribute: str | None) -> str:
    if attribute in MILLISECONDS:
        value = value / 1000
    return f"{value:g}"


def _resolve(value, attributes: dict, fallback: str | None = None) -> str:
    """A tooltip number: a fixed value, a card attribute it points at, or the action's default attribute."""
    attribute = fallback
    if isinstance(value, dict):
        kind = value.get("$type", "")
        if kind == "TFixedValue":
            return _number(value.get("Value", 0), None)
        if kind.startswith("TReferenceValueCardAttribute"):
            attribute = value.get("AttributeType")
    if attribute and attribute in attributes:
        return _number(attributes[attribute], attribute)
    return "?"


def _label(attribute: str) -> str:
    return re.sub(r"(Apply)?Amount$", "", attribute)


def _value_of(holder: dict, part: str | None, attributes: dict) -> tuple[str, str | None]:
    """The number an ability or aura shows for {ability.N[.part]}, and the attribute a
    modify-attribute action changes (the game draws that as an icon after the number)."""
    action = holder.get("Action") or {}
    default = ACTION_ATTRIBUTE.get(action.get("$type"))
    if part == "targets":
        fallback = default.replace("Amount", "Targets") if default else None
        return _resolve(action.get("TargetCount"), attributes, fallback), None
    if part == "mod":
        modifier = ((action.get("Value") or {}).get("Modifier") or {}).get("Value")
        return _resolve(modifier, attributes), None
    modified = action.get("AttributeType") if "ModifyAttribute" in (action.get("$type") or "") else None
    return _resolve(action.get("Value"), attributes, default), modified


def tier_attributes(template: dict, tier: str | None) -> dict:
    """GameData lists each tier as changes on the one below, so add them up from the starting tier."""
    tiers = template.get("Tiers") or {}
    start = template.get("StartingTier") or "Bronze"
    order = TIER_ORDER[TIER_ORDER.index(start):] if start in TIER_ORDER else list(tiers)
    if tier not in order:
        tier = start
    attributes: dict = {}
    for name in order:
        attributes.update((tiers.get(name) or {}).get("Attributes") or {})
        if name == tier:
            break
    return attributes


def describe_card(template: dict | None, card: dict) -> list[str]:
    """Tooltip lines with {ability.N} / {aura.N} filled from the live attributes."""
    if not template:
        return []
    attributes = tier_attributes(template, card.get("tier"))
    attributes.update(card.get("attributes") or {})
    abilities = template.get("Abilities") or {}
    auras = template.get("Auras") or {}

    def fill(match):
        kind, index, part = match.group(1), match.group(2), match.group(3)
        source = abilities if kind == "ability" else auras
        if index not in source:
            return "?"
        number, modified = _value_of(source[index], part, attributes)
        # "this gains 30" -> "this gains 30 Shield" when no word after the number says what.
        following = match.string[match.end():match.end() + 2]
        if modified and not re.match(r"\s*[A-Za-z%]", following):
            number += f" {_label(modified)}"
        return number

    localization = template.get("Localization") or {}
    texts = [(tooltip.get("Content") or {}).get("Text") or "" for tooltip in localization.get("Tooltips") or []]
    if not texts and (localization.get("Description") or {}).get("Text"):
        texts = [localization["Description"]["Text"]]  # encounters describe themselves here
    lines = [re.sub(r"\{(ability|aura)\.(\w+)(?:\.(\w+))?\}", fill, text) for text in texts]
    cooldown = attributes.get("CooldownMax")
    if cooldown:
        lines.insert(0, f"冷却 {_number(cooldown, 'CooldownMax')} 秒")
    return lines


def enrich(snapshot: dict, templates: Templates) -> dict:
    for card in snapshot.get("cards") or []:
        template = templates.get(card.get("template"))
        card["title"] = title(template, card.get("name"))
        card["template_type"] = (template or {}).get("$type")
        card["text"] = describe_card(template, card)
    return snapshot


def _socket_order(card: dict) -> int:
    digits = re.findall(r"\d+", card.get("socket") or "")
    return int(digits[-1]) if digits else 99


def _keywords(attrs: dict) -> list[str]:
    """Live keywords the card face shows as badges."""
    found = []
    if attrs.get("Multicast", 1) > 1:
        found.append(f"连发 ×{attrs['Multicast']}")
    if attrs.get("AmmoMax"):
        found.append(f"弹药 {attrs['AmmoMax']}")
    if attrs.get("CritChance"):
        found.append(f"暴击 {attrs['CritChance']}%")
    for key, label in (("Lifesteal", "吸血"), ("Flying", "飞行"), ("DestroyImmunity", "不可摧毁"),
                       ("Heated", "炽热"), ("Chilled", "冰冷"), ("CooldownDisabled", "冷却停止")):
        if attrs.get(key):
            found.append(label)
    return found


def _card_line(card: dict, offer: bool = False) -> str:
    bits = [TIERS.get(card.get("tier"), card.get("tier") or ""), SIZES.get(card.get("size"), "")]
    if card.get("enchant"):
        bits.append(f"附魔 {card['enchant']}")
    tags = [t for t in card.get("tags") or [] if t]
    if tags:
        bits.append("/".join(tags))
    attrs = card.get("attributes") or {}
    bits += _keywords(attrs)
    head = f"{card['title']}（{'，'.join(b for b in bits if b)}）"
    price = attrs.get("BuyPrice") if offer else attrs.get("SellPrice")
    if price is not None:
        head += f" {'售价' if offer else '卖出'} {price}"
    text = "；".join(card.get("text") or [])
    return head + (f"：{text}" if text else "")


def _player_line(player: dict | None) -> str:
    if not player:
        return "无"
    a = player.get("attributes") or {}
    main = (f"英雄 {player.get('hero')} | 生命 {a.get('Health')}/{a.get('HealthMax')} | 金币 {a.get('Gold')}"
            f"（收入 {a.get('Income')}）| 等级 {a.get('Level')} 经验 {a.get('Experience')} | 声望 {a.get('Prestige')}")
    # Custom_* are per-hero counters and ±999999999 marks a mechanic the hero lacks: JSON keeps them.
    extra = {k: v for k, v in a.items()
             if k not in PLAYER_MAIN and v and not k.startswith("Custom_") and abs(v) < 10 ** 8}
    if extra:
        main += " | " + "，".join(f"{k} {v}" for k, v in sorted(extra.items()))
    return main


def to_text(snapshot: dict) -> str:
    run = snapshot.get("run") or {}
    state = snapshot.get("state") or {}
    cards = snapshot.get("cards") or []
    by_id = {c["id"]: c for c in cards}
    page = state.get("name")
    lines = [f"页面：{PAGES.get(page, page)}（{page}，界面 {snapshot.get('app_state')}）",
             f"第 {run.get('day')} 天第 {run.get('hour')} 小时 | 胜 {run.get('victories')} 负 {run.get('losses')}",
             "我方：" + _player_line(snapshot.get("player"))]

    selection = [by_id[i] for i in state.get("selection") or [] if i in by_id]
    if selection:
        reroll = state.get("reroll_cost")
        head = f"可选（{len(selection)}）"
        if reroll is not None:
            remaining = state.get("rerolls_remaining")
            head += f"，刷新 {reroll} 金" + (f"，还能刷 {remaining} 次" if remaining is not None else "")
        lines.append(head + "：")
        lines += [f"  {n}. {_card_line(c, offer=True)}" for n, c in enumerate(selection, 1)]

    def group(owner: str, section: str | None, skills: bool = False) -> list[dict]:
        found = [c for c in cards if c.get("owner") == owner
                 and ((c.get("type") == "Skill") if skills else (c.get("type") != "Skill" and c.get("section") == section))]
        return sorted(found, key=_socket_order)

    for label, owner, section, skills in (("我方场上", "player", "Hand", False), ("我方储物箱", "player", "Stash", False),
                                           ("我方技能", "player", None, True)):
        found = group(owner, section, skills)
        lines.append(f"{label}：" + ("空" if not found else ""))
        lines += [f"  - {_card_line(c)}" for c in found]

    opponent_board = group("opponent", "Hand")
    if snapshot.get("opponent") and (opponent_board or page in ("Combat", "PVPCombat")):
        lines.append("对手：" + _player_line(snapshot.get("opponent")))
        lines += [f"  - {_card_line(c)}" for c in opponent_board]
        lines += [f"  - [技能] {_card_line(c)}" for c in group("opponent", None, True)]
    return "\n".join(lines)


def load(args) -> dict:
    path = args.file or STATE
    if path.endswith(".jsonl"):
        with open(path, encoding="utf-8") as f:
            rows = [line for line in f if line.strip()]
        return json.loads(rows[args.line])
    with open(path, encoding="utf-8") as f:
        return json.load(f)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--file", help="state.json or states.jsonl (default: the live game's state.json)")
    parser.add_argument("--line", type=int, default=-1, help="which line of a .jsonl file")
    parser.add_argument("--json", action="store_true")
    parser.add_argument("--watch", action="store_true")
    args = parser.parse_args()
    templates = Templates(latest_gamedata())

    def show():
        snapshot = enrich(load(args), templates)
        print(json.dumps(snapshot, ensure_ascii=False, indent=1) if args.json else to_text(snapshot))

    if not args.watch:
        show()
        return
    seen = None
    while True:
        try:
            stamp = os.stat(args.file or STATE).st_mtime
        except FileNotFoundError:
            stamp = None
        if stamp and stamp != seen:
            seen = stamp
            print(f"\n===== {time.strftime('%H:%M:%S')} =====")
            show()
        time.sleep(0.5)


if __name__ == "__main__":
    main()
