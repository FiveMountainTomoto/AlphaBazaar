"""Shared pieces for the RL training side (ppo.py, evaluate.py, smoke_env.py).

The public release shipped the environment (bazaar_env.py + sandbox env-server), the policy definition
(model.py) and the inference bridge, but not the trainer. This module holds what both the trainer and
the evaluator need:

  * card structure tables (card_struct.build, with the vocabulary db of env-server) and filling them
    into a Policy (PlacementCardEncoder's idx/num buffers, or the G2 struct_idx/struct_num);
  * policy construction from a config + optional initial weights (a training checkpoint, or the plain
    state dict of the published model.pt with its policy_config.json);
  * checkpoint save/load and export of a deployable model.pt + policy_config.json (the pair bridge.py's
    Champion and the live HUD load);
  * the return-bin target for Policy.return_head (training-only auxiliary classifier, 51 bins).

Nothing here is specific to one platform; paths come from the caller.
"""
import json
import os
import sys

import numpy as np
import torch

HERE = os.path.dirname(os.path.abspath(__file__))
if HERE not in sys.path:
    sys.path.insert(0, HERE)

import model as policy_model  # noqa: E402  (runtime/src/tools/rl/model.py)

CHECKPOINT_FORMAT = "alphabazaar-rl-ckpt-v1"

# The published policy_config.json (AlphaBazaar v0.1, d=256, 3 layers, G2a card encoder + placement
# lineup reader, positions, after critic, return bins, conditional pool, stage actor, input masks,
# factorized actions, patch embedding). card_struct is filled from the GameData the caller passes.
PUBLIC_POLICY_CONFIG = {
    "card_dim": 128, "card_encoder": "placement", "split": True, "positions": True, "board_context": True,
    "after_critic": True, "return_bins": 51, "conditional_pool": True, "stage_actor": True, "v3_context": True,
    "input_masks": True, "factorized_actions": True, "patch_embedding": True, "d": 256, "layers": 3, "heads": 4,
}


# --- environment -------------------------------------------------------------------------------------
def set_env_vars(pairs):
    """Apply KEY=VALUE settings (BAZAAR_PHI, BAZAAR_POOLS, BAZAAR_TARGETS, BAZAAR_MIDGAME_OWN, ...) before
    bazaar_env is imported: it reads them at import time."""
    for pair in pairs or []:
        key, _, value = pair.partition("=")
        if key:
            os.environ[key.strip()] = value.strip()


def split_extra(text):
    """--env-extra '--midgame-own 0.3 --sell-targets' -> list of args (simple whitespace split)."""
    return text.split() if text else []


def make_env(args, split=None, shaping=None, midgame_own="default"):
    """A BazaarVecEnv wired from the common CLI flags (see add_env_args). Imports bazaar_env lazily so
    env switches (set_env_vars) are in place first."""
    import bazaar_env  # noqa: PLC0415

    extra = list(getattr(args, "env_extra_list", None) or split_extra(getattr(args, "env_extra", "")))
    for flag, value in (("--db", getattr(args, "db", None)), ("--vocab-db", getattr(args, "vocab_db", None))):
        if value and flag not in extra:
            extra += [flag, value]
    midgame = getattr(args, "midgame_own", None) if midgame_own == "default" else midgame_own
    return bazaar_env.BazaarVecEnv(
        processes=args.processes, envs_per_process=args.envs, hero=args.hero, split=split or args.split,
        seed=args.seed, shaping=float(args.shaping if shaping is None else shaping), extra=tuple(extra),
        midgame_own=midgame, watchdog=float(getattr(args, "watchdog", 0) or 0))


# --- card structure tables ---------------------------------------------------------------------------
def build_card_tables(struct_db, vocab_db):
    """(idx, num, names) for the policy's card encoder.

    struct_db: the GameData whose cards give the structure tokens (min-count 3, as the placement model).
    vocab_db: the GameData env-server numbers the vocabulary from (--vocab-db); ids are its sorted
    card+monster Guids, 1-based. With the released data: struct_db = the Dec 2 client GameData and
    vocab_db = vocab_19_2.db gives the 538 structure ids of the published policy_config.json."""
    import card_tags  # noqa: PLC0415
    import card_struct  # noqa: PLC0415

    card_tags.vocab_db = lambda: vocab_db  # build() asks card_tags for env-server's vocabulary order
    idx, num, names = card_struct.build(struct_db)
    return idx, num, names


def fill_card_tables(policy, idx, num):
    """Copy the card tables into the policy's encoder (PlacementCardEncoder: idx/num; G2: struct_idx/num)."""
    if getattr(policy, "cards", None) is not None and hasattr(policy.cards, "idx"):
        if tuple(policy.cards.idx.shape) != tuple(idx.shape) or tuple(policy.cards.num.shape) != tuple(num.shape):
            raise ValueError(f"card tables {idx.shape}/{num.shape} do not fit the encoder "
                             f"{tuple(policy.cards.idx.shape)}/{tuple(policy.cards.num.shape)}")
        with torch.no_grad():
            policy.cards.idx.copy_(torch.as_tensor(idx, dtype=torch.long))
            policy.cards.num.copy_(torch.as_tensor(num, dtype=torch.float32))
    elif hasattr(policy, "struct_idx"):
        if tuple(policy.struct_idx.shape) != tuple(idx.shape) or tuple(policy.struct_num.shape) != tuple(num.shape):
            raise ValueError(f"card tables {idx.shape}/{num.shape} do not fit struct_idx/struct_num "
                             f"{tuple(policy.struct_idx.shape)}/{tuple(policy.struct_num.shape)}")
        policy.set_card_struct(idx, num)
    else:
        raise ValueError("this policy has no card-struct encoder (card_struct / card_encoder)")


# --- CLI flags shared by the training scripts --------------------------------------------------------
def add_env_args(parser):
    parser.add_argument("--processes", type=int, default=4, help="env-server processes (about one per CPU core)")
    parser.add_argument("--envs", type=int, default=4, help="runs hosted per env-server process")
    parser.add_argument("--hero", default="Vanessa", help="player hero: Dooley, Hero8, Jules, Karnok, Mak, Pygmalien, Stelle, Vanessa")
    parser.add_argument("--split", default="train", choices=("train", "eval", "all"))
    parser.add_argument("--seed", type=int, default=1)
    parser.add_argument("--shaping", type=float, default=0.0, help="reward potential shaping beta (beta * (Phi' - Phi))")
    parser.add_argument("--midgame-own", type=float, default=None,
                        help="overrides BAZAAR_MIDGAME_OWN (bazaar_env default 0.3 on split=train, 0 on eval)")
    parser.add_argument("--db", default=None, help="GameData the env-server rules run on (passed as --db)")
    parser.add_argument("--vocab-db", default=None, help="GameData env-server's vocabulary is numbered from (--vocab-db)")
    parser.add_argument("--struct-db", default=None, help="GameData whose cards build the structure tables (default: --db)")
    parser.add_argument("--env-extra", default="", help="extra args for env-server, e.g. '--eval-from 2026-12-06'")
    parser.add_argument("--env-set", action="append", default=[], metavar="KEY=VALUE",
                        help="environment switch read by bazaar_env at import (BAZAAR_PHI/POOLS/TARGETS/MIDGAME_OWN/...); repeatable")
    parser.add_argument("--watchdog", type=float, default=0.0, help="env-server reply timeout in seconds (0: off)")
    return parser


def add_card_args(parser):
    parser.add_argument("--config", default=None, help="policy_config.json (default: the published one, card_struct from the tables)")
    return parser


# --- policy & checkpoints ----------------------------------------------------------------------------
def default_policy_config(header, tables):
    cfg = dict(PUBLIC_POLICY_CONFIG)
    idx, num, names = tables
    cfg["card_struct"] = [len(names), int(idx.shape[1]), int(idx.shape[2]), int(num.shape[-1])]
    if "PL" not in header or "PK" not in header:
        cfg["conditional_pool"] = False
    return cfg


def load_checkpoint(path):
    """(state_dict, config|None, step, optimizer|None, header|None) from a trainer checkpoint (a dict with
    'state'), or a plain state dict (the published model.pt)."""
    obj = torch.load(path, map_location="cpu", weights_only=False)
    if isinstance(obj, dict) and isinstance(obj.get("state"), dict):
        return obj["state"], obj.get("config"), int(obj.get("step") or 0), obj.get("optimizer"), obj.get("header")
    return obj, None, 0, None, None


def make_policy(header, config, tables=None, device="cpu", init_state=None):
    """Build Policy(header, **config); fill the card tables, load initial weights, move to device.

    init_state is loaded non-strictly only for the documented older-checkpoint keys (entity_run /
    ctx.run_in / patch_embedding, which stay zero); anything else missing or unexpected is an error."""
    cfg = dict(config)
    if cfg.get("card_struct") is None and tables is not None:
        cfg["card_struct"] = [len(tables[2]), int(tables[0].shape[1]), int(tables[0].shape[2]), int(tables[1].shape[-1])]
    policy = policy_model.Policy(header, **cfg)
    if init_state is not None:
        result = policy.load_state_dict(init_state, strict=False)
        allowed_missing = ("entity_run.weight", "ctx.run_in.weight", "patch_embedding.weight")
        missing = [k for k in result.missing_keys if not k.endswith(allowed_missing)]
        unexpected = list(result.unexpected_keys)
        if missing or unexpected:
            raise ValueError(f"checkpoint does not fit the policy: missing={missing[:8]} unexpected={unexpected[:8]}")
    if tables is not None:
        idx, num, names = tables
        if cfg.get("card_struct") and len(names) != int(cfg["card_struct"][0]):
            if init_state is None:
                raise ValueError(f"built {len(names)} structure ids but config has card_struct={cfg['card_struct']}; "
                                 "pass the GameData the config was built on as --struct-db")
            # init_state carried its own tables (cards.idx/num): keep them
        else:
            fill_card_tables(policy, idx, num)
    policy.to(device)
    return policy, cfg


def save_checkpoint(path, policy, config, header, step=0, optimizer=None, extra=None):
    payload = {"format": CHECKPOINT_FORMAT, "step": int(step), "config": dict(config), "header": header,
               "state": policy.state_dict()}
    if optimizer is not None:
        payload["optimizer"] = optimizer.state_dict()
    if extra:
        payload.update(extra)
    os.makedirs(os.path.dirname(os.path.abspath(path)), exist_ok=True)
    tmp = path + ".tmp"
    torch.save(payload, tmp)
    os.replace(tmp, path)
    return path


def export_policy(directory, policy, config):
    """Write the deployable pair: model.pt (plain state dict, what bridge.Champion torch.loads) and
    policy_config.json (what it builds Policy from)."""
    os.makedirs(directory, exist_ok=True)
    torch.save(policy.state_dict(), os.path.join(directory, "model.pt"))
    with open(os.path.join(directory, "policy_config.json"), "w", encoding="utf-8") as f:
        json.dump(dict(config), f)
    return directory


# --- pool table (exp-130) ----------------------------------------------------------------------------
def refresh_pool_table(policy, device):
    """exp-130: with header PK, the learner reads the pool cards' vectors from a table of every
    (card, tier) computed once per update without gradients (model.Policy.main uses policy.pool_table
    when gradients are on); the actor and the evaluation keep the exact per-batch encoding."""
    cards = getattr(policy, "cards", None)
    if cards is None or not hasattr(cards, "encode") or not getattr(policy, "PK", 0):
        policy.pool_table = None
        return None
    with torch.no_grad():
        keys = torch.arange(cards.idx.shape[0] * 6, device=device)
        policy.pool_table = torch.cat([cards.encode(k) for k in keys.split(4096)]).detach()
    return policy.pool_table


# --- return bins (auxiliary classifier, training only) ----------------------------------------------
def return_bin_target(returns, bins=51, lo=-1.0, hi=1.0):
    """Two-hot targets over `bins` evenly spaced centres in [lo, hi] for a normalised return.

    Return-to-go is normalised by 10 (a run's maximum victories) and clipped to [lo, hi]; the two bins
    around the value share the weight (HL-Gauss style). Training-only; evaluation never reads return_head."""
    returns = torch.as_tensor(returns, dtype=torch.float32)
    x = (returns.clamp(lo, hi) - lo) / (hi - lo) * (bins - 1)
    low = x.floor().long().clamp(0, bins - 2)
    frac = (x - low.to(x.dtype)).clamp(0.0, 1.0)
    target = torch.zeros(returns.shape[0], bins, dtype=torch.float32, device=returns.device)
    target.scatter_add_(1, low[:, None], (1.0 - frac)[:, None])
    target.scatter_add_(1, (low + 1)[:, None], frac[:, None])
    return target
