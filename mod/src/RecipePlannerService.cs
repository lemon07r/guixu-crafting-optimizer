using System;
using System.Collections.Generic;
using System.Linq;
using Xgame.Application.Cognition;
using Xgame.Application.Contracts;
using Xgame.Application.Crafting;
using Xgame.Application.Items;
using Xgame.Application.World;
using Xgame.Domain.Cognition;
using Xgame.Domain.Content;
using Xgame.Domain.World;

namespace CraftingOptimizer;

public enum PlannerScope
{
    ObtainableNow,
    TheoreticalAll
}

public sealed record PlannedIngredient(
    string ItemId,
    string ItemName,
    int Tier,
    int NeedPerBatch,
    int TotalNeed,
    int OwnedUsable,
    int MissingQty,
    int EstAcquisitionStones,
    bool IsObtainableNow);

public sealed record PlannedRecipeEntry(
    string Label,
    OptimizeMode Mode,
    OptimizationPlan Plan,
    int BatchCount,
    IReadOnlyList<PlannedIngredient> Ingredients,
    int TotalMissingCount,
    int EstMissingStones,
    bool CanApplyDirectly,
    bool IsObtainableNow,
    IReadOnlyList<string> UnmetRequirements);

public sealed record ExplorableTarget(
    string Id,
    string Name,
    string Detail,
    bool HasOwnedMaterial);

public sealed record PlannerResult(
    IReadOnlyList<PlannedRecipeEntry> Entries,
    TargetCompatibility Compatibility,
    IReadOnlyList<string> GlobalUnmetRequirements);

public static class RecipePlannerService
{
    public static PlannerResult Plan(
        WorldSnapshot world,
        IContentCatalog content,
        CraftingRecipeDefinition recipe,
        int maxDistinctSlots,
        int targetTier = 0,
        int batchCount = 1,
        PlannerScope scope = PlannerScope.ObtainableNow,
        string? targetStatBias = null,
        string? targetSpecialtyItemId = null,
        int minQualityTarget = 0,
        int minQualityChancePct = 100,
        int toolTier = 1,
        bool commissioned = false,
        string? preferredOutputId = null)
    {
        batchCount = Math.Clamp(batchCount, 1, 99);
        ForgeModelDefinition forge = content.CraftModel.ForgeOf(recipe.CraftDiscipline) ?? content.CraftModel.ForgeRules;
        ForgeKindDefinition? kind = forge.KindOf(recipe.ForgeClass);
        GearLinesDefinition gearLines = content.CombatModel.Gear ?? GearLinesDefinition.Empty;

        WorldCharacter player = world.PlayerCharacter;
        WorldCharacter pool = new CraftingService(content).MaterialPoolAt(world, world.PlayerPersonId, player.LocationId);
        int playerCraftTier = player.TierOf(recipe.CraftDiscipline);
        int evalCraftTier = scope == PlannerScope.TheoreticalAll
            ? Math.Max(playerCraftTier, Math.Max(1, targetTier))
            : playerCraftTier;

        var ownedMap = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (ItemStack s in pool.Items)
        {
            if (s.Quantity > 0) ownedMap[s.ItemId] = ownedMap.GetValueOrDefault(s.ItemId) + s.Quantity;
        }

        // Determine candidate materials & obtainability
        int virtualStockPerItem = Math.Max(20, forge.CapOf(recipe.ForgeClass) * batchCount);
        var virtualStacks = new List<ItemStack>();
        var obtainableSet = new HashSet<string>(StringComparer.Ordinal);

        // Pre-index visible in-stock shop items in known world
        var shopAvailSet = BuildObtainableShopSet(world, content, player);
        var gatherAvailSet = BuildObtainableGatherSet(world, content, player);

        foreach (ItemDefinition item in content.Items.All)
        {
            if (!item.CanDiscard) continue;
            bool eligible = kind != null && kind.SlotList.Count > 0
                ? kind.SlotList.Any(s => s.Accepts(item))
                : ForgeRules.IsMaterial(item, forge);
            if (!eligible) continue;

            int ownedUsable = Math.Max(0, ownedMap.GetValueOrDefault(item.Id) - ModConfig.Current.GetReserveFor(item.Id));
            bool isObtainable = ownedUsable >= 1 || shopAvailSet.Contains(item.Id) || gatherAvailSet.Contains(item.Id);
            if (isObtainable) obtainableSet.Add(item.Id);

            if (scope == PlannerScope.ObtainableNow && !isObtainable) continue;

            // In ObtainableNow, cap to owned + obtainable; if only owned (not in shop/gather), cap to ownedUsable
            int qty = (scope == PlannerScope.ObtainableNow && !shopAvailSet.Contains(item.Id) && !gatherAvailSet.Contains(item.Id))
                ? ownedUsable
                : Math.Max(ownedUsable, virtualStockPerItem);

            if (qty > 0)
            {
                virtualStacks.Add(new ItemStack(item.Id, qty));
            }
        }

        WorldCharacter virtualOwner = player with { Possessions = virtualStacks };

        var compat = CraftOptimizer.CheckTargetCompatibility(content, recipe, targetStatBias, targetSpecialtyItemId);

        var globalUnmet = new List<string>();
        if (targetTier > 0 && playerCraftTier < targetTier)
        {
            globalUnmet.Add(UiTextHelper.L(
                $"当前{recipe.CraftDiscipline}技艺 {playerCraftTier} 品，制作 {targetTier} 品会被压阶（需提升技艺或委托）。",
                $"Current {recipe.CraftDiscipline} Tier {playerCraftTier} < target Tier {targetTier} (will cap unless commissioned)."));
        }
        if (toolTier > 0 && targetTier > 0 && toolTier < targetTier)
        {
            globalUnmet.Add(UiTextHelper.L(
                $"当前工具 {toolTier} 品，可能限制 {targetTier} 品起炼或产量。",
                $"Current tool Tier {toolTier} < target Tier {targetTier}."));
        }

        OptimizationRequest MakeReq(OptimizeMode mode, bool frugal = false, string? specOverride = null) => new(
            World: world,
            Owner: virtualOwner,
            Content: content,
            Recipe: recipe,
            Placed: Array.Empty<(string, int)>(),
            MaxDistinctSlots: maxDistinctSlots,
            Mode: mode,
            TargetTier: targetTier,
            ToolTier: Math.Max(toolTier, scope == PlannerScope.TheoreticalAll ? Math.Max(1, targetTier) : toolTier),
            CraftTier: evalCraftTier,
            AffinityScore: CraftAffinityRules.QualityPoints(player, content.CraftModel, recipe.CraftDiscipline),
            AidScore: CraftAffinityRules.AidQualityPoints(player, content.Items, content.Effects, content.Engravings, content.CultivationMethods, content.CombatMethods, recipe.CraftDiscipline),
            Commissioned: commissioned,
            PreferredOutputId: preferredOutputId,
            TargetStatBias: targetStatBias,
            TargetSpecialtyItemId: specOverride ?? targetSpecialtyItemId,
            Frugal: frugal,
            ComputeVanillaSavings: false,
            MinQualityTarget: minQualityTarget,
            MinQualityChancePct: minQualityChancePct,
            FullTrayReoptimize: true,
            StrictTargets: false,
            AllowOptionalWondersOverride: mode == OptimizeMode.Quality && ModConfig.Current.AllowOptionalWondersInQuality,
            IgnoreProtection: scope == PlannerScope.TheoreticalAll);

        // Note: Temporarily bypass protected item blocks for virtual planning only? No — respect player's ProtectedItemIds unless owned is 0
        var entries = new List<PlannedRecipeEntry>();
        var seenSignatures = new HashSet<string>(StringComparer.Ordinal);

        void TryAddEntry(string label, OptimizeMode mode, OptimizationPlan plan)
        {
            if (!plan.CanCraft || plan.Inputs.Count == 0) return;
            string sig = string.Join("|", plan.Inputs.OrderBy(i => i.ItemId, StringComparer.Ordinal).Select(i => $"{i.ItemId}:{i.Quantity}"));
            if (!seenSignatures.Add(sig)) return;

            var ingList = new List<PlannedIngredient>();
            int totalMissing = 0;
            int estMissingStones = 0;
            bool allObtainable = true;
            var unmet = new List<string>(globalUnmet);

            foreach (var (itemId, qtyPerBatch) in plan.Inputs)
            {
                int totalNeed = qtyPerBatch * batchCount;
                int ownedUsable = Math.Max(0, ownedMap.GetValueOrDefault(itemId) - ModConfig.Current.GetReserveFor(itemId));
                int miss = Math.Max(0, totalNeed - ownedUsable);
                bool obt = obtainableSet.Contains(itemId);
                if (!obt && miss > 0) allObtainable = false;

                int estCost = miss > 0 ? MaterialSourcingService.EstimateAcquisitionCost(world, content, itemId, miss) : 0;
                totalMissing += miss;
                estMissingStones += estCost;

                ingList.Add(new PlannedIngredient(
                    itemId,
                    UiTextHelper.ItemName(content, itemId),
                    Math.Max(1, content.Items.Find(itemId)?.Tier ?? 1),
                    qtyPerBatch,
                    totalNeed,
                    ownedUsable,
                    miss,
                    estCost,
                    obt));
            }

            if (!allObtainable)
            {
                unmet.Add(UiTextHelper.L("部分材料当前未见闻或暂无稳定购买/采集点", "Some materials lack known shop/gather sources"));
            }
            if (!string.IsNullOrEmpty(plan.TargetWarning))
            {
                unmet.Add(plan.TargetWarning);
            }

            bool canApply = totalMissing == 0 && (targetTier <= 0 || playerCraftTier >= plan.ResolvedTier || commissioned);

            entries.Add(new PlannedRecipeEntry(
                label, mode, plan, batchCount, ingList,
                totalMissing, estMissingStones, canApply, allObtainable, unmet));
        }

        // 4 primary modes
        TryAddEntry(UiTextHelper.ModeName(OptimizeMode.Economy), OptimizeMode.Economy, CraftOptimizer.Optimize(MakeReq(OptimizeMode.Economy)));
        TryAddEntry(UiTextHelper.ModeName(OptimizeMode.Balanced), OptimizeMode.Balanced, CraftOptimizer.Optimize(MakeReq(OptimizeMode.Balanced)));
        TryAddEntry(UiTextHelper.ModeName(OptimizeMode.Quality), OptimizeMode.Quality, CraftOptimizer.Optimize(MakeReq(OptimizeMode.Quality)));
        TryAddEntry(UiTextHelper.ModeName(OptimizeMode.Profit), OptimizeMode.Profit, CraftOptimizer.Optimize(MakeReq(OptimizeMode.Profit)));

        // Alternative 1: Owned-only plan (if different)
        var ownedOnlyPlan = CraftOptimizer.Optimize(MakeReq(OptimizeMode.Balanced) with { Owner = pool, CraftTier = playerCraftTier, ToolTier = toolTier, IgnoreProtection = false });
        if (ownedOnlyPlan.CanCraft)
        {
            TryAddEntry(UiTextHelper.L("仅用现有库存", "Owned Only"), OptimizeMode.Balanced, ownedOnlyPlan);
        }

        // Alternative 2: Frugal Balanced (if different)
        TryAddEntry(UiTextHelper.L("省料均衡", "Frugal Balanced"), OptimizeMode.Balanced, CraftOptimizer.Optimize(MakeReq(OptimizeMode.Balanced, frugal: true)));

        // Alternative 3: Explore top regional specialty if none requested & item is gear
        if (string.IsNullOrEmpty(targetSpecialtyItemId) && string.IsNullOrEmpty(targetStatBias))
        {
            var specs = ListExplorableSpecialties(content, recipe, ownedMap);
            var firstSpec = specs.FirstOrDefault(s => s.HasOwnedMaterial) ?? specs.FirstOrDefault();
            if (firstSpec != null)
            {
                var specPlan = CraftOptimizer.Optimize(MakeReq(OptimizeMode.Balanced, specOverride: firstSpec.Id));
                if (specPlan.CanCraft && specPlan.GuaranteedSpecialty != null)
                {
                    TryAddEntry(UiTextHelper.L($"产区特化: {firstSpec.Name}", $"Regional: {firstSpec.Name}"), OptimizeMode.Balanced, specPlan);
                }
            }
        }

        return new PlannerResult(entries, compat, globalUnmet);
    }

    public static IReadOnlyList<ExplorableTarget> ListExplorableBiases(
        IContentCatalog content,
        CraftingRecipeDefinition recipe,
        IReadOnlyDictionary<string, int>? ownedMap = null)
    {
        ForgeModelDefinition forge = content.CraftModel.ForgeOf(recipe.CraftDiscipline) ?? content.CraftModel.ForgeRules;
        var list = new List<ExplorableTarget>();
        foreach (string stat in forge.Bias.Values.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal))
        {
            bool hasOwned = ownedMap != null && ownedMap.Any(kv =>
                kv.Value > 0 && content.Items.Find(kv.Key) is ItemDefinition d && forge.BiasOf(d.CraftClass) == stat);
            list.Add(new ExplorableTarget(stat, UiTextHelper.StatName(stat), stat, hasOwned));
        }
        return list;
    }

    public static IReadOnlyList<ExplorableTarget> ListExplorableSpecialties(
        IContentCatalog content,
        CraftingRecipeDefinition recipe,
        IReadOnlyDictionary<string, int>? ownedMap = null)
    {
        GearLinesDefinition gearLines = content.CombatModel.Gear ?? GearLinesDefinition.Empty;
        ForgeModelDefinition forge = content.CraftModel.ForgeOf(recipe.CraftDiscipline) ?? content.CraftModel.ForgeRules;
        var list = new List<ExplorableTarget>();

        foreach (GearSpecialtyDefinition sp in gearLines.SpecialtyList)
        {
            foreach (string matId in sp.Materials)
            {
                ItemDefinition? mat = content.Items.Find(matId);
                if (mat == null || !ForgeRules.IsMaterial(mat, forge)) continue;
                bool hasOwned = ownedMap != null && ownedMap.GetValueOrDefault(matId) > 0;
                list.Add(new ExplorableTarget(
                    matId,
                    $"{UiTextHelper.T(sp.Origin)}·{UiTextHelper.T(sp.Name)}",
                    $"{UiTextHelper.ItemName(content, matId)} ({UiTextHelper.StatName(sp.Stat)})",
                    hasOwned));
            }
        }
        return list;
    }

    private static HashSet<string> BuildObtainableShopSet(WorldSnapshot world, IContentCatalog content, WorldCharacter player)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        bool revealAll = ModConfig.Current.RevealUndiscoveredSources;
        KnowledgeLedger ledger = KnowledgeLedger.FromSnapshot(world.Knowledge);
        var homeLocs = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (LocationInteriorDefinition interior in content.LocationInteriors)
        {
            string cid = CountyRef.Of(interior.LocationId) ?? "";
            if (!world.CountyIds.Contains(cid, StringComparer.Ordinal)) continue;
            foreach (LocationSlotDefinition slot in interior.Slots)
            {
                if (!slot.ActionList.Contains("trade.buy")) continue;
                if (!revealAll && !SlotVisibility.CanSee(world, ledger, homeLocs, player, slot)) continue;
                if (SectCounters.ClosedTo(content, world.Organizations, player, slot, interior.LocationId) != null) continue;
                foreach (ShopItemDefinition entry in MarketRules.ShelfOf(world.ShopStocks, slot))
                {
                    if (MarketRules.Available(world.ShopStocks, slot, entry) > 0)
                    {
                        set.Add(entry.ItemId);
                    }
                }
            }
        }
        return set;
    }

    private static HashSet<string> BuildObtainableGatherSet(WorldSnapshot world, IContentCatalog content, WorldCharacter player)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        bool revealAll = ModConfig.Current.RevealUndiscoveredSources;
        KnowledgeLedger ledger = KnowledgeLedger.FromSnapshot(world.Knowledge);
        var homeLocs = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (LocationInteriorDefinition interior in content.LocationInteriors)
        {
            string cid = CountyRef.Of(interior.LocationId) ?? "";
            if (!world.CountyIds.Contains(cid, StringComparer.Ordinal)) continue;
            foreach (LocationSlotDefinition slot in interior.Slots)
            {
                if (!slot.FacilityTagList.Contains("facility.gather", StringComparer.Ordinal)) continue;
                if (!revealAll && !SlotVisibility.CanSee(world, ledger, homeLocs, player, slot)) continue;
                if (GatherAccessRules.Of(content, world, player, slot, interior.LocationId).Kind == GatherAccessKind.Denied) continue;

                foreach (string? yId in new[] { slot.YieldItemId, slot.RareYieldItemId, slot.TreasureYieldItemId })
                {
                    if (!string.IsNullOrEmpty(yId) && GatherRules.CanReach(player, yId, content.Items, content.CraftModel.GatheringRules))
                    {
                        set.Add(yId);
                    }
                }
            }
        }
        return set;
    }
}
