"""Self-improvement on real S20 PvP: the model proposes, the simulator judges by real fights, the model learns the winners.

    python improve.py --data 'data/*.jsonl' --model runs/train/model.pt --out runs/improve \
        --sandbox <path/to/gamedata_or_sandbox> --db GameData_20261120.db \
        --objective versus --ghosts pool_s20_gains.jsonl --vs 16 --seeds 1 [--rounds 5] [--processes 32]

Each round, on the training lineups (held-out ones, split "held", are only measured):
  1. candidates: the model's beam (8 distinct canonical layouts), the answers kept so far (at first the label
     and its alts), the label itself, the player's own layout when the sample has one ("current"), and
     --mutations local neighbours of the current best answer (2026-12-06: first a hole fill and socket snaps from
     candidates.py when the lineup has a fillable hole / socket effects, then adjacent swaps, stash<->board swaps
     that fit, block shifts by one socket when socket effects make the offset matter; never more than --mutations),
     so the loop can leave the 10-second-dummy's habits behind; their sources are fill_hole / socket_snap / mutation;
  2. `place-rank --objective versus`: every candidate fights the same --vs same-day boards on the same seeds
     (common random numbers, set by the sample alone), score = win rate (a multiple of 1/fights);
  3. answers: layouts within --near-abs of the best win rate (default 0.03 < one fight in 16, i.e. ties).
     The previous leader stays first unless beaten by at least --switch-margin (default one fight), which
     damps the winner's curse of picking the max of ~30 noisy scores. If the best is 0 (every candidate lost
     every fight) the lineup keeps its previous answers: losing layouts are not taught;
  4. a few epochs on the answers.
Every scored candidate goes to scored_<round>.jsonl (for critic.py). Held-out lineups go to place-score.
--objective output keeps the old behaviour (output score, --near share of the best).
--objective strength (2026-12-05; needs a sandbox with place-rank strength, bin_s20_place_v3): the very fights of versus,
each scored continuously (a win 1, a loss 0.55 * share of the opponent's health taken + 0.25 * share of 30 s survived,
always below a win), so lineups where every candidate loses every fight are still ranked instead of keeping their old
answers. Defaults for it: --near-abs 0.01, --switch-margin half a fight (0.5 / (vs*seeds)); --win-hp/--loss-damage/
--loss-time/--time-ms pass other weights through to place-rank.
"""
import argparse
import glob
import json
import os
import subprocess

import numpy as np
import torch

from data import read, is_held, is_heldcard, layout_key, layout_actions, GAP, END
from candidates import valid, from_actions, fill_hole_variants, socket_snap_variants  # noqa: F401 (re-exported)
from model import load, checkpoint
from train import evaluate, evaluate_loss, loss_of, pointer_starts, tensors

DB = os.environ.get("BAZAAR_GAMEDATA", "")


def candidates(model, encoder, samples, device, size=512, width=8):
    """The model's distinct beam layouts per lineup."""
    model.eval()
    out = {}
    with torch.no_grad():
        for start in range(0, len(samples), size):
            chunk = samples[start:start + size]
            orders, logp, _ = model.beam(tensors(encoder.batch(chunk, trim=True), device), width=width)
            for n, s in enumerate(chunk):
                layouts = []
                for o, lp in zip(orders[n].cpu().numpy(), logp[n].cpu().numpy()):
                    if lp > -1e8:
                        try:
                            starts = pointer_starts(s, o)
                        except ValueError:
                            continue
                        if starts not in layouts:
                            layouts.append(starts)
                out[s["i"]] = layouts
    return out


def mutations(s, starts, count, rng, tags=None):
    """Up to count distinct valid neighbours of a layout (never more: the rank budget stays as it was). First the
    deterministic bad-case moves (candidates.py): one hole fill when a stashed item fits an empty unlocked run, and
    up to min(2, max(1, count // 2)) socket snaps when the lineup has socket effects; then, in the remaining slots,
    the shuffled adjacent swaps of fielded items, stash<->board swaps (respecting the unlocked cells), and moving the
    block one socket left/right (only matters with socket effects). tags: a list that receives each layout's source
    ("fill_hole", "socket_snap" or "mutation")."""
    actions = [a for a in layout_actions(s, starts) if a != END]
    out, seen = [], {layout_key(s, starts)}
    names = []

    def add(lay, name):
        if len(out) < count and lay is not None and valid(s, lay):
            key = layout_key(s, lay)
            if key not in seen:
                seen.add(key)
                out.append(lay)
                names.append(name)
                return True
        return False

    if count > 0:
        for lay in fill_hole_variants(s, starts, max_variants=1):
            add(lay, "fill_hole")
        if s.get("effects"):
            for lay in socket_snap_variants(s, starts, max_variants=min(2, max(1, count // 2))):
                add(lay, "socket_snap")
    items = [n for n, a in enumerate(actions) if a != GAP]
    stash = [k for k, at in enumerate(starts) if at < 0]
    moves = []
    for x, y in zip(items, items[1:]):
        if s["pieces"][actions[x]]["id"] != s["pieces"][actions[y]]["id"] or s["pieces"][actions[x]]["tier"] != s["pieces"][actions[y]]["tier"]:
            m = list(actions)
            m[x], m[y] = m[y], m[x]
            moves.append(m)
    for x in items:
        for k in stash:
            m = list(actions)
            m[x] = k
            moves.append(m)
    if s.get("effects"):
        moves.append([GAP] + actions)
        if actions and actions[0] == GAP:
            moves.append(actions[1:])
    rng.shuffle(moves)
    for m in moves:
        if len(out) >= count:
            break
        add(from_actions(s, m), "mutation")
    if tags is not None:
        tags.extend(names)
    return out


def rank(args, samples, layouts, work, salt=None):
    """place-rank over --processes shards (at most --max-concurrent running at once, each with --rank-threads);
    returns {i: (scores, wins, fights)}. salt: place-rank --salt (None: args.salt, else 0; benchmark.py's callers)."""
    if salt is None:
        salt = getattr(args, "salt", None)
        salt = 0 if salt is None else salt
    os.makedirs(work, exist_ok=True)
    rank_threads = getattr(args, "rank_threads", 1)
    max_conc = getattr(args, "max_concurrent", 0) or args.processes
    pending, outputs = [], []
    reused = 0
    for p in range(args.processes):
        part = [s for s in samples if s["i"] % args.processes == p]
        if not part:
            continue
        data, cand, out = (os.path.join(work, f"{name}_{p}.jsonl") for name in ("data", "cand", "rank"))
        outputs.append(out)
        # Reuse a completed shard from an earlier interrupted run if the candidate inputs are identical.
        cand_text = "".join(json.dumps({"i": s["i"], "candidates": layouts[s["i"]]}) + "\n" for s in part)
        if (os.path.exists(out) and os.path.exists(cand) and open(cand).read() == cand_text
                and sum(1 for _ in open(out)) == len(part)):
            reused += 1
            continue
        with open(data, "w") as f:
            f.writelines(json.dumps(s) + "\n" for s in part)
        with open(cand, "w") as f:
            f.write(cand_text)
        command = [args.sandbox, "place-rank", "--db", args.db, "--ghost-gains", "none", "--data", data, "--candidates", cand,
                   "--objective", args.objective, "--threads", str(rank_threads), "--out", out]
        if args.objective in ("versus", "strength"):
            command += ["--ghosts", args.ghosts, "--vs", str(args.vs), "--seeds", str(args.seeds), "--salt", str(salt)]
            for flag in ("win_hp", "loss_damage", "loss_time", "time_ms"):
                if getattr(args, flag, None) is not None:
                    command += ["--" + flag.replace("_", "-"), str(getattr(args, flag))]
        else:
            command += ["--seeds", str(args.seeds)]
        pending.append((command, out))
    if reused:
        print(f"[improve] reused {reused}/{len(outputs)} completed rank shards; running {len(pending)} (max_concurrent={max_conc}, threads={rank_threads})", flush=True)
    env = dict(os.environ)
    env.setdefault("DOTNET_ROOT", os.path.expanduser("~/.dotnet-sdk9"))
    env["DOTNET_PROCESSOR_COUNT"] = str(max(1, rank_threads))
    from concurrent.futures import ThreadPoolExecutor
    def _run_one(item):
        cmd, out = item
        rc = subprocess.run(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.STDOUT, env=env).returncode
        if rc != 0:
            raise RuntimeError(f"place-rank failed (rc={rc}) for {out}")
    if pending:
        with ThreadPoolExecutor(max_workers=min(max_conc, len(pending))) as ex:
            for _ in ex.map(_run_one, pending):
                pass
    scores = {}
    for out in outputs:
        with open(out) as f:
            for line in f:
                row = json.loads(line)
                scores[row["i"]] = (row["scores"], row.get("wins"), row.get("fights"))
    return scores


def choose(args, s, prev, row):
    """New answers for a lineup from its scored layouts [(score, layout)] (sorted best first), or None to keep prev."""
    best = row[0][0]
    if best <= 0:
        return None  # nothing won a fight (or scored): keep the previous teaching
    if args.objective in ("versus", "strength"):
        winners = [lay for sc, lay in row if sc >= best - args.near_abs - 1e-9]
        lead = next(((sc, lay) for sc, lay in row if layout_key(s, lay) == layout_key(s, prev[0])), None)
        if lead is not None and lead[0] >= best - args.switch_margin - 1e-9:
            winners = [lead[1]] + [lay for lay in winners if layout_key(s, lay) != layout_key(s, lead[1])]
        return winners
    return [lay for sc, lay in row if sc >= (1 - args.near) * best]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--data", required=True, help="glob of place-data JSONL files")
    parser.add_argument("--holdout-cards", default=None, help="place-data --heldcards-out file: drop training lineups holding those cards")
    parser.add_argument("--model", required=True, help="model.pt from train.py")
    parser.add_argument("--out", required=True)
    parser.add_argument("--sandbox", required=True)
    parser.add_argument("--db", default=DB)
    parser.add_argument("--objective", choices=("versus", "strength", "output"), default="versus")
    parser.add_argument("--win-hp", type=float, default=None, help="strength: a win scores 1 - W + W * health share (place-rank default 0)")
    parser.add_argument("--loss-damage", type=float, default=None, help="strength: weight of damage share on a loss (default 0.55)")
    parser.add_argument("--loss-time", type=float, default=None, help="strength: weight of survival-time share on a loss (default 0.25)")
    parser.add_argument("--time-ms", type=int, default=None, help="strength: survival time that counts in full (default 30000)")
    parser.add_argument("--ghosts", help="S20 pool (all boards; needed for versus and for place-score win rates)")
    parser.add_argument("--vs", type=int, default=16)
    parser.add_argument("--seeds", type=int, default=1)
    parser.add_argument("--salt", type=int, default=None,
                        help="place-rank --salt for every round (default: 1000 + round, never 0 nor the audit salts 2/3)")
    parser.add_argument("--rounds", type=int, default=5)
    parser.add_argument("--start-round", type=int, default=1, help="resume from model_{start_round-1}.pt and answers_{start_round-1}.json")
    parser.add_argument("--epochs", type=int, default=4, help="epochs per round")
    parser.add_argument("--mutations", type=int, default=6, help="local neighbours of the best answer per lineup")
    parser.add_argument("--width", type=int, default=8, help="beam width")
    parser.add_argument("--near", type=float, default=0.01, help="output objective: share of the best")
    parser.add_argument("--near-abs", type=float, default=None,
                        help="versus/strength: score distance to the best that still counts (default versus 0.03, strength 0.01)")
    parser.add_argument("--switch-margin", type=float, default=None,
                        help="versus: default one fight (1 / (vs*seeds)); strength: half a fight")
    parser.add_argument("--processes", type=int, default=32)
    parser.add_argument("--rank-threads", type=int, default=1, help="threads per place-rank process (reduces RAM vs many 1-thread procs)")
    parser.add_argument("--max-concurrent", type=int, default=0, help="max concurrent place-rank processes (0 = --processes)")
    parser.add_argument("--samples", type=int, default=0, help="use only the first N training lineups (0: all)")
    parser.add_argument("--lr", type=float, default=1e-4)
    parser.add_argument("--wd", type=float, default=0.01)
    parser.add_argument("--batch", type=int, default=256)
    parser.add_argument("--device", choices=("auto", "cpu", "cuda"), default="auto")
    parser.add_argument("--threads", type=int, default=4)
    parser.add_argument("--text-emb", default=None,
                        help="build_text_emb.py table (GUID-keyed): text-arm checkpoints need it; AST-only ones ignore it")
    parser.add_argument("--score-held", type=int, default=1, help="run place-score on held-out lineups each round")
    args = parser.parse_args()
    if args.objective in ("versus", "strength") and not args.ghosts:
        parser.error(f"--objective {args.objective} needs --ghosts")
    if args.near_abs is None:
        args.near_abs = 0.01 if args.objective == "strength" else 0.03
    if args.switch_margin is None:
        args.switch_margin = {"versus": 1.0, "strength": 0.5}.get(args.objective, 0.0) / (args.vs * args.seeds)
    torch.set_num_threads(args.threads)
    os.makedirs(args.out, exist_ok=True)
    device = ("cuda" if torch.cuda.is_available() else "cpu") if args.device == "auto" else args.device

    samples = [s for s in read(sorted(glob.glob(args.data)), args.holdout_cards) if s["score"] < 1e6]
    held = [s for s in samples if is_held(s) and not is_heldcard(s)]  # board-held: measured and place-scored
    heldcard = [s for s in samples if is_heldcard(s)]  # card-held: loss reported only (as train.py)
    train = {s["i"]: s for s in samples if not is_held(s)}
    if args.samples:
        train = dict(list(train.items())[:args.samples])
    init_model = os.path.join(args.out, f"model_{args.start_round - 1}.pt") if args.start_round > 1 else args.model
    model, encoder = load(init_model, args.db, device, text_emb=args.text_emb)
    saved = torch.load(init_model, map_location="cpu", weights_only=False)
    optimizer = torch.optim.AdamW(model.parameters(), lr=args.lr, weight_decay=args.wd)
    opt_prev = os.path.join(args.out, f"opt_{args.start_round - 1}.pt")
    if args.start_round > 1 and os.path.exists(opt_prev):
        optimizer.load_state_dict(torch.load(opt_prev, map_location=device, weights_only=False))
    ans_prev = os.path.join(args.out, f"answers_{args.start_round - 1}.json")
    if args.start_round > 1 and os.path.exists(ans_prev):
        answers = {int(k): v for k, v in json.loads(open(ans_prev).read()).items() if int(k) in train}
    else:
        answers = {i: [s["label"]] + [alt["starts"] for alt in s.get("alts", [])] for i, s in train.items()}
    log = open(os.path.join(args.out, "log.jsonl"), "a")
    rng = np.random.default_rng(args.start_round)

    for round_ in range(args.start_round, args.rounds + 1):
        proposed = candidates(model, encoder, list(train.values()), device, width=args.width)
        pool, source = {}, {}
        for i, s in train.items():
            pool[i], source[i] = [], []
            extra = [("label", s["label"])] + ([("human", s["current"])] if s.get("current") else [])
            extra += [("kept", lay) for lay in answers[i]] + [("beam", lay) for lay in proposed[i]]
            tags = []
            muts = mutations(s, answers[i][0], args.mutations, np.random.default_rng(round_ * 1_000_003 + i), tags)
            extra += list(zip(tags, muts))
            keys = set()
            for name, lay in extra:
                if len(lay) == len(s["pieces"]) and valid(s, lay) and layout_key(s, lay) not in keys:
                    keys.add(layout_key(s, lay))
                    pool[i].append(lay)
                    source[i].append(name)
        salt = args.salt if args.salt is not None else 1000 + round_
        scores = rank(args, list(train.values()), pool, os.path.join(args.out, f"work_{round_}"), salt=salt)
        stats = {"lineups": len(train), "kept_zero": 0, "changed": 0, "answers": 0, "label": [], "best": [], "human": [],
                 "best_from": {}}
        with open(os.path.join(args.out, f"scored_{round_}.jsonl"), "w") as f:
            for i, layouts in pool.items():
                sc, wins, fights = scores[i]
                row = sorted([(x, lay, src) for x, lay, src in zip(sc, layouts, source[i]) if x is not None], key=lambda r: -r[0])
                f.write(json.dumps({"i": i, "objective": args.objective, "layouts": [lay for _, lay, _ in row],
                                    "scores": [x for x, _, _ in row], "sources": [src for _, _, src in row], "fights": fights}) + "\n")
                if not row:
                    continue
                stats["label"].append(sc[0] or 0)
                stats["best"].append(row[0][0])
                if train[i].get("current"):
                    human = layout_key(train[i], train[i]["current"])
                    stats["human"].extend([x for x, lay, _ in row if layout_key(train[i], lay) == human][:1])
                stats["best_from"][row[0][2]] = stats["best_from"].get(row[0][2], 0) + 1
                new = choose(args, train[i], answers[i], [(x, lay) for x, lay, _ in row])
                if new is None:
                    stats["kept_zero"] += 1
                    continue
                stats["changed"] += layout_key(train[i], new[0]) != layout_key(train[i], answers[i][0])
                answers[i] = new
                stats["answers"] += len(new)
        taught = [dict(train[i], label=answers[i][0], alts=[{"starts": lay} for lay in answers[i][1:]]) for i in train]
        model.train()
        for _ in range(args.epochs):
            order = rng.permutation(len(taught))
            for start in range(0, len(order), args.batch):
                b = tensors(encoder.batch([taught[k] for k in order[start:start + args.batch]]), device)
                loss = loss_of(model, b)
                optimizer.zero_grad()
                loss.backward()
                torch.nn.utils.clip_grad_norm_(model.parameters(), 1.0)
                optimizer.step()
        model.eval()
        torch.save(checkpoint(model, encoder.names, saved["struct_names"], saved["args"], improve=vars(args), round=round_),
                   os.path.join(args.out, f"model_{round_}.pt"))
        torch.save(optimizer.state_dict(), os.path.join(args.out, f"opt_{round_}.pt"))
        with open(os.path.join(args.out, f"answers_{round_}.json"), "w") as f:
            json.dump({str(k): v for k, v in answers.items()}, f)
        row = {"round": round_, "objective": args.objective, "lineups": len(train), "salt": salt,
               "label score": float(np.mean(stats["label"])) if stats["label"] else None,
               "best found": float(np.mean(stats["best"])) if stats["best"] else None,
               "human score": float(np.mean(stats["human"])) if stats["human"] else None,
               "best from": stats["best_from"], "kept (best 0)": stats["kept_zero"], "leader changed": stats["changed"],
               "answers per lineup": stats["answers"] / max(1, len(train) - stats["kept_zero"])}
        if heldcard:  # reported only, never place-scored with the board-held split
            row["heldcard_loss"] = evaluate_loss(model, encoder, heldcard, device)["held_loss"]
        if held:
            held_scores, preds = evaluate(model, encoder, held, device)
            row.update({k: v for k, v in held_scores.items() if k != "cohorts"})
            pred_path = os.path.join(args.out, f"pred_{round_}.jsonl")
            with open(pred_path, "w") as f:
                f.writelines(json.dumps(p) + "\n" for p in preds)
            if args.score_held:
                held_path = os.path.join(args.out, "held.jsonl")
                with open(held_path, "w") as f:
                    f.writelines(json.dumps(s) + "\n" for s in held)
                score_threads = min(64, max(args.processes, args.processes * getattr(args, "rank_threads", 1)))
                command = [args.sandbox, "place-score", "--db", args.db, "--ghost-gains", "none", "--data", held_path,
                           "--pred", pred_path, "--threads", str(score_threads), "--out", os.path.join(args.out, f"scores_{round_}.jsonl")]
                if args.ghosts:
                    command += ["--ghosts", args.ghosts, "--vs", str(args.vs), "--seeds", str(args.seeds)]
                env = dict(os.environ)
                env.setdefault("DOTNET_ROOT", os.path.expanduser("~/.dotnet-sdk9"))
                env["DOTNET_PROCESSOR_COUNT"] = str(score_threads)
                row["place-score"] = subprocess.run(command, capture_output=True, text=True, env=env).stdout.strip().splitlines()[-3:]
        print(json.dumps(row, ensure_ascii=False), flush=True)
        log.write(json.dumps(row, ensure_ascii=False) + "\n")
        log.flush()


if __name__ == "__main__":
    main()
