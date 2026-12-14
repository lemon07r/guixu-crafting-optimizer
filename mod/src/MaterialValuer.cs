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

public static class MaterialValuer
{
    private static readonly ConcurrentDictionary<string, double> ScarcityCache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, int> RecipeUseCache = new(StringComparer.Ordinal);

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

        int uses = RecipeUseCache.GetOrAdd(item.Id, id => RecipeUses.Of(content, item).Count);
        double useFactor = 1.0 + 0.05 * Math.Min(uses, 6);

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

        int reserved = Math.Max(0, config.ReserveMinStock);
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
