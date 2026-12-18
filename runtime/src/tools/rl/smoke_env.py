"""Self-test for the training environment: starts env-server(s) through bazaar_env, prints the header the
policy is built from, plays random legal actions and reports throughput and finished runs.

    python smoke_env.py --processes 2 --envs 2 --hero Vanessa --split train --steps 200 \
        --db GameData.db --vocab-db vocab_19_2.db --env-extra '--eval-from 2026-12-06'

Use it before a training run: it shows whether the sandbox, GameData and ghost pool load, how many
records come back per step, and the step rate (the environment, not the GPU, is usually the bottleneck).
"""
import argparse
import os
import sys
import time

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
if HERE not in sys.path:
    sys.path.insert(0, HERE)

import train_lib as tl  # noqa: E402


def parse_args(argv=None):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    tl.add_env_args(p)
    p.add_argument("--steps", type=int, default=200, help="decisions per env slot")
    args = p.parse_args(argv)
    args.env_extra_list = tl.split_extra(args.env_extra)
    return args


def main(argv=None):
    args = parse_args(argv)
    tl.set_env_vars(args.env_set)
    t0 = time.time()
    env = tl.make_env(args)
    print(f"env up in {time.time() - t0:.1f}s: {env.num_envs} runs, record_bytes={env.dtype.itemsize}", flush=True)
    print("header:", {k: env.header[k] for k in ("G", "E", "F", "O", "XE", "XR", "XC", "X", "PL", "PK", "W",
                                                 "vocab", "record_bytes", "hero", "split")
                      if k in env.header}, flush=True)
    obs = env.reset()
    rng = np.random.default_rng(args.seed)
    t0 = time.time()
    episodes = []
    for step in range(args.steps):
        acts = np.zeros(len(obs), dtype=np.int32)
        for i, mask in enumerate(obs["mask"]):
            legal = np.flatnonzero(mask)
            acts[i] = rng.choice(legal) if len(legal) else 0
        nxt = env.step(acts)
        for r in np.nonzero(nxt["done"])[0]:
            episodes.append((int(nxt["ep_wins"][r]), int(nxt["ep_losses"][r]), int(nxt["ep_days"][r])))
        obs = nxt
        if (step + 1) % 50 == 0:
            print(f"  step {step + 1}: {len(obs)} runs, legal options {int(obs['mask'].sum())}, "
                  f"mean reward {float(obs['reward'].mean()):.3f}, episodes done {len(episodes)}", flush=True)
    elapsed = time.time() - t0
    print(f"{args.steps} decisions x {len(obs)} runs = {args.steps * len(obs)} transitions in {elapsed:.1f}s "
          f"({args.steps * len(obs) / max(1e-9, elapsed):.0f} decisions/s)", flush=True)
    if episodes:
        wins = [e[0] for e in episodes]
        print(f"finished runs: {len(episodes)}, mean wins {np.mean(wins):.2f}, max wins {max(wins)}", flush=True)
    env.close()


if __name__ == "__main__":
    main()
