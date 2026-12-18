#!/usr/bin/env bash
# AlphaBazaar Linux training bundle — single entry point.
#
#   ./aab.sh setup          install the .NET 9 runtime (if missing), create .venv, install CUDA PyTorch + NumPy
#   ./aab.sh smoke [args]   environment self-test (header, record bytes, throughput, finished runs)
#   ./aab.sh train [args]   PPO training (defaults below; extra args are appended, later flags win)
#   ./aab.sh eval  [args]   evaluate a checkpoint (default: runtime/model/model.pt); --random = baseline
#   ./aab.sh env            print the paths and versions this bundle uses
#
# Environment overrides:
#   AAB_HERO=Vanessa  AAB_PROCESSES=4  AAB_ENVS=4  AAB_STEPS=2000000  AAB_ROLLOUT=128  AAB_MINIBATCH=512
#   AAB_EPOCHS=4  AAB_LR=3e-4  AAB_SHAPING=0.05  AAB_AMP=bf16  AAB_EVAL_FROM=2026-12-06  AAB_RUNS=runs/ppo
#   AAB_TORCH_INDEX=https://download.pytorch.org/whl/cu128   DOTNET=/path/to/dotnet
# A directory "$ROOT/wheels" with torch/numpy .whl files makes "setup" install offline.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]:-$0}")" && pwd)"
REPO="$ROOT/repo"
DATA="$ROOT/runtime/data"
MODEL="$ROOT/runtime/model"
BIN="$ROOT/runtime/bin"
VENV="$ROOT/.venv"
PY="$VENV/bin/python"
DB="$DATA/vocab_19_2.db"
STRUCT_DB="$DATA/client_GameData.db"
GHOSTS="$DATA/ghost_pool.jsonl"
TIERS="$DATA/encounter_tiers_by_day.json"
SPARRING="$MODEL/opponent_copies.tsv"
HERO="${AAB_HERO:-Vanessa}"
EVAL_FROM="${AAB_EVAL_FROM:-2026-12-06}"
OUT="${AAB_RUNS:-$ROOT/runs/ppo}"
TORCH_INDEX="${AAB_TORCH_INDEX:-https://download.pytorch.org/whl/cu128}"
RL_DIR="$REPO/runtime/src/tools/rl"

usage() { sed -n '2,18p' "$0"; }

find_dotnet() {
  if [ -n "${DOTNET:-}" ] && [ -x "${DOTNET}" ]; then echo "$DOTNET"; return 0; fi
  if [ -x "$HOME/.dotnet/dotnet" ]; then echo "$HOME/.dotnet/dotnet"; return 0; fi
  if command -v dotnet >/dev/null 2>&1; then command -v dotnet; return 0; fi
  return 1
}

install_dotnet() {
  if find_dotnet >/dev/null 2>&1; then return 0; fi
  echo "==> installing the .NET 9 runtime into $HOME/.dotnet"
  local script; script="$(mktemp)"
  if command -v curl >/dev/null 2>&1; then
    curl -sSL https://dot.net/v1/dotnet-install.sh -o "$script"
  else
    wget -qO "$script" https://dot.net/v1/dotnet-install.sh
  fi
  bash "$script" --channel 9.0 --runtime dotnet --install-dir "$HOME/.dotnet"
  rm -f "$script"
  export PATH="$HOME/.dotnet:$PATH"
}

setup_python() {
  if [ ! -x "$PY" ]; then
    echo "==> creating virtualenv $VENV"
    local py3; py3="$(command -v python3 || command -v python)"
    "$py3" -m venv "$VENV"
  fi
  "$PY" -m pip install --upgrade pip
  if [ -d "$ROOT/wheels" ] && ls "$ROOT/wheels"/*.whl >/dev/null 2>&1; then
    echo "==> installing PyTorch + NumPy from $ROOT/wheels (offline)"
    "$PY" -m pip install --no-index --find-links "$ROOT/wheels" torch numpy
  else
    echo "==> installing PyTorch from $TORCH_INDEX (CUDA build) + NumPy"
    "$PY" -m pip install --index-url "$TORCH_INDEX" torch
    "$PY" -m pip install -r "$REPO/python/requirements.txt"
  fi
  "$PY" -c "import torch, numpy; print('torch', torch.__version__, 'cuda', torch.cuda.is_available(), 'numpy', numpy.__version__)"
}

write_wrapper() {
  local dotnet="$1"
  cat > "$ROOT/sandbox.sh" <<EOF
#!/bin/sh
exec "$dotnet" "$BIN/BazaarSandbox.dll" "\$@"
EOF
  chmod +x "$ROOT/sandbox.sh"
}

activate_env() {
  local dotnet
  dotnet="$(find_dotnet)" || { echo "dotnet not found: run './aab.sh setup' first" >&2; exit 1; }
  [ -f "$BIN/BazaarSandbox.dll" ] || { echo "missing $BIN/BazaarSandbox.dll" >&2; exit 1; }
  [ -f "$DB" ] && [ -f "$GHOSTS" ] || { echo "missing data files in $DATA" >&2; exit 1; }
  [ -f "$STRUCT_DB" ] || STRUCT_DB="$DB"
  write_wrapper "$dotnet"
  export BAZAAR_SANDBOX="$ROOT/sandbox.sh"
  export BAZAAR_GHOSTS="$GHOSTS"
  export BAZAAR_SPARRING_COPIES="$SPARRING"
  export DOTNET="$dotnet"
}

cmd_setup() {
  install_dotnet
  setup_python
  activate_env
  echo "setup complete."
  echo "  dotnet: $(find_dotnet) ($("$(find_dotnet)" --version 2>/dev/null | head -n 1))"
  echo "  python: $("$PY" --version)"
  echo "next:  ./aab.sh smoke      then:  ./aab.sh train"
}

cmd_smoke() {
  activate_env
  [ -x "$PY" ] || { echo "python env missing: run './aab.sh setup' first" >&2; exit 1; }
  "$PY" "$RL_DIR/smoke_env.py" \
    --processes "${AAB_SMOKE_PROCESSES:-2}" --envs "${AAB_SMOKE_ENVS:-2}" \
    --hero "$HERO" --split train --steps "${AAB_SMOKE_STEPS:-200}" \
    --db "$DB" --vocab-db "$DB" --struct-db "$STRUCT_DB" \
    --env-extra "--encounter-tiers $TIERS --eval-from $EVAL_FROM" "$@"
}

cmd_train() {
  activate_env
  [ -x "$PY" ] || { echo "python env missing: run './aab.sh setup' first" >&2; exit 1; }
  "$PY" "$RL_DIR/ppo.py" \
    --hero "$HERO" --processes "${AAB_PROCESSES:-4}" --envs "${AAB_ENVS:-4}" \
    --shaping "${AAB_SHAPING:-0.05}" --steps "${AAB_STEPS:-2000000}" \
    --rollout "${AAB_ROLLOUT:-128}" --minibatch "${AAB_MINIBATCH:-512}" --epochs "${AAB_EPOCHS:-4}" \
    --lr "${AAB_LR:-3e-4}" --amp "${AAB_AMP:-bf16}" \
    --db "$DB" --vocab-db "$DB" --struct-db "$STRUCT_DB" \
    --env-extra "--encounter-tiers $TIERS --eval-from $EVAL_FROM" \
    --out "$OUT" --save-every "${AAB_SAVE_EVERY:-10}" \
    --eval-every "${AAB_EVAL_EVERY:-10}" --eval-runs "${AAB_EVAL_RUNS:-16}" \
    "$@"
}

cmd_eval() {
  activate_env
  [ -x "$PY" ] || { echo "python env missing: run './aab.sh setup' first" >&2; exit 1; }
  local args=("$@")
  if [ "${#args[@]}" -eq 0 ] && [ -f "$MODEL/model.pt" ]; then
    args=(--checkpoint "$MODEL/model.pt" --config "$MODEL/policy_config.json" --runs "${AAB_EVAL_RUNS:-64}")
  fi
  "$PY" "$RL_DIR/evaluate.py" \
    --hero "$HERO" --processes "${AAB_EVAL_PROCESSES:-4}" --envs "${AAB_EVAL_ENVS:-4}" \
    --db "$DB" --vocab-db "$DB" --struct-db "$STRUCT_DB" \
    --env-extra "--encounter-tiers $TIERS --eval-from $EVAL_FROM" "${args[@]}"
}

cmd_env() {
  activate_env
  echo "bundle:        $ROOT"
  echo "repo:          $REPO"
  echo "sandbox:       $BIN/BazaarSandbox.dll"
  echo "dotnet:        $(find_dotnet)"
  echo "data:          $DB + $GHOSTS"
  echo "struct db:     $STRUCT_DB"
  echo "sparring:      $SPARRING"
  echo "eval from:     $EVAL_FROM"
  echo "out:           $OUT"
  if [ -x "$PY" ]; then
    "$PY" -c "import torch, numpy; print('torch', torch.__version__, 'cuda', torch.cuda.is_available(), 'numpy', numpy.__version__)"
  fi
}

case "${1:-}" in
  setup) shift; cmd_setup "$@" ;;
  smoke) shift; cmd_smoke "$@" ;;
  train) shift; cmd_train "$@" ;;
  eval)  shift; cmd_eval "$@" ;;
  env)   shift; cmd_env "$@" ;;
  -h|--help|help) usage ;;
  *) usage; exit 1 ;;
esac
