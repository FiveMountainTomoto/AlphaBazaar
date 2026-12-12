"""Trains the S20 placement model on place-data samples and reports how often it places like the label.

    python train.py --data 'data/place_*.jsonl' --db GameData_20261120.db --out runs/placer [--epochs 40] [--d 128 --layers 3]

Every 20th sample (by i) is held out. Each epoch reports, on the held-out samples:
  fielded  share of items the model puts on the board or in the stash as the calculator does;
  placed   share of items on exactly the calculator's socket (or both in the stash);
  exact    share of lineups laid out exactly as the calculator (pieces of a kind alike).
A layout counts as placed like the calculator when it matches the label or any of its alts (layouts
the calculator scored as well). The epoch with the lowest held-out loss is kept: model.pt, and
pred.jsonl for `BazaarSandbox place-score`, which scores the layouts in the simulator: "starts" is the
model's answer (the pointer model's most likely order) and "candidates" its 8 most likely orders,
for the simulator to pick from.
"""
import argparse
import glob
import json
import os
import time

import numpy as np
import torch
import torch.nn.functional as F

import card_struct
from data import Encoder, best_agreement, decode, read, GAP, END, SCHEMA, MAX_PIECES, is_held, is_heldcard, layout_actions, effect_families
from model import Placer, PointerPlacer, checkpoint


def tensors(batch, device):
    return {k: torch.as_tensor(v).to(device) for k, v in batch.items()}


def pointer_starts(s, order):
    """Decode item/skip/stop actions into absolute sockets, preserving empty cells."""
    starts, at = [-1] * len(s["pieces"]), s["low"]
    for k in order:
        if k == END:
            break
        if k == GAP:
            if at > s["high"]: raise ValueError("skip beyond board")
            at += 1
            continue
        if k < 0 or k >= len(s["pieces"]) or starts[k] >= 0 or at + s["pieces"][k]["cells"] - 1 > s["high"]:
            raise ValueError("invalid placement action")
        starts[k] = at
        at += s["pieces"][k]["cells"]
    return starts


def loss_of(model, b):
    logits = model(b)
    if isinstance(model, PointerPlacer):
        rows = b["step_valid"]
        right = logits.masked_fill(b["step_target"] == 0, -1e9)
        return (torch.logsumexp(logits, -1) - torch.logsumexp(right, -1))[rows].mean()
    rows = b["piece_card"] > 0
    return -(b["target"][rows] * F.log_softmax(logits[rows], -1)).sum(-1).mean()


def evaluate_loss(model, encoder, samples, device, size=512):
    model.eval()
    losses = []
    with torch.no_grad():
        for start in range(0, len(samples), size):
            chunk = samples[start:start + size]
            b = tensors(encoder.batch(chunk), device)
            losses.append(loss_of(model, b).item() * len(chunk))
    return {"held_loss": sum(losses) / len(samples)}


def evaluate(model, encoder, samples, device, size=512):
    model.eval()
    preds, same, losses = [], np.zeros(3), []
    pieces = 0
    cohorts = {}
    with torch.no_grad():
        for start in range(0, len(samples), size):
            chunk = samples[start:start + size]
            b = tensors(encoder.batch(chunk), device)
            losses.append(loss_of(model, b).item() * len(chunk))
            candidates = [[] for _ in chunk]
            if isinstance(model, PointerPlacer):
                orders, logp, count = model.beam(b)
                for n, s in enumerate(chunk):
                    for o, lp in zip(orders[n].cpu().numpy(), logp[n].cpu().numpy()):
                        if lp <= -1e8:
                            continue
                        try:
                            starts = pointer_starts(s, o)
                        except ValueError:
                            continue
                        if starts not in candidates[n]:
                            candidates[n].append(starts)
                answers = [c[0] for c in candidates]
            else:
                answers = [decode(p, s) for s, p in zip(chunk, torch.softmax(model(b), -1).cpu().numpy())]
            for s, starts, others in zip(chunk, answers, candidates):
                placed, fielded, exact = best_agreement(s, starts)
                same += (fielded, placed, exact)
                pieces += len(s["pieces"])
                tags = (["17_to_20"] if len(s["pieces"]) > 16 else ["up_to_16"])
                if s["effects"]: tags.append("socket_effects")
                tags.extend(effect_families(s))
                if GAP in layout_actions(s, s["label"]): tags.append("gapped_labels")
                for tag in tags:
                    row=cohorts.setdefault(tag,dict(samples=0,pieces=0,placed=0,fielded=0,exact=0))
                    row["samples"]+=1;row["pieces"]+=len(s["pieces"]);row["placed"]+=placed;row["fielded"]+=fielded;row["exact"]+=int(exact)
                preds.append({"i": s["i"], "starts": starts, "candidates": others})
    for row in cohorts.values():
        row["placed"]/=max(1,row["pieces"]);row["fielded"]/=max(1,row["pieces"]);row["exact"]/=row["samples"]
    return {"held_loss": sum(losses) / len(samples), "fielded": same[0] / pieces, "placed": same[1] / pieces,
            "exact": same[2] / len(samples), "cohorts":cohorts}, preds


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--data", required=True, help="glob of place-data JSONL files")
    parser.add_argument("--out", required=True)
    parser.add_argument("--epochs", type=int, default=40)
    parser.add_argument("--batch", type=int, default=256)
    parser.add_argument("--lr", type=float, default=3e-4)
    parser.add_argument("--d", type=int, default=128)
    parser.add_argument("--layers", type=int, default=3)
    parser.add_argument("--dropout", type=float, default=0.1)
    parser.add_argument("--wd", type=float, default=0.01)
    parser.add_argument("--db")
    parser.add_argument("--seed", type=int, default=1)
    parser.add_argument("--evaluate", help="only evaluate this model.pt on the held-out samples")
    parser.add_argument("--device", choices=("auto", "cpu", "cuda"), default="auto")
    parser.add_argument("--threads", type=int, default=4)
    parser.add_argument("--eval-batch", type=int, default=64)
    parser.add_argument("--fast-eval", action="store_true",
                        help="compute only held_loss each epoch and run beam decode once on the best checkpoint (CPU speedup)")
    parser.add_argument("--text-emb", default=None,
                        help="build_text_emb.py table: add frozen card-text embeddings (default: AST only)")
    parser.add_argument("--text-bottleneck", type=int, default=64, help="text_dim -> this -> d (with --text-emb)")
    parser.add_argument("--holdout-cards", default=None,
                        help="place-data --heldcards-out file: drop training lineups holding those cards; the heldcard split is "
                             "reported apart (never used to pick the checkpoint)")
    parser.add_argument("--model", choices=("pointer", "classes"), default="pointer",
                        help="pointer: items left to right, then stop; classes: one of 11 classes per item")
    args = parser.parse_args()
    torch.manual_seed(args.seed)
    torch.set_num_threads(args.threads)
    os.makedirs(args.out, exist_ok=True)
    device = ("cuda" if torch.cuda.is_available() else "cpu") if args.device == "auto" else args.device

    # Dummy scores in the hundreds of millions come from the old billion-health dummy (see
    # PlacementScore.Output): their labels chase one card's share-of-health damage.
    samples = [s for s in read(sorted(glob.glob(args.data)), args.holdout_cards) if s["score"] < 1e6]
    heldcard = [s for s in samples if is_heldcard(s)]
    held = [s for s in samples if is_held(s) and not is_heldcard(s)]
    train = [s for s in samples if not is_held(s)]
    if not train or not held:
        raise ValueError("training and held-out splits must both be nonempty")
    db = args.db or card_struct.DEFAULT_DB
    idx, num, struct_names, vocab = card_struct.build(db)
    encoder = Encoder(vocab)
    for s in samples:  # fix the hero and enchantment indices before the model is sized
        encoder.encode(s)
    kind = PointerPlacer if args.model == "pointer" else Placer
    if encoder.unknown:
        print(f"warning: {encoder.unknown} card references not in {db} (read as none)", flush=True)
    text = dict(text_emb=None)
    if args.text_emb and not args.evaluate:
        from build_text_emb import load_text_table
        table, meta = load_text_table(args.text_emb, vocab, with_meta=True)
        text = dict(text_emb=table, text_bottleneck=args.text_bottleneck)
        print(f"text embeddings {args.text_emb}: dim {meta['dim']}, {meta['missing']} of {meta['cards']} cards missing "
              f"(zeros), bottleneck {args.text_bottleneck}", flush=True)
    model = kind(idx, num, len(struct_names), heroes=len(encoder.names["hero"]) + 8,
                 enchantments=len(encoder.names["ench"]) + 8, d=args.d, layers=args.layers,
                 dropout=args.dropout, **text).to(device)
    if text["text_emb"] is not None:
        model.text_meta = meta
    if args.evaluate:
        from model import load
        model, encoder = load(args.evaluate, db, device, text_emb=args.text_emb)
        scores, preds = evaluate(model, encoder, held, device, size=args.eval_batch)
        print(json.dumps(scores))
        if heldcard:
            print(json.dumps({"heldcard": True, **evaluate(model, encoder, heldcard, device, size=args.eval_batch)[0]}))
        with open(os.path.join(args.out, "pred.jsonl"), "w") as f:
            f.writelines(json.dumps(p) + "\n" for p in preds)
        return
    optimizer = torch.optim.AdamW(model.parameters(), lr=args.lr, weight_decay=args.wd)
    steps = args.epochs * ((len(train) + args.batch - 1) // args.batch)
    schedule = torch.optim.lr_scheduler.OneCycleLR(optimizer, args.lr, total_steps=steps, pct_start=0.05)
    print(f"{len(train)} train, {len(held)} held-out, {len(heldcard)} held-card samples; {sum(p.numel() for p in model.parameters()) / 1e6:.2f}M "
          f"parameters on {device}", flush=True)

    rng = np.random.default_rng(args.seed)
    weights=np.array([3.0 if GAP in layout_actions(s,s["label"]) else (2.0 if len(s["pieces"])>16 else 1.0) for s in train])
    weights/=weights.sum()
    best = -float("inf")
    log = open(os.path.join(args.out, "log.jsonl"), "w")
    for epoch in range(1, args.epochs + 1):
        model.train()
        started, losses = time.time(), []
        # Give gaps and full inventories useful exposure without duplicating held-out examples.
        order = rng.choice(len(train),len(train),replace=True,p=weights)
        for start in range(0, len(order), args.batch):
            b = tensors(encoder.batch([train[k] for k in order[start:start + args.batch]]), device)
            loss = loss_of(model, b)
            optimizer.zero_grad()
            loss.backward()
            torch.nn.utils.clip_grad_norm_(model.parameters(), 1.0)
            optimizer.step()
            schedule.step()
            losses.append(loss.item())
        if args.fast_eval:
            scores, preds = evaluate_loss(model, encoder, held, device, size=args.eval_batch), None
        else:
            scores, preds = evaluate(model, encoder, held, device, size=args.eval_batch)
        row = {"epoch": epoch, "loss": float(np.mean(losses)), "seconds": round(time.time() - started), **scores}
        if heldcard:  # reported only: the checkpoint is picked on the board-held split
            row["heldcard_loss"] = evaluate_loss(model, encoder, heldcard, device, size=args.eval_batch)["held_loss"]
        print(json.dumps(row), flush=True)
        log.write(json.dumps(row) + "\n")
        log.flush()
        if -scores["held_loss"] > best:
            best = -scores["held_loss"]
            torch.save(checkpoint(model, encoder.names, struct_names, vars(args)), os.path.join(args.out, "model.pt"))
            if preds is not None:
                with open(os.path.join(args.out, "pred.jsonl"), "w") as f:
                    f.writelines(json.dumps(p) + "\n" for p in preds)
    if args.fast_eval:
        from model import load
        best_model, best_enc = load(os.path.join(args.out, "model.pt"), db, device, text_emb=args.text_emb)
        scores, preds = evaluate(best_model, best_enc, held, device, size=args.eval_batch)
        print(json.dumps({"final_best": True, **scores}), flush=True)
        log.write(json.dumps({"final_best": True, **scores}) + "\n")
        log.flush()
        with open(os.path.join(args.out, "pred.jsonl"), "w") as f:
            f.writelines(json.dumps(p) + "\n" for p in preds)
    if heldcard:
        from model import load
        best_model, best_enc = load(os.path.join(args.out, "model.pt"), db, device, text_emb=args.text_emb)
        scores, preds = evaluate(best_model, best_enc, heldcard, device, size=args.eval_batch)
        print(json.dumps({"final_best": True, "heldcard": True, **scores}), flush=True)
        log.write(json.dumps({"final_best": True, "heldcard": True, **scores}) + "\n")
        log.flush()
        with open(os.path.join(args.out, "pred_heldcard.jsonl"), "w") as f:
            f.writelines(json.dumps(p) + "\n" for p in preds)
    print(f"best held-out loss {-best:.3f} -> {args.out}")


if __name__ == "__main__":
    main()
