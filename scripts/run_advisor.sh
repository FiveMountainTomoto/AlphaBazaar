#!/bin/bash
# Launch AlphaBazaar in Advisor Mode (recommended):
# Shows the draggable dark-gold in-game HUD + golden glow on recommended cards/buttons.
# You can toggle Off / Advisor / Auto live from the in-game HUD at any time.
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
export LIVE_RL_CACHE="$REPO_ROOT/runtime"
export LIVE_RL_SPARRING="${LIVE_RL_SPARRING:-32}"

exec "$REPO_ROOT/.venv/bin/python" -u "$REPO_ROOT/python/live_rl/drive.py" \
  --hero "${LIVE_RL_HERO:-Vanessa}" --advisor --no-video --take-over --runs 100 "$@"
