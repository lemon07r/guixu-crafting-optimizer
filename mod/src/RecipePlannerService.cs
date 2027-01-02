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
    bool IsObtainableNow,
    int Reserve = 0,
    bool Named = true)
{
    /// <summary>What reserved plans still have to buy of this item, before this plan.</summary>
    public int ReservedShort { get; init; }
}

public sealed record PlannedBatch(OptimizationPlan Plan, int Count);

/// <summary>BatchCount is how many batches the stock really covers; Batches, totals, shortages and cost all describe those.</summary>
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
    string MultiBatchNote = "")
{
    public IReadOnlyList<PlannedBatch> Batches { get; init; } = Array.Empty<PlannedBatch>();

    public int TotalUnits => Batches.Sum(b => b.Plan.Units * b.Count);

    /// <summary>The worst tray's chance, because that holds for every batch.</summary>
    public double LowestTopPct => Batches.Count == 0 ? Plan.TopPct : Batches.Min(b => b.Plan.TopPct);
}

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
        string? preferredOutputId = null,
        int roomToolTier = 0) =>
        PlanSteps(world, content, recipe, maxDistinctSlots, targetTier, batchCount, scope, targetStatBias, targetSpecialtyItemId,
            minQualityTarget, minQualityChancePct, toolTier, commission, preferredOutputId, roomToolTier).OfType<PlannerResult>().First();

    /// <summary>The same work in pieces of one solve each, so a window can spread it over frames. Yields null until the result.</summary>
    public static IEnumerable<PlannerResult?> PlanSteps(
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
        string? preferredOutputId = null,
        int roomToolTier = 0)
    {
        bool commissioned = commission != null;
        toolTier = commission?.ToolTier ?? toolTier;
        batchCount = Math.Clamp(batchCount, 1, 99);
        ForgeModelDefinition forge = content.CraftModel.ForgeOf(recipe.CraftDiscipline) ?? content.CraftModel.ForgeRules;
        ForgeKindDefinition? kind = forge.KindOf(recipe.ForgeClass);

        WorldCharacter player = world.PlayerCharacter;
        WorldCharacter pool = new CraftingService(content).MaterialPoolAt(world, world.PlayerPersonId, player.LocationId);
        int playerCraftTier = player.TierOf(recipe.CraftDiscipline);
        // The game lets an untrained hand make Grade 1.
        int reachableTier = Math.Max(1, playerCraftTier);
        int evalCraftTier = scope == PlannerScope.TheoreticalAll
            ? Math.Max(playerCraftTier, Math.Max(1, targetTier))
            : playerCraftTier;

        var ownedMap = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (ItemStack s in pool.Items)
        {
            if (s.Quantity > 0 && ItemOperations.CountsById(s)) ownedMap[s.ItemId] = ownedMap.GetValueOrDefault(s.ItemId) + s.Quantity;
        }

        ShoppingBasket.EnsureWorld(world);
        Dictionary<string, int> taken = PlanReservations.Taken();
        // What reserved plans still have to get themselves. They buy first, and fill the reserve.
        int ReservedShort(string id) => ShortFor(taken, id);
        int ShortFor(IReadOnlyDictionary<string, int> needs, string id) => needs.TryGetValue(id, out int held)
            ? Math.Max(0, held + ModConfig.Current.GetReserveFor(id) - ownedMap.GetValueOrDefault(id)) : 0;

        int theoreticalStockPerItem = Math.Max(20, forge.CapOf(recipe.ForgeClass) * batchCount);
        var virtualStacks = new List<ItemStack>();
        var unknown = new HashSet<string>(StringComparer.Ordinal);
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
            int takenQty = taken.GetValueOrDefault(item.Id);
            ownedUsableMap[item.Id] = Math.Max(0, rawOwned - takenQty - reserve);

            ItemAcquisitionSnapshot acq = MaterialSourcingService.InspectAcquisition(world, content, item.Id, revealAll);
            // Buying identifies an item; gathering does not.
            bool known = GameCompat.Knows(world, content, item.Id);
            if (!known) unknown.Add(item.Id);
            int gatherStock = known ? acq.OpenGatherStock : 0;
            int externalStock = acq.TotalShopStock + gatherStock;

            int before = ReservedShort(item.Id);
            if (MaterialSourcingService.PoolAfter(acq, before) is { } bestPool)
            {
                int unitPrice = before == 0 ? acq.BestUnitBuyPrice
                    : MaterialSourcingService.EstimateAcquisitionCost(world, content, item.Id, before + 1, revealAll)
                        - MaterialSourcingService.EstimateAcquisitionCost(world, content, item.Id, before, revealAll);
                double tpAmortized = bestPool.TeleportAvailable ? bestPool.TeleportCostStones / Math.Max(1.0, Math.Min(bestPool.Stock, 5)) : 0.0;
                double travelPenalty = bestPool.BestTotalDays * 2.0;
                missingCostMap[item.Id] = unitPrice + tpAmortized + travelPenalty;
            }
            else if (externalStock > before)
            {
                missingCostMap[item.Id] = Math.Max(1.0, MarketRules.BuyPrice(item, content.EconomyModel) * 1.15);
            }
            else
            {
                missingCostMap[item.Id] = Math.Max(1.0, MarketRules.BuyPrice(item, content.EconomyModel) * 1.5);
            }

            realAvailMap[item.Id] = Math.Max(0, rawOwned + externalStock - takenQty - reserve);
            if (scope == PlannerScope.ObtainableNow)
            {
                // The solver subtracts the reserve itself.
                if (realAvailMap[item.Id] > 0) virtualStacks.Add(new ItemStack(item.Id, rawOwned + externalStock - takenQty));
            }
            else
            {
                virtualStacks.Add(new ItemStack(item.Id, Math.Max(rawOwned, theoreticalStockPerItem)));
            }
        }

        yield return null;

        WorldCharacter virtualOwner = player with { Possessions = virtualStacks };
        var marketCtx = scope == PlannerScope.ObtainableNow
            ? new MarketValuationContext(world, content, ownedUsableMap, missingCostMap)
            : new MarketValuationContext(world, content);

        var compat = CraftOptimizer.CheckTargetCompatibility(content, recipe, targetStatBias, targetSpecialtyItemId);

        var globalUnmet = new List<string>();
        if (targetTier > 0 && reachableTier < targetTier && !commissioned)
        {
            globalUnmet.Add(UiTextHelper.L(
                $"当前{recipe.CraftDiscipline}技艺 {playerCraftTier} 品，制作 {targetTier} 品会被压阶（需提升技艺或委托）。",
                $"Current {UiTextHelper.T(recipe.CraftDiscipline)} Tier {playerCraftTier} < target Tier {targetTier} (will cap unless commissioned)."));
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
            if (commission == null && roomToolTier > toolTier)
            {
                globalUnmet.Add(UiTextHelper.L(
                    $"此处另有 {roomToolTier} 品工具，可在工坊里换用后再筹算。",
                    $"This room also has a Tier {roomToolTier} tool: select it in the room, then plan again."));
            }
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

        // Sect fields share one contribution balance, so what each material could get alone is not what a run can get.
        // Only reserved plans that contribution can pay for in full spend any; one that cannot be completed must not block other recipes.
        Dictionary<string, int> DaysAfterReserved(IReadOnlySet<string> usedHere)
        {
            var days = new Dictionary<string, int>(StringComparer.Ordinal);
            var held = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (SavedPlan plan in PlanReservations.Plans)
            {
                var trialHeld = new Dictionary<string, int>(held, StringComparer.Ordinal);
                var trialDays = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var (id, qty) in plan.Needs) trialHeld[id] = trialHeld.GetValueOrDefault(id) + qty;
                if (trialHeld.Keys.All(id => usedHere.Contains(id) || !GameCompat.Knows(world, content, id) || MaterialSourcingService.TakeSectStock(
                    MaterialSourcingService.InspectAcquisition(world, content, id, revealAll), ShortFor(trialHeld, id), trialDays)))
                {
                    (held, days) = (trialHeld, trialDays);
                }
            }
            return days;
        }
        bool SectPays(IEnumerable<(string ItemId, int Quantity)> needs)
        {
            var all = needs.ToList();
            Dictionary<string, int> days = DaysAfterReserved(all.Select(x => x.ItemId).ToHashSet(StringComparer.Ordinal));
            return all.All(x => unknown.Contains(x.ItemId) || MaterialSourcingService.TakeSectStock(
                MaterialSourcingService.InspectAcquisition(world, content, x.ItemId, revealAll),
                Math.Max(0, x.Quantity + taken.GetValueOrDefault(x.ItemId) + ModConfig.Current.GetReserveFor(x.ItemId) - ownedMap.GetValueOrDefault(x.ItemId)), days));
        }

        var entries = new List<PlannedRecipeEntry>();
        var seenSignatures = new HashSet<string>(StringComparer.Ordinal);

        IEnumerable<PlannerResult?> Allocate(OptimizationRequest req, OptimizationPlan plan, List<PlannedBatch> into)
        {
            if (!plan.CanCraft || plan.Inputs.Count == 0) yield break;
            foreach (PlannedBatch? batch in AllocateBatches(req, plan, batchCount, scope == PlannerScope.ObtainableNow ? SectPays : null))
            {
                if (batch == null) yield return null; else into.Add(batch);
            }
        }

        IEnumerable<PlannerResult?> TryAddEntry(string label, OptimizationRequest req, OptimizationPlan? solved = null, List<PlannedBatch>? allocated = null)
        {
            OptimizationPlan plan = solved ?? CraftOptimizer.Optimize(req);
            yield return null;
            if (!plan.CanCraft || plan.Inputs.Count == 0) yield break;
            List<PlannedBatch> batches = allocated ?? new List<PlannedBatch>();
            if (allocated == null) foreach (PlannerResult? step in Allocate(req, plan, batches)) yield return step;
            int planned = batches.Sum(b => b.Count);
            if (planned == 0) yield break;
            plan = batches[0].Plan;
            string sig = string.Join("/", batches.Select(b => $"{b.Count}*" + string.Join("|", b.Plan.Inputs.OrderBy(i => i.ItemId, StringComparer.Ordinal).Select(i => $"{i.ItemId}:{i.Quantity}"))));
            if (!seenSignatures.Add(sig)) yield break;

            var ingList = new List<PlannedIngredient>();
            int totalMissing = 0;
            int estMissingStones = 0;
            bool allObtainable = true;
            var unmet = new List<string>(globalUnmet);
            bool sectShort = false;
            Dictionary<string, int> sectDays = DaysAfterReserved(batches.SelectMany(b => b.Plan.Inputs.Select(i => i.ItemId)).ToHashSet(StringComparer.Ordinal));

            foreach (var g in batches.SelectMany(b => b.Plan.Inputs.Select(i => (i.ItemId, Quantity: i.Quantity * b.Count))).GroupBy(i => i.ItemId, StringComparer.Ordinal))
            {
                string itemId = g.Key;
                int totalNeed = g.Sum(i => i.Quantity);
                int ownedUsable = ownedUsableMap.GetValueOrDefault(itemId);
                int reserve = ModConfig.Current.GetReserveFor(itemId);
                // The reserve has to be filled first when less than it is owned.
                int beforeThis = ReservedShort(itemId);
                int toBuy = Math.Max(0, totalNeed + taken.GetValueOrDefault(itemId) + reserve - ownedMap.GetValueOrDefault(itemId));
                int miss = toBuy - beforeThis;
                bool obt = realAvailMap.GetValueOrDefault(itemId) >= totalNeed;
                if (obt && !unknown.Contains(itemId) && !MaterialSourcingService.TakeSectStock(MaterialSourcingService.InspectAcquisition(world, content, itemId, revealAll), toBuy, sectDays))
                {
                    sectShort = true;
                    obt = false;
                }
                if (!obt) allObtainable = false;

                int estCost = MaterialSourcingService.EstimateAcquisitionCost(world, content, itemId, toBuy, revealAll)
                    - MaterialSourcingService.EstimateAcquisitionCost(world, content, itemId, beforeThis, revealAll);
                totalMissing += miss;
                estMissingStones += estCost;

                ingList.Add(new PlannedIngredient(
                    itemId,
                    UiTextHelper.MaterialName(world, content, itemId),
                    Math.Max(1, content.Items.Find(itemId)?.Tier ?? 1),
                    plan.Inputs.Where(i => i.ItemId == itemId).Sum(i => i.Quantity),
                    totalNeed,
                    ownedUsable,
                    miss,
                    estCost,
                    obt,
                    reserve,
                    UiTextHelper.IsNamed(world, content, itemId)) { ReservedShort = beforeThis });
            }

            if (!allObtainable)
            {
                unmet.Add(UiTextHelper.L("部分材料当前存量不足或暂无稳定购买/采集点", "Some materials lack sufficient stock or known shop/gather sources"));
            }
            if (ingList.Any(i => unknown.Contains(i.ItemId) && !i.IsObtainableNow))
            {
                unmet.Add(UiTextHelper.L("含未鉴定的材料：需先鉴定，或从坊市买到（买到即识得）才能使用。", "Includes unappraised materials: appraise them first, or buy one from a shop (buying identifies it)."));
            }
            if (sectShort)
            {
                unmet.Add(UiTextHelper.L("宗门贡献不够采齐这些材料：每采一日扣一次，各处宗门田共用。数量与花费仅供参考。", "Not enough sect contribution to gather all of this: each day costs contribution, shared by all of the sect's fields. Amounts and cost are only a guide."));
            }
            if (planned < batchCount)
            {
                unmet.Add(UiTextHelper.L($"此方案只排出 {planned} 炉（要求 {batchCount} 炉），数量与花费按 {planned} 炉计。", $"This plan covers {planned} of {batchCount} batches; amounts and cost are for {planned}."));
            }
            if (batches.Max(b => b.Plan.WastePct) is >= HighWastePct and var waste) unmet.Add(WasteWarning(waste));
            unmet.AddRange(batches.Select(b => b.Plan.TargetWarning).Where(w => !string.IsNullOrEmpty(w)).Distinct(StringComparer.Ordinal));

            string multiBatchNote = batches.Count <= 1 ? string.Empty : UiTextHelper.L("各炉用料与结果不同：", "Trays and results differ:")
                + string.Concat(batches.Select(b => $"\n×{b.Count} [" + string.Join(", ", b.Plan.Inputs.Select(i => $"{UiTextHelper.MaterialName(world, content, i.ItemId)} ×{i.Quantity}")) + "]  " + OutcomeText(b.Plan)));

            bool canApply = totalMissing == 0 && (targetTier <= 0 || reachableTier >= plan.ResolvedTier || commissioned)
                && plan.ResolvedTier <= toolLimit && !bookMissing;
            if (canApply && TrayBuilder.Restriction(content, recipe, ownedMap, plan.Inputs, Array.Empty<(string, int)>(), req.Mode) is { Length: > 0 } restricted)
            {
                canApply = false;
                unmet.Add(restricted);
            }

            entries.Add(new PlannedRecipeEntry(
                label, req.Mode, plan, planned, ingList,
                totalMissing, estMissingStones, canApply, allObtainable, unmet, multiBatchNote) { Batches = batches });
        }

        WorldCharacter stillOwned = taken.Count == 0 ? pool : pool with { Possessions = Without(pool.Items, taken) };
        var wanted = new[] { OptimizeMode.Economy, OptimizeMode.Balanced, OptimizeMode.Quality, OptimizeMode.Profit }
            .Select(mode => (Label: UiTextHelper.ModeName(mode), Request: MakeReq(mode))).ToList();
        OptimizationRequest ownedReq = MakeReq(OptimizeMode.Balanced, ownerOverride: stillOwned) with { CraftTier = playerCraftTier, ToolTier = toolTier, IgnoreProtection = false };
        foreach (PlannerResult? step in wanted.SelectMany(x => TryAddEntry(x.Label, x.Request))) yield return step;

        // Spare owned pieces may raise the quality for little.
        OptimizationPlan owned = CraftOptimizer.Optimize(ownedReq);
        yield return null;
        OptimizationRequest fullerReq = ownedReq with { Mode = OptimizeMode.Quality };
        OptimizationPlan fuller = CraftOptimizer.Optimize(fullerReq);
        yield return null;
        List<PlannedBatch> ownedRun = new(), fullerRun = new();
        foreach (PlannerResult? step in Allocate(ownedReq, owned, ownedRun).Concat(Allocate(fullerReq, fuller, fullerRun))) yield return step;
        bool useFuller = IsWorthFilling(ownedRun, fullerRun);
        foreach (PlannerResult? step in TryAddEntry(UiTextHelper.L("仅用现有库存", "Owned Only"), useFuller ? fullerReq : ownedReq, useFuller ? fuller : owned, useFuller ? fullerRun : ownedRun)) yield return step;
        foreach (PlannerResult? step in TryAddEntry(UiTextHelper.L("省料均衡", "Frugal Balanced"), MakeReq(OptimizeMode.Balanced, frugal: true))) yield return step;

        if (string.IsNullOrEmpty(targetSpecialtyItemId) && string.IsNullOrEmpty(targetStatBias))
        {
            var specs = ListExplorableSpecialties(content, recipe, ownedMap);
            var firstSpec = specs.FirstOrDefault(s => s.HasOwnedMaterial) ?? specs.FirstOrDefault();
            if (firstSpec != null)
            {
                OptimizationRequest specReq = MakeReq(OptimizeMode.Balanced, specOverride: firstSpec.Id);
                if (CraftOptimizer.Optimize(specReq) is { CanCraft: true, GuaranteedSpecialty: not null } specPlan)
                {
                    foreach (PlannerResult? step in TryAddEntry(UiTextHelper.L($"产区特化: {firstSpec.Name}", $"Regional: {firstSpec.Name}"), specReq, specPlan)) yield return step;
                }
            }
        }

        yield return new PlannerResult(entries, compat, globalUnmet);
    }

    public const double HighWastePct = 25.0;

    public static string WasteWarning(double wastePct) => UiTextHelper.L(
        $"废品率高达 {wastePct:0.#}%。多放料或换更合适的料可降低；可比较「均衡」与「极品」方案。",
        $"High waste chance: {wastePct:0.#}%. More or better-suited pieces lower it; compare the Balanced and Quality plans.");

    // Cheap filler raises a small tray a full grade or more for about a third of its value; dear pieces cost several times as much.
    private const double CheapFillLimit = 1.5;

    /// <summary>Compares whole runs: a fuller first tray can leave too little for the later ones.</summary>
    internal static bool IsWorthFilling(IReadOnlyList<PlannedBatch> run, IReadOnlyList<PlannedBatch> fuller)
    {
        if (run.Count == 0 || fuller.Count == 0) return false;
        OptimizationPlan plan = run[0].Plan, other = fuller[0].Plan;
        double Total(IReadOnlyList<PlannedBatch> batches, Func<OptimizationPlan, double> value) => batches.Sum(b => b.Count * value(b.Plan));
        return other.OutputItemId == plan.OutputItemId && other.ResolvedTier == plan.ResolvedTier
            && fuller.Sum(b => b.Count) >= run.Sum(b => b.Count)
            && Total(fuller, p => p.ExpectedQuality) > Total(run, p => p.ExpectedQuality)
            && Total(fuller, p => p.TotalEffectiveCost) <= Total(run, p => p.TotalEffectiveCost) * CheapFillLimit
            && (fuller.All(b => b.Plan.TargetAffixSatisfied) || !run.All(b => b.Plan.TargetAffixSatisfied))
            && (fuller.All(b => b.Plan.TargetSpecialtySatisfied) || !run.All(b => b.Plan.TargetSpecialtySatisfied));
    }

    private static IReadOnlyList<ItemStack> Without(IReadOnlyList<ItemStack> stacks, IReadOnlyDictionary<string, int> taken)
    {
        var left = new Dictionary<string, int>(taken, StringComparer.Ordinal);
        var kept = new List<ItemStack>();
        foreach (ItemStack s in stacks)
        {
            int cut = ItemOperations.CountsById(s) ? Math.Min(s.Quantity, left.GetValueOrDefault(s.ItemId)) : 0;
            if (cut > 0) left[s.ItemId] -= cut;
            if (s.Quantity > cut) kept.Add(cut == 0 ? s : s with { Quantity = s.Quantity - cut });
        }
        return kept;
    }

    /// <summary>What one tray promises: odds, then whatever is guaranteed.</summary>
    public static string OutcomeText(OptimizationPlan plan)
    {
        string guaranteed = GuaranteeText(plan);
        return guaranteed.Length == 0 ? OddsText(plan) : $"{OddsText(plan)}  |  {guaranteed}";
    }

    public static string OddsText(OptimizationPlan plan) => UiTextHelper.L(
        $"顶阶 {plan.TopPct:0}% · 均阶 {plan.ExpectedQuality:0.0} · 废品 {plan.WastePct:0.#}%",
        $"Top {plan.TopPct:0}% · Avg {plan.ExpectedQuality:0.0} · Waste {plan.WastePct:0.#}%");

    public static string GuaranteeText(OptimizationPlan plan)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(plan.GuaranteedSecondLine))
            parts.Add(UiTextHelper.L($"必定第二条：{UiTextHelper.StatName(plan.GuaranteedSecondLine)}", $"Line 2: {UiTextHelper.StatName(plan.GuaranteedSecondLine)}"));
        if (plan.GuaranteedSpecialty is { } origin)
            parts.Add(UiTextHelper.L("地域前缀：", "Prefix: ") + $"{UiTextHelper.T(origin.Origin)}·{UiTextHelper.T(origin.Name)}");
        return string.Join("  |  ", parts);
    }

    // Each different tray has to be laid out by hand, and each costs a solve.
    private const int MaxDifferentTrays = 4;

    /// <summary>Takes whole batches of one product out of the request's stock, so no piece is used twice. Yields null before each new solve.</summary>
    private static IEnumerable<PlannedBatch?> AllocateBatches(
        OptimizationRequest req, OptimizationPlan plan, int batchCount, Func<IEnumerable<(string ItemId, int Quantity)>, bool>? sectPays)
    {
        string? product = plan.OutputItemId;
        int tier = plan.ResolvedTier;
        var left = req.Owner.Items.Where(s => s.Quantity > 0 && ItemOperations.CountsById(s))
            .GroupBy(s => s.ItemId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(s => s.Quantity), StringComparer.Ordinal);
        int Usable(string id) => left.GetValueOrDefault(id) - (req.IgnoreProtection ? 0 : ModConfig.Current.GetReserveFor(id));

        var taken = new List<(string ItemId, int Quantity)>();
        bool Payable(int count) => sectPays == null || sectPays(taken.Concat(plan.Inputs.Select(i => (i.ItemId, Quantity: i.Quantity * count)))
            .GroupBy(i => i.ItemId, StringComparer.Ordinal).Select(g => (g.Key, g.Sum(i => i.Quantity))));

        int remaining = batchCount;
        for (int trays = 1; ; trays++)
        {
            int fit = Math.Min(remaining, plan.Inputs.Min(i => Usable(i.ItemId) / i.Quantity));
            if (fit <= 0) break;
            int paid = fit;
            while (paid > 0 && !Payable(paid)) paid--;
            if (paid == 0 && trays > 1) break;
            // A recipe that contribution cannot cover even once is still shown, with a warning.
            fit = Math.Max(1, paid);
            yield return new PlannedBatch(plan, fit);
            remaining -= fit;
            if (paid == 0 || remaining == 0 || trays == MaxDifferentTrays) break;
            yield return null;
            foreach (var (id, qty) in plan.Inputs)
            {
                left[id] -= qty * fit;
                taken.Add((id, qty * fit));
            }
            plan = CraftOptimizer.Optimize(req with
            {
                TargetTier = tier,
                Owner = req.Owner with { Possessions = left.Where(x => x.Value > 0).Select(x => new ItemStack(x.Key, x.Value)).ToList() }
            });
            if (!plan.CanCraft || plan.Inputs.Count == 0 || plan.ResolvedTier != tier || plan.OutputItemId != product) break;
        }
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
