# Crafting Optimizer & Material Planner / 炼制筹算 — Smart Fill, Recipe Planning, Previews & Sourcing (V1.0.1)

Non-cheating crafting quality-of-life and planning mod for **Guixu: Mortal Realm** (V1.0.1), supporting **Alchemy (炼丹)**, **Artificing (炼器)**, **Talismans (符箓)**, **Arrays (阵法)**, **Gear Refining (重炼)**, **Engraving (刻纹)**, and **Cave Facility Upgrades (洞府升级)**.

## Features (v2.0.0)

- **4 Direct Optimization Modes (+ Vanilla), Orthogonal to Save Mats:**
  - **Economy (省料):** Minimum material cost for the exact target grade (supports mixed-grade recipes without unwanted grade bumps).
  - **Balanced (均衡):** Best quality-to-cost trade-off with waste avoidance and automatic saturation cap.
  - **Quality (极品):** Maximizes expected quality / Talisman extra potency while avoiding wasted excess materials.
  - **Profit (收益):** Maximizes expected net profit (`Expected Sale Value - Input Cost`), accounting for quality multipliers, yield, and failure/waste odds.
  - **Save Mats (`省料`)** remains orthogonal: when checked, auto-fill caps ingredient count to the minimum required pieces under any mode.
  - **Quality Targets & Full-Tray Re-optimize:** Require minimum quality & probability (e.g., `Top >= 90%`), hold `Shift` on Fill Recipe (or toggle in `F6`) to re-optimize the full tray, and view craftable batch/product counts.
- **Inventory-Independent Recipe Planner (`Plan / 筹算`):**
  - Plan optimal Economy / Balanced / Quality / Profit recipes and worthwhile alternatives even for materials you do not own yet.
  - Switch between **Obtainable Now** and **All Catalog** scopes, plan multi-batch quantities, explore all 2nd-line affixes and regional prefixes with live compatibility checks (`Auto-Synergy` vs `Incompatible`), and apply owned plans directly to the tray.
- **Rich Outcome Previews & Equipped Gear Comparison (`Preview / 预览`):**
  - Switch between **Placed Tray** and **Proposed Plan** with vanilla-style details: guaranteed stats/ranges/consumable scaling, exact quality & random line probabilities, equipped gear comparison (`GearReadout.Against`), expected sale/profit, and collapsible `ForgeScore` breakdown.
  - Compare all 4 modes side-by-side and apply with one click.
- **Individual Sourcing & Grouped Shopping Assistant (`Source / 寻材`, `F8`):**
  - **Anywhere Lookup:** Press `F8` while hovering any item tooltip, click `Source` in the **Item Codex (`万物谱`)**, or use quick `Source` buttons on **Cave Upgrades**, **Gear Refining**, and **Engraving**.
  - **Grouped Routes & Travel:** Groups shopping lists by `County -> Location -> Vendor/Gather Site` with teleport availability/stone costs, overland travel days, out-of-stock restock rates, Beast/Garden/Ruins/Sect/Craftable sources, and 4 sort modes (`Cheapest / Closest / Fastest / Easiest`).
  - **Consolidated Shopping List:** Add missing materials across recipes/upgrades and export a plain-text copyable checklist.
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

## Companion Mods

- [Smarter Auto Combat & Auto-Chat / 智能自动战斗与自动闲谈](https://steamcommunity.com/sharedfiles/filedetails/?id=3850344539)
- [Clear Choices / 明示抉择 — Outcome & Mechanic Previews](https://steamcommunity.com/sharedfiles/filedetails/?id=3852208722)
