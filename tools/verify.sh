#!/usr/bin/env bash
# Build, test and loader-check this mod against the installed game. Extra mod folders are loaded together with it.
# Usage: tools/verify.sh [other-mod-dir ...]
set -euo pipefail
cd "$(dirname "$0")/.."
GAME_DIR="${GUIXU_GAME_DIR:-$HOME/.local/share/Steam/steamapps/common/GuixuMortalRealm}"
GAME_BIN="${GUIXU_GAME_BIN:-$GAME_DIR/data_Xgame_windows_x86_64}"
[ "$(sha256sum < mod/config.json | cut -d' ' -f1)" = f738a5db09b5697591af1d7aabc650a705ba85825a19e8ec6fe2a7dce839d47e ] || {
  echo "mod/config.json differs from the shipped default. Steam would overwrite players' settings." >&2; exit 1; }
props=("-p:GameDir=$GAME_DIR" "-p:GameBin=${GAME_BIN%/}/")
dotnet build mod/src/crafting.optimizer.csproj -c Release -v q "${props[@]}"
dotnet build bench/CraftingOptimizerBench.csproj -c Release -v q "${props[@]}"
run() { "$GAME_DIR/dotnet/dotnet" --roll-forward Major bench/bin/Release/net8.0/CraftingOptimizerBench.dll "$@"; }
run
run --verify-loader "$PWD/mod"
run --check-refs "$GAME_BIN" "$PWD/mod" "$@"
# Players on an older branch get the same DLLs. Older branches are best effort, so gaps there only warn.
# The Linux data folder usually holds an older build; set GUIXU_COMPAT_BIN to use another.
COMPAT_BIN="${GUIXU_COMPAT_BIN:-$GAME_DIR/data_Xgame_linuxbsd_x86_64}"
if [ -f "$COMPAT_BIN/Xgame.dll" ] && ! cmp -s "$GAME_BIN/Xgame.dll" "$COMPAT_BIN/Xgame.dll"; then
  run --check-refs "$COMPAT_BIN" "$PWD/mod" "$@" || echo "WARNING: some features will not work on the older build in $COMPAT_BIN." >&2
else
  echo "WARNING: no older game build in $COMPAT_BIN, so older versions were not checked." >&2
fi
[ $# -eq 0 ] || run --verify-loader "$PWD/mod" "$@"
echo "OK: $(grep -oE '"Xgame/[^"]+"' "$GAME_BIN/Xgame.deps.json" | head -1)"
