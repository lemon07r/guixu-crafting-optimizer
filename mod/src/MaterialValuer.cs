using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Xgame.Application.Contracts;
using Xgame.Application.Crafting;
using Xgame.Application.Items;
using Xgame.Domain.Content;
using Xgame.Domain.World;

namespace CraftingOptimizer;

public sealed record MaterialUseSummary(
    string ItemId,
    IReadOnlyList<string> RecipeNames,
    IReadOnlyList<string> ForgeClasses,
    IReadOnlyList<string> CaveUpgrades,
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
    bool IsSpecialty);

public static class MaterialValuer
{
    private static readonly ConcurrentDictionary<string, double> ScarcityCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, MaterialUseSummary> UseCache = new(StringComparer.Ordinal);

    public static MaterialUseSummary UsesOf(IContentCatalog content, string itemId)
    {
        if (string.IsNullOrEmpty(itemId))
        {
            return new MaterialUseSummary(string.Empty, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<int>());
        }

        return UseCache.GetOrAdd(itemId, id =>
        {
            ItemDefinition? item = content.Items.Find(id);
            if (item == null)
            {
                return new MaterialUseSummary(id, Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<int>());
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

            var upgrades = new List<string>();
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
                            upgrades.Add($"{block.DisplayName} Lv.{lvl + 2}");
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
                upgrades.Distinct(StringComparer.Ordinal).ToList(),
                engraveTiers);
        });
    }

    public static MaterialValueBreakdown Explain(
        ItemDefinition item,
        int ownedQty,
        IContentCatalog content,
        string? targetSpecialtyId = null)
    {
        IReadOnlyList<ItemSourceKind> sources = ItemSources.Of(content, item.Id);
        bool hasShop = sources.Contains(ItemSourceKind.Shop);
        bool hasGather = sources.Contains(ItemSourceKind.Gather) || sources.Contains(ItemSourceKind.Garden);
        GearSpecialtyDefinition? spec = GearSpecialtyRules.OfMaterial(content.CombatModel.Gear ?? GearLinesDefinition.Empty, item.Id);
        MaterialUseSummary uses = UsesOf(content, item.Id);
        double eff = EffectiveCost(item, ownedQty, content, targetSpecialtyId);
        return new MaterialValueBreakdown(
            item.Id,
            Math.Max(0, item.BaseValueStones),
            eff,
            uses.TotalUses,
            hasShop,
            hasShop || hasGather,
            spec != null);
    }

    public static double EffectiveCost(
        ItemDefinition item,
        int ownedQty,
        IContentCatalog content,
        string? targetSpecialtyId = null)
    {
        double baseVal = Math.Max(1, item.BaseValueStones);

        double rarityFactor = item.Rarity switch
        {
            "wonder" => 8.0,
            "rare" => 2.2,
            _ => 1.0
        };

        double scarcityFactor = ScarcityCache.GetOrAdd(item.Id, id =>
        {
            IReadOnlyList<ItemSourceKind> sources = ItemSources.Of(content, id);
            bool hasShop = sources.Contains(ItemSourceKind.Shop);
            bool hasGather = sources.Contains(ItemSourceKind.Gather) || sources.Contains(ItemSourceKind.Garden);
            if (!hasShop && !hasGather) return 2.0;
            if (!hasShop && hasGather) return 1.25;
            return 1.0;
        });

        double specialtyFactor = 1.0;
        GearSpecialtyDefinition? spec = GearSpecialtyRules.OfMaterial(content.CombatModel.Gear ?? GearLinesDefinition.Empty, item.Id);
        if (spec != null && !string.Equals(spec.Id, targetSpecialtyId, StringComparison.Ordinal))
        {
            specialtyFactor = 1.4;
        }

        MaterialUseSummary uses = UsesOf(content, item.Id);
        double upgradePenalty = uses.CaveUpgrades.Count > 0 ? 0.15 : 0.0;
        double useFactor = 1.0 + 0.04 * Math.Min(uses.RecipeNames.Count, 6) + upgradePenalty;

        double stockFactor = ownedQty >= 12 ? 0.92 : ownedQty <= 2 ? 1.15 : 1.0;

        return baseVal * rarityFactor * scarcityFactor * specialtyFactor * useFactor * stockFactor;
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
        if (usable < ownedQty && usable == placedQty)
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
        string? targetSpecialtyId = null)
    {
        double sum = 0;
        foreach (var (id, qty) in inputs)
        {
            if (qty <= 0) continue;
            ItemDefinition? def = content.Items.Find(id);
            if (def == null) continue;
            sum += EffectiveCost(def, ownedByItem.GetValueOrDefault(id), content, targetSpecialtyId) * qty;
        }
        return sum;
    }
}
