"""A card's structure as a multi-hot vector, for every index of env-server's vocabulary.

    python tools/rl/card_tags.py [--db GameData.db] --out card_tags.npy

env-server numbers cards (and monsters) by sorted Guid, 1-based, 0 for none (EnvServer.Vocabulary);
.NET orders Guids like their lowercase string form, so sorting the strings gives the same indices.
The ids are 19.2's GameData's (vocab_db), whatever GameData the rules run on (latest_db, the 10-23 patch).
Tokens come from GameData: the card's type, size, heroes, tags and hidden tags, the attributes it
has, and walking its abilities, auras and selection rules: every $type, AttributeType, target
section, operator and tag list on the way (e.g. what a skill buffs, what triggers an item, what a
merchant sells). Tokens seen on fewer than --min-count cards are dropped. Rows are scaled to unit
length; row 0 (padding) and monsters are all zeros except a "monster" token.

The policy adds a learned projection of this row to the card's embedding (B3), so rare cards and
skills, whose numbers are mostly zero, still share what they do with common ones.
"""
import argparse
import collections
import json
import os
import sqlite3

import numpy as np

RESEARCH = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))
WALK_KEYS = {"$type", "AttributeType", "TargetSection", "Operator", "Operation", "ActiveIn", "Tags",
             "TargetMode", "Enchantment", "CombatantType", "WorksIn"}
SKIP_KEYS = {"Localization", "VFXConfig", "Id", "Ids", "InternalName", "InternalDescription", "TranslationKey",
             "ArtKey", "AudioKey", "Version", "MigrationData", "Presentation", "TooltipIds"}


# The GameData the simulator's rules run on and the one env-server's vocabulary is numbered from, pinned by folder
# as sandbox Program.cs pins them (RulesData, VocabData): the live patch of 2026-10-23 and 19.2 (2026-10-13).
# 10-23 adds a monster id, which would renumber every id sorted after it, so the rows stay 19.2's.
RULES_DATA, VOCAB_DATA = "gamedata_2026-10-23", "live_2026-10-13"


def latest_db():
    """The GameData the rules run on (the name is from when it was the newest .cache/live_* snapshot)."""
    return os.path.join(RESEARCH, ".cache", RULES_DATA, "GameData.db")


def vocab_db():
    """The GameData env-server's vocabulary is numbered from (19.2), whatever GameData the rules run on."""
    return os.path.join(RESEARCH, ".cache", VOCAB_DATA, "GameData.db")


def vocab_ids():
    """env-server's vocabulary (EnvServer.Vocabulary): every card and monster id of vocab_db(), lowercase,
    sorted; an id's index is its position + 1."""
    connection = sqlite3.connect(f"file:{vocab_db()}?mode=ro", uri=True)
    ids = set()
    for table in ("cards", "monsters"):
        for (data,) in connection.execute(f"SELECT Data FROM {table}"):
            guid = json.loads(data).get("Id")
            if guid:
                ids.add(guid.lower())
    return sorted(ids)


def walk(node, parent, out):
    if isinstance(node, dict):
        for key, value in node.items():
            if key in SKIP_KEYS:
                continue
            if key in WALK_KEYS:
                values = value if isinstance(value, list) else [value]
                for v in values:
                    if isinstance(v, (str, int)) and not isinstance(v, bool):
                        out.add(f"{parent}.{key}={v}")
            walk(value, "id" if key.isdigit() else key, out)  # ability/aura ids are just numbers
    elif isinstance(node, list):
        for value in node:
            walk(value, parent, out)


def card_tokens(card):
    out = {f"type={card.get('$type')}", f"size={card.get('Size')}"}
    out |= {f"hero={h}" for h in card.get("Heroes") or []}
    out |= {f"tag={t}" for t in card.get("Tags") or []}
    out |= {f"hidden={t}" for t in card.get("HiddenTags") or []}
    tiers = card.get("Tiers") or {}
    start = tiers.get(card.get("StartingTier")) or (next(iter(tiers.values())) if tiers else {})
    out |= {f"attr={a}" for a in (start.get("Attributes") or {})}
    for key in ("Abilities", "Auras", "SelectionContext", "Enchantments", "Rules"):
        if key in card:
            walk(card[key], key, out)
    return out


def build(db, min_count=3):
    connection = sqlite3.connect(f"file:{db}?mode=ro", uri=True)
    tokens = {}
    for (data,) in connection.execute("SELECT Data FROM cards"):
        card = json.loads(data)
        if card.get("Id"):
            tokens[card["Id"].lower()] = card_tokens(card)
    for (data,) in connection.execute("SELECT Data FROM monsters"):
        card = json.loads(data)
        if card.get("Id") and card["Id"].lower() not in tokens:
            tokens[card["Id"].lower()] = {"monster"}
    counts = collections.Counter(t for ts in tokens.values() for t in ts)
    names = sorted(t for t, n in counts.items() if n >= min_count)
    column = {t: i for i, t in enumerate(names)}
    ids = vocab_ids()  # rows: env-server's vocabulary (19.2's ids), whatever GameData `db` is
    table = np.zeros((len(ids) + 1, len(names)), dtype=np.float32)
    for row, guid in enumerate(ids, start=1):
        cols = [column[t] for t in tokens.get(guid, ()) if t in column]
        if cols:
            table[row, cols] = 1 / np.sqrt(len(cols))
    return table, names, ids


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--db")
    parser.add_argument("--min-count", type=int, default=3)
    parser.add_argument("--out", required=True)
    args = parser.parse_args()
    table, names, ids = build(args.db or latest_db(), args.min_count)
    np.save(args.out, table)
    with open(os.path.splitext(args.out)[0] + "_names.json", "w") as f:
        json.dump(names, f)
    print(f"{table.shape[0]} vocabulary rows x {table.shape[1]} tokens -> {args.out}")


if __name__ == "__main__":
    main()
