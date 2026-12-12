"""The S20 placement model: reads the candidate items, the skills and the socket effects, and lays the
board out left to right (PointerPlacer). From bazaar_placement20_slots_20261031/model/model.py, with:

  * P0-3: the card table (card_idx, card_num) is a NON-persistent buffer, rebuilt from --db at load time
    (load()), so load_state_dict can never put a stale patch's table back; only the structure vocabulary
    (struct_names) travels with the checkpoint;
  * ONNX-friendly ops: cumsum(...) > 0 instead of cummax, one_hot instead of in-place scatter_, no in-place
    writes on graph tensors, MHA fastpath off;
  * canonical decoding: of several free pieces of one kind (card, tier, enchantment, cells, gains) only the
    lowest-index one may be chosen, so beam slots are never spent on swaps of identical items;
  * optional frozen card-text embeddings (--text-emb, build_text_emb.py): a GUID-keyed table aligned to the
    db's vocab, a NON-persistent buffer like the card table (P0-3: never saved, rebuilt from --text-emb at load),
    through a small bottleneck (text_dim -> 64 -> d) added to each card vector. Without it (text_dim 0) the
    model has no extra parameters or buffers and AST-only checkpoints load and behave exactly as before.
"""
import os
import sys

import torch
import torch.nn as nn
import torch.nn.functional as F

from data import CLASSES, GAP, END, STEPS, RUN_FEATURES, NUMBERS, MAX_PIECES, SCHEMA

torch.backends.mha.set_fastpath_enabled(False)
NEG = -1e9


class CardEncoder(nn.Module):
    def __init__(self, idx, num, structures, d, text_emb=None, text_dim=0, text_bottleneck=64):
        super().__init__()
        # Rebuilt from the GameData in use on every load; never saved, never loaded (P0-3).
        self.register_buffer("card_idx", torch.as_tensor(idx, dtype=torch.long), persistent=False)  # [V, T, M]
        self.register_buffer("card_num", torch.as_tensor(num, dtype=torch.float32), persistent=False)  # [V, 6, T, NUM]
        tokens, numbers = idx.shape[1], num.shape[-1]
        self.structure = nn.Embedding(structures + 1, d, padding_idx=0)
        self.numbers = nn.Linear(numbers, d)
        self.slot = nn.Embedding(tokens, d)
        self.mix = nn.TransformerEncoderLayer(d, 4, 2 * d, dropout=0.0, batch_first=True)
        if text_emb is not None:
            text_emb = torch.as_tensor(text_emb, dtype=torch.float32)
            if text_emb.shape[0] != idx.shape[0] or (text_dim and text_emb.shape[1] != text_dim):
                raise ValueError(f"text table {tuple(text_emb.shape)} does not fit {idx.shape[0]} cards x {text_dim}")
            text_dim = text_emb.shape[1]
        elif text_dim:
            raise ValueError("text_dim > 0 needs the text table (--text-emb)")
        self.text_dim, self.text_bottleneck = int(text_dim), int(text_bottleneck)
        if self.text_dim:
            # Frozen and rebuilt from --text-emb on every load; never saved, never loaded (P0-3).
            self.register_buffer("card_text", text_emb, persistent=False)  # [V, text_dim]
            # Own RNG stream: every other parameter starts exactly as in the AST-only model of the same seed (paired A/B).
            with torch.random.fork_rng(devices=[]):
                self.text_proj = nn.Sequential(nn.Linear(text_dim, text_bottleneck), nn.LayerNorm(text_bottleneck),
                                               nn.GELU(), nn.Linear(text_bottleneck, d))

    def forward(self, card, tier):
        """card, tier: [...]. Returns [..., d]."""
        shape = card.shape
        card, tier = card.reshape(-1), tier.reshape(-1)
        ids = self.card_idx[card]  # [N, T, M]
        tokens = self.structure(ids).sum(2) + self.numbers(self.card_num[card, tier]) + self.slot.weight
        first = torch.arange(ids.shape[1], device=ids.device) == 0
        empty = (ids[:, :, 0] == 0) & ~first  # keep the card token so a row never masks everything
        mixed = self.mix(tokens, src_key_padding_mask=empty)
        out = mixed[:, 0]
        if self.text_dim:
            out = out + self.text_proj(self.card_text[card])
        return out.reshape(*shape, -1)


class Placer(nn.Module):
    def __init__(self, idx, num, structures, heroes=32, enchantments=64, d=128, layers=3, heads=4, dropout=0.1,
                 run_features=RUN_FEATURES, text_emb=None, text_dim=0, text_bottleneck=64):
        super().__init__()
        self.cards = CardEncoder(idx, num, structures, d, text_emb, text_dim, text_bottleneck)
        self.text_meta = None  # provenance of the text table (load_text_table), saved by checkpoint()
        self.tier = nn.Embedding(6, d)
        self.ench = nn.Embedding(enchantments, d)
        self.cells = nn.Embedding(4, d)
        self.role = nn.Embedding(4, d)  # 0 global, 1 item, 2 skill, 3 socket effect
        self.socket = nn.Embedding(11, d)  # a socket effect's socket + 1
        self.hero = nn.Embedding(heroes, d)
        self.numbers = nn.Linear(NUMBERS, d)
        self.run_in = nn.Linear(run_features, d, bias=False)
        layer = nn.TransformerEncoderLayer(d, heads, 4 * d, dropout=dropout, batch_first=True)
        self.encoder = nn.TransformerEncoder(layer, layers, enable_nested_tensor=False)
        self.head = nn.Sequential(nn.Linear(d, d), nn.GELU(), nn.Linear(d, CLASSES))

    def _encode_effects(self, b):
        """[B, E, d] socket-effect tokens before the encoder (shared with critic.Critic's layout features)."""
        effects = (self.cards(b["effect_card"], b["effect_tier"]) + self.tier(b["effect_tier"])
                   + self.socket(b["effect_socket"]) + self.role.weight[3])
        return effects + self.run_in(b["effect_run"])

    def encode(self, b, items_extra=None, effects_extra=None, top_extra=None):
        """Encoder output over [global, pieces, skills, effects]. items_extra [B, P, d], effects_extra [B, E, d] and
        top_extra [B, d] are added to those tokens (None: nothing added, the exact computation of before)."""
        pieces = (self.cards(b["piece_card"], b["piece_tier"]) + self.tier(b["piece_tier"])
                  + self.ench(b["piece_ench"]) + self.cells(b["piece_cells"]) + self.role.weight[1])
        pieces = pieces + self.run_in(b["piece_run"])
        if items_extra is not None:
            pieces = pieces + items_extra
        skills = self.cards(b["skill_card"], b["skill_tier"]) + self.tier(b["skill_tier"]) + self.role.weight[2]
        skills = skills + self.run_in(b["skill_run"])
        effects = self._encode_effects(b)
        if effects_extra is not None:
            effects = effects + effects_extra
        top = (self.hero(b["hero"]) + self.numbers(b["numbers"]) + self.role.weight[0]).unsqueeze(1)
        if top_extra is not None:
            top = top + top_extra.unsqueeze(1)
        tokens = torch.cat([top, pieces, skills, effects], 1)
        padding = torch.cat([torch.zeros_like(b["hero"], dtype=torch.bool).unsqueeze(1), ~b["piece_valid"],
                             ~b["skill_valid"], ~b["effect_valid"]], 1)
        return self.encoder(tokens, src_key_padding_mask=padding), padding, pieces.shape[1]

    def forward(self, b):
        mixed, _, count = self.encode(b)
        return self.head(mixed[:, 1:1 + count]).masked_fill(~b["allowed"], NEG)


class PointerPlacer(Placer):
    """Left to right: at each step point at an unused item, skip one socket (GAP), or stop (END); what is
    left waits in the stash. A step offers only free items that still fit, and of free items of one kind
    only the lowest-index one; a skip only if an item fits after it, never a stop right after a skip. So
    every layout has exactly one action sequence and beam slots are distinct layouts. Each item's score also hears the socket effects it would cover."""

    def __init__(self, idx, num, structures, decoder_layers=2, **kwargs):
        super().__init__(idx, num, structures, **kwargs)
        d = self.role.weight.shape[1]
        self.begin = nn.Parameter(torch.zeros(d))
        self.gap_token = nn.Parameter(torch.zeros(d))
        self.end_token = nn.Parameter(torch.zeros(d))
        self.gap_score = nn.Linear(d, 1)
        self.step = nn.Embedding(STEPS, d)
        self.used = nn.Embedding(11, d)
        self.at = nn.Embedding(11, d)
        self.cover = nn.Linear(d, d)
        layer = nn.TransformerDecoderLayer(d, 4, 4 * d, dropout=kwargs.get("dropout", 0.1), batch_first=True)
        self.decoder = nn.TransformerDecoder(layer, decoder_layers)
        self.query, self.key, self.stop = nn.Linear(d, d), nn.Linear(d, d), nn.Linear(d, 1)

    def scores(self, memory, padding, count, b, order, step=None):
        """Logits [B, L, items + 2] for steps 0..L-1 given order[:, t] = step t's choice
        (items, then GAP = MAX_PIECES, END = MAX_PIECES + 1; count == MAX_PIECES). step=t: only step t's
        logits ([B, 1, items + 2]; decoding, which needs no others)."""
        batch, steps = order.shape
        items = memory[:, 1:1 + count]
        cells = b["piece_cells"]
        chosen = order.clamp(max=count - 1)
        consumed = torch.where(order < count, cells.gather(1, chosen), (order == GAP).long())
        taken = torch.cat([torch.zeros_like(order[:, :1]), torch.cumsum(consumed, 1)[:, :-1]], 1)
        selected = items.gather(1, chosen[..., None].expand(-1, -1, items.shape[-1]))
        selected = torch.where((order == GAP)[..., None], self.gap_token, selected)
        selected = torch.where((order == END)[..., None], self.end_token, selected)
        previous = torch.cat([self.begin.expand(batch, 1, -1), selected[:, :-1]], 1)
        start = (b["low"][:, None] + taken).clamp(max=10)
        inputs = previous + self.step.weight[:steps] + self.used(taken.clamp(max=10)) + self.at(start)
        causal = torch.triu(torch.ones(steps, steps, dtype=torch.bool, device=order.device), 1)
        out = self.decoder(inputs, memory, tgt_mask=causal, memory_key_padding_mask=padding)
        hot = F.one_hot(order[:, :-1], count + 2)[..., :count]
        picked = torch.cumsum(torch.cat([torch.zeros_like(hot[:, :1]), hot], 1), 1) > 0  # [B, L, P]
        after_gap = torch.cat([torch.zeros_like(order[:, :1], dtype=torch.bool), order[:, :-1] == GAP], 1)[..., None]
        if step is not None:
            out, start, taken = out[:, step:step + 1], start[:, step:step + 1], taken[:, step:step + 1]
            picked, after_gap, steps = picked[:, step:step + 1], after_gap[:, step:step + 1], 1
        keys = self.key(items)
        scale = items.shape[-1] ** 0.5
        logits = torch.einsum("bld,bpd->blp", self.query(out), keys) / scale
        effects = memory[:, memory.shape[1] - b["effect_card"].shape[1]:]
        on = torch.bmm(b["socket_effect"].to(effects.dtype), effects)  # [B, 10, d]: all effects on a cell
        on = torch.cat([on, torch.zeros_like(on[:, :3])], 1)
        covered = torch.zeros(batch, steps, count, items.shape[-1], dtype=items.dtype, device=items.device)
        for offset in range(3):
            slot = (start + offset).clamp(max=12)
            under = on.gather(1, slot[..., None].expand(-1, -1, effects.shape[-1]))
            covered = covered + (offset < cells)[:, None, :, None].to(items.dtype) * under[:, :, None]
        logits = logits + (self.cover(covered) * keys[:, None]).sum(-1) / scale
        # picked: items chosen before each step, a one-hot of earlier choices accumulated (no scatter_, no cummax).
        # Canonical: piece j is closed while a lower-index free piece of its kind exists.
        kind = b["piece_kind"]
        index = torch.arange(count, device=order.device)
        earlier = ((kind[:, :, None] == kind[:, None, :]) & (index[:, None] < index[None, :])[None]).to(items.dtype)
        shadowed = torch.bmm((~picked).to(items.dtype), earlier) > 0
        room = (b["width"][:, None] - taken)[..., None]
        closed = (~b["piece_valid"])[:, None] | picked | shadowed | (cells[:, None] > room)
        # Canonical gaps: a skip only when some free item still fits after it, and no stop right after a skip
        # (trailing skips would repeat the layout without them).
        fits_after = (b["piece_valid"][:, None] & ~picked & (cells[:, None] <= room - 1)).any(-1, keepdim=True)
        gap = self.gap_score(out).masked_fill(~fits_after, NEG)
        stop = self.stop(out).masked_fill(after_gap, NEG)
        return torch.cat([logits.masked_fill(closed, NEG), gap, stop], -1)

    def forward(self, b):
        memory, padding, count = self.encode(b)
        return self.scores(memory, padding, count, b, b["order"])

    @torch.no_grad()
    def beam(self, b, width=8):
        """The width most likely canonical orders: [B, width, STEPS] actions and log-probabilities [B, width]
        (-inf for slots a lineup with fewer distinct layouts leaves empty). Distinct orders are distinct layouts."""
        memory, padding, count = self.encode(b)
        batch = memory.shape[0]
        repeat = lambda x: x.repeat_interleave(width, 0)
        memory, padding = repeat(memory), repeat(padding)
        wide = {k: repeat(v) for k, v in b.items()}
        order = torch.full((batch * width, STEPS), END, dtype=torch.long, device=memory.device)
        done = torch.zeros(batch * width, dtype=torch.bool, device=memory.device)
        score = torch.full((batch, width), float("-inf"), device=memory.device)
        score[:, 0] = 0
        end_only = F.one_hot(torch.tensor(END, device=memory.device), count + 2).bool()
        for t in range(STEPS):
            logits = self.scores(memory, padding, count, wide, order, step=t)[:, 0]
            valid = logits > NEG / 2
            step = torch.log_softmax(logits.masked_fill(~valid, float("-inf")), -1)
            step = torch.nan_to_num(step, nan=float("-inf"))
            step = torch.where(done[:, None], torch.where(end_only, 0.0, float("-inf")), step)
            best, index = (score.reshape(-1, 1) + step).reshape(batch, -1).topk(width, -1)
            parent = (torch.arange(batch, device=memory.device)[:, None] * width + index // (count + 2)).reshape(-1)
            choice = (index % (count + 2)).reshape(-1)
            order, done = order[parent], done[parent]
            column = torch.arange(STEPS, device=memory.device) == t
            order = torch.where(column[None] & ~done[:, None], choice[:, None], order)
            done = done | (choice == END)
            score = best
        return order.reshape(batch, width, STEPS), score, count

    @torch.no_grad()
    def place(self, b):
        """Greedy: [B, STEPS] actions."""
        memory, padding, count = self.encode(b)
        order = torch.full((b["hero"].shape[0], STEPS), END, dtype=torch.long, device=memory.device)
        done = torch.zeros(order.shape[0], dtype=torch.bool, device=memory.device)
        for t in range(STEPS):
            pick = self.scores(memory, padding, count, b, order, step=t)[:, 0].argmax(-1)
            pick = torch.where(done, END, pick)
            column = torch.arange(STEPS, device=order.device) == t
            order = torch.where(column[None], pick[:, None], order)
            done = done | (pick == END)
        return order, count


STALE = {"cards.idx", "cards.num", "cards.card_idx", "cards.card_num", "cards.card_text"}  # never loaded (P0-3)


def build_model(idx, num, struct_names, names, a, text_emb=None, text_bottleneck=None):
    return PointerPlacer(idx, num, len(struct_names), heroes=len(names["hero"]) + 8,
                         enchantments=len(names["ench"]) + 8, d=a.get("d", 128), layers=a.get("layers", 3),
                         dropout=a.get("dropout", 0.1), text_emb=text_emb,
                         text_bottleneck=text_bottleneck or a.get("text_bottleneck") or 64)


def text_fields(model):
    """Checkpoint keys of the text arm ({} for AST-only models, whose checkpoints stay as they were)."""
    cards = model.cards
    if not getattr(cards, "text_dim", 0):
        return {}
    return {"text_dim": cards.text_dim, "text_bottleneck": cards.text_bottleneck,
            "text_emb_meta": getattr(model, "text_meta", None)}


def checkpoint(model, names, struct_names, args, **extra):
    """What a checkpoint holds: weights (no card table, no text table), hero/enchantment names, the structure
    vocabulary, and for the text arm its size and the text table's provenance."""
    return {"schema": SCHEMA, "max_pieces": MAX_PIECES, "gap_action": GAP, "end_action": END,
            "state": model.state_dict(), "names": names, "struct_names": list(struct_names), "args": args,
            **text_fields(model), **extra}


def text_table(saved, vocab, text_emb=None, path="checkpoint"):
    """(table [V, D] aligned to vocab, meta) for a checkpoint trained with --text-emb, else (None, None).
    text_emb: the table file to use (default: the one the checkpoint was trained with, if it still exists).
    An AST-only checkpoint ignores text_emb (with a note), so one --text-emb can be passed to every model."""
    dim = int(saved.get("text_dim") or 0)
    if not dim:
        if text_emb:
            print(f"[model] {path}: AST-only checkpoint, --text-emb {text_emb} ignored", file=sys.stderr, flush=True)
        return None, None
    from build_text_emb import load_text_table
    source = text_emb or ((saved.get("text_emb_meta") or {}).get("path")) or (saved.get("args") or {}).get("text_emb")
    if not source or not os.path.exists(source):
        raise ValueError(f"{path} was trained with --text-emb (dim {dim}): pass --text-emb (saved path {source!r} missing)")
    table, meta = load_text_table(source, vocab, with_meta=True)
    if table.shape[1] != dim:
        raise ValueError(f"{source}: text dim {table.shape[1]}, {path} needs {dim}")
    return table, meta


def load(path, db, device="cpu", text_emb=None):
    """(model, encoder) for a checkpoint on GameData db: the card table is rebuilt from db with the
    checkpoint's structure vocabulary (P0-3); stale card-table keys of older checkpoints are dropped.
    A text-arm checkpoint gets its text table from text_emb (or its saved path), aligned to db's vocab."""
    import card_struct
    from data import Encoder
    saved = torch.load(path, map_location=device, weights_only=False)
    if saved.get("schema") != SCHEMA:
        raise ValueError(f"{path}: schema {saved.get('schema')!r}, need {SCHEMA!r}")
    idx, num, struct_names, vocab = card_struct.build(db, names=saved["struct_names"])
    table, meta = text_table(saved, vocab, text_emb, path)
    model = build_model(idx, num, struct_names, saved["names"], saved["args"], table,
                        saved.get("text_bottleneck")).to(device)
    model.text_meta = meta
    state = {k: v for k, v in saved["state"].items() if k not in STALE}
    model.load_state_dict(state, strict=True)
    model.eval()
    return model, Encoder(vocab, saved["names"], frozen=True)
