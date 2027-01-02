# AGENTS.md: Crafting Optimizer (`crafting.optimizer`)

Harmony code mod for Guixu. Fills crafting trays, plans recipes, previews results and finds materials. `F6` opens settings, `F9` sources the hovered item.

## Layout

- `mod/src/CraftOptimizer.cs`: the solver. `Optimize` splits into slotted, batch (no filling slot) and unslotted recipes; `SolveBoundedTierDp` is the core search; `ScoreObjective` is the one definition of "better" for each mode.
- `CraftPreviewBuilder.cs`: evaluates a given tray with the same rules and costs.
- `MaterialValuer.cs`: material cost, protection, reserves, and the per-request cache (`MarketValuationContext`).
- `RecipePlannerService.cs`, `MaterialSourcingService.cs`: planning without stock, and where to get materials.
- `CraftingUiPatches.cs`: every hook on the crafting rooms. The `*Modal.cs` files and `OptimizerPanel.cs` are windows.
- `bench/SolverOracle.cs`: lists every tray the game accepts for random small inventories and compares the best one with the solver.

## Changing the solver

Run `CraftingOptimizerBench.dll --oracle 12000 <new seed>`: it must report 0 illegal and 0 missed. The oracle derives legality from game code only; do not call mod helpers from it. Easy rules to miss:

- The product is the best existing item at or below the tray tier, then limited by that product's own recipe book.
- Tool reach + 1 caps the output tier, except for commissions.
- A slot role has one tray position; spare positions go to the filling slot only.
- `BandFor` doubles the piece band for some low-tier trays, and potency extras can go past its maximum.

## Build and verify

```bash
tools/verify.sh                                  # build, tests, loader check
tools/verify.sh ../better-auto/mod ../clear-choices/mod   # and all three mods together
```

- Benches run on the game's bundled .NET 10 (`$GAME_DIR/dotnet/dotnet`). System .NET 11 breaks Harmony 2.4.2.
- Steam updates `data_Xgame_windows_x86_64/`. The Linux data folder can be several versions old, so never build against it.
- Only the latest `bugbeta` branch is supported; older branches are best effort. `GameCompat.cs` wraps the game members they lack. `OldGameNotice.cs` is the same file in all three mods and reads `gameVersion` from `mod.json`, so set that to the tested version on each release. Running better-auto's `verify.sh` with this mod's folder checks every game member it uses.
- `mod/config.json` is git-ignored but ships in the package. Keep it byte-identical to the last release; players edit that same file. `verify.sh` checks the hash.
- The headless checks cannot see a UI hook that binds but finds no node to attach to. After UI changes or a game patch, run `../better-auto/tools/ui-smoke/run.sh zh <mod-dir>...` (then `en`) and look at the screenshots.
- After a game patch, read `$GAME_DIR/modding/changes/`, run `verify.sh`, then fix whatever the loader check reports. A hook that binds can still be semantically wrong, so check the decompiled method too.

## Rules

- Mod ID, Workshop ID, hotkeys and opt-in defaults are fixed. Workshop titles are Chinese first.
- All player text is bilingual.
- One failed hook must disable only its own feature.
- Commits carry no AI attribution. Release with `better-auto/tools/workshop-uploader` and always update the existing Workshop item.
