using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Xgame.Application.Contracts;
using Xgame.Application.Crafting;
using Xgame.Application.Items;
using Xgame.Application.World;
using Xgame.Domain.Content;
using Xgame.Domain.World;

namespace CraftingOptimizer;

public sealed record MaterialUseSummary(
    string ItemId,
    IReadOnlyList<string> RecipeNames,
    IReadOnlyList<string> ForgeClasses,
    IReadOnlyList<(string Name, int Level)> CaveUpgrades,
    IReadOnlyList<int> EngravingTiers)
{
    public int TotalUses => RecipeNames.Count + ForgeClasses.Count + CaveUpgrades.Count + EngravingTiers.Count;
}

public sealed record MaterialValueBreakdown(
    string ItemId,
    int BaseStones,
    double EffectiveCost,
    int UsefulnessCount,
    bool IsBuyable,
    bool IsRenewable,
    bool IsSpecialty,
    double BuyReplacementCost = 0.0,
    double OwnedOpportunityCost = 0.0);

public sealed class MarketValuationContext
{
    private readonly WorldSnapshot? _world;
    private readonly IContentCatalog _content;
    private readonly ConcurrentDictionary<string, ItemAcquisitionSnapshot> _acqCache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string ItemId, int Owned, string? Specialty, OptimizeMode Mode), double> _unitCosts = new();
    private readonly IReadOnlyDictionary<string, int>? _ownedUsableOverride;
    private readonly IReadOnlyDictionary<string, double>? _missingCostOverride;

    public MarketValuationContext(
        WorldSnapshot? world,
        IContentCatalog content,
        IReadOnlyDictionary<string, int>? ownedUsableOverride = null,
        IReadOnlyDictionary<string, double>? missingCostOverride = null)
    {
        _world = world;
        _content = content;
        _ownedUsableOverride = ownedUsableOverride;
        _missingCostOverride = missingCostOverride;
    }

    public ItemAcquisitionSnapshot? GetAcquisition(string itemId)
    {
        if (_world == null || string.IsNullOrEmpty(itemId)) return null;
        return _acqCache.GetOrAdd(itemId, id => MaterialSourcingService.InspectAcquisition(_world, _content, id, includeUndiscovered: false));
    }

    private readonly ConcurrentDictionary<(string Discipline, string ClassId, int Tier, string? Preferred, string? Reader), ItemDefinition?> _products = new();
    private readonly ConcurrentDictionary<(string ItemId, int Score, bool Insight), (double Waste, double Top, double Quality, double UnitSale)> _outcomes = new();

    /// <summary>The item this class yields at a capped tray tier, honouring the player's pick.</summary>
    public ItemDefinition? ProductOf(ForgeModelDefinition forge, string classId, int cappedTier, string? preferredId, WorldCharacter? reader) =>
        _products.GetOrAdd((forge.Discipline, classId, cappedTier, preferredId, reader?.PersonId), _ =>
        {
            GearLinesDefinition gear = _content.CombatModel.Gear ?? GearLinesDefinition.Empty;
            var made = ForgeRules.Candidates(classId, cappedTier, _content.Items, gear, forge);
            ItemDefinition? pick = (string.IsNullOrEmpty(preferredId) ? null : made.FirstOrDefault(c => c.Id == preferredId)) ?? made.FirstOrDefault();
            int book = pick == null || reader == null ? int.MaxValue : RecipeBooks.CapOf(reader, pick, _content);
            if (pick == null || pick.Tier <= book) return pick;
            string family = RecipeBookCatalog.KeyOf(pick);
            for (int tier = book; tier > 0; tier--)
            {
                ItemDefinition? lower = ForgeRules.Candidates(classId, tier, _content.Items, gear, forge).FirstOrDefault(c => RecipeBookCatalog.KeyOf(c) == family);
                if (lower != null) return lower;
            }
            return null;
        });

    public (double Waste, double Top, double Quality, double UnitSale) OutcomeOf(ForgeModelDefinition forge, ItemDefinition product, int score, bool insight) =>
        _outcomes.GetOrAdd((product.Id, score, insight), _ =>
        {
            CraftOptimizer.ComputeQualityStats(forge, _content.ItemQuality, score, insight, out var _, out double waste, out double top, out double quality, out var _);
            return (waste, top, quality, CraftOptimizer.EstimateExpectedSaleStones(product, _content, score, insight, 1, forge));
        });

    public double GetUnitCost(ItemDefinition item, int ownedUsable, string? targetSpecialtyId, OptimizeMode mode) =>
        _unitCosts.GetOrAdd((item.Id, ownedUsable, targetSpecialtyId, mode), _ => ComputeUnitCost(item, targetSpecialtyId, mode));

    private double ComputeUnitCost(ItemDefinition item, string? targetSpecialtyId, OptimizeMode mode)
    {
        ItemAcquisitionSnapshot? acq = GetAcquisition(item.Id);

        // 1. Base & Buy/Replacement Cost
        double baseVal = Math.Max(1, item.BaseValueStones);
        int catalogBuy = Math.Max(1, MarketRules.BuyPrice(item, _content.EconomyModel));
        int catalogSell = Math.Max(1, MarketRules.SellPrice(item, _content.EconomyModel));

        bool hasLiveVendor = acq != null && acq.BestUnitBuyPrice < int.MaxValue && acq.TotalShopStock > 0;
        double liveBuy = hasLiveVendor ? acq!.BestUnitBuyPrice : catalogBuy;

        // 2. Scarcity & Renewability (live world aware when world != null, catalog fallback otherwise)
        IReadOnlyList<ItemSourceKind> staticSources = ItemSources.Of(_content, item.Id);
        bool staticShop = staticSources.Contains(ItemSourceKind.Shop);
        bool staticGather = staticSources.Contains(ItemSourceKind.Gather) || staticSources.Contains(ItemSourceKind.Garden);

        double scarcityFactor;
        if (acq != null)
        {
            if (hasLiveVendor && acq.TotalShopStock >= 5) scarcityFactor = 1.0;
            else if (hasLiveVendor || acq.HasOpenGather) scarcityFactor = 1.15;
            else if (acq.HasKnownVendor || acq.TotalGatherStock > 0) scarcityFactor = 1.35;
            else if (!staticShop && !staticGather) scarcityFactor = 2.0;
            else scarcityFactor = 1.65;
        }
        else
        {
            scarcityFactor = (!staticShop && !staticGather) ? 2.0 : (!staticShop && staticGather) ? 1.25 : 1.0;
        }

        double rarityFactor = item.Rarity switch
        {
            "wonder" => 6.5,
            "rare" => 2.0,
            _ => 1.0
        };

        double specialtyFactor = 1.0;
        GearSpecialtyDefinition? spec = GearSpecialtyRules.OfMaterial(_content.CombatModel.Gear ?? GearLinesDefinition.Empty, item.Id);
        if (spec != null && !string.Equals(spec.Id, targetSpecialtyId, StringComparison.Ordinal))
        {
            specialtyFactor = 1.4;
        }

        MaterialUseSummary uses = MaterialValuer.UsesOf(_content, item.Id);
        double upgradePenalty = uses.CaveUpgrades.Count > 0 ? 0.15 : 0.0;
        double engravePenalty = uses.EngravingTiers.Count > 0 ? 0.10 : 0.0;
        double recipePenalty = 0.035 * Math.Min(uses.RecipeNames.Count, 6);
        double forgePenalty = 0.015 * Math.Min(uses.ForgeClasses.Count, 4);
        double useFactor = 1.0 + recipePenalty + forgePenalty + upgradePenalty + engravePenalty;

        // 3. Owned opportunity cost vs Acquisition/Replacement cost
        if (_ownedUsableOverride != null && _ownedUsableOverride.TryGetValue(item.Id, out int realOwnedUsable))
        {
            // Planner mode: if item isn't owned in real inventory, price it at actual acquisition cost!
            if (realOwnedUsable <= 0)
            {
                double acqCost = _missingCostOverride != null && _missingCostOverride.TryGetValue(item.Id, out double mc)
                    ? mc
                    : liveBuy;
                return Math.Max(1.0, acqCost * rarityFactor * specialtyFactor * (scarcityFactor > 1.3 ? 1.15 : 1.0));
            }
        }

        if (mode == OptimizeMode.Profit)
        {
            // Profit mode evaluates true economic cost:
            // Easily replaceable / buyable items cost ~sell/replacement blend; scarce non-buyables carry scarcity premium.
            double economicBase = hasLiveVendor
                ? Math.Min(liveBuy, Math.Max(catalogSell, baseVal * 0.85))
                : catalogSell * scarcityFactor;
            return Math.Max(1.0, economicBase * (item.Rarity == "wonder" ? 3.5 : item.Rarity == "rare" ? 1.4 : 1.0) * specialtyFactor);
        }

        // Owned opportunity cost scales from liquidation/replacement floor up by rarity, scarcity, and multi-usefulness.
        double oppBase = hasLiveVendor
            ? Math.Min(liveBuy, Math.Max(catalogSell, baseVal))
            : Math.Max(baseVal, catalogSell) * scarcityFactor;

        return Math.Max(1.0, oppBase * rarityFactor * specialtyFactor * useFactor);
    }
}

public static class MaterialValuer
{
    private static readonly ConcurrentDictionary<string, MaterialUseSummary> UseCache = new(StringComparer.Ordinal);

    /// <summary>What else the material is good for, as the sourcing window lists it.</summary>
    public static string UsesText(MaterialUseSummary uses)
    {
        string Names(IEnumerable<string> names) => string.Join(UiTextHelper.L("、", ", "), names);
        var parts = new List<string>();
        if (uses.RecipeNames.Count > 0) parts.Add(UiTextHelper.L("配方: ", "Recipes: ") + Names(uses.RecipeNames.Take(3).Select(UiTextHelper.T)));
        if (uses.CaveUpgrades.Count > 0) parts.Add(UiTextHelper.L("洞府升级: ", "Upgrades: ") + Names(uses.CaveUpgrades.Take(2).Select(u => $"{UiTextHelper.T(u.Name)} Lv.{u.Level}")));
        if (uses.EngravingTiers.Count > 0) parts.Add(UiTextHelper.L($"刻纹: {string.Join("/", uses.EngravingTiers)}品", $"Engrave: T{string.Join("/T", uses.EngravingTiers)}"));
        return string.Join(" | ", parts);
    }

    public static MaterialUseSummary UsesOf(IContentCatalog content, string itemId)
    {
        if (string.IsNullOrEmpty(itemId))
        {
            return new MaterialUseSummary(string.Empty, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<(string, int)>(), Array.Empty<int>());
        }

        return UseCache.GetOrAdd(itemId, id =>
        {
            ItemDefinition? item = content.Items.Find(id);
            if (item == null)
            {
                return new MaterialUseSummary(id, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<(string, int)>(), Array.Empty<int>());
            }

            var recipes = RecipeUses.Of(content, item)
                .Select(r => r.DisplayName)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var forgeClasses = new List<string>();
            GearLinesDefinition gear = content.CombatModel.Gear ?? GearLinesDefinition.Empty;
            foreach (ForgeModelDefinition forge in content.CraftModel.ForgeModels)
            {
                if (!ForgeRules.IsMaterial(item, forge)) continue;
                foreach (var (cid, cname, _) in forge.ClassesIn(gear))
                {
                    ForgeKindDefinition? kind = forge.KindOf(cid);
                    if (kind != null && kind.SlotList.Count > 0)
                    {
                        if (kind.SlotList.Any(s => s.Accepts(item)))
                        {
                            forgeClasses.Add(cname);
                        }
                    }
                    else if (!forge.Slotted)
                    {
                        forgeClasses.Add(cname);
                    }
                }
            }

            var upgrades = new List<(string Name, int Level)>();
            HomeUpgradeModel? hu = content.CraftModel.HomeUpgrade;
            if (hu != null)
            {
                foreach (HomeUpgradeBlock block in hu.Blocks)
                {
                    for (int lvl = 0; lvl < block.Levels.Count; lvl++)
                    {
                        HomeUpgradeLevel level = block.Levels[lvl];
                        bool matches = level.Materials.Any(m =>
                            (!string.IsNullOrEmpty(m.ItemId) && string.Equals(m.ItemId, item.Id, StringComparison.Ordinal)) ||
                            (string.IsNullOrEmpty(m.ItemId) && !string.IsNullOrEmpty(m.ClassId)
                                && string.Equals(m.ClassId, item.CraftClass, StringComparison.Ordinal)
                                && item.Tier >= m.Tier
                                && item.Rarity != "wonder"
                                && item.Equipment == null
                                && item.Tool == null));
                        if (matches)
                        {
                            upgrades.Add((block.DisplayName, lvl + 2));
                        }
                    }
                }
            }

            var engraveTiers = new List<int>();
            foreach (var kv in content.Engravings.CostByTier)
            {
                if (int.TryParse(kv.Key, out int tier) && kv.Value.Any(e => string.Equals(e.ItemId, item.Id, StringComparison.Ordinal)))
                {
                    engraveTiers.Add(tier);
                }
            }
            engraveTiers.Sort();

            return new MaterialUseSummary(
                id,
                recipes,
                forgeClasses.Distinct(StringComparer.Ordinal).ToList(),
                upgrades.Distinct().ToList(),
                engraveTiers);
        });
    }

    public static MaterialValueBreakdown Explain(
        ItemDefinition item,
        int ownedQty,
        IContentCatalog content,
        string? targetSpecialtyId = null,
        MarketValuationContext? market = null)
    {
        IReadOnlyList<ItemSourceKind> sources = ItemSources.Of(content, item.Id);
        bool hasShop = sources.Contains(ItemSourceKind.Shop);
        bool hasGather = sources.Contains(ItemSourceKind.Gather) || sources.Contains(ItemSourceKind.Garden);
        GearSpecialtyDefinition? spec = GearSpecialtyRules.OfMaterial(content.CombatModel.Gear ?? GearLinesDefinition.Empty, item.Id);
        MaterialUseSummary uses = UsesOf(content, item.Id);
        double eff = EffectiveCost(item, ownedQty, content, targetSpecialtyId, market, OptimizeMode.Balanced);
        double buyCost = market?.GetAcquisition(item.Id) is ItemAcquisitionSnapshot acq && acq.BestUnitBuyPrice < int.MaxValue
            ? acq.BestUnitBuyPrice
            : MarketRules.BuyPrice(item, content.EconomyModel);
        double oppCost = EffectiveCost(item, ownedQty, content, targetSpecialtyId, market, OptimizeMode.Economy);

        return new MaterialValueBreakdown(
            item.Id,
            Math.Max(0, item.BaseValueStones),
            eff,
            uses.TotalUses,
            hasShop,
            hasShop || hasGather,
            spec != null,
            buyCost,
            oppCost);
    }

    public static double EffectiveCost(
        ItemDefinition item,
        int ownedQty,
        IContentCatalog content,
        string? targetSpecialtyId = null,
        MarketValuationContext? market = null,
        OptimizeMode mode = OptimizeMode.Balanced)
    {
        int reserve = ModConfig.Current.GetReserveFor(item.Id);
        int usableSurplus = Math.Max(0, ownedQty - reserve);
        if (market != null)
        {
            return market.GetUnitCost(item, usableSurplus, targetSpecialtyId, mode);
        }
        return new MarketValuationContext(null, content).GetUnitCost(item, usableSurplus, targetSpecialtyId, mode);
    }

    public static int AvailableCount(
        ItemDefinition item,
        int ownedQty,
        int placedQty,
        bool allowWonder,
        OptimizeMode mode,
        ModConfig config,
        out bool blockedByProtection)
    {
        blockedByProtection = false;
        if (ownedQty <= placedQty)
        {
            return Math.Max(0, placedQty);
        }

        if (config.IsProtected(item.Id))
        {
            blockedByProtection = true;
            return placedQty;
        }

        bool isWonder = ItemTaxonomy.IsWonderMaterial(item);
        if (isWonder && !allowWonder)
        {
            if (config.ProtectWonders || !(mode == OptimizeMode.Quality && config.AllowOptionalWondersInQuality))
            {
                blockedByProtection = true;
                return placedQty;
            }
        }

        if (item.Rarity == "rare" && mode == OptimizeMode.Economy && config.ProtectRareInEconomy)
        {
            blockedByProtection = true;
            return placedQty;
        }

        int reserved = config.GetReserveFor(item.Id);
        int usable = Math.Max(placedQty, ownedQty - reserved);
        if (usable < ownedQty && reserved > 0)
        {
            blockedByProtection = true;
        }
        return usable;
    }

    public static int TotalBaseCost(IEnumerable<(string ItemId, int Quantity)> inputs, ItemCatalogDefinition items)
    {
        int sum = 0;
        foreach (var (id, qty) in inputs)
        {
            if (qty <= 0) continue;
            sum += Math.Max(0, items.Find(id)?.BaseValueStones ?? 0) * qty;
        }
        return sum;
    }

    public static double TotalEffectiveCost(
        IEnumerable<(string ItemId, int Quantity)> inputs,
        IReadOnlyDictionary<string, int> ownedByItem,
        IContentCatalog content,
        string? targetSpecialtyId = null,
        MarketValuationContext? market = null,
        OptimizeMode mode = OptimizeMode.Balanced)
    {
        double sum = 0;
        foreach (var (id, qty) in inputs)
        {
            if (qty <= 0) continue;
            ItemDefinition? def = content.Items.Find(id);
            if (def == null) continue;
            sum += EffectiveCost(def, ownedByItem.GetValueOrDefault(id), content, targetSpecialtyId, market, mode) * qty;
        }
        return sum;
    }
}
