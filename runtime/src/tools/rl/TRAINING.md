# RL training side (main policy)

The public release shipped the environment (`bazaar_env.py` + sandbox `env-server`), the policy
definition (`model.py`) and the inference bridge, but not the trainer. These files close that gap:

| file | what it is |
|---|---|
| `train_lib.py` | shared: card-structure tables, `Policy` construction from a config (+ initial weights), checkpoint save/load, deployable `model.pt + policy_config.json` export, return-bin targets, env construction from CLI flags |
| `ppo.py` | PPO trainer (rollout -> GAE -> clipped surrogate + value + auxiliary heads -> checkpoints / exports) |
| `evaluate.py` | greedy evaluation on the `eval` split (or `--random` baseline) |
| `smoke_env.py` | environment self-test: header, record bytes, throughput, finished runs |

`bazaar_env.py`, `model.py`, `card_struct.py`, `card_tags.py`, `card_constraints.py`,
`action_factorization.py`, `conditional_pool.py` are unchanged from the release.

## Data the trainer expects

| role | file in this repo | notes |
|---|---|---|
| rules + vocabulary GameData | `runtime/data/vocab_19_2.db` | MD5 `9b8adf4366512ce6b1fcba1e17aaf64e` = `TRAINED_GAMEDATA`; vocab (sorted card+monster Guids, 1-based) = header `vocab: 3552` |
| card-structure source | client `GameData.db` (Dec 2) | `card_struct.build` on it against the 19.2 vocabulary gives the **538** structure ids of `runtime/model/policy_config.json` (the 19.2 db alone gives 537) -> pass it as `--struct-db` |
| opponent ghosts | `runtime/data/ghost_pool.jsonl` | 40473 boards, dates 2026-12-02..07, all 8 heroes; `--eval-from 2026-12-06` keeps later boards for `eval` |
| Phi sparring weights | `runtime/model/opponent_copies.tsv` | `BAZAAR_SPARRING_COPIES` (bazaar_env's default path is the original repo layout) |
| encounter tiers | `runtime/data/encounter_tiers_by_day.json` | pass `--encounter-tiers` via `--env-extra` if your env-server needs it |

Paths in `bazaar_env.py` (`DOTNET`, `SANDBOX_DLL`, `GHOSTS`, `SPARRING`) are the original repository
layout; adapt them or set `BAZAAR_SANDBOX`, `BAZAAR_GHOSTS`, `BAZAAR_SPARRING_COPIES`.
`--db/--vocab-db` are forwarded to env-server, `--struct-db` only builds the policy's card tables.

## Quick start

```bash
# 0. environment self-test (header, record bytes, throughput, finished runs)
python smoke_env.py --processes 2 --envs 2 --hero Vanessa --split train --steps 200 \
  --db GameData.db --vocab-db vocab_19_2.db --struct-db client_GameData.db \
  --env-extra '--eval-from 2026-12-06'

# 1. train PPO from scratch (published architecture, card_struct=538)
python ppo.py --db GameData.db --vocab-db vocab_19_2.db --struct-db client_GameData.db \
  --hero Vanessa --processes 8 --envs 4 --shaping 0.05 \
  --env-extra '--eval-from 2026-12-06' \
  --steps 2000000 --rollout 128 --minibatch 512 --epochs 4 --lr 3e-4 \
  --device cuda --amp bf16 --out runs/ppo_v0 --save-every 10 --eval-every 10 --eval-runs 16

# 2. fine-tune from the published v0.1 weights (plain model.pt + its policy_config.json)
python ppo.py --db GameData.db --vocab-db vocab_19_2.db --struct-db client_GameData.db \
  --init-from runtime/model/model.pt --config runtime/model/policy_config.json \
  --hero Vanessa --processes 8 --envs 4 --shaping 0.05 --steps 500000 --out runs/ppo_v0_ft

# 3. resume our checkpoint (weights + optimizer + step)
python ppo.py --resume runs/ppo_v0/ckpt_1000000.pt --db GameData.db --vocab-db vocab_19_2.db \
  --struct-db client_GameData.db --steps 4000000 --out runs/ppo_v0

# 4. evaluate on the eval split (or --random baseline)
python evaluate.py --checkpoint runs/ppo_v0/ckpt_2000000.pt \
  --db GameData.db --vocab-db vocab_19_2.db --struct-db client_GameData.db \
  --processes 4 --envs 4 --runs 64 --env-extra '--eval-from 2026-12-06'
```

Any hero can be trained with `--hero Dooley|Jules|Pygmalien|Mak|Karnok|Stelle|Hero8|Vanessa`; the
environment, ghost pool and model are hero-generic (the hero is `global[12..19]` one-hot). Run the
sandbox's `ghost-check`/`season20-checks` for a new hero before training it (module fidelity).

## What the trainer does

* **Rollout** (`ppo.collect`): `BazaarVecEnv.step` on every env slot for `--rollout` decisions; masked
  categorical sample from `Policy` logits, value per decision. Record semantics: the record returned by
  `step` carries the reward/done of the action just taken, and at `done=1` already shows the next run's
  first decision (auto reset), so the bootstrap value there is 0. GAE per slot, bootstrapping from the
  last state's value; defaults `gamma=1` (return = the run's PvP wins), `lam=0.95`.
* **Update** (`ppo.update`): `--epochs` passes over the rollout in `--minibatch` chunks; PPO clipped
  surrogate, value MSE (`--vf-coef`), entropy bonus (`--ent-coef`), grad clipping; advantages normalised
  per rollout. Illegal options are masked inside `Policy.forward`.
* **Auxiliary heads** (training only; weights are *our choices*, the original constants were not
  published):
  * `--return-aux-weight 0.05`: 51-bin two-hot classifier on the value hidden state
    (`Policy.return_head`), target = return-to-go / 10 clipped to [-1, 1];
  * `--after-lambda 0`: `A += lambda * (Q(s,a) - V(s))` from the after critic (`Policy.after`);
  * `--after-value-weight 0`: MSE of `Q(s,a)` to the value target;
  * `--after-aux-weight 0`: 51-bin classifier on the chosen option (`Policy.after_return_head`).
* **exp-130 pool table**: with header `PK`, the learner reads pool-card vectors from a no-grad table of
  every (card, tier), refreshed after each optimiser step (`--no-pool-table` disables it).
* **Checkpoints**: `OUT/ckpt_<step>.pt` = `{format, step, config, header, state, optimizer}`; every save
  also writes `OUT/deploy/model.pt` (plain state dict) + `policy_config.json` — the exact pair
  `python/live_rl/bridge.py`'s `Champion` loads, so a trained policy can be dropped into
  `runtime/model/` and tried live with the HUD / advisor (for another hero the bridge's hero parameter
  and `drive.py`'s Vanessa check have to be opened).
* **Eval in the loop**: `--eval-every` / `--eval-runs` call `evaluate.run_eval` in-process on a
  separate `split="eval"` env (no shaping, no midgame starts) and append to `OUT/eval.jsonl`.

## Known gaps / reminders

* `real_phi.py` (`phi_source="real"`) is not shipped: the default Phi is the simulator's
  (`--phi-feature --sparring-copies`, `opponent_copies.tsv`). `BAZAAR_SPARRING_REWARD`, `BAZAAR_LUCK`,
  `BAZAAR_PLACEMENT` and the `train_midgame/sell_unified.py` sell-target variant stay off; the
  published v0.1 checkpoint has no such keys either.
* `bazaar_env.py` uses `select.select` on child pipes, which only works on POSIX: run training on
  Linux/macOS (or WSL2). The sandbox itself is cross-platform (.NET 9).
* An episode is a whole run (thousands of decisions, PvP wins sparse): shaping (`--shaping beta`),
  `--midgame-own` and the eval split matter. Environment switches go through `--env-set KEY=VALUE`
  (`BAZAAR_PHI`, `BAZAAR_POOLS`, `BAZAAR_TARGETS`, `BAZAAR_MIDGAME_OWN`, ...); they are read when
  `bazaar_env` is imported.
* `--init-from runtime/model/model.pt` needs `--config runtime/model/policy_config.json` (a plain state
  dict carries no config); our checkpoints carry both.
* Verified offline with the live bridge header and the published `model.pt`: card tables (538 ids),
  policy load (7,023,035 params), `actor`/`greedy` on synthetic records, one PPO update (finite stats,
  gradients), checkpoint + deploy roundtrip.
