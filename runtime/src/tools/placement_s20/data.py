"""place-data samples (sandbox/RunSim/PlacementData.cs) as arrays for the placement model (S20 edition).

From bazaar_placement20_slots_20261031/model/data.py. Changes: the card vocabulary is the --db's own
(card_struct.build, never a checkpoint's: P0-3); unknown cards read as 0; "numbers" adds log health;
"piece_kind" groups interchangeable pieces, and the pointer teaching is canonical: of several free pieces of
one kind only the lowest-index one may be chosen (the model masks the others), so beams never hold two orders
that are the same layout.

A sample's candidates are its pieces (items that may fight); the label gives each piece the socket
it starts on, or -1 for the stash. The model answers one of 11 classes per piece: start socket 0-9,
or STASH. Pieces of one kind (same card, tier, enchantment) are interchangeable, so each of them is
taught the spread of their group's labels rather than one arbitrary member's.
"""
import json
import sqlite3

import numpy as np


TIERS = ["Bronze", "Silver", "Gold", "Diamond", "Legendary"]
STASH = 10
CLASSES = 11
MAX_PIECES, MAX_SKILLS, MAX_EFFECTS = 20, 16, 32
GAP, END = MAX_PIECES, MAX_PIECES + 1
STEPS = 11  # at most ten cell-consuming placements/skips, then stop
SCHEMA = "placement-s20-v1"
NUMBERS = 5
RUN_FEATURES = 19
NOTE_IDS = {"001092a2-3703-4f7d-b686-ce812f6622ea", "04eca54a-69bf-4874-8b6d-56d284bb58be",
            "38686c0c-ef93-4fb3-81ce-4f5f6d918f11", "681de13d-5388-4638-b2e7-20bc566fdda1",
            "9d043620-fcd5-40d7-94c0-208d31480562", "a9adbfdc-567e-4fe6-a9e3-7eded0bc1279",
            "c82b1942-e666-495e-8ed2-54ad13e15c97"}


def effect_families(s):
    ids={e["id"].lower() for e in s["effects"]}
    tags=[]
    if ids & NOTE_IDS:tags.append("music_notes")
    if "d5515ae3-b98d-4272-8add-82f441969ffe" in ids:tags.append("cooler_cells")
    if "c017c0dd-af3c-47e0-b510-3661d9dcd7f2" in ids:tags.append("stove_cells")
    return tags


def is_held(s):
    # "heldcard" (place-data --heldcard-share: lineups built around cards held out of training) is never trained on either.
    return s.get("split", "held" if s["i"] % 20 == 0 else "train") in ("held", "heldcard")


def is_heldcard(s):
    return s.get("split") == "heldcard"


def held_card_ids(path):
    """place-data --heldcards-out file (id<TAB>name<TAB>...): the cards a card-holdout test keeps out of training."""
    with open(path) as f:
        return {line.split("\t")[0].strip().lower() for line in f if line.strip()}


def piece_kind(p):
    return (p["id"], p["tier"], p["ench"], p["cells"], tuple(sorted((p.get("gains") or {}).items())))


def vocabulary(db):
    """Guid -> row of card_struct's arrays for GameData db (its card ids, sorted, from 1)."""
    import card_struct
    return card_struct.build(db)[3]


def read(paths, holdout_cards=None):
    """With holdout_cards (a --heldcards-out file), training lineups holding any of those cards are dropped, so the
    "heldcard" split tests cards the model never saw (old data without "held_cards" is checked by id too)."""
    samples = []
    for path in paths:
        with open(path) as f:
            samples += [json.loads(line) for line in f if line.strip()]
    if holdout_cards:
        held = held_card_ids(holdout_cards)
        keep = [s for s in samples if is_held(s) or not any(p["id"].lower() in held for p in s["pieces"])]
        import sys
        print(f"holdout cards {holdout_cards}: {len(held)} cards; dropped {len(samples) - len(keep)} of "
              f"{sum(not is_held(s) for s in samples)} training lineups that hold one", file=sys.stderr, flush=True)
        samples = keep
    return sorted(samples, key=lambda s: s["i"])


class Encoder:
    """Turns samples into fixed-size arrays. Heroes and enchantments get indices as first seen;
    save `names` with the model so a later run indexes them the same way. A frozen encoder (serving
    a trained model) reads a hero, enchantment or card it never saw as none (0)."""

    def __init__(self, vocab, names=None, frozen=False):
        self.vocab = vocab
        self.names = names or {"hero": [""], "ench": [""]}
        self.frozen = frozen
        self.unknown = 0  # cards missing from the vocabulary (read as none)

    def index(self, kind, name):
        table = self.names[kind]
        if name not in table:
            if self.frozen:
                return 0
            table.append(name)
        return table.index(name)

    def card(self, guid):
        row = self.vocab.get(str(guid).lower(), 0)
        if row == 0:
            self.unknown += 1
        return row

    def encode(self, s):
        n = len(s["pieces"])
        if not 0 <= n <= MAX_PIECES:
            raise ValueError(f"candidate count {n} exceeds supported {MAX_PIECES}; no truncation")
        if not 0 <= s["low"] <= s["high"] <= 9:
            raise ValueError("unlocked board range must lie within sockets 0..9")
        if len(s["effects"]) > MAX_EFFECTS:
            raise ValueError("too many socket effects; no truncation")
        a = {
            "piece_run": np.zeros((MAX_PIECES, RUN_FEATURES), np.float32),
            "skill_run": np.zeros((MAX_SKILLS, RUN_FEATURES), np.float32),
            "effect_run": np.zeros((MAX_EFFECTS, RUN_FEATURES), np.float32),
            "piece_card": np.zeros(MAX_PIECES, np.int64), "piece_tier": np.zeros(MAX_PIECES, np.int64),
            "piece_ench": np.zeros(MAX_PIECES, np.int64), "piece_cells": np.zeros(MAX_PIECES, np.int64),
            "skill_card": np.zeros(MAX_SKILLS, np.int64), "skill_tier": np.zeros(MAX_SKILLS, np.int64),
            "effect_card": np.zeros(MAX_EFFECTS, np.int64), "effect_tier": np.zeros(MAX_EFFECTS, np.int64),
            "effect_socket": np.zeros(MAX_EFFECTS, np.int64),
            "hero": np.int64(self.index("hero", s["hero"])),
            "numbers": np.array([s["day"] / 10, s["low"] / 9, s["high"] / 9, s["level"] / 10,
                                 np.log1p(max(0, s.get("health") or 0)) / 10], np.float32),
            "piece_kind": np.arange(MAX_PIECES, dtype=np.int64) + 1000,  # padding never alike
            "allowed": np.zeros((MAX_PIECES, CLASSES), bool),
            "target": np.zeros((MAX_PIECES, CLASSES), np.float32),
            "width": np.int64(s["high"] - s["low"] + 1),
            "low": np.int64(s["low"]),
            "socket_effect": np.zeros((10, MAX_EFFECTS), np.float32),
            "piece_valid": np.zeros(MAX_PIECES, bool),
            "skill_valid": np.zeros(MAX_SKILLS, bool),
            "effect_valid": np.zeros(MAX_EFFECTS, bool),
            "order": np.full(STEPS, END, np.int64),
            "step_target": np.zeros((STEPS, MAX_PIECES + 2), np.float32),
            "step_valid": np.zeros(STEPS, bool),
        }
        groups = {}
        for k, p in enumerate(s["pieces"]):
            a["piece_kind"][k] = groups.setdefault(piece_kind(p), len(groups))
        for k, p in enumerate(s["pieces"]):
            if p["cells"] not in (1, 2, 3):
                raise ValueError("item footprint must be 1, 2 or 3")
            a["piece_valid"][k] = True
            a["piece_run"][k] = p.get("run") or np.zeros(RUN_FEATURES)
            a["piece_card"][k] = self.card(p["id"])
            a["piece_tier"][k] = TIERS.index(p["tier"]) + 1 if p["tier"] in TIERS else 0
            a["piece_ench"][k] = self.index("ench", p["ench"] or "")
            a["piece_cells"][k] = p["cells"]
            for start in range(s["low"], s["high"] - p["cells"] + 2):
                a["allowed"][k, start] = True
            a["allowed"][k, STASH] = True
        for k, c in enumerate(s["skills"][:MAX_SKILLS]):
            a["skill_valid"][k] = True
            a["skill_run"][k] = c.get("run") or np.zeros(RUN_FEATURES)
            a["skill_card"][k] = self.card(c["id"])
            a["skill_tier"][k] = TIERS.index(c["tier"]) + 1 if c["tier"] in TIERS else 0
        for k, c in enumerate(s["effects"][:MAX_EFFECTS]):
            if not 0 <= c["socket"] <= 9:
                raise ValueError("socket effect outside board")
            a["effect_valid"][k] = True
            a["effect_run"][k] = c.get("run") or np.zeros(RUN_FEATURES)
            a["effect_card"][k] = self.card(c["id"])
            a["effect_tier"][k] = TIERS.index(c["tier"]) + 1 if c["tier"] in TIERS else 0
            a["effect_socket"][k] = c["socket"] + 1
            if 0 <= c["socket"] <= 9:
                a["socket_effect"][c["socket"], k] = 1
        if "label" in s:
            layouts = answers(s)
            for group in kinds(s).values():
                for starts in layouts:
                    classes = [label_class(starts[k]) for k in group]
                    for k in group:
                        for c in classes:
                            a["target"][k, c] += 1 / len(classes) / len(layouts)
            # The pointer model's teaching follows the label left to right, then stop. At each step the
            # next kind of every answer that agrees with the label so far is right, as its canonical piece
            # (the lowest-index free piece of that kind, the only one the model may choose), or the stop
            # where such an answer ends.
            kind = [piece_kind(p) for p in s["pieces"]]
            orders = [layout_actions(s, starts) for starts in layouts]
            sequences = [[action if action >= MAX_PIECES else kind[action] for action in actions] for actions in orders]
            free = set(range(n))
            for t in range(len(sequences[0])):
                for seq in sequences:
                    if seq[:t] != sequences[0][:t] or t >= len(seq):
                        continue
                    if isinstance(seq[t], int):
                        a["step_target"][t, seq[t]] = 1
                    else:
                        a["step_target"][t, min(j for j in free if kind[j] == seq[t])] = 1
                a["step_valid"][t] = True
                step = sequences[0][t]
                if isinstance(step, int):
                    a["order"][t] = step
                else:
                    a["order"][t] = min(j for j in free if kind[j] == step)
                    free.discard(int(a["order"][t]))
        return a

    def batch(self, samples, trim=False, encoded=None):
        """Stacked arrays. trim: cut skill and socket-effect padding to the batch's longest (pieces stay at
        MAX_PIECES, whose index the GAP/END actions follow); padding is masked, so answers do not change."""
        rows = encoded if encoded is not None else [self.encode(s) for s in samples]
        out = {key: np.stack([r[key] for r in rows]) for key in rows[0]}
        if trim:
            skills = max(1, int(out["skill_valid"].sum(1).max()))
            effects = max(1, int(out["effect_valid"].sum(1).max()))
            for key in ("skill_run", "skill_card", "skill_tier", "skill_valid"):
                out[key] = out[key][:, :skills]
            for key in ("effect_run", "effect_card", "effect_tier", "effect_socket", "effect_valid"):
                out[key] = out[key][:, :effects]
            out["socket_effect"] = out["socket_effect"][:, :, :effects]
        return out


def answers(s):
    """The label and the calculator's other layouts that scored as well (alts)."""
    return [s["label"]] + [alt["starts"] for alt in s.get("alts", [])]


def layout_actions(s, starts):
    """Exact absolute positions, including leading/interior gaps; -1 means stash."""
    if len(starts) != len(s["pieces"]):
        raise ValueError("label/candidate length mismatch")
    actions, at = [], s["low"]
    for position, k in sorted((p, k) for k, p in enumerate(starts) if p >= 0):
        if position != int(position) or position < at or position + s["pieces"][k]["cells"] - 1 > s["high"]:
            raise ValueError("overlapping/out-of-bounds label")
        actions.extend([GAP] * (position - at))
        actions.append(k)
        at = position + s["pieces"][k]["cells"]
    actions.append(END)
    if len(actions) > STEPS:
        raise ValueError("layout exceeds action horizon")
    return actions


def label_class(start):
    return STASH if start < 0 else start


def kinds(s):
    """Piece indices grouped by kind (card, tier, enchantment)."""
    groups = {}
    for k, p in enumerate(s["pieces"]):
        groups.setdefault(piece_kind(p), []).append(k)
    return groups


def decode(probs, s):
    """Starts for a sample's pieces from the model's class probabilities ([pieces, 11]).

    Two steps, because a piece's chance to fight is spread over ten start classes and a single
    stash class: first the pieces most likely to fight (one minus the stash class) while they fit,
    skipping those the model sends to the stash outright; then those in the order of their expected
    start, side by side, from the offset their start classes like best."""
    n = len(s["pieces"])
    low, high = s["low"], s["high"]
    cells = [p["cells"] for p in s["pieces"]]
    field = 1 - probs[:n, STASH]
    chosen, used = [], 0
    for k in np.argsort(-field):
        if field[k] >= 0.2 and used + cells[k] <= high - low + 1:
            chosen.append(int(k))
            used += cells[k]
    where = probs[:n, :STASH] / np.maximum(probs[:n, :STASH].sum(1, keepdims=True), 1e-9)
    order = sorted(chosen, key=lambda k: float(where[k] @ np.arange(STASH)))
    best = None
    for offset in range(high - low + 2 - used):
        at, score, starts = low + offset, 0.0, {}
        for k in order:
            starts[k] = at
            score += float(np.log(where[k, at] + 1e-9))
            at += cells[k]
        if best is None or score > best[0]:
            best = (score, starts)
    return [best[1].get(k, -1) for k in range(n)]


def layout_key(s, starts):
    """Same layout up to swapping pieces of one kind (as PlacementProblem.Key)."""
    return tuple(sorted((st, piece_kind(p)) for st, p in zip(starts, s["pieces"]) if st >= 0))


def agreement(s, starts, label=None):
    """(pieces placed as the label, pieces on/off the board as the label), counting kinds as alike."""
    label = label or s["label"]
    same = fielded = 0
    for group in kinds(s).values():
        want = sorted(label_class(label[k]) for k in group)
        got = sorted(label_class(starts[k]) for k in group)
        left = list(want)
        for c in got:
            if c in left:
                left.remove(c)
                same += 1
        fielded += len(group) - abs(sum(c != STASH for c in want) - sum(c != STASH for c in got))
    return same, fielded


def best_agreement(s, starts):
    """agreement() with whichever answer (label or alt) the layout is closest to, and whether it is one."""
    layouts = answers(s)
    placed, fielded = max(agreement(s, starts, layout) for layout in layouts)
    return placed, fielded, layout_key(s, starts) in {layout_key(s, layout) for layout in layouts}
