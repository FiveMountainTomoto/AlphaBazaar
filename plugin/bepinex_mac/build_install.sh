#!/bin/bash
# Build BepInEx 5.4.23.5 against HarmonyX 2.15 / MonoMod 25 (the stock build's
# MonoMod 22 has no arm64 detours) and copy the core into the Mac game.
#
#   tools/bazaar_plugin/bepinex_mac/build_install.sh
#   GAME=/some/copy tools/bazaar_plugin/bepinex_mac/build_install.sh   # another install
set -euo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
GAME="${GAME:-$HOME/Library/Application Support/Steam/steamapps/common/The Bazaar}"
DOTNET="${DOTNET:-$HOME/.dotnet/dotnet}"
WORK="$(mktemp -d)"
trap 'rm -rf "$WORK"' EXIT

git clone -q --branch v5.4.23.5 --depth 1 https://github.com/BepInEx/BepInEx.git "$WORK/src"
cd "$WORK/src"
git submodule update --init -q
git apply "$HERE/bepinex-5.4.23.5-harmonyx-2.15.patch"
git -C submodules/BepInEx.Harmony apply "$HERE/bepinex-harmony-interop.patch"
"$DOTNET" build BepInEx.Preloader/BepInEx.Preloader.csproj -c Release -nologo -v quiet

# BepInEx itself plus the NuGet HarmonyX/MonoMod it was built against.
# 0Harmony20.dll (the Harmony 2.0 shim) stays the stock one: it does not build
# against MonoMod 25 and only old plugins load it.
OUT=BepInEx.Preloader/bin/Release/net35
mkdir -p "$GAME/BepInEx/core"
for dll in BepInEx BepInEx.Preloader HarmonyXInterop BepInEx.Harmony 0Harmony \
           MonoMod.Core MonoMod.Iced MonoMod.RuntimeDetour MonoMod.Utils MonoMod.Backports MonoMod.ILHelpers; do
  cp "$OUT/$dll.dll" "$GAME/BepInEx/core/"
done
echo "installed into $GAME/BepInEx/core"
