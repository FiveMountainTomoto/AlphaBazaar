import os
"""What each card does, as tokens, for an encoder that never sees the card id (S20 edition).

    python card_struct.py --db <path/to/gamedata_or_sandbox> [--check]

Derived from bazaar_placement20_slots_20261031/model/card_struct.py (the RL agent's G2 features), with
the P0-3 fix: the card table is ALWAYS built from the GameData the caller is running on (--db), and only the
structure vocabulary (`struct_names`, the AST atoms) is saved with a checkpoint. A model loaded on a newer
patch rebuilds its card table from that patch with the saved atoms: new cards get real structure vectors,
atoms the checkpoint never saw map to 0 ([UNK]/none) and are dropped.

Rows: every card of the DB (items, skills, socket effects, ...), sorted by lowercase Guid, from 1 (0 = none).
For each row one card-level token and up to K ability tokens; a token is a bag of up to M structure ids plus
NUM numbers that depend on the tier (sign*log1p(|v|)/7 of the attributes its action uses, plus a has-number
flag). Arrays: idx int32 [V, 1+K, M], num float32 [V, 6, 1+K, NUM].
"""
import argparse
import collections
import json
import math
import sqlite3

import numpy as np

TIERS = ["Bronze", "Silver", "Gold", "Diamond", "Legendary"]
K, M, NUM = 6, 24, 3
CARD_TYPES = {"TCardItem", "TCardSkill", "TCardSocketEffect", "TCardMusicNoteSocketEffect", "TCardPlayerEffect"}
WALK_KEYS = {"$type", "AttributeType", "TargetSection", "Operator", "Operation", "ActiveIn", "Tags",
             "TargetMode", "Enchantment", "CombatantType", "WorksIn"}
SKIP_KEYS = {"Localization", "VFXConfig", "Id", "Ids", "InternalName", "InternalDescription", "TranslationKey",
             "ArtKey", "AudioKey", "Version", "MigrationData", "Presentation", "TooltipIds"}
DEFAULT_DB = os.environ.get("BAZAAR_GAMEDATA", "")


def walk(node, parent, out, refs):
    if isinstance(node, dict):
        if node.get("$type") == "TReferenceValueCardAttribute" and node.get("AttributeType"):
            refs.append(node["AttributeType"])
        for key, value in node.items():
            if key in SKIP_KEYS:
                continue
            if key in WALK_KEYS:
                for v in value if isinstance(value, list) else [value]:
                    if isinstance(v, (str, int)) and not isinstance(v, bool):
                        out.add(f"{parent}.{key}={v}")
            walk(value, "id" if key.isdigit() else key, out, refs)
    elif isinstance(node, list):
        for value in node:
            walk(value, parent, out, refs)


def tier_attributes(card):
    """Attributes at each tier: GameData lists what changes, so carry the last value up."""
    tiers = card.get("Tiers") or {}
    out, current = {}, {}
    for t in TIERS:
        current = dict(current, **((tiers.get(t) or {}).get("Attributes") or {}))
        out[t] = dict(current)
    return out


def scale(v):
    return math.copysign(math.log1p(abs(v)), v) / 7


def card_tokens(card):
    """[(structure strings, attribute names its numbers come from)], card token first."""
    attrs = set()
    for t in (card.get("Tiers") or {}).values():
        attrs |= set((t or {}).get("Attributes") or {})
    head = {"kind=card", f"type={card.get('$type')}", f"size={card.get('Size')}"}
    head |= {f"hero={h}" for h in card.get("Heroes") or []}
    head |= {f"tag={t}" for t in card.get("Tags") or []}
    head |= {f"hidden={t}" for t in card.get("HiddenTags") or []}
    head |= {f"attr={a}" for a in attrs}
    if card.get("Enchantments"):
        head.add("enchantable")
    tokens = [(head, [])]
    for kind in ("Abilities", "Auras"):
        for _, ability in sorted((card.get(kind) or {}).items(), key=lambda p: (len(p[0]), p[0])):
            out, refs = {f"kind={kind}"}, []
            walk(ability, kind, out, refs)
            action = ((ability.get("Action") or {}).get("$type") or "")
            for prefix in ("TActionPlayer", "TActionCard", "TAction"):
                if action.startswith(prefix):
                    implied = action[len(prefix):] + "Amount"
                    if implied in attrs and implied not in refs:
                        refs.insert(0, implied)
                    break
            tokens.append((out, refs))
    return tokens[:1 + K]


def load_cards(db):
    connection = sqlite3.connect(f"file:{db}?mode=ro", uri=True)
    cards = {}
    for (data,) in connection.execute("SELECT Data FROM cards"):
        card = json.loads(data)
        if card.get("Id") and card.get("$type") in CARD_TYPES:
            cards[card["Id"].lower()] = card
    connection.close()
    return cards


def build(db, min_count=3, names=None):
    """(idx, num, names, vocab) for GameData `db`. vocab: lowercase Guid -> row (1-based, sorted ids of db).
    names: a checkpoint's structure vocabulary (atoms outside it map to 0), else every atom on at least
    min_count of db's cards."""
    cards = load_cards(db)
    ids = sorted(cards)
    tokens = {g: card_tokens(c) for g, c in cards.items()}
    counts = collections.Counter(s for ts in tokens.values() for strings, _ in ts for s in strings)
    names = list(names) if names is not None else sorted(s for s, n in counts.items() if n >= min_count)
    column = {s: i + 1 for i, s in enumerate(names)}  # 0 = none / [UNK]
    rank = {s: counts[s] for s in counts}
    idx = np.zeros((len(ids) + 1, 1 + K, M), dtype=np.int32)
    num = np.zeros((len(ids) + 1, 6, 1 + K, NUM), dtype=np.float32)
    for row, guid in enumerate(ids, start=1):
        card = cards[guid]
        attrs = tier_attributes(card)
        start = card.get("StartingTier") if card.get("StartingTier") in TIERS else "Bronze"
        for k, (strings, refs) in enumerate(tokens[guid]):
            cols = sorted((column[s] for s in strings if s in column), key=lambda c: (-rank.get(names[c - 1], 0), c))[:M]
            idx[row, k, :len(cols)] = cols
            for t in range(6):
                at = attrs[TIERS[t - 1] if t else start]
                values = [at[r] for r in refs if r in at][:NUM - 1]
                for j, v in enumerate(values):
                    num[row, t, k, j] = scale(float(v))
                num[row, t, k, NUM - 1] = 1.0 if values else 0.0
    vocab = {guid: row for row, guid in enumerate(ids, start=1)}
    return idx, num, names, vocab


def coverage(db, names=None):
    """{type: (cards, cards with no row or an empty card token)} for the DB's items, skills and socket effects."""
    idx, _, _, vocab = build(db, names=names)
    out = {}
    for guid, card in load_cards(db).items():
        kind = card.get("$type")
        row = vocab.get(guid, 0)
        total, missing = out.get(kind, (0, 0))
        out[kind] = (total + 1, missing + int(row == 0 or idx[row, 0, 0] == 0))
    return out


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--db", default=DEFAULT_DB)
    parser.add_argument("--min-count", type=int, default=3)
    parser.add_argument("--out")
    args = parser.parse_args()
    idx, num, names, vocab = build(args.db, args.min_count)
    used = (idx[:, :, 0] > 0).sum(1)
    print(f"{idx.shape[0]} rows, {len(names)} structure ids, tokens per card {used[used > 0].mean():.2f}")
    for kind, (total, missing) in sorted(coverage(args.db).items()):
        print(f"  {kind}: {total} cards, {missing} missing")
    if args.out:
        np.savez(args.out, idx=idx, num=num, names=np.array(names))


if __name__ == "__main__":
    main()
