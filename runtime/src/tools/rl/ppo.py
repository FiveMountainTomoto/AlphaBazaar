"""PPO trainer for AlphaBazaar's Policy on env-server records (the main training pipeline).

The original project's ppo.py is not part of the public release; this is a complete reimplementation on
top of the shipped pieces: bazaar_env.py (BazaarVecEnv), model.py (Policy) and the sandbox env-server.
Where the comments in model.py / bazaar_env.py mention an experiment whose exact constants were never
published, the choice made here is marked "our choice" and exposed as a flag.

    python ppo.py --db GameData.db --vocab-db vocab_19_2.db --struct-db client_GameData.db \
        --processes 8 --envs 4 --hero Vanessa --shaping 0.05 \
        --steps 2000000 --rollout 128 --minibatch 512 --epochs 4 --lr 3e-4 --device cuda --amp bf16 \
        --out runs/ppo_v0 --export-dir runs/ppo_v0/deploy

Record semantics (EnvServer.cs): one row per decision. env.step(actions) returns the next decision record
with reward/done of the transition just taken; done=1 carries the finished run's totals (ep_wins, ...)
and the record already shows the next run's first decision (auto reset), so the bootstrap value there
is 0. Rewards are +1 per PvP win plus optional potential shaping beta*(Phi'-Phi) (env-server --shaping).

Our choices (all flags): return-bin auxiliary weight (--return-aux-weight 0.05); the after-critic
advantage mixing formula (--after-lambda 0: A += lambda*(Q(s,a) - V(s))); after-value MSE weight
(--after-value-weight 0); after-return auxiliary weight (--after-aux-weight 0); AdamW with a constant lr;
per-rollout advantage normalisation; gamma/lam defaults 1.0/0.95 (gamma=1: the return is the run's PvP
wins, GAE's lambda carries credit across the episode's thousands of decisions).
"""
import argparse
import collections
import json
import os
import sys
import time

import numpy as np
import torch
import torch.nn.functional as F

HERE = os.path.dirname(os.path.abspath(__file__))
if HERE not in sys.path:
    sys.path.insert(0, HERE)

import model as policy_model  # noqa: E402
import train_lib as tl  # noqa: E402


def masked_log_softmax(logits, mask):
    return F.log_softmax(logits.float().masked_fill(mask == 0, -1e9), dim=-1)


@torch.no_grad()
def actor(policy, obs, device, amp, sample=True, want_q=False, want_return=False):
    """One decision per env row: action, log-prob, value and (optional) Q(s, a) of the sampled action."""
    b = policy_model.to_tensors(obs, device)
    policy.want_return_logits = bool(want_return and policy.return_head is not None)
    policy.want_q = bool(want_q and policy.after is not None)
    policy.after_return_actions = None
    with torch.autocast(device_type=device.type, dtype=torch.bfloat16, enabled=amp):
        logits, value = policy(b)
    logp_all = masked_log_softmax(logits, b["mask"])
    if sample:
        action = torch.multinomial(logp_all.exp(), 1).squeeze(1)
    else:
        action = logits.float().argmax(1)
    logp = logp_all.gather(1, action[:, None]).squeeze(1)
    q = None
    if policy.q is not None:
        q = policy.q.gather(1, action[:, None]).squeeze(1)
    return (action.cpu().numpy(), logp.cpu().numpy(), value.float().cpu().numpy(),
            None if q is None else q.cpu().numpy())


@torch.no_grad()
def value_of(policy, obs, device, amp):
    b = policy_model.to_tensors(obs, device)
    policy.want_return_logits = False
    policy.want_q = False
    policy.after_return_actions = None
    with torch.autocast(device_type=device.type, dtype=torch.bfloat16, enabled=amp):
        _, value = policy(b)
    return value.float().cpu().numpy()


def collect(env, policy, device, amp, rollout, args):
    """Rollout of `rollout` decisions on every env slot; GAE per slot (done=1 ends credit: the next row
    is a new episode's first decision). Records, actions, log-probs, advantages and value targets flatten
    in the same t-major order."""
    n = env.num_envs
    obs = env.reset()
    T = rollout
    recs = [None] * T
    actions = np.zeros((T, n), np.int64)
    logps = np.zeros((T, n), np.float32)
    values = np.zeros((T, n), np.float32)
    rewards = np.zeros((T, n), np.float32)
    dones = np.zeros((T, n), np.float32)
    qs = np.zeros((T, n), np.float32) if args.after_lambda > 0 else None
    episodes = collections.deque(maxlen=100)
    want_q = args.after_lambda > 0 or args.after_value_weight > 0
    for t in range(T):
        recs[t] = obs
        a, lp, v, q = actor(policy, obs, device, amp, sample=True, want_q=want_q)
        actions[t], logps[t], values[t] = a, lp, v
        if qs is not None and q is not None:
            qs[t] = q
        nxt = env.step(a.astype(np.int32))
        rewards[t] = nxt["reward"]
        dones[t] = nxt["done"].astype(np.float32)
        for r in np.nonzero(nxt["done"])[0]:
            episodes.append({"wins": int(nxt["ep_wins"][r]), "losses": int(nxt["ep_losses"][r]),
                             "days": int(nxt["ep_days"][r])})
        obs = nxt
    last_v = value_of(policy, obs, device, amp)
    adv = np.zeros((T, n), np.float32)
    running = np.zeros(n, np.float32)
    for t in reversed(range(T)):
        nonterm = 1.0 - dones[t]
        next_v = last_v if t == T - 1 else values[t + 1]
        delta = rewards[t] + args.gamma * next_v * nonterm - values[t]
        running = delta + args.gamma * args.lam * nonterm * running
        adv[t] = running
    if qs is not None:
        adv = adv + args.after_lambda * (qs - values)  # our choice of the exp-179 mixing
    ret = adv + values
    return {"records": np.concatenate(recs), "actions": actions.reshape(-1), "logp": logps.reshape(-1),
            "values": values.reshape(-1), "adv": adv.reshape(-1), "ret": ret.reshape(-1),
            "episodes": list(episodes), "n": T * n}


def parse_args(argv=None):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    tl.add_env_args(p)
    tl.add_card_args(p)
    p.add_argument("--device", default="cuda" if torch.cuda.is_available() else "cpu")
    p.add_argument("--amp", default="off", choices=("off", "bf16"))
    p.add_argument("--out", default="runs/ppo", help="checkpoints, log.jsonl, eval.jsonl")
    p.add_argument("--export-dir", default=None, help="model.pt + policy_config.json for deployment (default: OUT/deploy)")
    p.add_argument("--init-from", default=None,
                   help="weights to start from: our checkpoint or a plain model.pt (+ --config); a checkpoint brings its config")
    p.add_argument("--resume", default=None, help="our checkpoint: weights + optimizer + step, training continues")
    p.add_argument("--freeze-cards", action="store_true", help="freeze the pretrained card encoder and lineup reader")
    p.add_argument("--no-pool-table", action="store_true", help="disable exp-130's no-grad pool table for the learner")
    p.add_argument("--card-struct", action="store_true", help="only print the card tables built from --struct-db/--vocab-db and exit")
    p.add_argument("--steps", type=int, default=1_000_000, help="total decisions to collect across all envs")
    p.add_argument("--rollout", type=int, default=128, help="decisions per env per update")
    p.add_argument("--epochs", type=int, default=4, help="optimiser passes over one rollout")
    p.add_argument("--minibatch", type=int, default=512)
    p.add_argument("--lr", type=float, default=3e-4)
    p.add_argument("--weight-decay", type=float, default=0.0)
    p.add_argument("--gamma", type=float, default=1.0)
    p.add_argument("--lam", type=float, default=0.95)
    p.add_argument("--clip", type=float, default=0.2)
    p.add_argument("--ent-coef", type=float, default=0.01)
    p.add_argument("--vf-coef", type=float, default=0.5)
    p.add_argument("--max-grad-norm", type=float, default=1.0)
    p.add_argument("--return-aux-weight", type=float, default=0.05, help="51-bin return classifier (Policy.return_head)")
    p.add_argument("--after-lambda", type=float, default=0.0, help="mix (Q(s,a)-V(s)) into the advantages")
    p.add_argument("--after-value-weight", type=float, default=0.0, help="MSE of Q(s,a) to the value target")
    p.add_argument("--after-aux-weight", type=float, default=0.0, help="51-bin classifier on the chosen option (after_return_head)")
    p.add_argument("--save-every", type=int, default=10, help="updates between checkpoints (0: only at the end)")
    p.add_argument("--log-every", type=int, default=1, help="updates between log lines")
    p.add_argument("--eval-every", type=int, default=0, help="updates between eval-split evaluations (0: off)")
    p.add_argument("--eval-runs", type=int, default=16, help="episodes per evaluation")
    args = p.parse_args(argv)
    args.amp = args.amp == "bf16"
    args.env_extra_list = tl.split_extra(args.env_extra)
    return args


def update(policy, optimizer, data, args, device, step):
    """PPO epochs over one rollout; returns averaged stats."""
    n = len(data["actions"])
    adv = data["adv"].astype(np.float64)
    adv = ((adv - adv.mean()) / (adv.std() + 1e-8)).astype(np.float32)
    ret_all = torch.as_tensor(data["ret"], dtype=torch.float32, device=device)
    old_logp = torch.as_tensor(data["logp"], dtype=torch.float32, device=device)
    actions = torch.as_tensor(data["actions"], dtype=torch.long, device=device)
    bins = int(getattr(policy, "return_bins", 0) or 0)
    ret_targets = tl.return_bin_target(ret_all / 10.0, bins=bins) if bins else None
    stats = collections.defaultdict(float)
    batches = 0
    for _epoch in range(args.epochs):
        perm = torch.randperm(n).numpy()
        for start in range(0, n, args.minibatch):
            idx = perm[start:start + args.minibatch]
            if len(idx) < 2:
                continue
            b = policy_model.to_tensors(data["records"][idx], device)
            a_mb = actions[idx]
            policy.after_return_actions = (
                a_mb if args.after_aux_weight > 0 and policy.after_return_head is not None else None)
            policy.want_return_logits = bool(args.return_aux_weight > 0 and policy.return_head is not None)
            policy.want_q = bool(args.after_value_weight > 0 and policy.after is not None)
            with torch.autocast(device_type=device.type, dtype=torch.bfloat16, enabled=args.amp):
                logits, value = policy(b)
            logits, value = logits.float(), value.float()
            logp_all = masked_log_softmax(logits, b["mask"])
            logp = logp_all.gather(1, a_mb[:, None]).squeeze(1)
            ratio = (logp - old_logp[idx]).exp()
            adv_mb = torch.as_tensor(adv[idx], dtype=torch.float32, device=device)
            surrogate = torch.min(ratio * adv_mb, ratio.clamp(1 - args.clip, 1 + args.clip) * adv_mb)
            pg_loss = -surrogate.mean()
            probs = logp_all.exp()
            entropy = -(probs * logp_all).sum(-1).mean()
            ret_mb = ret_all[idx]
            v_loss = 0.5 * ((value - ret_mb) ** 2).mean()
            loss = pg_loss - args.ent_coef * entropy + args.vf_coef * v_loss
            if policy.want_return_logits and policy.return_logits is not None and ret_targets is not None:
                aux = -(ret_targets[idx] * F.log_softmax(policy.return_logits.float(), -1)).sum(-1).mean()
                loss = loss + args.return_aux_weight * aux
                stats["aux_return"] += aux.detach().item()
            if policy.after_return_logits is not None and args.after_aux_weight > 0 and ret_targets is not None:
                aux = -(ret_targets[idx] * F.log_softmax(policy.after_return_logits.float(), -1)).sum(-1).mean()
                loss = loss + args.after_aux_weight * aux
                stats["aux_after_return"] += aux.detach().item()
            if policy.want_q and policy.q is not None and args.after_value_weight > 0:
                q_taken = policy.q.gather(1, a_mb[:, None]).squeeze(1)
                q_loss = 0.5 * ((q_taken - ret_mb) ** 2).mean()
                loss = loss + args.after_value_weight * q_loss
                stats["q_value"] += q_loss.detach().item()
            optimizer.zero_grad(set_to_none=True)
            loss.backward()
            if args.max_grad_norm > 0:
                torch.nn.utils.clip_grad_norm_(policy.parameters(), args.max_grad_norm)
            optimizer.step()
            if getattr(policy, "pool_table", None) is not None:
                tl.refresh_pool_table(policy, device)
            with torch.no_grad():
                logratio = logp - old_logp[idx]
                approx_kl = ((ratio - 1) - logratio).mean().item()
                clipfrac = ((ratio - 1).abs() > args.clip).float().mean().item()
            stats["pg"] += pg_loss.detach().item()
            stats["v"] += v_loss.detach().item()
            stats["ent"] += entropy.detach().item()
            stats["kl"] += approx_kl
            stats["clipfrac"] += clipfrac
            batches += 1
    return {k: v / max(1, batches) for k, v in stats.items()}


def main(argv=None):
    args = parse_args(argv)
    tl.set_env_vars(args.env_set)  # BAZAAR_PHI/POOLS/TARGETS/... are read when bazaar_env is imported
    if args.device.startswith("cuda") and not torch.cuda.is_available():
        raise SystemExit("--device cuda but torch.cuda.is_available() is False")
    device = torch.device(args.device)
    torch.manual_seed(args.seed)
    np.random.seed(args.seed)
    os.makedirs(args.out, exist_ok=True)
    export_dir = args.export_dir or os.path.join(args.out, "deploy")

    struct_db = args.struct_db or args.db
    vocab_db = args.vocab_db or args.db
    tables = None
    if struct_db and vocab_db:
        t0 = time.time()
        tables = tl.build_card_tables(struct_db, vocab_db)
        print(f"card tables: idx {tables[0].shape} num {tables[1].shape} names {len(tables[2])} "
              f"({time.time() - t0:.1f}s)", flush=True)
    if args.card_struct:
        return

    env = tl.make_env(args)
    header = env.header
    print("env:", {k: header[k] for k in ("G", "E", "F", "O", "vocab", "record_bytes", "decision_kinds",
                                         "option_kinds", "hero", "split") if k in header}, flush=True)
    if tables is not None and len(tables[2]) + 1 != int(header["vocab"]):
        raise SystemExit(f"card tables have {len(tables[2]) + 1} rows but the env vocabulary is {header['vocab']}: "
                         "--vocab-db/--struct-db do not belong together")

    state, config, start_step, opt_state = None, None, 0, None
    path = args.resume or args.init_from
    if path:
        state, ckpt_cfg, ckpt_step, ckpt_opt, ckpt_header = tl.load_checkpoint(path)
        config = ckpt_cfg
        if args.resume:
            start_step, opt_state = ckpt_step, ckpt_opt
        if ckpt_header:
            for key in ("vocab", "record_bytes"):
                if key in ckpt_header and ckpt_header[key] != header.get(key):
                    raise SystemExit(f"checkpoint header {key}={ckpt_header[key]} != env {header.get(key)}: "
                                     "different vocabulary or GameData")
    if args.config:
        with open(args.config, encoding="utf-8") as f:
            config = json.load(f)
    elif config is None:
        if tables is None:
            raise SystemExit("no --config given and no --db/--vocab-db/--struct-db to build card_struct from")
        config = tl.default_policy_config(header, tables)

    policy, config = tl.make_policy(header, config, tables, str(device), init_state=state)
    if args.freeze_cards:
        policy.freeze_cards(True)
    if not args.no_pool_table and getattr(policy, "PK", 0) and getattr(policy, "cards", None) is not None:
        tl.refresh_pool_table(policy, device)
    else:
        policy.pool_table = None
    policy.train()
    print(f"policy: {sum(p.numel() for p in policy.parameters()):,} params; config: { {k: config[k] for k in config if k != 'card_struct'} }; "
          f"card_struct={config.get('card_struct')}; device={device}", flush=True)

    optimizer = torch.optim.AdamW(policy.parameters(), lr=args.lr, weight_decay=args.weight_decay)
    if opt_state is not None and args.resume:
        optimizer.load_state_dict(opt_state)
    log_path = os.path.join(args.out, "log.jsonl")
    step, update_i = start_step, 0
    t_start = time.time()
    try:
        while step < args.steps:
            t0 = time.time()
            data = collect(env, policy, device, args.amp, args.rollout, args)
            stats = update(policy, optimizer, data, args, device, step)
            step += data["n"]
            update_i += 1
            eps = data["episodes"]
            row = {"update": update_i, "step": step, "seconds": round(time.time() - t0, 1),
                   "sps": round(data["n"] / max(1e-9, time.time() - t0), 1),
                   "ret_mean": round(float(data["ret"].mean()), 4),
                   **{k: round(float(v), 5) for k, v in stats.items()},
                   "episodes": len(eps),
                   "ep_wins": round(float(np.mean([e["wins"] for e in eps])), 2) if eps else None,
                   "ep_losses": round(float(np.mean([e["losses"] for e in eps])), 2) if eps else None,
                   "ep_days": round(float(np.mean([e["days"] for e in eps])), 2) if eps else None}
            with open(log_path, "a", encoding="utf-8") as f:
                f.write(json.dumps(row) + "\n")
            if update_i % max(1, args.log_every) == 0:
                print(json.dumps(row), flush=True)
            if args.save_every and update_i % args.save_every == 0:
                tl.save_checkpoint(os.path.join(args.out, f"ckpt_{step}.pt"), policy, config, header, step, optimizer)
                tl.export_policy(export_dir, policy, config)
            if args.eval_every and args.eval_runs and update_i % args.eval_every == 0:
                import evaluate as ev  # noqa: PLC0415
                result = ev.run_eval(policy, header, args, device, runs=args.eval_runs)
                with open(os.path.join(args.out, "eval.jsonl"), "a", encoding="utf-8") as f:
                    f.write(json.dumps({"update": update_i, "step": step, "eval": result}) + "\n")
                print("eval:", json.dumps(result), flush=True)
                policy.train()
        tl.save_checkpoint(os.path.join(args.out, f"ckpt_{step}.pt"), policy, config, header, step, optimizer)
        tl.export_policy(export_dir, policy, config)
        print(f"done: {step} decisions in {time.time() - t_start:.0f}s -> {args.out} (deployable model in {export_dir})",
              flush=True)
    finally:
        env.close()


if __name__ == "__main__":
    main()

