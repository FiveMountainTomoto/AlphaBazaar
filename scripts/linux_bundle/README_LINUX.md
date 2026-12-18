# AlphaBazaar Linux training bundle

This archive is self-contained for **training the main policy**: the sandbox simulator, the training
data, the training scripts and one entry script. The game itself is not needed on this machine
(only for recording new ghost boards or live HUD play).

## Contents

```
aab.sh                      entry point: setup / smoke / train / eval / env
repo/                       the repository at the commit this bundle was built from (git archive HEAD)
runtime/bin/                BazaarSandbox.dll + the managed game assemblies + runtimes/linux-x64/libe_sqlite3.so
runtime/data/
  vocab_19_2.db             training GameData = TRAINED_GAMEDATA (rules + vocabulary, header vocab 3552)
  client_GameData.db        Dec-2 client GameData (card-structure source, gives the 538 structure ids;
                            optional — without it the 19.2 db gives 537 and from-scratch config adapts)
  ghost_pool.jsonl          opponent ghosts (40473 boards, 2026-12-02..07, all 8 heroes)
  encounter_tiers_by_day.json
runtime/model/
  opponent_copies.tsv       Phi sparring weights
  model.pt, policy_config.json, trial, commit   published v0.1 checkpoint (for fine-tuning / eval)
```

## Requirements

- x86_64 Linux, `python3` with `venv`, ~5 GB free disk, **internet for `setup`** (.NET 9 runtime and
  the PyTorch wheel are not in the archive; ~2.5 GB for the CUDA wheel).
- NVIDIA driver for the 5080 (CUDA 12.8+); without a GPU everything still runs on CPU, much slower.
- Offline install: put the `torch-*.whl` and `numpy-*.whl` into `./wheels/` first and preinstall the
  .NET 9 runtime (`dotnet-install.sh --channel 9.0 --runtime dotnet`); `setup` then uses them.

## Quick start

```bash
tar -xzf alphabazaar-train-linux.tar.gz
cd alphabazaar-train-linux
chmod +x aab.sh            # or: bash aab.sh ...

./aab.sh setup             # .NET 9 runtime if missing, .venv, CUDA PyTorch + NumPy
./aab.sh smoke             # 2 env-server processes, 2 runs each, 200 decisions: header + throughput
./aab.sh train             # 2M decisions, 4x4 runs, shaping 0.05, eval every 10 updates -> runs/ppo/
./aab.sh eval              # evaluate runtime/model/model.pt on the eval split (held-out ghosts)
./aab.sh eval --checkpoint runs/ppo/ckpt_<n>.pt --runs 64
./aab.sh eval --random --runs 32      # random baseline for comparison
./aab.sh env               # show paths / dotnet / torch versions
```

Extra arguments are appended, and a later flag overrides the default of the same name:

```bash
# fine-tune the published v0.1 policy
./aab.sh train --init-from "$PWD/runtime/model/model.pt" --config "$PWD/runtime/model/policy_config.json" \
               --steps 500000 --out "$PWD/runs/ppo_ft"
# resume our own checkpoint (weights + optimizer + step)
./aab.sh train --resume "$PWD/runs/ppo/ckpt_128000.pt" --steps 4000000 --out "$PWD/runs/ppo"
# another hero (environment, ghosts and model are hero-generic: hero is global[12..19] one-hot)
AAB_HERO=Jules ./aab.sh smoke
AAB_HERO=Jules ./aab.sh train --out "$PWD/runs/ppo_jules"
```

Key knobs (environment variables): `AAB_HERO`, `AAB_PROCESSES`, `AAB_ENVS` (env-server processes x
runs per process; about one process per CPU core), `AAB_STEPS`, `AAB_ROLLOUT`, `AAB_MINIBATCH`,
`AAB_EPOCHS`, `AAB_LR`, `AAB_SHAPING` (beta * (Phi' - Phi) reward shaping), `AAB_AMP` (`bf16`/`off`),
`AAB_EVAL_FROM` (ghost date split; train keeps earlier boards, eval keeps on/after), `AAB_RUNS`
(output dir), `AAB_TORCH_INDEX` (e.g. a different CUDA wheel index).

## What runs inside (paths already wired by aab.sh)

`aab.sh` writes `sandbox.sh` (`exec dotnet runtime/bin/BazaarSandbox.dll "$@"`) and exports
`BAZAAR_SANDBOX`, `BAZAAR_GHOSTS`, `BAZAAR_SPARRING_COPIES`, then calls
`repo/runtime/src/tools/rl/{smoke_env,ppo,evaluate}.py` with:

```
--db runtime/data/vocab_19_2.db --vocab-db runtime/data/vocab_19_2.db
--struct-db runtime/data/client_GameData.db (falls back to vocab_19_2.db)
--env-extra "--encounter-tiers runtime/data/encounter_tiers_by_day.json --eval-from 2026-12-06"
```

`--encounter-tiers` is required here: without it env-server falls back to a developer-machine path.
Environment switches read by `bazaar_env` at import (`BAZAAR_PHI`, `BAZAAR_POOLS`, `BAZAAR_TARGETS`,
`BAZAAR_MIDGAME_OWN`, ...) keep their release defaults; pass them with `--env-set KEY=VALUE`
(e.g. `./aab.sh train --env-set BAZAAR_PHI=0`).

## Outputs

- `runs/ppo/ckpt_<step>.pt` — `{format, step, config, header, state, optimizer}` (resume with)
- `runs/ppo/deploy/model.pt` + `policy_config.json` — deployable pair (what the live bridge loads;
  copy into the Windows `runtime/model/` to play with it; another hero needs the bridge/hero parameter
  opened in `python/live_rl`)
- `runs/ppo/log.jsonl` — one line per update (losses, kl, clipfrac, entropy, sps, episode stats)
- `runs/ppo/eval.jsonl` — in-loop eval results

## Troubleshooting

- `dotnet not found` → `./aab.sh setup`, or set `DOTNET=/path/to/dotnet`.
- `torch.cuda.is_available() False` → wrong wheel for the driver; try
  `AAB_TORCH_INDEX=https://download.pytorch.org/whl/cu128 ./aab.sh setup` (or cu129/cu126 matching).
- env-server exits before its header → run `./aab.sh env`, then the sandbox by hand:
  `./sandbox.sh env-server --envs 1 --hero Vanessa --split train --ghosts "$PWD/runtime/data/ghost_pool.jsonl" --db "$PWD/runtime/data/vocab_19_2.db" --encounter-tiers "$PWD/runtime/data/encounter_tiers_by_day.json"`.
- Ghost/GameData mismatch warnings mean the 19.2 vocabulary does not know some newer ghost cards
  (they read as id 0; rules still run) — train with a newer GameData as `--db` while keeping
  `--vocab-db` on 19.2, or retrain from scratch with a new vocabulary.
- Training is POSIX-only (`bazaar_env` uses `select` on pipes); do not run it on Windows.
