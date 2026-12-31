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
    IReadOnlyList<string> UnmetRequirements,
    string MultiBatchNote = "");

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
        CommissionTerms? commission = null,
        string? preferredOutputId = null)
    {
        bool commissioned = commission != null;
        toolTier = commission?.ToolTier ?? toolTier;
        batchCount = Math.Clamp(batchCount, 1, 99);
        ForgeModelDefinition forge = content.CraftModel.ForgeOf(recipe.CraftDiscipline) ?? content.CraftModel.ForgeRules;
        ForgeKindDefinition? kind = forge.KindOf(recipe.ForgeClass);

        WorldCharacter player = world.PlayerCharacter;
        WorldCharacter pool = new CraftingService(content).MaterialPoolAt(world, world.PlayerPersonId, player.LocationId);
        int playerCraftTier = player.TierOf(recipe.CraftDiscipline);
        int evalCraftTier = scope == PlannerScope.TheoreticalAll
            ? Math.Max(playerCraftTier, Math.Max(1, targetTier))
            : playerCraftTier;

        var ownedMap = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (ItemStack s in pool.Items)
        {
            if (s.Quantity > 0 && ItemOperations.CountsById(s)) ownedMap[s.ItemId] = ownedMap.GetValueOrDefault(s.ItemId) + s.Quantity;
        }

        int theoreticalStockPerItem = Math.Max(20, forge.CapOf(recipe.ForgeClass) * batchCount);
        var virtualStacks = new List<ItemStack>();
        var obtainableSet = new HashSet<string>(StringComparer.Ordinal);
        var ownedUsableMap = new Dictionary<string, int>(StringComparer.Ordinal);
        var missingCostMap = new Dictionary<string, double>(StringComparer.Ordinal);
        var realAvailMap = new Dictionary<string, int>(StringComparer.Ordinal);

        bool revealAll = ModConfig.Current.RevealUndiscoveredSources;

        foreach (ItemDefinition item in content.Items.All)
        {
            if (!item.CanDiscard) continue;
            bool eligible = kind != null && kind.SlotList.Count > 0
                ? kind.SlotList.Any(s => s.Accepts(item))
                : ForgeRules.IsMaterial(item, forge);
            if (!eligible) continue;

            int rawOwned = ownedMap.GetValueOrDefault(item.Id);
            int reserve = ModConfig.Current.GetReserveFor(item.Id);
            int ownedUsable = Math.Max(0, rawOwned - reserve);
            ownedUsableMap[item.Id] = ownedUsable;

            ItemAcquisitionSnapshot acq = MaterialSourcingService.InspectAcquisition(world, content, item.Id, revealAll);
            int realisticGather = acq.HasOpenGather
                ? Math.Max(acq.TotalGatherStock, acq.BestGatherDailyRate > 0 ? Math.Min(10, (int)Math.Floor(acq.BestGatherDailyRate * 3)) : 0)
                : (acq.TotalGatherStock > 0 ? acq.TotalGatherStock : 0);
            int externalStock = acq.TotalShopStock + realisticGather;
            bool isObtainable = ownedUsable >= 1 || externalStock >= 1;
            if (isObtainable) obtainableSet.Add(item.Id);

            if (acq.TotalShopStock > 0 && acq.BestUnitBuyPrice < int.MaxValue)
            {
                ShopOffer bestPool = acq.KnownPools[0];
                double tpAmortized = bestPool.TeleportAvailable ? bestPool.TeleportCostStones / Math.Max(1.0, Math.Min(bestPool.Stock, 5)) : 0.0;
                double travelPenalty = bestPool.BestTotalDays * 2.0;
                missingCostMap[item.Id] = acq.BestUnitBuyPrice + tpAmortized + travelPenalty;
            }
            else if (realisticGather > 0)
            {
                missingCostMap[item.Id] = Math.Max(1.0, MarketRules.BuyPrice(item, content.EconomyModel) * 1.15);
            }
            else
            {
                missingCostMap[item.Id] = Math.Max(1.0, MarketRules.BuyPrice(item, content.EconomyModel) * 1.5);
            }

            if (scope == PlannerScope.ObtainableNow)
            {
                if (!isObtainable) continue;
                int totalRawQty = rawOwned + externalStock;
                int totalUsableQty = ownedUsable + externalStock;
                realAvailMap[item.Id] = totalUsableQty;
                if (totalUsableQty > 0)
                {
                    // Pass rawOwned + externalStock so AvailableCount subtracts reserve ONCE (no double subtraction)
                    virtualStacks.Add(new ItemStack(item.Id, totalRawQty));
                }
            }
            else
            {
                int qty = Math.Max(rawOwned, theoreticalStockPerItem);
                realAvailMap[item.Id] = qty;
                virtualStacks.Add(new ItemStack(item.Id, qty));
            }
        }

        WorldCharacter virtualOwner = player with { Possessions = virtualStacks };
        var marketCtx = scope == PlannerScope.ObtainableNow
            ? new MarketValuationContext(world, content, ownedUsableMap, missingCostMap)
            : new MarketValuationContext(world, content);

        var compat = CraftOptimizer.CheckTargetCompatibility(content, recipe, targetStatBias, targetSpecialtyItemId);

        var globalUnmet = new List<string>();
        if (targetTier > 0 && playerCraftTier < targetTier && !commissioned)
        {
            globalUnmet.Add(UiTextHelper.L(
                $"当前{recipe.CraftDiscipline}技艺 {playerCraftTier} 品，制作 {targetTier} 品会被压阶（需提升技艺或委托）。",
                $"Current {recipe.CraftDiscipline} Tier {playerCraftTier} < target Tier {targetTier} (will cap unless commissioned)."));
        }
        bool bookMissing = !commissioned && RecipeBooks.IsPlayer(player) && new CraftingService(content).RecipeCapOf(player, recipe) == 0;
        int toolLimit = commission != null ? commission.MaxTier : toolTier <= 0
            ? int.MaxValue
            : CraftingService.ToolReach(player, toolTier, recipe.CraftDiscipline, content) + 1;
        if (targetTier > toolLimit)
        {
            globalUnmet.Add(UiTextHelper.L(
                commission != null ? CraftOptimizer.CommissionLimitNote(toolLimit) : $"当前工具最多做到 {toolLimit} 品，做 {targetTier} 品需换更高阶工具。",
                commission != null ? CraftOptimizer.CommissionLimitNote(toolLimit) : $"Current tool reaches Tier {toolLimit} at most; Tier {targetTier} needs a better tool."));
        }

        OptimizationRequest MakeReq(OptimizeMode mode, bool frugal = false, string? specOverride = null, WorldCharacter? ownerOverride = null) => new(
            World: world,
            Owner: ownerOverride ?? virtualOwner,
            Content: content,
            Recipe: recipe,
            Placed: Array.Empty<(string, int)>(),
            MaxDistinctSlots: maxDistinctSlots,
            Mode: mode,
            TargetTier: targetTier,
            ToolTier: Math.Max(toolTier, scope == PlannerScope.TheoreticalAll && !commissioned ? Math.Max(1, targetTier) : toolTier),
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
            IgnoreProtection: scope == PlannerScope.TheoreticalAll,
            MarketContext: marketCtx) { Commission = commission };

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
                int ownedUsable = ownedUsableMap.GetValueOrDefault(itemId);
                int miss = Math.Max(0, totalNeed - ownedUsable);
                bool obt = obtainableSet.Contains(itemId) && realAvailMap.GetValueOrDefault(itemId) >= totalNeed;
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
                unmet.Add(UiTextHelper.L("部分材料当前存量不足或暂无稳定购买/采集点", "Some materials lack sufficient stock or known shop/gather sources"));
            }
            if (!string.IsNullOrEmpty(plan.TargetWarning))
            {
                unmet.Add(plan.TargetWarning);
            }

            string multiBatchNote = string.Empty;
            if (batchCount > 1 && scope == PlannerScope.ObtainableNow)
            {
                multiBatchNote = ComputeMultiBatchAllocationNote(
                    MakeReq(mode), virtualStacks, batchCount, plan, content);
            }

            bool canApply = totalMissing == 0 && (targetTier <= 0 || playerCraftTier >= plan.ResolvedTier || commissioned)
                && plan.ResolvedTier <= toolLimit && !bookMissing;

            entries.Add(new PlannedRecipeEntry(
                label, mode, plan, batchCount, ingList,
                totalMissing, estMissingStones, canApply, allObtainable, unmet, multiBatchNote));
        }

        TryAddEntry(UiTextHelper.ModeName(OptimizeMode.Economy), OptimizeMode.Economy, CraftOptimizer.Optimize(MakeReq(OptimizeMode.Economy)));
        TryAddEntry(UiTextHelper.ModeName(OptimizeMode.Balanced), OptimizeMode.Balanced, CraftOptimizer.Optimize(MakeReq(OptimizeMode.Balanced)));
        TryAddEntry(UiTextHelper.ModeName(OptimizeMode.Quality), OptimizeMode.Quality, CraftOptimizer.Optimize(MakeReq(OptimizeMode.Quality)));
        TryAddEntry(UiTextHelper.ModeName(OptimizeMode.Profit), OptimizeMode.Profit, CraftOptimizer.Optimize(MakeReq(OptimizeMode.Profit)));

        var ownedOnlyPlan = CraftOptimizer.Optimize(MakeReq(OptimizeMode.Balanced, ownerOverride: pool) with { CraftTier = playerCraftTier, ToolTier = toolTier, IgnoreProtection = false });
        if (ownedOnlyPlan.CanCraft)
        {
            TryAddEntry(UiTextHelper.L("仅用现有库存", "Owned Only"), OptimizeMode.Balanced, ownedOnlyPlan);
        }

        TryAddEntry(UiTextHelper.L("省料均衡", "Frugal Balanced"), OptimizeMode.Balanced, CraftOptimizer.Optimize(MakeReq(OptimizeMode.Balanced, frugal: true)));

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

    private static string ComputeMultiBatchAllocationNote(
        OptimizationRequest baseReq,
        List<ItemStack> initialStacks,
        int batchCount,
        OptimizationPlan uniformPlan,
        IContentCatalog content)
    {
        var remPool = initialStacks.ToDictionary(s => s.ItemId, s => s.Quantity, StringComparer.Ordinal);
        bool anyDiff = false;
        int sequentialBatchesOk = 0;

        for (int b = 0; b < batchCount; b++)
        {
            var curStacks = remPool.Where(kv => kv.Value > 0).Select(kv => new ItemStack(kv.Key, kv.Value)).ToList();
            OptimizationPlan step = CraftOptimizer.Optimize(baseReq with { Owner = baseReq.Owner with { Possessions = curStacks } });
            if (!step.CanCraft) break;
            sequentialBatchesOk++;

            if (!InputsMatch(step.Inputs, uniformPlan.Inputs))
            {
                anyDiff = true;
            }
            foreach (var (id, qty) in step.Inputs)
            {
                remPool[id] = Math.Max(0, remPool.GetValueOrDefault(id) - qty);
            }
        }

        if (sequentialBatchesOk == batchCount && anyDiff)
        {
            return UiTextHelper.L(
                $"多炉提示：第 1~{batchCount} 炉若分批动态替换有限库存，可完整炼制全部 {batchCount} 炉（免受单批固定配方库存上限限制）。",
                $"Multi-batch tip: Sequential allocation adapts across finite stock to complete all {batchCount} batches.");
        }
        return string.Empty;
    }

    private static bool InputsMatch(IReadOnlyList<(string ItemId, int Quantity)> a, IReadOnlyList<(string ItemId, int Quantity)> b)
    {
        if (a.Count != b.Count) return false;
        var mapA = a.ToDictionary(x => x.ItemId, x => x.Quantity, StringComparer.Ordinal);
        return b.All(x => mapA.TryGetValue(x.ItemId, out int q) && q == x.Quantity);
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
}
