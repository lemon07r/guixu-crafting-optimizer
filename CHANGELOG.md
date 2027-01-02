# Changelog

## v2.3.1 (game 2.3.0, `bugbeta` branch)

- **Can I wear it?** For gear, the planner and the preview now say whether you can wear the result now, need to refine it first, or can't wear it yet, for a self-made and a commissioned piece. The answer comes from the game's own rule, which lets you wear what you made yourself at any grade.
- **Upgrade route to higher gear**: when a commissioned piece would be too high for your realm, or you aim above your own skill, a hint explains making Tier 1 yourself and paying a forge to upgrade it, with the stones and pieces this takes.
- **Plan a whole set**: "Reserve This Plan" sets a plan's materials aside. Later plans treat them as used, material choice and prices start from what they leave in the shops, and the shopping list adds their needs to what you listed yourself. Click a reserved plan to release it, for example before you craft it. Loading a save, continuing as an heir or closing the game drops the reservations and the shopping list.
- **Waste warning**: a plan with a waste chance of 25% or more now says so, and the preview button shows the waste chance instead of the top-quality chance.
- **Owned Only** also uses spare materials you own when they raise the quality cheaply, without costing you a batch of the run.
- **Fixed**: with no crafting skill yet, a Tier 1 plan was marked as not ready although the game lets you make it.
- **Fixed**: the planner's skill warning showed the craft's Chinese name in English.
- When your tool can't reach the chosen tier, the planner mentions a better one in the same room.

## v2.3.0 (game 2.3.0, `bugbeta` branch)

- **`F9` no longer starts a quick load**: the game uses `F9` for quick load too, so sourcing an item also loaded your last quick save. Now the mod keeps the key press when it opens or closes the finder. With no item under the mouse and the finder closed, `F9` quick-loads as usual, even if the planner or settings are open. This also holds if you change either key.
- **Multi-batch plans you can really craft**: every batch now draws from the same stock, so nothing is counted twice. Batches may use up to four different trays. If materials run short, the plan says how many batches it covers, and its amounts and cost are for those. When trays differ, each one shows its own odds and guaranteed stats.
- **Apply no longer loses your tray**: a plan is checked by the game's own rules first. If it can't be placed, you see why and the old tray stays. While crafting is in progress, including during a help request, Apply and full-tray refill leave the tray alone. If a refill fails halfway, you get the old tray back. With the game's extra-Wonder option on, the game fills by its own rules, so the tray is no longer cleared first.
- **Protected and reserved materials**: a plan that needs them can no longer be applied, even if you changed the setting after opening the planner. Applying replaces the whole tray, including what you placed by hand, and the button now says so. Changing a setting while the planner is open plans again. If you own less than your reserve, the amount to buy now includes what is missing from it.
- **Appraisal (new in 2.3.0)**: Obtainable plans no longer count gathered materials you haven't appraised, and the `F6` material list hides their names as the game does. `F9`, the finder and the planner no longer reveal an unappraised item's name either, unless a shop you know sells it. Shop goods still count, because buying them identifies them.
- **Treasure Barge**: the material finder lists its goods, prices, when they change, and how many wanted items it still takes.
- **Books**: the finder now tells books that restock every year from books that may not return, also after they sell out.
- **Sect gathering**: fields of one sect share your contribution, so a plan stops at the batches it can pay for. If it can't pay for even one, the plan says so.
- **Costs and shopping list**: prices rise as you buy more, just as in the shop. Plans count only what can be gathered now, and owned items are no longer subtracted twice.
- **Save Mats** always picks the fewest pieces. It could use 12 where 6 were enough when mixing tiers. Between equally small trays it now picks the best one, which it sometimes missed for talisman blanks.
- **Faster**: in tests, plans took about 40-50% less time for 1 or 10 batches and about 80% less for 99. The planner now works in short steps and shows "Calculating" instead of freezing the game. It can still stutter briefly, in tests for about a quarter of a second at worst. A large plan can still take two or three seconds. Picking another finished plan is instant.
- **Windows**: the finder now opens in front of the planner, and Escape closes the front window first.
- **English text**: item, facility and trait names that stayed in Chinese are translated, the planner says what each row chooses, and the cost per unit explains why it can be higher than the input.
- The older game notice now warns that saves made by 2.3.0 can't be opened by older versions.
- **Checked against brute force**: 72,000 random small cases had no illegal trays and no missed recipes. Two results were below the best, one by 20% and one by 0.01%.
- Tooling: the solver oracle now works out results and fees itself, fails on wasteful Save Mats plans, `--profile` measures speed, and `verify.sh` checks the game members the mod uses. Gaps on an older build only warn.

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
