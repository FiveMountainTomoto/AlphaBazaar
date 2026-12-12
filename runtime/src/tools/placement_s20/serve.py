import os
"""The S20 placement model as a child process: one lineup per stdin line, its candidate layouts out.

    python serve.py --model runs/improve/model_5.pt --db GameData_20261120.db [--width 8] [--critic critic.pt]

Protocol (sandbox ModelPlacement, PlacementProvider.cs): first line {"ready": true}; then per request line
(a place-data sample without label: hero, day, level, health, low, high, pieces [id, tier, ench, cells, gains,
run], skills, effects [socket]) one reply line {"candidates": [[start per piece, -1 stash], ...]}, most likely
first (beam search; with --critic, reordered by the critic's value, 0 fights). Errors: {"candidates": [], "error"}.
--augment-candidates (2026-12-06): auto (default) adds candidates.py's hole-fill / socket-snap variants of the top
beam layouts before the critic reorders them, only when a critic is given (no-critic replies are untouched); on adds
them always (after the beam layouts when there is no critic); off never.
--amp (2026-12-07): auto (default) = bf16 autocast for the beam and the critic on CUDA, none on CPU; the critic reads
distinct (card, tier) cards and reorders a whole micro-batch in one forward (critic.rerank_many).
serve_socket.py serves the same protocol to many clients on a Unix socket with micro-batching.
"""
import argparse
import json
import sys
import time

import torch

from candidates import augment_layouts
from data import MAX_PIECES
from model import load
from train import pointer_starts, tensors

DB = os.environ.get("BAZAAR_GAMEDATA", "")


AUGMENT = ("auto", "on", "off")
AMP = ("auto", "bf16", "none")


class Service:
    """Batched answers for lineups: model beam (+ optional critic rerank)."""

    def __init__(self, model_path, db=DB, width=8, critic=None, device="cpu", text_emb=None, augment="auto", max_extra=4,
                 amp="auto"):
        if augment not in AUGMENT:
            raise ValueError(f"augment {augment!r}: one of {AUGMENT}")
        if amp not in AMP:
            raise ValueError(f"amp {amp!r}: one of {AMP}")
        self.device = device
        self.amp = amp if amp != "auto" else ("bf16" if device.startswith("cuda") else "none")
        self.kind = "cuda" if device.startswith("cuda") else "cpu"
        self.width = width
        self.model, self.encoder = load(model_path, db, device, text_emb=text_emb)
        self.critic = None
        if critic:
            from critic import load_critic
            self.critic = load_critic(critic, db, device, text_emb=text_emb)
            assert self.critic.names == self.encoder.names, "critic/policy hero/ench vocab mismatch"
            self.critic.distinct_cards(True)  # same forward as the per-slot CardEncoder, fewer card rows
        self.augment = augment == "on" or (augment == "auto" and self.critic is not None)
        self.max_extra = max_extra

    def answer(self, lineups):
        """[reply dict] for a list of lineups (one bad lineup does not spoil the others)."""
        replies = [None] * len(lineups)
        good, encoded = [], []
        for n, lineup in enumerate(lineups):
            try:
                if len(lineup["pieces"]) > MAX_PIECES:
                    raise ValueError(f"more than {MAX_PIECES} candidates; nothing is truncated")
                if not lineup["pieces"]:
                    replies[n] = {"candidates": [[]]}
                    continue
                encoded.append(self.encoder.encode(lineup))
                good.append(n)
            except (ValueError, KeyError, IndexError, TypeError) as exc:
                replies[n] = {"candidates": [], "error": str(exc)}
        if good:
            with torch.no_grad(), torch.autocast(self.kind, dtype=torch.bfloat16, enabled=(self.amp == "bf16")):
                b = tensors(self.encoder.batch(None, trim=True, encoded=encoded), self.device)
                orders, logp, _ = self.model.beam(b, width=self.width)
            orders, logp = orders.cpu().numpy(), logp.float().cpu().numpy()
            all_layouts = []
            for row, n in enumerate(good):
                layouts = []
                for order, lp in zip(orders[row], logp[row]):
                    if lp > -1e8:
                        try:
                            starts = pointer_starts(lineups[n], order)
                        except ValueError:
                            continue
                        if starts not in layouts:
                            layouts.append(starts)
                if self.augment:
                    layouts = augment_layouts(lineups[n], layouts, max_extra=self.max_extra)
                all_layouts.append(layouts)
            if self.critic is not None:
                from critic import rerank_many
                all_layouts = rerank_many(self.critic, self.encoder, [lineups[n] for n in good], all_layouts,
                                          self.device, amp=self.amp, encoded=encoded)
            for n, layouts in zip(good, all_layouts):
                replies[n] = {"candidates": layouts}
        return replies


def add_arguments(parser):
    parser.add_argument("--model", required=True)
    parser.add_argument("--db", default=DB)
    parser.add_argument("--width", type=int, default=8, help="beam width: how many candidates")
    parser.add_argument("--critic", help="critic.pt: reorder the beam by its value (model + critic)")
    parser.add_argument("--augment-candidates", choices=AUGMENT, default="auto",
                        help="hole-fill / socket-snap variants added to the beam: auto = only with --critic, on, off")
    parser.add_argument("--device", choices=("cpu", "cuda"), default="cpu")
    parser.add_argument("--amp", choices=AMP, default="auto",
                        help="bf16 autocast for beam + critic: auto = bf16 on CUDA, none on CPU")
    parser.add_argument("--threads", type=int, default=1)
    parser.add_argument("--text-emb", default=None,
                        help="build_text_emb.py table (GUID-keyed): text-arm checkpoints need it; AST-only ones ignore it")


def main():
    parser = argparse.ArgumentParser()
    add_arguments(parser)
    args = parser.parse_args()
    torch.set_num_threads(args.threads)
    service = Service(args.model, args.db, args.width, args.critic, args.device, text_emb=args.text_emb,
                      augment=args.augment_candidates, amp=args.amp)
    print(json.dumps({"ready": True}), flush=True)
    for line in sys.stdin:
        if not line.strip():
            continue
        try:
            lineup = json.loads(line)
        except json.JSONDecodeError as exc:
            print(json.dumps({"candidates": [], "error": f"bad json: {exc}"}), flush=True)
            continue
        print(json.dumps(service.answer([lineup])[0]), flush=True)


if __name__ == "__main__":
    main()
