"""(S20 edition: trains on improve.py's real-PvP scored_<round>.jsonl; with versus scores, which are win rates in
steps of 1/fights, pairs count when they differ by at least --margin-abs, default 0.03 = any whole fight in 16.
The card table is rebuilt from --db (P0-3); the critic starts from the policy's lineup reader.)

A value head for layouts: reads the lineup and one layout of it, and scores it, so the pointer
model's candidates can be told apart without the simulator.

    python tools/placement_model/critic.py --data all.jsonl --scored 'runs/improve/scored_*.jsonl' \
        --policy runs/improve/model_5.pt --db GameData.db --out runs/critic [--loss pair]

Teaching: every layout improve.py had the simulator score (scored_<round>.jsonl, training lineups
only). Its use is to pick among one lineup's candidates, so by default it learns rankings inside a
lineup (--loss pair): for pairs of layouts of the same lineup whose scores differ by at least
--margin of the lineup's best (closer ones are within the two seeds' noise), the better one should
score higher (logistic loss on the difference). --loss mse instead regresses each layout's score over
its lineup's best, the first version: 0.943 of the calculator's output score on the held-out picks.
Every tenth lineup (i ending in 1) is kept out to watch the ranking learn: pairs in the right order,
and the picked layout's score over its lineup's best. Measured on the held-out lineups (i a multiple
of 20): the policy's beam candidates, the critic's pick among them written to pred.jsonl for
`place-score` (whose "model" line is then the critic's pick).

2026-12-07 training upgrades (critic_training_audit_20261207.md): each lineup encoded once per batch and cached
(repeat_batch, bit-identical to encoder.batch of the repeats), the card encoder run once per distinct card
(--distinct-cards), bf16 autocast on CUDA (--amp, fp32 value head), warmup + cosine (--schedule, --warmup-epochs,
--min-lr), --grad-clip, --wd, --dropout, --seed, pair weights (--pair-weight clip|none|diff, --pair-scale), --resume
from a critic.pt, fixed validation metrics (pairs>=0.05, regret), critic.pt = best epoch (--select), critic_last.pt =
last epoch, log.jsonl, --skip-held-pred.
"""
import argparse
import glob
import json
import math
import os
import time

import numpy as np
import torch
import torch.nn as nn
import torch.nn.functional as F

import card_struct
from data import MAX_PIECES, STASH, SCHEMA, Encoder, read, is_held
from model import CardEncoder, Placer, load, STALE, text_fields, text_table
from improve import candidates
from train import tensors


LAYOUT_FEATURES = (None, "layout_v2")


class DistinctCardEncoder(CardEncoder):
    """CardEncoder over each distinct (card, tier) of the batch once, gathered back (each card is its own sequence in
    CardEncoder.mix, so the numbers are the same; same parameters and state_dict keys). A critic batch repeats every
    lineup's cards once per layout (~20x): on the RTX PRO 6000 this took a training step from 87 to 25 ms (2026-12-07)."""

    def forward(self, card, tier):
        distinct, back = torch.unique((card * 8 + tier).reshape(-1), return_inverse=True)
        return super().forward(distinct // 8, distinct % 8)[back].reshape(*card.shape, -1)


class Critic(Placer):
    """Placer's reading of the lineup, with each item's place (start socket, or the stash) added to
    its token; the global token answers the layout's score relative to the lineup's best.

    layout_features="layout_v2" (2026-12-06, bad-case audit) adds the layout's geometry explicitly, all zero-initialised
    so a warm start from the policy begins exactly at the v1 reading:
      * end_where: each fielded item's last socket (start + cells - 1; the stash for stashed / padding items);
      * cover_in: the sum of the socket-effect tokens under each fielded item's cells (as PointerPlacer's cover);
      * eff_occ: on each socket-effect token, whether an item covers its socket or it is left empty;
      * board_occ_in: on the global token, the 10 occupied cells, the share of empty unlocked cells, and whether
        anything is stashed.
    None (every checkpoint without "critic_features") is the v1 critic, unchanged."""

    def __init__(self, idx, num, structures, layout_features=None, **kwargs):
        super().__init__(idx, num, structures, **kwargs)
        if layout_features not in LAYOUT_FEATURES:
            raise ValueError(f"layout_features {layout_features!r}: one of {LAYOUT_FEATURES}")
        d = self.role.weight.shape[1]
        self.where = nn.Embedding(STASH + 1, d)
        self.value = nn.Sequential(nn.Linear(d, d), nn.GELU(), nn.Linear(d, 1))
        self.layout_features = layout_features
        self.distinct_cards(False)
        if layout_features == "layout_v2":
            self.end_where = nn.Embedding(STASH + 1, d)
            self.cover_in = nn.Linear(d, d)
            self.eff_occ = nn.Embedding(2, d)
            self.board_occ_in = nn.Linear(12, d)
            with torch.no_grad():
                for module in (self.end_where, self.cover_in, self.eff_occ, self.board_occ_in):
                    for param in module.parameters():
                        param.zero_()

    def distinct_cards(self, on=True):
        """Card encoder over distinct (card, tier) only (critic.py --distinct-cards, training); off (load_critic, serving):
        the per-slot reading of before."""
        self.cards.__class__ = DistinctCardEncoder if on else CardEncoder
        return self

    def layout(self, b):
        """(items_extra [B, P, d], effects_extra [B, E, d], top_extra [B, d]) of layout_v2. Scatter-free (one_hot,
        gather, bmm) and free of host syncs."""
        where, cells = b["piece_where"], b["piece_cells"]
        on_board = b["piece_valid"] & (where < STASH)
        raw = self._encode_effects(b)
        dtype, d = raw.dtype, raw.shape[-1]
        effect_valid = b["effect_valid"].unsqueeze(-1).to(dtype)
        on = torch.bmm(b["socket_effect"].to(dtype), raw * effect_valid)  # [B, 10, d]: the effects on each cell
        on = torch.cat([on, on.new_zeros(on.shape[0], 4, d)], 1)  # [B, 14, d]: stash (10) and overhangs read 0
        covered = torch.zeros_like(raw[:, :1]).expand(-1, where.shape[1], -1)
        occupied = torch.zeros_like(where[:, :1]).expand(-1, 10)
        for offset in range(3):
            under = on_board & (offset < cells)  # [B, P]: this item has a cell at start + offset
            slot = (where + offset).clamp(max=13)
            covered = covered + on.gather(1, slot.unsqueeze(-1).expand(-1, -1, d)) * under.unsqueeze(-1).to(dtype)
            occupied = occupied + (F.one_hot(slot, 14)[..., :10] * under.unsqueeze(-1).long()).sum(1)
        cell_occ = occupied > 0  # [B, 10]
        end = torch.where(on_board, (where + cells - 1).clamp(0, STASH - 1), torch.full_like(where, STASH))
        items = self.where(where) + self.end_where(end) + self.cover_in(covered) * on_board.unsqueeze(-1).to(dtype)
        socket = (b["effect_socket"] - 1).clamp(0, 9)
        is_cov = cell_occ.gather(1, socket) & b["effect_valid"]
        effects = self.eff_occ(is_cov.long()) * effect_valid
        sockets = torch.arange(10, device=where.device)
        low = b["low"].unsqueeze(1)
        unlocked = (sockets >= low) & (sockets < low + b["width"].unsqueeze(1))
        empty = (unlocked & ~cell_occ).to(dtype).sum(1, keepdim=True) / 10.0
        stashed = (b["piece_valid"] & (where == STASH)).any(1, keepdim=True).to(dtype)
        top = self.board_occ_in(torch.cat([cell_occ.to(dtype), empty, stashed], 1))
        return items, effects, top

    def forward(self, b):
        if self.layout_features is None:
            mixed, _, _ = self.encode(b, self.where(b["piece_where"]))
        else:
            items, effects, top = self.layout(b)
            mixed, _, _ = self.encode(b, items, effects_extra=effects, top_extra=top)
        top = mixed[:, 0]
        with torch.autocast(top.device.type, enabled=False):  # fp32 value head under --amp bf16 (a no-op otherwise)
            return self.value(top.float()).squeeze(-1)


def with_layout(batch, layouts):
    where = np.full((len(layouts), MAX_PIECES), STASH, np.int64)
    for n, starts in enumerate(layouts):
        for k, st in enumerate(starts):
            where[n, k] = STASH if st < 0 else st
    return dict(batch, piece_where=where)


def repeat_batch(encoder, lineups, counts, trim=False, encoded=None):
    """encoder.batch([lineups[0]] * counts[0] + [lineups[1]] * counts[1] + ..., trim), bit for bit, with every lineup
    encoded once (or taken from encoded: its encoder.encode rows) and its rows np.repeat-ed (2026-12-07: critic.py
    used to encode each lineup once per scored layout, ~20x per lineup per batch)."""
    rows = encoded if encoded is not None else [encoder.encode(s) for s in lineups]
    counts = np.asarray(counts, dtype=np.int64)
    if len(rows) != len(counts) or (counts < 0).any() or not counts.any():
        raise ValueError("one non-negative count per lineup, at least one row")
    keep = np.flatnonzero(counts)
    out = {key: np.stack([rows[k][key] for k in keep]) for key in rows[keep[0]]}
    if trim:  # Encoder.batch's trim on the distinct rows: the same maxima as over the repeated rows
        skills = max(1, int(out["skill_valid"].sum(1).max()))
        effects = max(1, int(out["effect_valid"].sum(1).max()))
        for key in ("skill_run", "skill_card", "skill_tier", "skill_valid"):
            out[key] = out[key][:, :skills]
        for key in ("effect_run", "effect_card", "effect_tier", "effect_socket", "effect_valid"):
            out[key] = out[key][:, :effects]
        out["socket_effect"] = out["socket_effect"][:, :, :effects]
    return {key: np.repeat(value, counts[keep], axis=0) for key, value in out.items()}


_TRIU = {}


def ordered_pairs(scores, gap):
    """(better, worse, |diff|) arrays of the pairs of scores at least gap apart, in np.triu_indices order (the old
    ordered()'s list, vectorised)."""
    n = len(scores)
    if n not in _TRIU:
        _TRIU[n] = np.triu_indices(n, 1)
    i, j = _TRIU[n]
    diff = scores[i] - scores[j]
    keep = np.abs(diff) >= gap
    i, j, diff = i[keep], j[keep], diff[keep]
    up = diff > 0
    return np.where(up, i, j), np.where(up, j, i), np.abs(diff)


def pair_weights(gaps, how, scale):
    """Per-pair loss weights (None: every pair 1, the old loss). clip: min(1, |diff| / scale), a soft margin for pairs
    inside the fights' noise; diff: |diff| (the loss is the weighted mean, so only relative sizes matter)."""
    if how == "none":
        return None
    if how == "clip":
        return np.minimum(1.0, gaps / scale)
    if how == "diff":
        return gaps.astype(np.float64)
    raise ValueError(how)


def lr_at(step, total, warm, base, low, schedule):
    """Learning rate of optimizer step `step` (0-based): linear warmup over `warm` steps, then constant or cosine to low."""
    if step < warm:
        return base * (step + 1) / warm
    if schedule == "constant":
        return base
    t = min(1.0, (step - warm) / max(1, total - warm))
    return low + 0.5 * (base - low) * (1.0 + math.cos(math.pi * t))


FIXED_GAP = 0.05  # "pairs>=0.05": comparable across --margin-abs / --pair-weight (8-fight pairs this far apart rarely flip)
SELECT = {"pick": ("pick / best", "pairs>=0.05"), "pairs05": ("pairs>=0.05", "pick / best")}
V2_KEYS = ("end_where.", "cover_in.", "eff_occ.", "board_occ_in.")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--data", required=True, help="glob of place-data JSONL files")
    parser.add_argument("--holdout-cards", default=None, help="place-data --heldcards-out file: drop training lineups holding those cards")
    parser.add_argument("--scored", required=True, help="glob of improve.py's scored_<round>.jsonl")
    parser.add_argument("--policy", required=True, help="pointer model whose candidates the critic picks among")
    parser.add_argument("--db", default=card_struct.DEFAULT_DB)
    parser.add_argument("--out", required=True)
    parser.add_argument("--epochs", type=int, default=10)
    parser.add_argument("--lineups", type=int, default=32, help="lineups per batch (all their scored layouts)")
    parser.add_argument("--lr", type=float, default=3e-4, help="peak learning rate (after warmup)")
    parser.add_argument("--min-lr", type=float, default=1e-5, help="--schedule cosine's final learning rate")
    parser.add_argument("--schedule", choices=("cosine", "constant"), default="cosine")
    parser.add_argument("--warmup-epochs", type=float, default=None,
                        help="linear warmup (default: 1.0 fresh cosine, 0.5 with --resume, 0 for --schedule constant)")
    parser.add_argument("--wd", type=float, default=0.01, help="AdamW weight decay")
    parser.add_argument("--grad-clip", type=float, default=1.0, help="gradient norm clip (0: off)")
    parser.add_argument("--dropout", type=float, default=None, help="encoder dropout (default: the policy's)")
    parser.add_argument("--seed", type=int, default=1)
    parser.add_argument("--amp", choices=("auto", "bf16", "none"), default="auto",
                        help="bf16 autocast for training and watching (auto: bf16 on CUDA, none on CPU); the value head stays fp32")
    parser.add_argument("--resume", default=None,
                        help="critic.pt to continue from (v1 or layout_v2; fresh optimizer and schedule); never the --out's own critic.pt")
    parser.add_argument("--select", choices=tuple(SELECT), default="pick",
                        help="critic.pt keeps the best epoch by pick / best (tie: pairs>=0.05) or by pairs>=0.05 (tie: pick / best)")
    parser.add_argument("--skip-held-pred", action="store_true", help="do not write pred.jsonl (fast ablations)")
    parser.add_argument("--distinct-cards", choices=("on", "off"), default="on",
                        help="run the card encoder once per distinct (card, tier) of a batch (same numbers, ~3.5x faster steps)")
    parser.add_argument("--encode-cache", choices=("on", "off"), default="on",
                        help="keep every training lineup's encoder rows in RAM after their first encoding")
    parser.add_argument("--loss", choices=("pair", "mse"), default="pair")
    parser.add_argument("--margin", type=float, default=0.01, help="pairs closer than this share of the best are ties")
    parser.add_argument("--pairs", type=int, default=64, help="pairs per lineup per batch at most")
    parser.add_argument("--margin-abs", type=float, default=None,
                        help="absolute score gap for a pair (default 0.03 for versus scores, 0.01 for strength, else --margin share of the best)")
    parser.add_argument("--pair-weight", choices=("clip", "none", "diff"), default="clip",
                        help="pair loss weight: clip = min(1, |diff| / --pair-scale) (default), none = every pair 1 (the old loss), diff = |diff|")
    parser.add_argument("--pair-scale", type=float, default=0.05, help="--pair-weight clip's full-weight gap")
    parser.add_argument("--text-emb", default=None,
                        help="build_text_emb.py table (GUID-keyed): text-arm checkpoints need it; AST-only ones ignore it")
    parser.add_argument("--layout-features", choices=("layout_v2", "none"), default="layout_v2",
                        help="layout_v2 (default): explicit item ends, socket-effect coverage and board occupancy; none: the v1 critic")
    parser.add_argument("--device", choices=("auto", "cpu", "cuda"), default="auto")
    args = parser.parse_args()
    layout_features = None if args.layout_features == "none" else args.layout_features
    os.makedirs(args.out, exist_ok=True)
    device = ("cuda" if torch.cuda.is_available() else "cpu") if args.device == "auto" else args.device
    best_path, last_path = os.path.join(args.out, "critic.pt"), os.path.join(args.out, "critic_last.pt")
    if args.resume and os.path.abspath(args.resume) == os.path.abspath(best_path):
        raise SystemExit(f"--resume {args.resume} is this --out's critic.pt, which the new best epoch overwrites: use a new --out")
    if args.warmup_epochs is None:
        args.warmup_epochs = 0.0 if args.schedule == "constant" else (0.5 if args.resume else 1.0)
    amp = args.amp if args.amp != "auto" else ("bf16" if device == "cuda" else "none")
    torch.manual_seed(args.seed)

    samples = {s["i"]: s for s in read(sorted(glob.glob(args.data)), args.holdout_cards) if s["score"] < 1e6}
    versus = strength = False
    rows = {}
    for path in sorted(glob.glob(args.scored)):
        with open(path) as f:
            for line in f:
                row = json.loads(line)
                versus |= row.get("objective") in ("versus", "strength")
                strength |= row.get("objective") == "strength"
                seen = rows.setdefault(row["i"], {})
                for layout, score in zip(row["layouts"], row["scores"]):
                    seen[tuple(layout)] = score
    groups = []  # (i, layouts, scores) of every lineup with at least two different scores
    for i, seen in rows.items():
        scores = np.array(list(seen.values()), dtype=np.float64)
        if i in samples and scores.max() > 0 and scores.max() > scores.min():
            groups.append((i, [list(layout) for layout in seen], scores))
    del rows
    if args.margin_abs is None and versus:
        # strength scores are continuous in [0, 1] (no 1/fights steps): a smaller gap still separates real differences.
        args.margin_abs = 0.01 if strength else 0.03
    check = [g for g in groups if g[0] % 10 == 1]
    teach = [g for g in groups if g[0] % 10 != 1]
    print(f"{sum(len(g[1]) for g in groups)} scored layouts of {len(groups)} lineups "
          f"({len(teach)} to learn from, {len(check)} to check on), loss {args.loss}", flush=True)

    saved = torch.load(args.policy, map_location="cpu", weights_only=False)
    policy, encoder = load(args.policy, args.db, device, text_emb=args.text_emb)
    idx, num = policy.cards.card_idx.cpu().numpy(), policy.cards.card_num.cpu().numpy()
    names = saved["struct_names"]
    a = saved["args"]
    dropout = a.get("dropout", 0.1) if args.dropout is None else args.dropout
    sizes = dict(heroes=len(encoder.names["hero"]) + 8, enchantments=len(encoder.names["ench"]) + 8, d=a["d"],
                 layers=a["layers"], dropout=dropout)
    if policy.cards.text_dim:  # the policy's text table and bottleneck size (its text_proj weights are copied below)
        sizes.update(text_emb=policy.cards.card_text.cpu(), text_bottleneck=policy.cards.text_bottleneck)
    critic = Critic(idx, num, len(names), layout_features=layout_features, **sizes).to(device)
    critic.text_meta = policy.text_meta
    critic.load_state_dict(policy.state_dict(), strict=False)  # start from the policy's reading of the lineup
    critic.distinct_cards(args.distinct_cards == "on")
    if args.resume:
        prev = torch.load(args.resume, map_location="cpu", weights_only=False)
        if prev.get("names") != encoder.names or prev.get("struct_names") != names:
            raise SystemExit(f"--resume {args.resume}: its vocabularies differ from --policy {args.policy}'s")
        if prev.get("critic_features") == "layout_v2" and layout_features is None:
            raise SystemExit("--resume is a layout_v2 critic: --layout-features none would drop its layout weights")
        missing, unexpected = critic.load_state_dict({k: v for k, v in prev["state"].items() if k not in STALE}, strict=False)
        # a v1 critic resumed as layout_v2: only the zero-initialised layout_v2 weights are new (it starts exactly at v1)
        new_ok = layout_features == "layout_v2" and prev.get("critic_features") is None
        if unexpected or [k for k in missing if not (new_ok and k.startswith(V2_KEYS))]:
            raise SystemExit(f"--resume {args.resume} does not fit: missing {missing}, unexpected {unexpected}")
        print(f"resumed from {args.resume} (features {prev.get('critic_features')}, epoch {prev.get('epoch')})", flush=True)
        del prev
    optimizer = torch.optim.AdamW(critic.parameters(), lr=args.lr, weight_decay=args.wd)
    rng = np.random.default_rng(args.seed)
    cache = {} if args.encode_cache == "on" else None

    def encoded(i):
        if cache is None:
            return encoder.encode(samples[i])
        row = cache.get(i)
        if row is None:
            row = cache[i] = encoder.encode(samples[i])
        return row

    def autocast():
        return torch.autocast(device_type="cuda" if device.startswith("cuda") else "cpu", dtype=torch.bfloat16,
                              enabled=amp == "bf16")

    def values(chunk):
        """The critic's score of every layout of every lineup in chunk, flat [sum of layouts] (lineup by lineup)."""
        batch = repeat_batch(encoder, None, [len(layouts) for _, layouts, _ in chunk], trim=True,
                             encoded=[encoded(i) for i, _, _ in chunk])
        b = tensors(with_layout(batch, [lay for _, layouts, _ in chunk for lay in layouts]), device)
        with autocast():
            return critic(b)

    def gap_of(scores):
        return args.margin_abs if args.margin_abs is not None else args.margin * scores.max()

    def loss_of(chunk):
        """The batch loss (one host-to-device copy of the targets / pair indices per batch), or None if the chunk
        holds no pair."""
        v = values(chunk).float()
        if args.loss == "mse":
            target = np.concatenate([scores / scores.max() for _, _, scores in chunk])
            return ((v - torch.as_tensor(target, dtype=v.dtype).to(v.device)) ** 2).mean()
        better, worse, gaps, offset = [], [], [], 0
        for _, layouts, scores in chunk:
            x, y, g = ordered_pairs(scores, gap_of(scores))
            if len(x) > args.pairs:
                pick = rng.choice(len(x), args.pairs, replace=False)
                x, y, g = x[pick], y[pick], g[pick]
            better.append(x + offset)
            worse.append(y + offset)
            gaps.append(g)
            offset += len(layouts)
        if not sum(len(x) for x in better):
            return None
        weight = pair_weights(np.concatenate(gaps), args.pair_weight, args.pair_scale)
        index = np.stack([np.concatenate(better), np.concatenate(worse)]).astype(np.int64)
        if weight is None:
            index = torch.as_tensor(index).to(v.device)
            return F.softplus(v[index[1]] - v[index[0]]).mean()
        packed = torch.as_tensor(np.concatenate([index, weight[None]]).astype(np.float64)).to(v.device)
        index, weight = packed[:2].long(), packed[2].float()
        return (F.softplus(v[index[1]] - v[index[0]]) * weight).sum() / weight.sum().clamp_min(1e-12)

    def watch():
        """On the kept-out lineups: pairs in the right order (at the training gap, and at the fixed gap 0.05), the pick's
        score over the best, and the score lost to the best (regret)."""
        critic.eval()
        right = pairs = right5 = pairs5 = 0
        picked, chance, regret = [], [], []
        with torch.no_grad():
            for start in range(0, len(check), args.lineups):
                chunk = check[start:start + args.lineups]
                flat = values(chunk).float().cpu().numpy()
                cuts = np.cumsum([len(layouts) for _, layouts, _ in chunk])[:-1]
                for v, (_, _, scores) in zip(np.split(flat, cuts), chunk):
                    x, y, _ = ordered_pairs(scores, gap_of(scores))
                    right += int((v[x] > v[y]).sum())
                    pairs += len(x)
                    x, y, _ = ordered_pairs(scores, FIXED_GAP)
                    right5 += int((v[x] > v[y]).sum())
                    pairs5 += len(x)
                    pick = scores[int(v.argmax())]
                    picked.append(pick / scores.max())
                    regret.append(scores.max() - pick)
                    chance.append(scores.mean() / scores.max())
        mean = (lambda x: float(np.mean(x)) if x else float("nan"))  # no kept-out lineup: nan, and the last epoch is kept
        return {"pairs right": right / max(pairs, 1), "pairs>=0.05": right5 / max(pairs5, 1),
                "pick / best": mean(picked), "regret": mean(regret), "random pick / best": mean(chance)}

    def save(path, state, **extra):
        payload = {"schema": SCHEMA + "-critic", "state": state, "names": encoder.names, "struct_names": names, "args": a,
                   "margin_abs": args.margin_abs, "critic_features": critic.layout_features, **text_fields(critic),
                   "train_args": vars(args), **extra}
        torch.save(payload, path + ".tmp")
        os.replace(path + ".tmp", path)  # a killed job never leaves a half-written checkpoint

    steps = -(-len(teach) // args.lineups)
    total, warm = args.epochs * steps, int(round(args.warmup_epochs * steps))
    config = dict(amp=amp, device=device, dropout=dropout, distinct_cards=args.distinct_cards, steps_per_epoch=steps, warmup_steps=warm, total_steps=total,
                  margin_abs=args.margin_abs, pair_weight=args.pair_weight, pair_scale=args.pair_scale, resume=args.resume)
    print("config " + json.dumps(config), flush=True)
    with open(os.path.join(args.out, "log.jsonl"), "a") as log:
        log.write(json.dumps({"config": config, "args": vars(args)}) + "\n")
    best_key, best_state, best_epoch, baseline, step, lr = None, None, None, None, 0, args.lr
    if args.resume:  # the starting point on the same metrics (epoch 0): critic.pt is never worse than the resumed critic
        baseline = watch()
        best_key, best_epoch = tuple(baseline[k] for k in SELECT[args.select]), 0
        best_state = {k: v.detach().to("cpu", copy=True) for k, v in critic.state_dict().items()}
        record = {"epoch": 0, **baseline, "best": True, "resumed": args.resume}
        print(json.dumps(record), flush=True)
        with open(os.path.join(args.out, "log.jsonl"), "a") as log:
            log.write(json.dumps(record) + "\n")
    for epoch in range(1, args.epochs + 1):
        critic.train()
        began = time.time()
        losses = []
        order = rng.permutation(len(teach))
        for start in range(0, len(order), args.lineups):
            lr = lr_at(step, total, warm, args.lr, args.min_lr, args.schedule)
            for group in optimizer.param_groups:
                group["lr"] = lr
            step += 1
            loss = loss_of([teach[k] for k in order[start:start + args.lineups]])
            if loss is None:
                continue
            optimizer.zero_grad()
            loss.backward()
            if args.grad_clip > 0:
                torch.nn.utils.clip_grad_norm_(critic.parameters(), max_norm=args.grad_clip)
            optimizer.step()
            losses.append(loss.detach())
        mean = float(torch.stack(losses).float().mean()) if losses else float("nan")  # one sync per epoch
        trained = time.time() - began
        seen = watch()
        key = tuple(seen[k] for k in SELECT[args.select])
        better = best_key is None or key > best_key or not check
        record = {"epoch": epoch, "loss": mean, **seen, "lr": lr, "best": better, "train s": round(trained, 1),
                  "epoch s": round(time.time() - began, 1)}
        state = {k: v.detach().to("cpu", copy=True) for k, v in critic.state_dict().items()}
        if better:
            best_key, best_state, best_epoch = key, state, epoch
            save(best_path, state, epoch=epoch, val=seen, selected_by=args.select)
        save(last_path, state, epoch=epoch, val=seen)
        print(json.dumps(record), flush=True)
        with open(os.path.join(args.out, "log.jsonl"), "a") as log:
            log.write(json.dumps(record) + "\n")
    if best_state is None:  # --epochs 0 without --resume: the starting weights
        best_state, best_epoch = {k: v.detach().to("cpu", copy=True) for k, v in critic.state_dict().items()}, 0
    if best_epoch == 0:  # no epoch beat the start (or --epochs 0, e.g. --resume X to score X on the fixed metrics)
        save(best_path, best_state, epoch=0, val=baseline, selected_by=args.select)
    critic.load_state_dict(best_state)
    print(f"critic.pt <- epoch {best_epoch} (by {args.select}); critic_last.pt <- epoch {args.epochs}", flush=True)
    if args.skip_held_pred:
        return

    # The held-out lineups: the policy's candidates, the (best epoch's) critic's pick.
    held = [s for s in samples.values() if is_held(s)]
    proposed = candidates(policy, encoder, held, device)
    critic.eval()
    held = [s for s in held if proposed[s["i"]]]
    with open(os.path.join(args.out, "pred.jsonl"), "w") as f, torch.no_grad():
        for start in range(0, len(held), args.lineups):
            chunk = held[start:start + args.lineups]
            lays = [lay for s in chunk for lay in proposed[s["i"]]]
            b = tensors(with_layout(repeat_batch(encoder, chunk, [len(proposed[s["i"]]) for s in chunk]), lays), device)
            flat = critic(b).float().cpu().numpy()
            cuts = np.cumsum([len(proposed[s["i"]]) for s in chunk])[:-1]
            for s, v in zip(chunk, np.split(flat, cuts)):
                layouts = proposed[s["i"]]
                f.write(json.dumps({"i": s["i"], "starts": layouts[int(v.argmax())], "candidates": layouts}) + "\n")
    print(f"critic's picks -> {args.out}/pred.jsonl")


def load_critic(path, db, device="cpu", text_emb=None):
    """A critic.pt on GameData db (card table, and the text table of a text-arm critic, rebuilt as model.load).
    Its "critic_features" (absent in v1 checkpoints: None) picks the Critic's layout features; strict load either way."""
    saved = torch.load(path, map_location=device, weights_only=False)
    idx, num, names, vocab = card_struct.build(db, names=saved["struct_names"])
    a = saved["args"]
    table, meta = text_table(saved, vocab, text_emb, path)
    text = dict(text_emb=table, text_bottleneck=saved.get("text_bottleneck") or 64) if table is not None else {}
    critic = Critic(idx, num, len(names), layout_features=saved.get("critic_features"),
                    heroes=len(saved["names"]["hero"]) + 8, enchantments=len(saved["names"]["ench"]) + 8,
                    d=a["d"], layers=a["layers"], dropout=a.get("dropout", 0.1), **text).to(device)
    critic.text_meta = meta
    critic.names = saved["names"]
    critic.load_state_dict({k: v for k, v in saved["state"].items() if k not in STALE}, strict=True)
    return critic.eval()


def rerank(critic, encoder, lineup, layouts, device="cpu"):
    """layouts reordered by the critic's value, best first (0 fights)."""
    if len(layouts) <= 1:
        return layouts
    with torch.no_grad():
        v = critic(tensors(with_layout(repeat_batch(encoder, [lineup], [len(layouts)]), layouts), device)).float().cpu().numpy()
    return [layouts[k] for k in np.argsort(-v, kind="stable")]


def rerank_many(critic, encoder, lineups, layouts_list, device="cpu", amp="none", encoded=None):
    """rerank for many lineups in one critic forward (serving micro-batches, 2026-12-07): [layouts reordered best
    first] per lineup. Lineups with <= 1 layout are passed through; all the others share one repeat_batch (trim) +
    with_layout + tensors call and one critic(b), under bf16 autocast when amp == "bf16" (the value head stays fp32),
    with one host copy split by the layout counts. amp "none": the same orderings as rerank per lineup."""
    out = [list(lays) for lays in layouts_list]
    busy = [n for n, lays in enumerate(layouts_list) if len(lays) > 1]
    if not busy:
        return out
    counts = [len(layouts_list[n]) for n in busy]
    flat = [lay for n in busy for lay in layouts_list[n]]
    enc_busy = [encoded[n] for n in busy] if encoded is not None else None
    kind = "cuda" if str(device).startswith("cuda") else "cpu"
    with torch.no_grad(), torch.autocast(kind, dtype=torch.bfloat16, enabled=(amp == "bf16")):
        b = tensors(with_layout(repeat_batch(encoder, [lineups[n] for n in busy], counts, trim=True, encoded=enc_busy), flat), device)
        v = critic(b).float().cpu().numpy()
    for n, part in zip(busy, np.split(v, np.cumsum(counts)[:-1])):
        out[n] = [layouts_list[n][k] for k in np.argsort(-part, kind="stable")]
    return out


if __name__ == "__main__":
    main()
