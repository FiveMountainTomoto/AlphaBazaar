"""Chinese display text for the HUD: option labels, phase and card/encounter names.

The bridge builds option labels in English ("buy Mantis Shrimp Bronze 2g", "reroll 2g", "leave", ...) and the
names are GameData's English titles. The client already keeps the game's own localisation next to its data
cache: prod/cache/translations/zh-CN.bytes is a SQLite table (hash -> text) where each card's
Localization.Title.Key resolves to its official Chinese title ("皮皮虾" for Mantis Shrimp). This module
builds {English title: Chinese title} from GameData + that file and rewrites the labels for the HUD.

Display only: the driver's decision logs and everything the bridge/policy sees keep the English strings.
"""
import json
import os
import re
import sqlite3

HERE = os.path.dirname(os.path.abspath(__file__))
CACHE = os.environ.get("LIVE_RL_CACHE") or os.path.normpath(os.path.join(HERE, "..", "..", "runtime"))

TIER_ZH = {"Bronze": "铜", "Silver": "银", "Gold": "金", "Diamond": "钻", "Legendary": "传奇"}
TIERS = set(TIER_ZH)
PAGE_ZH = {"Choice": "选择", "Encounter": "商店/事件", "Combat": "战斗", "PVPCombat": "PvP 对战", "Loot": "战利品",
           "LevelUp": "升级奖励", "Pedestal": "台座", "NewRun": "开局", "EndRunVictory": "本局结束（胜）",
           "EndRunDefeat": "本局结束（负）", "Shutdown": "结束"}
VERBS = (("buy", "买"), ("take", "拿"), ("sell_target", "卖前挪"), ("sell", "卖"), ("monster", "打怪"),
         ("target", "台座目标"), ("levelup", "升级奖励"), ("merchant", "商人"), ("event", "事件"),
         ("pedestal", "台座"), ("step", "选项"))
PRICE = re.compile(r" (\d+)g$")
PERCENT = re.compile(r" \(\d+%\)$")


def locale_candidates():
    profile = os.environ.get("USERPROFILE") or os.path.expanduser("~")
    return [os.environ.get("BAZAAR_LOCALE_FILE"),
            os.path.join(profile, "AppData", "LocalLow", "Tempo Storm", "The Bazaar", "prod", "cache",
                         "translations", "zh-CN.bytes"),
            os.path.expanduser("~/Library/Application Support/com.TempoStorm.TheBazaar/prod/cache/translations/zh-CN.bytes"),
            os.path.expanduser("~/.config/unity3d/Tempo Storm/The Bazaar/prod/cache/translations/zh-CN.bytes")]


def _connect_ro(path):
    uri = "file:" + path.replace("\\", "/").replace("?", "%3f").replace("#", "%23") + "?mode=ro"
    return sqlite3.connect(uri, uri=True)


class Translator:
    """English HUD strings -> Chinese, using the game's own zh-CN table for names (verbs are a small table)."""

    def __init__(self, db_path=None):
        self.names = {}
        try:
            if db_path and os.path.exists(db_path):
                self.names = self._load_names(db_path)
        except Exception:
            self.names = {}

    # --- the name table -----------------------------------------------------------------------------
    def _load_names(self, db_path):
        locale = next((p for p in locale_candidates() if p and os.path.exists(p)), None)
        if not locale:
            return {}
        key = "|".join(f"{p}:{os.path.getsize(p)}:{int(os.path.getmtime(p))}" for p in (db_path, locale))
        cache = os.path.join(CACHE, "zh_names.json")
        try:
            with open(cache, encoding="utf-8") as f:
                saved = json.load(f)
            if saved.get("key") == key and isinstance(saved.get("names"), dict):
                return saved["names"]
        except (OSError, ValueError):
            pass
        with _connect_ro(locale) as con:
            translations = dict(con.execute("SELECT hash, text FROM translation"))
        names = {}
        with _connect_ro(db_path) as con:
            for (data,) in con.execute("SELECT Data FROM cards"):
                try:
                    card = json.loads(data)
                except ValueError:
                    continue
                title = ((card.get("Localization") or {}).get("Title")) or {}
                en, zh = title.get("Text"), translations.get(title.get("Key"))
                if en and zh and en not in names:
                    names[en] = zh
        try:
            os.makedirs(CACHE, exist_ok=True)
            tmp = cache + ".tmp"
            with open(tmp, "w", encoding="utf-8") as f:
                json.dump({"key": key, "names": names}, f, ensure_ascii=False)
            os.replace(tmp, cache)
        except OSError:
            pass
        return names

    # --- pieces -------------------------------------------------------------------------------------
    NAME_TIER = re.compile(r"^(.*) \(([A-Za-z]+)\)$")

    def name(self, text):
        """'Mantis Shrimp' -> '皮皮虾'; 'Furnace (Silver)' -> '熔炉（银）' (an encounter's tier suffix)."""
        text = text or ""
        hit = self.names.get(text)
        if hit:
            return hit
        m = self.NAME_TIER.match(text)
        if m and m.group(2) in TIER_ZH:
            base = self.name(m.group(1))
            if base != m.group(1):
                return f"{base}（{TIER_ZH[m.group(2)]}）"
        return text

    def page(self, name):
        return PAGE_ZH.get(name or "", name or "")

    def phase(self, day, hour, page):
        label = self.page(page)
        if day is None:
            return label
        return f"第{day}天 {hour}时 · {label}" if hour is not None else f"第{day}天 · {label}"

    # --- labels -------------------------------------------------------------------------------------
    def label(self, text):
        """'buy Mantis Shrimp Bronze 2g' -> '买 皮皮虾·铜 2g'; anything unknown comes back unchanged."""
        text = (text or "").strip()
        if not text:
            return text
        m = PERCENT.search(text)
        if m:
            return self.label(text[:m.start()]) + m.group(0)
        m = re.fullmatch(r"reroll (\d+)g", text)
        if m:
            return f"刷新商店 {m.group(1)}g"
        if text == "leave":
            return "离开"
        if text == "pass":
            return "返回"
        m = re.fullmatch(r"pass \((.+)\)", text)
        if m:
            return f"返回（{self.name(m.group(1))}）"
        body, price = text, None
        m = PRICE.search(text)
        if m:
            body, price = text[:m.start()], f"{m.group(1)}g"
        for verb, zh in VERBS:
            if body.startswith(verb + " "):
                return self._choice(verb, zh, body[len(verb) + 1:], price)
        return text

    def _choice(self, verb, zh, rest, price):
        leftmost = ""
        if rest.endswith(" (leftmost)"):
            rest, leftmost = rest[:-len(" (leftmost)")], "（最左）"
        if verb in ("merchant", "event", "pedestal", "levelup"):
            tail = f" {price}" if price and verb != "levelup" else ""
            return f"{zh}：{self.name(rest)}{tail}{leftmost}"
        parts = rest.split(" ")
        tier, enchant, name = None, None, rest
        if verb in ("buy", "take"):
            if len(parts) >= 2 and parts[-1] in TIERS:
                tier, name = parts[-1], " ".join(parts[:-1])
            elif len(parts) >= 3 and parts[-2] in TIERS:  # name <tier> <enchantment>
                tier, enchant, name = parts[-2], parts[-1], " ".join(parts[:-2])
        elif len(parts) >= 2 and parts[-1] in TIERS:
            tier, name = parts[-1], " ".join(parts[:-1])
        out = f"{zh} {self.name(name)}" + (f"·{TIER_ZH.get(tier, tier)}" if tier else "")
        if enchant:
            out += f" {enchant}"
        if price and not (verb == "take" and price == "0g"):
            out += f" {price}"
        return out + leftmost
