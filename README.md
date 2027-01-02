# 炼丹炼器一键配料、配方预览与材料查询｜炼制筹算 / Crafting Optimizer: Auto-Fill & Material Finder (latest bugbeta)

Non-cheating crafting quality-of-life and planning mod for **Guixu: Mortal Realm** (only the latest `bugbeta` branch is supported), supporting **Alchemy (炼丹)**, **Artificing (炼器)**, **Talismans (符箓)**, **Arrays (阵法)**, **Gear Refining (重炼)**, **Engraving (刻纹)**, and **Cave Facility Upgrades (洞府升级)**.

## Features (v2.2.1)

- **4 Direct Optimization Modes (+ Vanilla), Orthogonal to Save Mats:**
  - **Economy (省料):** Minimum market-aware cost for the exact target grade (exploits mixed-grade combinations like G4+G1 for G2 whenever game rules allow, jointly solves multi-`tier=true` slots for Talismans/Meals, and handles Batch/0-fill-slot recipes).
  - **Balanced (均衡):** Best quality-to-cost trade-off with waste avoidance, automatic saturation cap, and surplus-aware depletion tie-breaking.
  - **Quality (极品):** Maximizes expected quality / Talisman extra potency while avoiding wasted excess materials.
  - **Profit (收益):** Maximizes expected net profit (`Expected Exact-Quality Sale Value - Input Cost`), accounting for `MarketRules.SellPrice` quality multipliers, yield, and failure/waste odds.
  - **Save Mats (`省料`)** remains orthogonal: when checked, auto-fill caps ingredient count to the minimum required pieces under any mode.
  - **Quality Targets & Full-Tray Re-optimize:** Require minimum quality & probability (e.g., `Top >= 90%`), hold `Shift` on Fill Recipe (or toggle in `F6`) to re-optimize the full tray, and view craftable batch/product counts.
- **Inventory-Independent Recipe Planner (`Plan / 筹算`):**
  - Plan optimal Economy / Balanced / Quality / Profit recipes and worthwhile alternatives even for materials you do not own yet.
  - **Obtainable Now** respects realistic vendor/gather stock and lets acquisition costs influence ingredient selection; supports sequential multi-batch allocation, **All Catalog** exploration, 2nd-line affixes & regional prefixes with live compatibility checks (`Auto-Synergy` vs `Incompatible`), and one-click fill when owned.
- **Rich Outcome Previews & Equipped Gear Comparison (`Preview / 预览`):**
  - Switch between **Placed Tray** and **Proposed Plan** with vanilla-style details: guaranteed stats/ranges/consumable scaling, exact quality & random line probabilities, equipped gear comparison (`GearReadout.Against`), expected sale/profit, and collapsible `ForgeScore` breakdown.
  - Compare all 4 modes side-by-side and apply with one click.
- **Bulk Sourcing & Grouped Shopping Assistant (`Source / 寻材`, `F9`):**
  - **Responsive Modals & Easy Dismissal (v2.1.1):** All optimizer windows (`SourcingModal`, `PlannerModal`, `PreviewModal`, `OptimizerPanel`) are viewport-anchored with wrapping toolbars/labels and can be closed via the pinned `×` button, clicking the dimmed backdrop, pressing `Escape` / right-click-back, or toggling `F9`. Respects V1.0.2 `RecipeBooks.IsPlayer` / `AlwaysRequiredFamilies` caps and `EngravingRules.PatternLocked`.
  - **Anywhere Lookup:** Press `F9` (customizable chord in `config.json`) while hovering any item tooltip, click `Source` in the **Item Codex (`万物谱`)**, or use quick `Source` buttons on **Cave Upgrades**, **Gear Refining**, and **Engraving**.
  - **5 Audited Sort Modes:** **Cheapest**, **Most Stock / Bulk** (`most_stock`), **Closest**, **Fastest**, and **Easiest**, with shared county pool deduplication, marginal scarcity pricing, `LocalBuyFactor` reputation discounts, real gather stock & daily regen rates, teleport/travel days, restock info, and 8 V1.0.1 `ItemSourceKind` labels.
  - **Interactive Quantity & Shopping Basket:** Adjust single-item target quantities, add missing items across recipes/upgrades to a world-keyed **Shopping Basket** (with `Subtract Owned` toggle), and export a copyable checklist.
- **Material Preservation (`F6`):**
  - Strict protection for Wonders, Rare materials in Economy mode, per-item protection toggles, and **per-item reserve quantities** (never bypassed on fallback in crafting or refining).

## Build & Verify

```bash
dotnet build mod/src/crafting.optimizer.csproj -c Release
dotnet build bench/CraftingOptimizerBench.csproj -c Release
GAME_DIR="$HOME/.local/share/Steam/steamapps/common/GuixuMortalRealm"
"$GAME_DIR/dotnet/dotnet" --roll-forward Major bench/bin/Release/net8.0/CraftingOptimizerBench.dll
"$GAME_DIR/dotnet/dotnet" --roll-forward Major bench/bin/Release/net8.0/CraftingOptimizerBench.dll --verify-loader
```

`tools/verify.sh` does all of this in one step. The suite compares the solver with a brute-force search that uses only the game's own rules. In 36,000 random small cases it found no illegal trays, no missed recipes, and one result 0.04% below the best. Large inventories are too big to check this way.

## Companion Mods

- [自动战斗AI与隐藏宝箱常显 / Smarter Combat AI & QoL (F8)](https://steamcommunity.com/sharedfiles/filedetails/?id=3850344539)
- [奇遇选项效果预览｜明示抉择 / Clear Choices (F7)](https://steamcommunity.com/sharedfiles/filedetails/?id=3852208722)
