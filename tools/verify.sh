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
[ $# -eq 0 ] || run --verify-loader "$PWD/mod" "$@"
echo "OK: $(grep -oE '"Xgame/[^"]+"' "$GAME_BIN/Xgame.deps.json" | head -1)"
