#!/bin/bash
# Build the state dump plugin against the installed game and copy it into BepInEx/plugins.
# Needs BepInEx set up first (bepinex_mac/build_install.sh). Takes effect the next time the game starts.
set -euo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
GAME="${GAME:-$HOME/Library/Application Support/Steam/steamapps/common/The Bazaar}"
DOTNET="${DOTNET:-$HOME/.dotnet/dotnet}"

"$DOTNET" build "$HERE/StateDump/StateDump.csproj" -c Release -nologo -v quiet -p:GameDir="$GAME"
mkdir -p "$GAME/BepInEx/plugins/BazaarStateDump"
# Copy then rename: a running game keeps the old file it has open, the next start loads the new one.
cp "$HERE/StateDump/bin/Release/netstandard2.1/BazaarStateDump.dll" "$GAME/BepInEx/plugins/BazaarStateDump/BazaarStateDump.dll.new"
mv -f "$GAME/BepInEx/plugins/BazaarStateDump/BazaarStateDump.dll.new" "$GAME/BepInEx/plugins/BazaarStateDump/BazaarStateDump.dll"

# helper.json: the top-right toast panel (toast.py, needs PyObjC: the bazaar_reader venv has it)
# and ffmpeg for the video of runs played by hand. VIDEO=0 switches the video off.
PYTHON="${PYTHON:-$HERE/../bazaar_reader/.venv/bin/python}"
FFMPEG="${FFMPEG:-$(command -v ffmpeg || echo ffmpeg)}"
/usr/bin/python3 - "$GAME/BepInEx/plugins/BazaarStateDump/helper.json" "$(cd "$(dirname "$PYTHON")" && pwd)/$(basename "$PYTHON")" \
    "$HERE/toast.py" "$FFMPEG" "${VIDEO:-1}" <<'PY'
import json, sys
out, python, toast, ffmpeg, video = sys.argv[1:]
json.dump({"python": python, "toast": toast, "ffmpeg": ffmpeg, "video": video == "1",
           "video_width": 1920, "video_fps": 20, "video_bitrate": "4M",
           "video_codec": "hevc_videotoolbox -tag:v hvc1",
           "optimize_all_key": "G", "optimize_all_budget_ms": 30000}, open(out, "w"), indent=2, ensure_ascii=False)
PY
echo "installed: $GAME/BepInEx/plugins/BazaarStateDump/BazaarStateDump.dll"
