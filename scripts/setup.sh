#!/bin/bash
# One-step setup for AlphaBazaar Plugin (macOS):
#   1. Copies required runtime assemblies from your local Steam installation of The Bazaar
#   2. Builds the C# bridge (BazaarSandbox + LiveRl) into runtime/bin/
#   3. Builds & installs the BepInEx plugin (BazaarStateDump.dll with HUD + golden glow)
#   4. Creates a local Python venv and installs PyTorch + NumPy
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "$0")/.." && pwd)"
GAME="${BAZAAR_GAME:-$HOME/Library/Application Support/Steam/steamapps/common/The Bazaar}"
MANAGED="$GAME/TheBazaar.app/Contents/Resources/Data/Managed"
DOTNET="${DOTNET:-$(command -v dotnet || echo "$HOME/.dotnet/dotnet")}"
PYTHON_BIN="${PYTHON_BIN:-$(command -v python3)}"

if [ ! -d "$MANAGED" ]; then
  echo "ERROR: Could not find The Bazaar Managed assemblies at: $MANAGED"
  echo "Set BAZAAR_GAME=/path/to/The Bazaar and re-run."
  exit 1
fi

if [ ! -x "$DOTNET" ]; then
  echo "ERROR: .NET 9 SDK not found. Install .NET 9 SDK or set DOTNET=/path/to/dotnet."
  exit 1
fi

echo "==> [1/4] Syncing local game assemblies into bridge/sandbox/lib/ (local only, gitignored)"
mkdir -p "$REPO_ROOT/bridge/sandbox/lib"
for dll in BazaarGameShared.dll MessagePack.dll MessagePack.Annotations.dll Newtonsoft.Json.dll Nanoid.dll; do
  cp -f "$MANAGED/$dll" "$REPO_ROOT/bridge/sandbox/lib/$dll"
done

echo "==> [2/4] Building LiveRl C# bridge -> runtime/bin/"
mkdir -p "$REPO_ROOT/bridge/sandbox/LiveRl"
cp -f "$REPO_ROOT/bridge/LiveRl/"*.cs "$REPO_ROOT/bridge/sandbox/LiveRl/"
"$DOTNET" build "$REPO_ROOT/bridge/sandbox/BazaarSandbox.csproj" \
  -c Release -o "$REPO_ROOT/runtime/bin" -p:StartupObject=BazaarSandbox.LiveRl.Entry -nologo -v quiet

echo "==> [3/4] Building & installing BepInEx HUD/Glow plugin -> $GAME/BepInEx/plugins/BazaarStateDump/"
"$DOTNET" build "$REPO_ROOT/plugin/StateDump/StateDump.csproj" \
  -c Release -nologo -v quiet -p:GameDir="$GAME"
mkdir -p "$GAME/BepInEx/plugins/BazaarStateDump"
cp "$REPO_ROOT/plugin/StateDump/bin/Release/netstandard2.1/BazaarStateDump.dll" \
   "$GAME/BepInEx/plugins/BazaarStateDump/BazaarStateDump.dll.new"
mv -f "$GAME/BepInEx/plugins/BazaarStateDump/BazaarStateDump.dll.new" \
      "$GAME/BepInEx/plugins/BazaarStateDump/BazaarStateDump.dll"

echo "==> [4/4] Setting up Python virtual environment (.venv)"
if [ ! -d "$REPO_ROOT/.venv" ]; then
  "$PYTHON_BIN" -m venv "$REPO_ROOT/.venv"
fi
"$REPO_ROOT/.venv/bin/pip" install -q -r "$REPO_ROOT/python/requirements.txt"

echo ""
echo "Setup complete!"
echo "Next: download the model weights bundle from GitHub Releases into runtime/model/ and runtime/placer/,"
echo "restart The Bazaar, and run:  ./scripts/run_advisor.sh"
