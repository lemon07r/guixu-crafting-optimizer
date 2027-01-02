# AGENTS.md: Crafting Optimizer (`crafting.optimizer`)

Harmony code mod for Guixu. Fills crafting trays, plans recipes, previews results and finds materials. `F6` opens settings, `F9` sources the hovered item.

## Layout

- `mod/src/CraftOptimizer.cs`: the solver. `Optimize` splits into slotted, batch (no filling slot) and unslotted recipes; `SolveBoundedTierDp` is the core search; `ScoreObjective` is the one definition of "better" for each mode.
- `CraftPreviewBuilder.cs`: evaluates a given tray with the same rules and costs.
- `MaterialValuer.cs`: material cost, protection, reserves, and the per-request cache (`MarketValuationContext`).
- `RecipePlannerService.cs`, `MaterialSourcingService.cs`: planning beyond owned stock, and where to get materials. `AllocateBatches` is the one source for batch counts, totals, shortages and cost.
- `WearAdvice.cs`: wear verdict and upgrade hint, straight from the game's `OvertierGearRules`. `PlanReservations.cs`: plans set aside for the session; the planner subtracts them from stock, and the shopping list adds their needs when it is built. Both are dropped on `WorldLoaded`/`WorldUnloaded` and when the world or the player changes.
- `TrayBuilder.cs`: lays out a plan and asks the game's `CheckWorkshop` before the room's tray is touched.
- `PlannerSession.cs`: runs a plan in slices on the UI thread (game caches and translations are not known to be thread-safe) and keeps the window order.
- `CraftingOptimizerMod.cs`: hotkeys. They act inside the key event (`RightClickBack._Input`), which runs before the game's shortcuts; never poll keys, because the game quick-loads on `F9`.
- `TreasureBarge.cs`: barge offers. Kept apart because its types do not exist before 2.3.0.
- `CraftingUiPatches.cs`: every hook on the crafting rooms. The `*Modal.cs` files and `OptimizerPanel.cs` are windows.
- `bench/SolverOracle.cs`: lists every tray the game accepts for random small inventories and compares the best one with the solver. It works out results, odds, fees and ties itself.
- `bench/ReviewChecks.cs`: protection, tray restore, hotkeys, sect fields, books, English text, Save Mats ties, wear lines and reserved plans.

## Changing the solver

Run `CraftingOptimizerBench.dll --oracle 12000 <new seed>`: it must report 0 illegal, 0 missed, 0 frugal with spare pieces and 0 with a wrong outcome. `--wasteful-control` breaks Save Mats on purpose and must exit 1. `--profile` measures speed. The oracle derives legality from game code only; do not call mod helpers from it. Easy rules to miss:

- The product is the best existing item at or below the tray tier, then limited by that product's own recipe book.
- Tool reach + 1 caps the output tier, except for commissions.
- A slot role has one tray position; spare positions go to the filling slot only.
- Since 2.3.0 owned and gathered materials need `ItemFamiliarity.Knows` (`GameCompat.Knows`). Shop goods do not: buying identifies them.
- Stock is what `ItemOperations.CountsById` accepts: not engraved, filled or held as evidence.
- `BandFor` doubles the piece band for some low-tier trays, and potency extras can go past its maximum.

## Build and verify

```bash
tools/verify.sh                                  # build, tests, loader check, game member check
tools/verify.sh ../better-auto/mod ../clear-choices/mod   # and all three mods together
```

- Benches run on the game's bundled .NET 10 (`$GAME_DIR/dotnet/dotnet`). System .NET 11 breaks Harmony 2.4.2.
- Steam updates `data_Xgame_windows_x86_64/`. The Linux data folder can be several versions old, so never build against it.
- Only the latest `bugbeta` branch is supported (now 2.3.0); older branches are best effort. `GameCompat.cs` wraps the game members they lack. `OldGameNotice.cs` is the same file in all three mods and reads `gameVersion` from `mod.json`, so set that to the tested version on each release. `GUIXU_COMPAT_BIN` points `verify.sh` at an older build; gaps there only warn. On 2.2.4 only the `TreasureBarge.cs` members are missing, and its one call is caught.
- `mod/config.json` is git-ignored but ships in the package. Keep it byte-identical to the last release; players edit that same file. `verify.sh` checks the hash.
- The headless checks cannot see a UI hook that binds but finds no node to attach to. After UI changes or a game patch, run `../better-auto/tools/ui-smoke/run.sh zh <mod-dir>...` (then `en`) and look at the screenshots.
- After a game patch, read `$GAME_DIR/modding/changes/`, run `verify.sh`, then fix whatever the loader check reports. A hook that binds can still be semantically wrong, so check the decompiled method too.

## Rules

- Mod ID, Workshop ID, hotkeys and opt-in defaults are fixed. Workshop titles are Chinese first.
- All player text is bilingual. Content names go through `UiTextHelper.T`; test [25] fails on raw Chinese and on labels the game's own table would replace.
- One failed hook must disable only its own feature.
- Commits carry no AI attribution. Release with `better-auto/tools/workshop-uploader` and always update the existing Workshop item.
