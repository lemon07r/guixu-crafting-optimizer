# Changelog

## v2.2.1 (game 2.2.4, `bugbeta` branch)

- **Older game versions**: fixes calls that older versions do not have, which broke the `F6` panel, the optimizer buttons and the pill preview there. Checked against 1.1.2 game code; only the latest `bugbeta` branch is supported.
- **Older game notice**: if your game is older than the mod is made for, the main menu says so and explains how to switch to the newest branch. It disappears once the game catches up.

## v2.2.0 (game 2.2.3, `bugbeta` branch)

- **Buttons restored**: 2.2.3 changed the crafting rooms, so the optimizer strip was missing from the Forge, Talisman and Array rooms, and the Source button from Refining and Engraving. In Alchemy the strip crowded the game's own buttons and now sits in the room header.
- **Solver follows the 2.2.3 rules**: fixed wrong product tiers and piece limits, Wonders counted as main materials, trays that could not be placed, wrong recipe-book limits, and Save Mats finding no recipe when one existed.
- **Commissions**: plans and previews use the workshop's tool, tier limit, fee and artisan instead of your own.
- **Save Mats** adds one piece at a time when the minimum cannot reach the tier, and keeps your chosen mode.
- **Checked against brute force**: 36,000 random small cases had no illegal trays, no missed recipes, and one result 0.04% below the best. A further 18,000 cases that included commissions had none of these.
- **Less memory**: about 15 MB per solve or less, down from about 100 MB.
- **Previews and planner**: they respect tool reach and missing recipe books, and the pill preview shows how Fire Control changes the result.
- **Sourcing** no longer reports a shortage when lower-tier pieces already in the tray block the chosen tier.
- Changing a setting updates the open crafting room at once, and leftover ingredients from another recipe no longer skew the forge preview.
- **Safer settings**: an unreadable `config.json` is kept as `config.json.bad`.
- Tooling: solver oracle, strict loader check and `tools/verify.sh`.

## v2.1.6 (game 1.1.1)

- **Discoverable Titles**: Renamed the mod to `炼丹炼器一键配料、配方预览与材料查询｜炼制筹算 / Crafting Optimizer: Auto-Fill & Material Finder` (Chinese first) and rewrote the Workshop intro to lead with concrete features and the `F6` / `F9` hotkeys. No gameplay changes.

## v2.1.5 (game 1.1.1)

- **v1.1.1 Tier-Dependent Main-Material Gates**: `CraftOptimizer` now applies the game's `ForgeRules.PassesGate` (main minimum `forge.MainMinOf(classId, tier)` at the resolved input tier, plus wonder minimum) to every DP terminal, and the DP main-count key saturates at the largest per-tier minimum so state merging stays optimal. Supports v1.1.1's lowered minimums: T4/T5 `armor`/`helm`/`shield`/`circlet` = 1 (base 3), T5 `material_bag` = 2 (base 6), T5 `battle_mountain` array = 1 (base 3). Mixed-tier inputs are gated by the tier they resolve to (e.g. 1 T5 main + T5/T3 fillers averaging T4 is legal; the same stock resolving to T3 still needs 3 mains). Removed the redundant `minMain` solver parameters and duplicate post-DP gate check.
- **Planner Stack Filtering**: `RecipePlannerService.Plan` owned counts, the Planner explorer's owned-material flags (`PlannerModal`) and `FilterRefineMaterials` now use `ItemOperations.CountsById`, so engraved/filled/evidence stacks are not treated as usable raw materials.
- **Bench**: Added v1.1.1 gate coverage (armor T4/T3, mixed-tier armor, material bag T5/T4, mountain array T5/T4) and a Planner engraved-stack check; `--verify-loader` now returns non-zero when any `CraftingUiPatches` reflection ref fails to resolve.

## v2.1.4 (game 1.1.0)

- **Free Clan Gather Open-Access Indexing**: Updated `MaterialSourcingService.BuildWorldAcquisitionIndex` so `GatherAccessKind.Member` nodes with `ContributionCost == 0` (v1.1.0 free player-clan fields) set `HasOpenGather = true` consistently with `DiscoverItemSources`.
- **Batch Preview Units & Stack Filtering**: Aligned `CraftPreviewBuilder.EvaluatePlaced` `Units` calculation with `CraftOptimizer.EvaluatePlan` (`Math.Max(ForgeUnits, FurnaceYield)`) and `recipeCap == 0` handling; filtered `Owner.Items` with `ItemOperations.CountsById` in `CraftOptimizer` (`Optimize` & `ComputeMaxBatches`) and `CraftPreviewBuilder` to exclude engraved/filled stacks.

## v2.1.3 (game 1.1.0)

- **v1.1.0 Compatibility & Clan Gather Access**:
  - Updated `gameVersion` to `1.1.0` and verified all 44 `CraftingUiPatches` reflection/Harmony hooks and `ItemCodexWindow` Pinyin search compatibility against v1.1.0.
  - Updated `MaterialSourcingService` to read live `GatherAccess.ContributionCost` so v1.1.0 free player-clan managed fields (`ContributionCost == 0`) are labeled `Clan (Free)` / `家族(免费)` with `accessTier = 0` instead of being penalized as `Sect (20 contrib/d)` in `cheapest`/`easiest` sorts.
  - Updated `CraftPreviewBuilder.EvaluatePlaced` to respect `req.Commissioned` and `CraftingService.RecipeCapOf` caps consistently with `CraftOptimizer`.

## v2.1.2 (game 1.0.2)

- **Compendium Watch/Follow Fix (`AfterCodexBuildPage`)**:
  - Wrapped `CodexWatch` and `CodexOptSourceBtn` inside a `VBoxContainer` (`CodexOptActionBox`) when inside the vanilla `MarginContainer`, preventing `Source` from stacking on top of and blocking the vanilla `Watch / Follow` button (restoring item following and market/auction buy orders).
- **v1.0.2 Reflection & Toolbar Layout Fixes (`CraftingUiPatches`)**:
  - Fixed `CraftingService` primary-constructor field lookup (`<content>P`) so optimizer auto-fill interception activates reliably on v1.0.2.
  - Fixed `BuildingRoomScene._alchemyFrugalBar` field type (`Control?`) and moved the Alchemy optimizer toolbar into a dedicated non-overlapping `HFlowContainer` (`CraftOptAlchemyBar`) above the tray bar, preventing overlap with the vanilla recipe press banner or `Clear`/`×` buttons.
  - Wrapped Forge top-middle optimizer controls inside an `HFlowContainer` (`CraftOptForgeFlow`) to prevent horizontal overflow.

## v2.1.1 (game 1.0.2)

- **Modal Overflow & Close Reliability Fix (`SourcingModal`, `PlannerModal`, `PreviewModal`, `OptimizerPanel`)**:
  - Replaced small fixed center pixel offsets + disabled horizontal scrolling (which caused `SourcingModal` and other panels to expand past the right edge of the `3840×2160` UI canvas and clip the `×` close button offscreen) with viewport-anchored responsive panels (`ModalShell`), wrapping `HFlowContainer` toolbars/steppers, `WordSmart` wrapped labels, and `ScrollMode.Auto`.
  - Added a dimmed backdrop (`Click outside` to close), `Escape` and `RightClickBack` closing (popping topmost modal first), `F9` toggle-to-close on `SourcingModal`, and automatic modal dismissal on `ScreenRouter.Navigate`.
- **v1.0.2 Compatibility**:
  - Updated `CraftOptimizer` to respect v1.0.2 `CraftingService.RecipeCapOf` / `RecipeBooks.IsPlayer` caps (including `AlwaysRequiredFamilies` that cap at `0` until the recipe book is learned, surfacing a clear warning instead of mispredicting).
  - Updated `AfterBuildEngravingWorkspace` to skip `EngravingRules.PatternLocked` items (e.g., `item.rootless_blunt_sword`).

## v2.1.0 (game 1.0.1)

- **Bulk & Most Stock Material Sourcing (`最多存货 / 批量`)**:
  - Added explicit **Most Stock / Bulk** (`most_stock`) sorting mode alongside audited **Cheapest**, **Closest**, **Fastest**, and **Easiest** modes so each mode matches its name and trade-offs.
  - Fixed shared county market pool deduplication (`MarketPoolDefinition.PoolIdOf`), local buyer reputation factors (`LocalBuyFactor`), and marginal scarcity pricing (`BuyUnitsAt`).
  - Added real `SourceKnowledge` fog-of-war respect, `special.*` location reachability, `GatherRules.Available` / `StockCapacity` + `HarvestBonusPct` + `FieldTending.HarvestSpeed` + daily regen rates, `RestockKind` classifications, and 8 missing V1.0.1 `ItemSourceKind` labels.
  - Removed premature display slicing from the consolidated shopping planner so alternative-item spillover, county consolidation, and shortfall trade-offs work across all vendors.
  - Added interactive quantity steppers for single-item lookup and a world-keyed **Shopping Basket** with `Subtract Owned` toggle and per-item removal.
- **Market-Aware Valuation & Mixed-Grade / Multi-Slot Solver**:
  - Replaced static scarcity heuristics with `MarketValuationContext`, distinguishing base catalog value, live buy/replacement cost, owned-material opportunity cost, and missing-item acquisition cost (plus `EngravingTiers` and `ForgeClasses` utility).
  - Jointly enumerates multiple `tier=true` slots for Talismans and Meals, supports Batch/0-fill-slot recipes, resolves actual output tier when `TargetTier == 0`, skips phantom quality DP on non-quality-bearing outputs, and computes exact `Quality=q` `MarketRules.SellPrice`.
  - Added additive `DepletionPenalty` tie-breaking to prefer consuming higher-surplus materials when costs and quality are tied.
  - Upgraded `ObtainableNow` recipe planning to use realistic purchasable/gatherable stock and acquisition-cost-aware ingredient selection, plus sequential multi-batch allocation.
- **Suite Hotkey Alignment (`F9`)**:
  - Moved hovered-item quick sourcing from `F8` to `F9` (`sourceHotkey: "F9"` with chord support such as `Shift+F9`, `Ctrl+Shift+S`) to eliminate conflict with *Smarter Combat AI & QoL* (`F8`), keeping the full suite conflict-free (`F6` Crafting Optimizer, `F7` Clear Choices, `F8` Smarter Combat AI & QoL, `F9` Hovered-Item Quick Source).

## v2.0.1 (game 1.0.1)

- Initial V1.0.1 release with 4-mode optimizer, quality targets, recipe planner, outcome previews, and grouped material sourcing.
