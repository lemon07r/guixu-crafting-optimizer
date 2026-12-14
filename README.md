# Crafting Optimizer / 炼制筹算 — Smart Fill, Previews & Sourcing / 智能配料与成色寻材 (V1.0.1)

Non-cheating crafting quality-of-life mod for **Guixu: Mortal Realm** (V1.0.1), supporting **Alchemy (炼丹)**, **Artificing (炼器)**, **Talismans (符箓)**, **Arrays (阵法)**, and **Gear Refining (重炼)**.

## Features

- **3 Optimization Modes (+ Vanilla):**
  - **Economy (省料):** Minimum material cost for the exact target grade (supports mixed-grade recipes, e.g. Grade 1 + Grade 4 herbs to craft a Grade 2 pill).
  - **Balanced (均衡):** Best quality-to-cost trade-off with waste avoidance and automatic saturation cap once 100% Top quality is reached.
  - **Quality (极品):** Maximizes expected quality / Talisman extra potency while avoiding wasted excess materials.
- **Affix & Regional Prefix Targeting (炼器):** Automatically fills `>50%` stat-biased materials for guaranteed Line 2 (`ForgeRules.SecondLine`) or `>50%` regional specialty materials for guaranteed `「Origin·Name」` prefixes (`GearSpecialtyRules.FromPieces`).
- **Guaranteed vs. Random Previews:** Clear breakdown of output grade, caps, yield, material cost & savings vs. vanilla Fill Recipe, exact `ForgeScore` components, Nascent Soul Craft Insight `+1` promotion, and exact quality/affix probabilities.
- **Material Preservation (`F6`):** Protect wonders, rare materials in Economy mode, minimum stock reserves, and specific items across both auto-fill and Gear Refining.
- **Material Sourcing:** Compare live shop stock, prices, gathering daily rates, and travel days with a shopping summary (respecting discovery fog by default).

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
