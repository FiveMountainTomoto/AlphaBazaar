"""What each card does, as tokens, for an encoder that never sees the card id (G2).

    python tools/rl/card_struct.py [--db GameData.db] --out card_struct.npz

For every index of env-server's vocabulary (sorted Guids, 1-based; see card_tags.py) one card-level
token and up to K ability tokens (abilities, then auras, in id order). A token is a bag of up to M
structure ids plus NUM numbers that depend on the tier:
  card token:    type, size, heroes, tags, hidden tags, the attributes it has, can be enchanted;
  ability token: ability or aura, and walking it: trigger, action, target, condition, duration
                 types, attribute types, target sections, tags, operators;
                 numbers: the attributes the action uses at the tier (explicit references to the
                 card's attributes, else the one its action type names: TActionPlayerBurnApply ->
                 BurnApplyAmount), sign·log1p(|v|)/7, plus a flag for "has a number".
Tier 0 (none) uses the card's starting tier. Monsters, encounters and the padding row get no tokens
(the policy keeps an id embedding for encounters).
Arrays: idx int32 [V, 1+K, M] (0 = none), num float32 [V, 6, 1+K, NUM], plus the structure names.
"""
import argparse
import collections
import json
import math
import os

import numpy as np

from card_tags import SKIP_KEYS, WALK_KEYS, latest_db, vocab_ids

TIERS = ["Bronze", "Silver", "Gold", "Diamond", "Legendary"]
K, M, NUM = 6, 24, 3
CARD_TYPES = {"TCardItem", "TCardSkill", "TCardSocketEffect", "TCardMusicNoteSocketEffect", "TCardPlayerEffect"}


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


def build(db, min_count=3, names=None):
    """Rows: env-server's vocabulary (19.2's ids, card_tags.vocab_ids); each card as GameData `db` has it (the
    rules', card_tags.latest_db, by default). names: a fixed list of structure ids (a pretrained encoder's;
    tokens outside it are dropped), else every token on at least min_count of db's cards."""
    import sqlite3
    connection = sqlite3.connect(f"file:{db}?mode=ro", uri=True)
    cards = {}
    for (data,) in connection.execute("SELECT Data FROM cards"):
        card = json.loads(data)
        if card.get("Id") and card.get("$type") in CARD_TYPES:
            cards[card["Id"].lower()] = card
    ids = vocab_ids()  # = env-server's vocabulary order
    tokens = {g: card_tokens(c) for g, c in cards.items()}
    counts = collections.Counter(s for ts in tokens.values() for strings, _ in ts for s in strings)
    names = list(names) if names is not None else sorted(s for s, n in counts.items() if n >= min_count)
    column = {s: i + 1 for i, s in enumerate(names)}  # 0 = none
    idx = np.zeros((len(ids) + 1, 1 + K, M), dtype=np.int32)
    num = np.zeros((len(ids) + 1, 6, 1 + K, NUM), dtype=np.float32)
    for row, guid in enumerate(ids, start=1):
        if guid not in tokens:
            continue
        card = cards[guid]
        attrs = tier_attributes(card)
        start = card.get("StartingTier") if card.get("StartingTier") in TIERS else "Bronze"
        for k, (strings, refs) in enumerate(tokens[guid]):
            cols = sorted((column[s] for s in strings if s in column), key=lambda c: -counts[names[c - 1]])[:M]
            idx[row, k, :len(cols)] = cols
            for t in range(6):
                at = attrs[TIERS[t - 1] if t else start]
                values = [at[r] for r in refs if r in at][:NUM - 1]
                for j, v in enumerate(values):
                    num[row, t, k, j] = scale(float(v))
                num[row, t, k, NUM - 1] = 1.0 if values else 0.0
    return idx, num, names


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--db")
    parser.add_argument("--min-count", type=int, default=3)
    parser.add_argument("--out", required=True)
    args = parser.parse_args()
    idx, num, names = build(args.db or latest_db(), args.min_count)
    np.savez(args.out, idx=idx, num=num, names=np.array(names))
    used = (idx[:, :, 0] > 0).sum(1)
    print(f"{idx.shape[0]} rows, {len(names)} structure ids, tokens per card {used[used > 0].mean():.2f}, "
          f"ability tokens with numbers {(num[:, 0, 1:, NUM - 1] > 0).sum()} -> {args.out}")


if __name__ == "__main__":
    main()
