"""Greedy evaluation of a trained Policy on the eval split of the ghost pool (the frozen-evaluation side).

    python evaluate.py --checkpoint runs/ppo/ckpt_1000000.pt \
        --db GameData.db --vocab-db vocab_19_2.db --struct-db client_GameData.db \
        --processes 4 --envs 4 --hero Vanessa --runs 64 --env-extra '--eval-from 2026-12-06'

--checkpoint: our training checkpoint (brings its config), or a plain model.pt of a deployment with
--config policy_config.json. The eval environment is BazaarVecEnv(split="eval", shaping=0, midgame_own=0):
held-out ghosts (on/after --eval-from), every run starts on day 1, no shaping. Actions are greedy masked
argmax (what bridge.Champion does live). --random picks a uniformly random legal option (baseline).

Metrics come from the finished run's totals in the done=1 record (EnvServer.cs): mean victories, 10-win
rate, mean losses, mean days, and wins/(wins+losses) as a PvP proxy (the record has no per-fight table).
"""
import argparse
import json
import os
import sys
import time

import numpy as np
import torch

HERE = os.path.dirname(os.path.abspath(__file__))
if HERE not in sys.path:
    sys.path.insert(0, HERE)

import model as policy_model  # noqa: E402
import train_lib as tl  # noqa: E402


@torch.no_grad()
def greedy_actions(policy, obs, device, amp):
    b = policy_model.to_tensors(obs, device)
    policy.want_return_logits = False
    policy.want_q = False
    policy.after_return_actions = None
    with torch.autocast(device_type=device.type, dtype=torch.bfloat16, enabled=amp):
        logits, _ = policy(b)
    return logits.float().masked_fill(b["mask"] == 0, -1e9).argmax(1).cpu().numpy()


def random_actions(obs, rng):
    out = np.zeros(len(obs), dtype=np.int32)
    for i, mask in enumerate(obs["mask"]):
        legal = np.flatnonzero(mask)
        out[i] = rng.choice(legal) if len(legal) else 0
    return out


def run_eval(policy, header, args, device, runs, env=None):
    """Play `runs` episodes (split=eval) and return the summary dict. policy may be None with args.random."""
    own_env = env is None
    if env is None:
        env = tl.make_env(args, split="eval", shaping=0.0, midgame_own=0.0)
        if header is None:
            header = env.header
    was_training = policy is not None and policy.training
    if policy is not None:
        policy.eval()
    rng = np.random.default_rng(getattr(args, "seed", 1) + 7919)
    limit = int(getattr(args, "max_steps", 400_000) or 400_000)
    results, steps = [], 0
    obs = env.reset()
    t0 = time.time()
    try:
        while len(results) < runs and steps < limit:
            acts = (random_actions(obs, rng) if getattr(args, "random", False)
                    else greedy_actions(policy, obs, device, args.amp))
            nxt = env.step(np.asarray(acts, dtype=np.int32))
            steps += len(obs)
            for r in np.nonzero(nxt["done"])[0]:
                results.append({"wins": int(nxt["ep_wins"][r]), "losses": int(nxt["ep_losses"][r]),
                                "days": int(nxt["ep_days"][r])})
                if len(results) >= runs:
                    break
            obs = nxt
    finally:
        if policy is not None and was_training:
            policy.train()
        if own_env:
            env.close()
    wins = np.array([r["wins"] for r in results], dtype=np.float64) if results else np.zeros(0)
    losses = np.array([r["losses"] for r in results], dtype=np.float64) if results else np.zeros(0)
    days = np.array([r["days"] for r in results], dtype=np.float64) if results else np.zeros(0)
    total = wins + losses
    return {
        "runs": len(results), "steps": int(steps), "seconds": round(time.time() - t0, 1),
        "hero": getattr(args, "hero", None), "random": bool(getattr(args, "random", False)),
        "mean_wins": round(float(wins.mean()), 3) if len(wins) else None,
        "win10_rate": round(float((wins >= 10).mean()), 3) if len(wins) else None,
        "mean_losses": round(float(losses.mean()), 3) if len(losses) else None,
        "mean_days": round(float(days.mean()), 3) if len(days) else None,
        "pvp_proxy": round(float((wins / np.maximum(1.0, total)).mean()), 3) if len(wins) else None,
        "wins_hist": {str(k): int((wins == k).sum()) for k in range(0, 11)} if len(wins) else {},
    }


def parse_args(argv=None):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    tl.add_env_args(p)
    tl.add_card_args(p)
    p.add_argument("--checkpoint", default=None,
                   help="our training checkpoint, or a plain model.pt (+ --config); omit with --random")
    p.add_argument("--runs", type=int, default=64, help="finished episodes to collect")
    p.add_argument("--max-steps", type=int, default=400_000, help="decisions cap across all envs")
    p.add_argument("--random", action="store_true", help="random legal actions instead of the policy (baseline)")
    p.add_argument("--device", default="cuda" if torch.cuda.is_available() else "cpu")
    p.add_argument("--amp", default="off", choices=("off", "bf16"))
    p.add_argument("--out", default=None, help="write the summary JSON here")
    args = p.parse_args(argv)
    args.amp = args.amp == "bf16"
    args.env_extra_list = tl.split_extra(args.env_extra)
    return args


def main(argv=None):
    args = parse_args(argv)
    tl.set_env_vars(args.env_set)
    device = torch.device(args.device)
    struct_db = args.struct_db or args.db
    vocab_db = args.vocab_db or args.db
    tables = tl.build_card_tables(struct_db, vocab_db) if struct_db and vocab_db else None

    env = tl.make_env(args, split="eval", shaping=0.0, midgame_own=0.0)
    header = env.header
    print("env:", {k: header[k] for k in ("G", "E", "F", "O", "vocab", "record_bytes", "hero", "split")
                   if k in header}, flush=True)

    policy = None
    if not args.random:
        if not args.checkpoint:
            raise SystemExit("--checkpoint (or --random for the baseline)")
        state, config, _step, _opt, ckpt_header = tl.load_checkpoint(args.checkpoint)
        if args.config:
            with open(args.config, encoding="utf-8") as f:
                config = json.load(f)
        if config is None:
            raise SystemExit("this checkpoint carries no config: pass its policy_config.json as --config")
        if ckpt_header:
            for key in ("vocab", "record_bytes"):
                if key in ckpt_header and ckpt_header[key] != header.get(key):
                    raise SystemExit(f"checkpoint header {key}={ckpt_header[key]} != env {header.get(key)}")
        policy, config = tl.make_policy(header, config, tables, str(device), init_state=state)
        policy.eval()
        print(f"policy: {sum(p.numel() for p in policy.parameters()):,} params; card_struct={config.get('card_struct')}",
              flush=True)

    summary = run_eval(policy, header, args, device, runs=args.runs, env=env)
    print(json.dumps(summary, ensure_ascii=False), flush=True)
    if args.out:
        os.makedirs(os.path.dirname(os.path.abspath(args.out)), exist_ok=True)
        with open(args.out, "w", encoding="utf-8") as f:
            json.dump(summary, f, indent=1)


if __name__ == "__main__":
    main()
