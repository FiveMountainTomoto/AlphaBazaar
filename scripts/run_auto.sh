#!/bin/bash
# Launch AlphaBazaar in Auto Mode (experimental — use at your own risk; Advisor mode is recommended).
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
export LIVE_RL_CACHE="$REPO_ROOT/runtime"
export LIVE_RL_SPARRING="${LIVE_RL_SPARRING:-32}"

exec "$REPO_ROOT/.venv/bin/python" -u "$REPO_ROOT/python/live_rl/drive.py" \
  --hero "${LIVE_RL_HERO:-Vanessa}" --no-video --take-over --pace human --runs 10 "$@"
