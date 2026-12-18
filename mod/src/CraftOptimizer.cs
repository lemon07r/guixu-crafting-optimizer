using System;
using System.Collections.Generic;
using System.Linq;
using Xgame.Application.Contracts;
using Xgame.Application.Crafting;
using Xgame.Application.Cultivation;
using Xgame.Application.World;
using Xgame.Domain.Content;
using Xgame.Domain.Cultivation;
using Xgame.Domain.World;

namespace CraftingOptimizer;

public enum TargetCompatKind
{
    None,
    Compatible,
    AutoSynergy,
    Incompatible
}

public sealed record TargetCompatibility(TargetCompatKind Kind, string Message);

public sealed record MissingRequirement(
    string Role,
    int Tier,
    int ShortQty,
    IReadOnlyList<string> AcceptedItemIds,
    bool BlockedByProtection,
    string Reason = "");

public sealed record OptimizationRequest(
    WorldSnapshot? World,
    WorldCharacter Owner,
    IContentCatalog Content,
    CraftingRecipeDefinition Recipe,
    IReadOnlyList<(string ItemId, int Quantity)> Placed,
    int MaxDistinctSlots,
    OptimizeMode Mode,
    int TargetTier = 0,
    int ToolTier = 0,
    int CraftTier = 0,
    int Aptitude = 0,
    int AffinityScore = 0,
    int AidScore = 0,
    bool Commissioned = false,
    string? PreferredOutputId = null,
    string? TargetStatBias = null,
    string? TargetSpecialtyItemId = null,
    bool Frugal = false,
    bool ComputeVanillaSavings = true,
    int MinQualityTarget = 0,
    int MinQualityChancePct = 100,
    bool FullTrayReoptimize = false,
    bool StrictTargets = false,
    bool? AllowOptionalWondersOverride = null,
    bool IgnoreProtection = false,
    MarketValuationContext? MarketContext = null);

public sealed record OptimizationPlan(
    bool CanCraft,
    IReadOnlyList<(string ItemId, int Quantity)> Inputs,
    int ResolvedTier,
    int RawTier,
    string? OutputItemId,
    ForgeScore? Score,
    IReadOnlyDictionary<int, double> QualityOdds,
    double WastePct,
    double TopPct,
    double ExpectedQuality,
    int Units,
    int PotencyPct,
    int TotalBaseCost,
    double TotalEffectiveCost,
    int VanillaBaseCost,
    string? GuaranteedSecondLine,
    GearSpecialtyDefinition? GuaranteedSpecialty,
    IReadOnlyDictionary<string, int> StatWeights,
    bool HasCraftInsightPromotion,
    IReadOnlyList<MissingRequirement> Missing,
    IReadOnlyList<string> BlockedProtectedItems,
    bool TargetAffixSatisfied = true,
    bool TargetSpecialtySatisfied = true,
    bool TargetQualitySatisfied = true,
    string TargetWarning = "",
    double ExpectedSaleStones = 0,
    double ExpectedNetProfit = 0,
    double CostPerSuccessUnit = 0,
    int MaxBatches = 0,
    int MaxBatchProducts = 0);

public static class CraftOptimizer
{
    [ThreadStatic]
    internal static bool BypassTopUpPatch;

    private const int MaxParetoPerKey = 4;

    private readonly record struct CandItem(
        ItemDefinition Def,
        int Tier,
        int Owned,
        int Placed,
        int Available,
        double EffectiveCost,
        int BaseCost,
        bool IsMain,
        bool IsWonder,
        bool IsRare,
        string? BiasStat,
        string? SpecialtyId,
        bool BlockedByProtection);

    private sealed record DpState(
        double Cost,
        int ScoreBonus,
        int MainCount,
        int DistinctCount,
        int BiasCount,
        double DepletionPenalty,
        Dictionary<string, int> Counts);

    public static TargetCompatibility CheckTargetCompatibility(
        IContentCatalog content,
        CraftingRecipeDefinition? recipe,
        string? targetStatBias,
        string? targetSpecialtyItemId)
    {
        if (string.IsNullOrEmpty(targetStatBias) && string.IsNullOrEmpty(targetSpecialtyItemId))
        {
            return new TargetCompatibility(TargetCompatKind.None, string.Empty);
        }
        if (string.IsNullOrEmpty(targetStatBias) || string.IsNullOrEmpty(targetSpecialtyItemId))
        {
            return new TargetCompatibility(TargetCompatKind.Compatible, string.Empty);
        }

        GearLinesDefinition gearLines = content.CombatModel.Gear ?? GearLinesDefinition.Empty;
        ForgeModelDefinition forge = (recipe != null ? content.CraftModel.ForgeOf(recipe.CraftDiscipline) : null)
            ?? content.CraftModel.ForgeRules;
        ItemDefinition? specMat = content.Items.Find(targetSpecialtyItemId);
        GearSpecialtyDefinition? spec = GearSpecialtyRules.OfMaterial(gearLines, targetSpecialtyItemId);
        string? specBias = specMat != null ? forge.BiasOf(specMat.CraftClass) : null;

        if (spec != null && !string.IsNullOrEmpty(specBias))
        {
            if (string.Equals(specBias, targetStatBias, StringComparison.Ordinal))
            {
                string statName = UiTextHelper.StatName(targetStatBias);
                return new TargetCompatibility(
                    TargetCompatKind.AutoSynergy,
                    UiTextHelper.L(
                        $"「{spec.Name}」产地料本身偏向{statName}，放过半即可同时锁定产区词缀与第二条。",
                        $"'{spec.Name}' material already biases {statName}; >50% satisfies both prefix and 2nd line."));
            }
            string specBiasName = UiTextHelper.StatName(specBias);
            string targetBiasName = UiTextHelper.StatName(targetStatBias);
            return new TargetCompatibility(
                TargetCompatKind.Incompatible,
                UiTextHelper.L(
                    $"无法兼得：「{spec.Name}」需单种料过半（偏向{specBiasName}），与「{targetBiasName}」过半互斥。",
                    $"Incompatible: '{spec.Name}' requires >50% of one {specBiasName}-biased item, which conflicts with >50% {targetBiasName}."));
        }

        return new TargetCompatibility(TargetCompatKind.Compatible, string.Empty);
    }

    public static OptimizationPlan Optimize(OptimizationRequest req)
    {
        IContentCatalog content = req.Content;
        ForgeModelDefinition forge = content.CraftModel.ForgeOf(req.Recipe.CraftDiscipline) ?? content.CraftModel.ForgeRules;
        string classId = req.Recipe.ForgeClass;
        ForgeKindDefinition? kind = forge.KindOf(classId);

        int craftTier = req.CraftTier > 0 ? req.CraftTier : req.Owner.TierOf(req.Recipe.CraftDiscipline);
        int effectiveCraftCap = req.Commissioned ? 9 : Math.Max(1, craftTier);
        var warnings = new List<string>();
        if (!req.Commissioned && RecipeBooks.IsPlayer(req.Owner))
        {
            ItemDefinition? prefItem = !string.IsNullOrEmpty(req.PreferredOutputId) ? content.Items.Find(req.PreferredOutputId) : null;
            int recipeCap = new CraftingService(content).RecipeCapOf(req.Owner, req.Recipe, prefItem);
            if (recipeCap == 0)
            {
                warnings.Add(UiTextHelper.L(
                    "尚未习得此配方必需的图纸/方子，当前炼制将会成废。",
                    "Recipe book required for this recipe is not yet learned (will produce waste)."));
            }
            else if (recipeCap > 0 && recipeCap < effectiveCraftCap)
            {
                effectiveCraftCap = recipeCap;
            }
        }
        int aptitude = req.Aptitude > 0 ? req.Aptitude : req.Owner.Profile.CraftAptitudes.GetValueOrDefault(req.Recipe.CraftDiscipline);
        int affinity = req.AffinityScore > 0 ? req.AffinityScore : CraftAffinityRules.QualityPoints(req.Owner, content.CraftModel, req.Recipe.CraftDiscipline);
        int aid = req.AidScore > 0 ? req.AidScore : CraftAffinityRules.AidQualityPoints(req.Owner, content.Items, content.Effects, content.Engravings, content.CultivationMethods, content.CombatMethods, req.Recipe.CraftDiscipline);

        bool insightPromo = !req.Commissioned
            && RealmCoreRules.HasInsight(req.Owner, "craft")
            && SoulInsightService.Mastered(req.Owner, req.Recipe.CraftDiscipline, content);

        MarketValuationContext market = req.MarketContext ?? new MarketValuationContext(req.World, content);

        var ownedMap = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (ItemStack s in req.Owner.Items)
        {
            if (s.Quantity > 0 && ItemOperations.CountsById(s))
            {
                ownedMap[s.ItemId] = ownedMap.GetValueOrDefault(s.ItemId) + s.Quantity;
            }
        }

        IReadOnlyList<(string ItemId, int Quantity)> effectivePlaced = req.FullTrayReoptimize
            ? Array.Empty<(string ItemId, int Quantity)>()
            : req.Placed;

        var placedMap = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (id, qty) in effectivePlaced)
        {
            if (qty > 0)
            {
                placedMap[id] = placedMap.GetValueOrDefault(id) + qty;
            }
        }

        int vanillaBaseCost = 0;
        if (req.ComputeVanillaSavings)
        {
            BypassTopUpPatch = true;
            try
            {
                var craftingSvc = new CraftingService(content);
                var vanilla = craftingSvc.ForgeTopUp(req.Owner, req.Recipe, effectivePlaced, req.MaxDistinctSlots,
                    wonder: false, preferredTier: req.TargetTier, requiredTier: req.TargetTier, frugal: req.Frugal);
                vanillaBaseCost = MaterialValuer.TotalBaseCost(vanilla, content.Items);
            }
            catch
            {
                vanillaBaseCost = 0;
            }
            finally
            {
                BypassTopUpPatch = false;
            }
        }

        var missing = new List<MissingRequirement>();
        var blockedItems = new HashSet<string>(StringComparer.Ordinal);
        bool targetAffixSatisfied = true;
        bool targetSpecialtySatisfied = true;
        bool targetQualitySatisfied = true;

        var compat = CheckTargetCompatibility(content, req.Recipe, req.TargetStatBias, req.TargetSpecialtyItemId);
        if (compat.Kind == TargetCompatKind.Incompatible)
        {
            warnings.Add(compat.Message);
        }

        IReadOnlyList<(string ItemId, int Quantity)>? bestInputs = (kind != null && kind.SlotList.Count > 0)
            ? OptimizeSlotted(req, forge, kind, craftTier, effectiveCraftCap, aptitude, affinity, aid, insightPromo,
                ownedMap, placedMap, effectivePlaced, market, missing, blockedItems, warnings,
                ref targetQualitySatisfied)
            : OptimizeUnslotted(req, forge, kind, craftTier, effectiveCraftCap, aptitude, affinity, aid, insightPromo,
                ownedMap, placedMap, market, missing, blockedItems, warnings,
                ref targetAffixSatisfied, ref targetSpecialtySatisfied, ref targetQualitySatisfied);

        if (bestInputs == null || bestInputs.Count == 0)
        {
            return new OptimizationPlan(
                CanCraft: false,
                Inputs: effectivePlaced,
                ResolvedTier: 0,
                RawTier: 0,
                OutputItemId: null,
                Score: null,
                QualityOdds: new Dictionary<int, double>(),
                WastePct: 0,
                TopPct: 0,
                ExpectedQuality: 0,
                Units: 0,
                PotencyPct: 0,
                TotalBaseCost: MaterialValuer.TotalBaseCost(effectivePlaced, content.Items),
                TotalEffectiveCost: MaterialValuer.TotalEffectiveCost(effectivePlaced, ownedMap, content, null, market, req.Mode),
                VanillaBaseCost: vanillaBaseCost,
                GuaranteedSecondLine: null,
                GuaranteedSpecialty: null,
                StatWeights: new Dictionary<string, int>(),
                HasCraftInsightPromotion: insightPromo,
                Missing: missing,
                BlockedProtectedItems: blockedItems.ToList(),
                TargetAffixSatisfied: targetAffixSatisfied,
                TargetSpecialtySatisfied: targetSpecialtySatisfied,
                TargetQualitySatisfied: targetQualitySatisfied,
                TargetWarning: string.Join(" ", warnings.Distinct()));
        }

        return EvaluatePlan(req, forge, kind, bestInputs, craftTier, effectiveCraftCap, aptitude, affinity, aid, insightPromo,
            ownedMap, market, vanillaBaseCost, missing, blockedItems.ToList(),
            targetAffixSatisfied, targetSpecialtySatisfied, targetQualitySatisfied,
            string.Join(" ", warnings.Distinct()));
    }

    public static IReadOnlyDictionary<OptimizeMode, OptimizationPlan> CompareModes(OptimizationRequest baseReq)
    {
        var result = new Dictionary<OptimizeMode, OptimizationPlan>();
        foreach (OptimizeMode mode in new[] { OptimizeMode.Economy, OptimizeMode.Balanced, OptimizeMode.Quality, OptimizeMode.Profit })
        {
            result[mode] = Optimize(baseReq with { Mode = mode, ComputeVanillaSavings = false });
        }
        return result;
    }

    public static (int MaxBatches, int TotalProducts) ComputeMaxBatches(
        OptimizationRequest req,
        IReadOnlyList<(string ItemId, int Quantity)> perBatch)
    {
        if (perBatch.Count == 0) return (0, 0);

        IContentCatalog content = req.Content;
        ForgeModelDefinition forge = content.CraftModel.ForgeOf(req.Recipe.CraftDiscipline) ?? content.CraftModel.ForgeRules;
        ForgeKindDefinition? kind = forge.KindOf(req.Recipe.ForgeClass);

        var ownedMap = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (ItemStack s in req.Owner.Items)
        {
            if (s.Quantity > 0 && ItemOperations.CountsById(s)) ownedMap[s.ItemId] = ownedMap.GetValueOrDefault(s.ItemId) + s.Quantity;
        }

        int craftTier = req.CraftTier > 0 ? req.CraftTier : req.Owner.TierOf(req.Recipe.CraftDiscipline);
        int effectiveCap = req.Commissioned ? 9 : Math.Max(1, craftTier);
        int rawTier = ForgeRules.TierOf(perBatch, content.Items, forge, req.Recipe.ForgeClass);
        int resolvedTier = ForgeRules.Capped(rawTier, effectiveCap);

        bool allowWonder = (kind?.SlotList.Any(s => s.Wonder) ?? false)
            || (req.AllowOptionalWondersOverride ?? (req.Mode == OptimizeMode.Quality && ModConfig.Current.AllowOptionalWondersInQuality));
        int wonderMin = forge.WonderMinOf(req.Recipe.ForgeClass, Math.Max(1, resolvedTier));
        if (wonderMin > 0) allowWonder = true;

        int maxBatches = int.MaxValue;
        foreach (var (itemId, needQty) in perBatch)
        {
            if (needQty <= 0) continue;
            ItemDefinition? def = content.Items.Find(itemId);
            if (def == null) return (0, 0);
            int owned = ownedMap.GetValueOrDefault(itemId);
            int avail = req.IgnoreProtection
                ? owned
                : MaterialValuer.AvailableCount(def, owned, placedQty: 0, allowWonder, req.Mode, ModConfig.Current, out _);
            int placed = req.Placed.Where(p => p.ItemId == itemId).Sum(p => p.Quantity);
            avail = Math.Max(avail, placed);
            maxBatches = Math.Min(maxBatches, avail / needQty);
        }

        if (maxBatches == int.MaxValue || maxBatches < 0) maxBatches = 0;

        int pieces = ForgeRules.Pieces(perBatch);
        GearLinesDefinition gearLines = content.CombatModel.Gear ?? GearLinesDefinition.Empty;
        int unitsPerBatch = Math.Max(
            ForgeUnits(kind, perBatch, content.Items),
            ForgeRules.FurnaceYield(forge, kind, resolvedTier, req.ToolTier, craftTier, pieces, content.Items, gearLines));

        return (maxBatches, maxBatches * Math.Max(1, unitsPerBatch));
    }

    public static int ForgeUnits(ForgeKindDefinition? kind, IReadOnlyList<(string ItemId, int Quantity)> placed, ItemCatalogDefinition items)
    {
        if (kind != null && kind.Batch && placed.Count > 0)
        {
            var fit = ForgeRules.Fit(kind, placed, items);
            return fit.Ok ? Math.Max(1, fit.Units) : 1;
        }
        return 1;
    }

    private static IReadOnlyList<(string ItemId, int Quantity)>? OptimizeSlotted(
        OptimizationRequest req,
        ForgeModelDefinition forge,
        ForgeKindDefinition kind,
        int craftTier,
        int effectiveCraftCap,
        int aptitude,
        int affinity,
        int aid,
        bool insightPromo,
        Dictionary<string, int> ownedMap,
        Dictionary<string, int> placedMap,
        IReadOnlyList<(string ItemId, int Quantity)> effectivePlaced,
        MarketValuationContext market,
        List<MissingRequirement> missing,
        HashSet<string> blockedItems,
        List<string> warnings,
        ref bool targetQualitySatisfied)
    {
        IContentCatalog content = req.Content;
        ItemCatalogDefinition items = content.Items;
        string classId = req.Recipe.ForgeClass;

        var placedFixed = new Dictionary<string, int>(StringComparer.Ordinal);
        var placedForFilling = new Dictionary<string, int>(StringComparer.Ordinal);

        var nonFillingSlots = kind.SlotList.Where(s => !ForgeSlotDefinition.Fills(kind, s)).ToList();
        var fillingSlots = kind.SlotList.Where(s => ForgeSlotDefinition.Fills(kind, s)).ToList();

        foreach (var (id, qty) in effectivePlaced)
        {
            ItemDefinition? def = items.Find(id);
            if (def == null || qty <= 0) continue;
            bool inFilling = fillingSlots.Any(s => s.Accepts(def));
            if (inFilling && !nonFillingSlots.Any(s => s.Accepts(def)))
            {
                placedForFilling[id] = placedForFilling.GetValueOrDefault(id) + qty;
            }
            else
            {
                placedFixed[id] = placedFixed.GetValueOrDefault(id) + qty;
            }
        }

        // Batch or zero-filling-slot slotted recipes (talisman.blank_*, talisman.ink, food.delicacy, food.mood_delicacy)
        if (fillingSlots.Count == 0)
        {
            return OptimizeSlottedNoFill(req, forge, kind, nonFillingSlots, placedFixed, craftTier, effectiveCraftCap,
                aptitude, affinity, aid, insightPromo, ownedMap, placedMap, market, missing, blockedItems, warnings,
                ref targetQualitySatisfied);
        }

        bool allowOptionalWonders = req.AllowOptionalWondersOverride
            ?? (req.Mode == OptimizeMode.Quality && ModConfig.Current.AllowOptionalWondersInQuality);

        // Enumerate smart fixed-slot configurations when non-filling slots have Tier==true (e.g. Talisman blank+ink, Beast Meal catalyst)
        // so cross-slot mixed-grade averaging (e.g. T1 blank + T1 ink + T4 main = Tier 2) is explored!
        var fixedConfigs = BuildFixedSlotConfigs(
            nonFillingSlots, placedFixed, placedForFilling, req, content, ownedMap, placedMap, market,
            allowOptionalWonders, blockedItems, missing, maxConfigs: 24);

        if (fixedConfigs.Count == 0)
        {
            return null;
        }

        ForgeSlotDefinition fillSlot = fillingSlots[0];
        bool allowFillWonder = fillSlot.Wonder || allowOptionalWonders;
        var fillCands = BuildCandidates(content, ownedMap, placedMap,
            d => fillSlot.Accepts(d),
            Array.Empty<string>(),
            allowWonder: allowFillWonder,
            req.Mode, ModConfig.Current, targetSpecialtyId: null, blockedItems, forge, req.IgnoreProtection, market);

        int targetTier = ResolveTargetTier(req, forge, kind, effectiveCraftCap, fillCands);
        int minScoreReq = MinScoreForQualityChance(forge, req.MinQualityTarget, req.MinQualityChancePct, insightPromo);

        IReadOnlyList<(string ItemId, int Quantity)>? globalBest = null;
        double globalBestObj = double.NegativeInfinity;
        bool globalQualOk = false;

        foreach (var fixedInputs in fixedConfigs)
        {
            var effectiveCands = new List<CandItem>();
            foreach (CandItem c in fillCands)
            {
                int usedFixed = fixedInputs.GetValueOrDefault(c.Def.Id);
                int fillPlaced = placedForFilling.GetValueOrDefault(c.Def.Id);
                int avail = Math.Max(fillPlaced, c.Available - usedFixed);
                if (avail > 0)
                {
                    effectiveCands.Add(c with { Available = avail, Placed = fillPlaced });
                }
            }

            int fixedPieces = fixedInputs.Values.Sum();
            var (bandMin, bandMax) = ForgeRules.BandAt(forge, classId, targetTier, items);
            int maxBandFactor = kind.LiftedPieceFactor > 1 ? kind.LiftedPieceFactor : 1;
            int capMax = forge.CapOf(classId);
            int minFill = Math.Max(fillSlot.Min, Math.Max(1, bandMin - fixedPieces));
            int effectiveBandMax = bandMax * maxBandFactor;
            int maxFill = req.Frugal
                ? minFill
                : Math.Max(minFill, (req.Mode == OptimizeMode.Quality && forge.ExtraPieces > 0 ? capMax : effectiveBandMax) - fixedPieces);

            int distinctBudget = Math.Max(0, req.MaxDistinctSlots - fixedInputs.Keys.Count(k => !placedForFilling.ContainsKey(k)));

            // For AllClasses filling slots (e.g. pill.seclusion_restore), ensure at least one item per required class
            IReadOnlyList<(string ItemId, int Quantity)>? result = null;
            bool qualOk = false;

            if (fillSlot.AllClasses && fillSlot.ClassList.Count > 0)
            {
                result = SolveAllClassesFill(
                    fillSlot, effectiveCands, placedForFilling, fixedInputs,
                    minFill, maxFill, targetTier, distinctBudget,
                    req, forge, kind, craftTier, effectiveCraftCap, aptitude, affinity, aid, insightPromo,
                    ownedMap, market, minScoreReq, out qualOk);
            }
            else
            {
                var pruned = PruneCandidates(effectiveCands, placedForFilling, targetStatBias: null, targetSpecialtyItemId: null, maxFill);
                result = SolveBoundedTierDp(
                    pruned, placedForFilling, mandatory: new Dictionary<string, int>(StringComparer.Ordinal),
                    minFill, maxFill, targetTier, distinctBudget,
                    req, forge, kind, fixedInputs, craftTier, effectiveCraftCap, aptitude, affinity, aid, insightPromo,
                    ownedMap, market, minScoreReq, enforceBiasMajority: false, out qualOk);
            }

            if (result == null) continue;

            var combined = MergeLists(fixedInputs, result);
            int actualTier = ActualResolvedTier(combined, req, forge, effectiveCraftCap, out ItemDefinition? picked);
            if (req.TargetTier > 0 && actualTier < targetTier && !kind.FixedTier)
            {
                // Cannot reach requested tier with this fixed combo
                continue;
            }
            if (req.TargetTier > 0 && targetTier < effectiveCraftCap && actualTier > targetTier && !kind.FixedTier)
            {
                // Strict no-upgrade violated
                continue;
            }

            bool bears = picked != null && ItemQualityRules.Bears(picked, content.CombatModel.Gear ?? GearLinesDefinition.Empty);
            bool effQualOk = !bears || qualOk;
            double obj = ScoreObjective(req, forge, kind, combined, actualTier, craftTier, effectiveCraftCap, aptitude, affinity, aid, insightPromo, ownedMap, market);

            if ((effQualOk && !globalQualOk) || (effQualOk == globalQualOk && obj > globalBestObj))
            {
                globalBestObj = obj;
                globalBest = combined;
                globalQualOk = effQualOk;
            }
        }

        if (globalBest != null)
        {
            if (!globalQualOk && minScoreReq > int.MinValue)
            {
                targetQualitySatisfied = false;
                string qName = UiTextHelper.QualityName(content, req.MinQualityTarget);
                warnings.Add(UiTextHelper.L(
                    $"当前材料无法达到「{qName} ≥{req.MinQualityChancePct}%」，已回退至最高可达方案。",
                    $"Cannot reach '{qName} >= {req.MinQualityChancePct}%' with available stock; showing best reachable."));
                if (req.StrictTargets) return null;
            }
            return globalBest;
        }

        int curAvail = fillCands.Sum(c => c.Available);
        var (bMin, _) = ForgeRules.BandAt(forge, classId, targetTier, items);
        int needEst = Math.Max(fillSlot.Min, Math.Max(1, bMin - fixedConfigs[0].Values.Sum()));
        string reason = fillCands.Any(c => c.BlockedByProtection)
            ? UiTextHelper.L("部分材料受保护或预留限制", "Blocked by material protection/reserve")
            : curAvail < needEst
                ? UiTextHelper.L($"总数量不足（需要 {needEst}，可用 {curAvail}）", $"Insufficient quantity (need {needEst}, avail {curAvail})")
                : UiTextHelper.L("无法满足品阶或槽位限制", "Cannot satisfy grade or distinct-slot constraints");
        missing.Add(new MissingRequirement(fillSlot.Role, targetTier, Math.Max(1, needEst - curAvail),
            items.All.Where(d => fillSlot.Accepts(d) && d.Tier >= targetTier).Select(d => d.Id).Take(12).ToList(),
            fillCands.Any(c => c.BlockedByProtection),
            reason));
        return null;
    }

    private static IReadOnlyList<(string ItemId, int Quantity)>? SolveAllClassesFill(
        ForgeSlotDefinition fillSlot,
        List<CandItem> effectiveCands,
        Dictionary<string, int> placedForFilling,
        Dictionary<string, int> fixedInputs,
        int minFill,
        int maxFill,
        int targetTier,
        int distinctBudget,
        OptimizationRequest req,
        ForgeModelDefinition forge,
        ForgeKindDefinition kind,
        int craftTier,
        int effectiveCraftCap,
        int aptitude,
        int affinity,
        int aid,
        bool insightPromo,
        Dictionary<string, int> ownedMap,
        MarketValuationContext market,
        int minScoreReq,
        out bool bestQualOk)
    {
        bestQualOk = false;
        IContentCatalog content = req.Content;
        ItemCatalogDefinition items = content.Items;

        var missingClasses = fillSlot.ClassList
            .Where(cc => !placedForFilling.Keys.Any(id => items.Find(id)?.CraftClass == cc))
            .ToList();

        // Build per-class top candidates (best per tier by cost) so mixed-grade G4+G1 across classes is explored!
        var classChoices = new List<List<CandItem>>();
        foreach (string cc in missingClasses)
        {
            var opts = effectiveCands
                .Where(c => c.Def.CraftClass == cc && c.Available > 0)
                .GroupBy(c => c.Tier)
                .Select(g => g.OrderBy(c => c.EffectiveCost).ThenByDescending(c => c.Available).First())
                .OrderBy(c => c.EffectiveCost)
                .ToList();
            if (opts.Count == 0) return null;
            classChoices.Add(opts);
        }

        // Generate up to 16 mandatory class pick combinations
        var combos = new List<Dictionary<string, int>> { new(StringComparer.Ordinal) };
        foreach (var opts in classChoices)
        {
            var next = new List<Dictionary<string, int>>();
            foreach (var cur in combos)
            {
                foreach (CandItem pick in opts.Take(4))
                {
                    var copy = new Dictionary<string, int>(cur, StringComparer.Ordinal);
                    copy[pick.Def.Id] = copy.GetValueOrDefault(pick.Def.Id) + 1;
                    if (copy.Count <= distinctBudget) next.Add(copy);
                }
            }
            combos = next.Take(16).ToList();
            if (combos.Count == 0) return null;
        }

        IReadOnlyList<(string ItemId, int Quantity)>? best = null;
        double bestObj = double.NegativeInfinity;

        foreach (var mand in combos)
        {
            var pruned = PruneCandidates(effectiveCands, mand, targetStatBias: null, targetSpecialtyItemId: null, maxFill);
            var res = SolveBoundedTierDp(
                pruned, placedForFilling, mand,
                minFill, maxFill, targetTier, distinctBudget,
                req, forge, kind, fixedInputs, craftTier, effectiveCraftCap, aptitude, affinity, aid, insightPromo,
                ownedMap, market, minScoreReq, enforceBiasMajority: false, out bool qOk);
            if (res == null) continue;

            var combined = MergeLists(fixedInputs, res);
            int actualTier = ActualResolvedTier(combined, req, forge, effectiveCraftCap, out _);
            double obj = ScoreObjective(req, forge, kind, combined, actualTier, craftTier, effectiveCraftCap, aptitude, affinity, aid, insightPromo, ownedMap, market);
            if ((qOk && !bestQualOk) || (qOk == bestQualOk && obj > bestObj))
            {
                bestObj = obj;
                best = res;
                bestQualOk = qOk;
            }
        }
        return best;
    }

    private static List<Dictionary<string, int>> BuildFixedSlotConfigs(
        List<ForgeSlotDefinition> nonFillingSlots,
        Dictionary<string, int> placedFixed,
        Dictionary<string, int> placedForFilling,
        OptimizationRequest req,
        IContentCatalog content,
        Dictionary<string, int> ownedMap,
        Dictionary<string, int> placedMap,
        MarketValuationContext market,
        bool allowOptionalWonders,
        HashSet<string> blockedItems,
        List<MissingRequirement> missing,
        int maxConfigs)
    {
        ItemCatalogDefinition items = content.Items;
        var configs = new List<Dictionary<string, int>> { new(placedFixed, StringComparer.Ordinal) };

        foreach (ForgeSlotDefinition slot in nonFillingSlots)
        {
            int need = Math.Max(1, slot.Min);
            bool allowW = slot.Wonder || allowOptionalWonders;
            var cands = BuildCandidates(content, ownedMap, placedMap,
                d => slot.Accepts(d), Array.Empty<string>(), allowW, req.Mode, ModConfig.Current, null, blockedItems, null, req.IgnoreProtection, market);

            var nextConfigs = new List<Dictionary<string, int>>();
            foreach (var baseMap in configs)
            {
                var seedMap = baseMap;
                if (slot.AllClasses)
                {
                    var working = new Dictionary<string, int>(baseMap, StringComparer.Ordinal);
                    bool okAll = true;
                    foreach (string cc in slot.ClassList)
                    {
                        if (working.Keys.Any(id => items.Find(id)?.CraftClass == cc)) continue;
                        CandItem? pick = cands
                            .Where(c => c.Def.CraftClass == cc && c.Available > working.GetValueOrDefault(c.Def.Id))
                            .OrderBy(c => c.EffectiveCost)
                            .ThenBy(c => c.Tier)
                            .Cast<CandItem?>()
                            .FirstOrDefault();
                        if (pick is not CandItem p || (working.GetValueOrDefault(p.Def.Id) == 0 && DistinctCount(working, placedForFilling) >= req.MaxDistinctSlots))
                        {
                            okAll = false;
                            if (configs.Count == 1)
                            {
                                missing.Add(new MissingRequirement(cc, 0, 1,
                                    items.All.Where(d => slot.Accepts(d) && d.CraftClass == cc).Select(d => d.Id).Take(10).ToList(),
                                    cands.Any(c => c.BlockedByProtection),
                                    UiTextHelper.L("槽位需要此类别材料", "Slot requires item of this class")));
                            }
                            break;
                        }
                        working[p.Def.Id] = working.GetValueOrDefault(p.Def.Id) + 1;
                    }
                    if (!okAll) continue;
                    int curAfter = working.Where(kv => items.Find(kv.Key) is ItemDefinition d && slot.Accepts(d)).Sum(kv => kv.Value);
                    if (curAfter >= need)
                    {
                        nextConfigs.Add(working);
                        continue;
                    }
                    seedMap = working;
                }

                int cur = seedMap.Where(kv => items.Find(kv.Key) is ItemDefinition d && slot.Accepts(d)).Sum(kv => kv.Value);
                if (cur >= need)
                {
                    nextConfigs.Add(seedMap);
                    continue;
                }

                int rem = need - cur;
                // Keep best candidate per tier (plus cheapest overall) when slot.Tier == true or single item; otherwise greedy fill
                var reps = slot.Tier
                    ? cands.GroupBy(c => (c.Tier, c.IsWonder, c.IsRare))
                        .Select(g => g.OrderByDescending(c => seedMap.ContainsKey(c.Def.Id)).ThenBy(c => c.EffectiveCost).First())
                        .OrderBy(c => c.EffectiveCost)
                        .Take(6)
                        .ToList()
                    : cands.OrderByDescending(c => seedMap.ContainsKey(c.Def.Id)).ThenBy(c => c.EffectiveCost).Take(3).ToList();

                bool addedAny = false;
                if (rem == 1)
                {
                    foreach (CandItem c in reps)
                    {
                        int already = seedMap.GetValueOrDefault(c.Def.Id);
                        if (c.Available - already < 1) continue;
                        if (already == 0 && DistinctCount(seedMap, placedForFilling) >= req.MaxDistinctSlots) continue;
                        var copy = new Dictionary<string, int>(seedMap, StringComparer.Ordinal) { [c.Def.Id] = already + 1 };
                        nextConfigs.Add(copy);
                        addedAny = true;
                    }
                }
                else
                {
                    // Multi-piece fixed slot: greedy fill starting from each tier rep
                    foreach (CandItem seed in reps.Take(3))
                    {
                        var copy = new Dictionary<string, int>(seedMap, StringComparer.Ordinal);
                        int r = rem;
                        foreach (CandItem c in cands.OrderByDescending(x => x.Def.Id == seed.Def.Id).ThenByDescending(x => copy.ContainsKey(x.Def.Id)).ThenBy(x => x.EffectiveCost))
                        {
                            if (r <= 0) break;
                            int already = copy.GetValueOrDefault(c.Def.Id);
                            int canAdd = Math.Max(0, c.Available - already);
                            if (canAdd <= 0) continue;
                            if (already == 0 && DistinctCount(copy, placedForFilling) >= req.MaxDistinctSlots) continue;
                            int take = Math.Min(r, canAdd);
                            copy[c.Def.Id] = already + take;
                            r -= take;
                        }
                        if (r == 0)
                        {
                            nextConfigs.Add(copy);
                            addedAny = true;
                        }
                    }
                }

                if (!addedAny && configs.Count == 1)
                {
                    missing.Add(new MissingRequirement(slot.Role, 0, rem,
                        items.All.Where(slot.Accepts).Select(d => d.Id).Take(12).ToList(),
                        cands.Any(c => c.BlockedByProtection),
                        cands.Any(c => c.BlockedByProtection)
                            ? UiTextHelper.L("部分材料受保护或预留限制", "Blocked by protection/reserve")
                            : UiTextHelper.L("材料数量不足", "Insufficient stock")));
                }
            }

            if (nextConfigs.Count == 0) return new List<Dictionary<string, int>>();

            // Deduplicate configs by exact item counts
            var dedup = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
            foreach (var cfg in nextConfigs)
            {
                string sig = string.Join("|", cfg.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}:{kv.Value}"));
                dedup.TryAdd(sig, cfg);
                if (dedup.Count >= maxConfigs) break;
            }
            configs = dedup.Values.ToList();
        }

        return configs;
    }

    private static IReadOnlyList<(string ItemId, int Quantity)>? OptimizeSlottedNoFill(
        OptimizationRequest req,
        ForgeModelDefinition forge,
        ForgeKindDefinition kind,
        List<ForgeSlotDefinition> slots,
        Dictionary<string, int> placedFixed,
        int craftTier,
        int effectiveCraftCap,
        int aptitude,
        int affinity,
        int aid,
        bool insightPromo,
        Dictionary<string, int> ownedMap,
        Dictionary<string, int> placedMap,
        MarketValuationContext market,
        List<MissingRequirement> missing,
        HashSet<string> blockedItems,
        List<string> warnings,
        ref bool targetQualitySatisfied)
    {
        IContentCatalog content = req.Content;
        ItemCatalogDefinition items = content.Items;

        var configs = BuildFixedSlotConfigs(
            slots, placedFixed, new Dictionary<string, int>(StringComparer.Ordinal),
            req, content, ownedMap, placedMap, market,
            req.AllowOptionalWondersOverride ?? (req.Mode == OptimizeMode.Quality && ModConfig.Current.AllowOptionalWondersInQuality),
            blockedItems, missing, maxConfigs: 24);
        if (configs.Count == 0) return null;

        // If Batch kind (talisman.blank_*, talisman.ink), also evaluate higher equal-multiple portions when not Frugal
        var candidates = new List<IReadOnlyList<(string ItemId, int Quantity)>>();
        foreach (var cfg in configs)
        {
            var baseList = cfg.Select(kv => (kv.Key, kv.Value)).ToList();
            candidates.Add(baseList);

            if (kind.Batch && !req.Frugal)
            {
                int basePieces = baseList.Sum(x => x.Value);
                int maxCap = Math.Max(basePieces, forge.CapOf(req.Recipe.ForgeClass));
                int maxPortions = Math.Max(1, maxCap / Math.Max(1, basePieces));
                for (int mult = 2; mult <= maxPortions; mult++)
                {
                    bool canScale = baseList.All(x =>
                    {
                        ItemDefinition? d = items.Find(x.Key);
                        if (d == null) return false;
                        int avail = req.IgnoreProtection
                            ? ownedMap.GetValueOrDefault(x.Key)
                            : MaterialValuer.AvailableCount(d, ownedMap.GetValueOrDefault(x.Key), placedMap.GetValueOrDefault(x.Key), true, req.Mode, ModConfig.Current, out _);
                        return avail >= x.Value * mult;
                    });
                    if (!canScale) break;
                    candidates.Add(baseList.Select(x => (x.Key, x.Value * mult)).ToList());
                }
            }
        }

        int targetTier = req.TargetTier > 0 ? Math.Min(req.TargetTier, effectiveCraftCap) : 0;
        int minScoreReq = MinScoreForQualityChance(forge, req.MinQualityTarget, req.MinQualityChancePct, insightPromo);
        IReadOnlyList<(string ItemId, int Quantity)>? bestMeeting = null;
        double bestMeetingObj = double.NegativeInfinity;
        IReadOnlyList<(string ItemId, int Quantity)>? bestFallback = null;
        double bestFallbackObj = double.NegativeInfinity;

        foreach (var cand in candidates)
        {
            var fit = ForgeRules.Fit(kind, cand, items);
            if (!fit.Ok) continue;

            int actualTier = ActualResolvedTier(cand, req, forge, effectiveCraftCap, out ItemDefinition? picked);
            if (targetTier > 0 && actualTier < targetTier && !kind.FixedTier) continue;
            if (targetTier > 0 && targetTier < effectiveCraftCap && actualTier > targetTier && !kind.FixedTier) continue;

            bool bears = picked != null && ItemQualityRules.Bears(picked, content.CombatModel.Gear ?? GearLinesDefinition.Empty);
            bool qualOk = true;
            if (bears && minScoreReq > int.MinValue)
            {
                ForgeScore qScore = ForgeRules.Score(cand, actualTier, craftTier, aptitude, items, forge, req.Recipe.ForgeClass, affinity, aid);
                qualOk = qScore.Total >= minScoreReq;
            }

            double obj = ScoreObjective(req, forge, kind, cand, actualTier, craftTier, effectiveCraftCap, aptitude, affinity, aid, insightPromo, ownedMap, market);
            if (qualOk)
            {
                if (obj > bestMeetingObj)
                {
                    bestMeetingObj = obj;
                    bestMeeting = cand;
                }
            }
            else if (obj > bestFallbackObj)
            {
                bestFallbackObj = obj;
                bestFallback = cand;
            }
        }

        if (bestMeeting != null)
        {
            targetQualitySatisfied = true;
            return bestMeeting;
        }
        if (bestFallback != null)
        {
            if (req.StrictTargets && req.MinQualityTarget > 0)
            {
                if (missing.Count == 0)
                {
                    missing.Add(new MissingRequirement("quality", 0, 1, Array.Empty<string>(), false,
                        UiTextHelper.L("当前材料无法满足成色目标", "Available materials cannot meet quality target")));
                }
                return null;
            }
            targetQualitySatisfied = false;
            return bestFallback;
        }

        if (missing.Count == 0)
        {
            missing.Add(new MissingRequirement("tier", 0, 1, Array.Empty<string>(), false,
                UiTextHelper.L("当前材料无法满足品阶或配方要求", "Available materials cannot meet tier or recipe requirements")));
        }
        return null;
    }

    private static IReadOnlyList<(string ItemId, int Quantity)>? OptimizeUnslotted(
        OptimizationRequest req,
        ForgeModelDefinition forge,
        ForgeKindDefinition? kind,
        int craftTier,
        int effectiveCraftCap,
        int aptitude,
        int affinity,
        int aid,
        bool insightPromo,
        Dictionary<string, int> ownedMap,
        Dictionary<string, int> placedMap,
        MarketValuationContext market,
        List<MissingRequirement> missing,
        HashSet<string> blockedItems,
        List<string> warnings,
        ref bool targetAffixSatisfied,
        ref bool targetSpecialtySatisfied,
        ref bool targetQualitySatisfied)
    {
        IContentCatalog content = req.Content;
        ItemCatalogDefinition items = content.Items;
        string classId = req.Recipe.ForgeClass;
        GearLinesDefinition gearLines = content.CombatModel.Gear ?? GearLinesDefinition.Empty;
        IReadOnlyList<string> mains = forge.MainClassesOf(classId, gearLines);

        string? targetSpecId = !string.IsNullOrEmpty(req.TargetSpecialtyItemId)
            ? GearSpecialtyRules.OfMaterial(gearLines, req.TargetSpecialtyItemId)?.Id
            : null;

        var allCands = BuildCandidates(content, ownedMap, placedMap,
            d => ForgeRules.IsMaterial(d, forge),
            mains,
            allowWonder: true,
            req.Mode, ModConfig.Current, targetSpecId, blockedItems, forge, req.IgnoreProtection, market);

        int targetTier = ResolveTargetTier(req, forge, kind, effectiveCraftCap, allCands);
        int wonderMin = forge.WonderMinOf(classId, targetTier);
        bool allowWonder = wonderMin > 0
            || (req.AllowOptionalWondersOverride ?? (req.Mode == OptimizeMode.Quality && ModConfig.Current.AllowOptionalWondersInQuality));

        blockedItems.Clear();
        var cands = BuildCandidates(content, ownedMap, placedMap,
            d => ForgeRules.IsMaterial(d, forge),
            mains,
            allowWonder,
            req.Mode, ModConfig.Current, targetSpecId, blockedItems, forge, req.IgnoreProtection, market);

        var (minPieces, maxPieces) = forge.BandOf(classId);
        if (req.Frugal)
        {
            maxPieces = minPieces;
        }
        int mainMin = forge.MainMinOf(classId, targetTier);

        // Build candidate mandatory wonder sets (if wonderMin > 0) so higher-tier or bias-matching wonders aren't ignored.
        var wonderSets = new List<Dictionary<string, int>>();
        if (wonderMin > 0)
        {
            int curWonders = placedMap
                .Where(kv => items.Find(kv.Key) is ItemDefinition d && ItemTaxonomy.IsWonderMaterial(d) && d.CraftClass.Length > 0 && d.Tier >= targetTier)
                .Sum(kv => kv.Value);
            int needW = Math.Max(0, wonderMin - curWonders);
            if (needW > 0)
            {
                var wCands = cands
                    .Where(c => ItemTaxonomy.IsWonderMaterial(c.Def) && c.Def.CraftClass.Length > 0 && c.Tier >= targetTier && c.Available > c.Placed)
                    .OrderBy(c => c.EffectiveCost)
                    .ThenBy(c => c.Tier)
                    .ToList();

                // Cheapest-first set + bias-matching/tier-matched alternatives
                var orderings = new List<IEnumerable<CandItem>>
                {
                    wCands,
                    wCands.OrderBy(c => c.Tier).ThenBy(c => c.EffectiveCost)
                };
                if (!string.IsNullOrEmpty(req.TargetStatBias))
                {
                    orderings.Add(wCands.OrderByDescending(c => c.BiasStat == req.TargetStatBias).ThenBy(c => c.EffectiveCost));
                }

                var seenW = new HashSet<string>(StringComparer.Ordinal);
                foreach (var ord in orderings)
                {
                    var mand = new Dictionary<string, int>(StringComparer.Ordinal);
                    int remW = needW;
                    foreach (CandItem w in ord)
                    {
                        if (remW <= 0) break;
                        int canAdd = w.Available - w.Placed;
                        int take = Math.Min(remW, canAdd);
                        mand[w.Def.Id] = mand.GetValueOrDefault(w.Def.Id) + take;
                        remW -= take;
                    }
                    if (remW == 0)
                    {
                        string sig = string.Join("|", mand.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}:{kv.Value}"));
                        if (seenW.Add(sig)) wonderSets.Add(mand);
                    }
                }

                if (wonderSets.Count == 0)
                {
                    missing.Add(new MissingRequirement(ForgeNeed.WonderRole, targetTier, needW,
                        items.All.Where(d => ItemTaxonomy.IsWonderMaterial(d) && d.CraftClass.Length > 0 && d.Tier >= targetTier).Select(d => d.Id).Take(10).ToList(),
                        cands.Any(c => c.IsWonder && c.BlockedByProtection),
                        UiTextHelper.L($"需要至少 {wonderMin} 件 {targetTier} 品天材地宝", $"Requires {wonderMin}x Tier {targetTier}+ wonder material")));
                    return null;
                }
            }
            else
            {
                wonderSets.Add(new Dictionary<string, int>(StringComparer.Ordinal));
            }
        }
        else
        {
            wonderSets.Add(new Dictionary<string, int>(StringComparer.Ordinal));
        }

        int minScoreReq = MinScoreForQualityChance(forge, req.MinQualityTarget, req.MinQualityChancePct, insightPromo);
        IReadOnlyList<(string ItemId, int Quantity)>? bestResult = null;
        double bestObj = double.NegativeInfinity;
        bool bestAffixOk = false;
        bool bestSpecOk = false;
        bool bestQualOk = false;

        foreach (var mandatory in wonderSets)
        {
            var pruned = PruneCandidates(cands, mandatory, req.TargetStatBias, req.TargetSpecialtyItemId, maxPieces);
            bool aOk = true, sOk = true, qOk = true;
            var localWarnings = new List<string>();

            var res = SolveUnslottedWithTargets(
                pruned, placedMap, mandatory, minPieces, maxPieces, targetTier, req.MaxDistinctSlots,
                req, forge, kind, craftTier, effectiveCraftCap, aptitude, affinity, aid, insightPromo, ownedMap, market,
                minScoreReq, localWarnings, ref aOk, ref sOk, ref qOk);

            if (res == null) continue;

            // The DP already enforces ForgeRules.PassesGate (tier-dependent main + wonder gate at the raw tier);
            // additionally require the wonder minimum at the capped/picked output tier.
            int actualTier = ActualResolvedTier(res, req, forge, effectiveCraftCap, out _);
            int reqWonderMin = forge.WonderMinOf(classId, actualTier);
            if (reqWonderMin > 0)
            {
                int wCount = res.Where(x => items.Find(x.ItemId) is ItemDefinition d && ItemTaxonomy.IsWonderMaterial(d) && d.CraftClass.Length > 0 && d.Tier >= actualTier).Sum(x => x.Quantity);
                if (wCount < reqWonderMin) continue;
            }

            double obj = ScoreObjective(req, forge, kind, res, actualTier, craftTier, effectiveCraftCap, aptitude, affinity, aid, insightPromo, ownedMap, market);
            int satRank = (aOk ? 1 : 0) + (sOk ? 1 : 0) + (qOk ? 2 : 0);
            int bestRank = (bestAffixOk ? 1 : 0) + (bestSpecOk ? 1 : 0) + (bestQualOk ? 2 : 0);

            if (bestResult == null || satRank > bestRank || (satRank == bestRank && obj > bestObj))
            {
                bestResult = res;
                bestObj = obj;
                bestAffixOk = aOk;
                bestSpecOk = sOk;
                bestQualOk = qOk;
                warnings.Clear();
                warnings.AddRange(localWarnings);
            }
        }

        if (bestResult != null)
        {
            targetAffixSatisfied = bestAffixOk;
            targetSpecialtySatisfied = bestSpecOk;
            targetQualitySatisfied = bestQualOk;
            return bestResult;
        }

        int availTotal = cands.Sum(c => c.Available);
        int availMain = cands.Where(c => c.IsMain).Sum(c => c.Available);
        int availTierPlus = cands.Where(c => c.Tier >= targetTier).Sum(c => c.Available);

        if (availMain < mainMin)
        {
            missing.Add(new MissingRequirement(ForgeNeed.MainRole, targetTier, mainMin - availMain,
                items.All.Where(d => mains.Contains(d.CraftClass, StringComparer.Ordinal) && d.Tier >= targetTier).Select(d => d.Id).Take(12).ToList(),
                cands.Any(c => c.IsMain && c.BlockedByProtection),
                UiTextHelper.L($"主料不足（需要 {mainMin}，可用 {availMain}）", $"Insufficient main materials (need {mainMin}, avail {availMain})")));
        }
        if (availTotal < minPieces)
        {
            missing.Add(new MissingRequirement(ForgeNeed.TotalRole, targetTier, minPieces - availTotal,
                items.All.Where(d => ForgeRules.IsMaterial(d, forge) && d.Tier >= targetTier).Select(d => d.Id).Take(12).ToList(),
                cands.Any(c => c.BlockedByProtection),
                cands.Any(c => c.BlockedByProtection)
                    ? UiTextHelper.L("部分材料受保护或预留限制", "Blocked by protection/reserve")
                    : UiTextHelper.L($"总料不足（需要 {minPieces}，可用 {availTotal}）", $"Insufficient total materials (need {minPieces}, avail {availTotal})")));
        }
        else if (availTierPlus == 0 && missing.Count == 0)
        {
            missing.Add(new MissingRequirement(ForgeNeed.TotalRole, targetTier, minPieces,
                items.All.Where(d => ForgeRules.IsMaterial(d, forge) && d.Tier >= targetTier).Select(d => d.Id).Take(12).ToList(),
                cands.Any(c => c.BlockedByProtection),
                UiTextHelper.L($"缺少 {targetTier} 品及以上材料（低品料均品阶不足）", $"No Tier {targetTier}+ materials available to reach grade")));
        }
        else if (missing.Count == 0 && cands.Count > req.MaxDistinctSlots)
        {
            missing.Add(new MissingRequirement(ForgeNeed.TotalRole, targetTier, minPieces,
                items.All.Where(d => ForgeRules.IsMaterial(d, forge) && d.Tier >= targetTier).Select(d => d.Id).Take(12).ToList(),
                cands.Any(c => c.BlockedByProtection),
                UiTextHelper.L($"受限于 {req.MaxDistinctSlots} 个材料格位，单一品种堆叠不足", $"Fragmented across >{req.MaxDistinctSlots} distinct slots")));
        }
        return null;
    }

    private static IReadOnlyList<(string ItemId, int Quantity)>? SolveUnslottedWithTargets(
        List<CandItem> cands,
        Dictionary<string, int> placedMap,
        Dictionary<string, int> mandatory,
        int minPieces,
        int maxPieces,
        int targetTier,
        int maxDistinctSlots,
        OptimizationRequest req,
        ForgeModelDefinition forge,
        ForgeKindDefinition? kind,
        int craftTier,
        int effectiveCraftCap,
        int aptitude,
        int affinity,
        int aid,
        bool insightPromo,
        Dictionary<string, int> ownedMap,
        MarketValuationContext market,
        int minScoreReq,
        List<string> warnings,
        ref bool targetAffixSatisfied,
        ref bool targetSpecialtySatisfied,
        ref bool targetQualitySatisfied)
    {
        bool hasSpecialtyTarget = !string.IsNullOrEmpty(req.TargetSpecialtyItemId);
        bool hasBiasTarget = !string.IsNullOrEmpty(req.TargetStatBias);

        if (!hasSpecialtyTarget && !hasBiasTarget)
        {
            var plan = SolveBoundedTierDp(cands, placedMap, mandatory, minPieces, maxPieces, targetTier,
                maxDistinctSlots, req, forge, kind, null, craftTier, effectiveCraftCap, aptitude, affinity, aid, insightPromo, ownedMap, market,
                minScoreReq, enforceBiasMajority: false, out bool qualOk);
            if (plan != null && !qualOk)
            {
                targetQualitySatisfied = false;
                string qName = UiTextHelper.QualityName(req.Content, req.MinQualityTarget);
                warnings.Add(UiTextHelper.L(
                    $"当前材料无法达到「{qName} ≥{req.MinQualityChancePct}%」，已回退至最高可达方案。",
                    $"Cannot reach '{qName} >= {req.MinQualityChancePct}%'; showing best reachable."));
                if (req.StrictTargets) return null;
            }
            return plan;
        }

        IReadOnlyList<(string ItemId, int Quantity)>? bestPlan = null;
        double bestObj = double.NegativeInfinity;
        bool bestQualOk = false;

        for (int totalN = minPieces; totalN <= maxPieces; totalN++)
        {
            int majorityNeed = totalN / 2 + 1;
            var forced = new Dictionary<string, int>(mandatory, StringComparer.Ordinal);
            foreach (var kv in placedMap)
            {
                forced[kv.Key] = Math.Max(forced.GetValueOrDefault(kv.Key), kv.Value);
            }

            if (hasSpecialtyTarget)
            {
                CandItem specCand = cands.FirstOrDefault(c => c.Def.Id == req.TargetSpecialtyItemId);
                if (specCand.Def == null || specCand.Available < majorityNeed)
                {
                    continue;
                }
                forced[specCand.Def.Id] = Math.Max(forced.GetValueOrDefault(specCand.Def.Id), majorityNeed);
            }

            if (forced.Values.Sum() > totalN || forced.Count > maxDistinctSlots)
            {
                continue;
            }

            var candidatePlan = SolveBoundedTierDp(cands, placedMap, forced, totalN, totalN, targetTier,
                maxDistinctSlots, req, forge, kind, null, craftTier, effectiveCraftCap, aptitude, affinity, aid, insightPromo, ownedMap, market,
                minScoreReq, enforceBiasMajority: hasBiasTarget, out bool qualOk);
            if (candidatePlan == null) continue;

            int actualTier = ActualResolvedTier(candidatePlan, req, forge, effectiveCraftCap, out _);
            double obj = ScoreObjective(req, forge, kind, candidatePlan, actualTier, craftTier, effectiveCraftCap, aptitude, affinity, aid, insightPromo, ownedMap, market);
            if (qualOk && !bestQualOk)
            {
                bestObj = obj;
                bestPlan = candidatePlan;
                bestQualOk = true;
            }
            else if (qualOk == bestQualOk && obj > bestObj)
            {
                bestObj = obj;
                bestPlan = candidatePlan;
            }
        }

        if (bestPlan != null)
        {
            if (!bestQualOk && minScoreReq > int.MinValue)
            {
                targetQualitySatisfied = false;
                string qName = UiTextHelper.QualityName(req.Content, req.MinQualityTarget);
                warnings.Add(UiTextHelper.L(
                    $"无法同时满足目标词缀/产区与「{qName} ≥{req.MinQualityChancePct}%」，已回退至最高可达品质。",
                    $"Cannot reach '{qName} >= {req.MinQualityChancePct}%' alongside target affix/prefix."));
                if (req.StrictTargets) return null;
            }
            return bestPlan;
        }

        if (hasSpecialtyTarget)
        {
            targetSpecialtySatisfied = false;
            warnings.Add(UiTextHelper.L("目标产区词缀所需材料不足（需单种过半）。", "Target regional prefix unreachable (requires >50% of its material)."));
        }
        if (hasBiasTarget)
        {
            targetAffixSatisfied = false;
            warnings.Add(UiTextHelper.L($"目标第二条「{UiTextHelper.StatName(req.TargetStatBias)}」材料不足（需过半）。", $"Target 2nd line '{UiTextHelper.StatName(req.TargetStatBias)}' unreachable (requires >50%)."));
        }

        if (req.StrictTargets)
        {
            return null;
        }

        if (hasSpecialtyTarget && hasBiasTarget)
        {
            bool dummyA = true, dummyS = true, dummyQ = true;
            var specOnly = SolveUnslottedWithTargets(
                cands, placedMap, mandatory, minPieces, maxPieces, targetTier, maxDistinctSlots,
                req with { TargetStatBias = null }, forge, kind, craftTier, effectiveCraftCap, aptitude, affinity, aid, insightPromo, ownedMap, market,
                minScoreReq, new List<string>(), ref dummyA, ref dummyS, ref dummyQ);
            if (specOnly != null)
            {
                targetSpecialtySatisfied = true;
                targetQualitySatisfied = dummyQ;
                return specOnly;
            }

            dummyA = true; dummyS = true; dummyQ = true;
            var biasOnly = SolveUnslottedWithTargets(
                cands, placedMap, mandatory, minPieces, maxPieces, targetTier, maxDistinctSlots,
                req with { TargetSpecialtyItemId = null }, forge, kind, craftTier, effectiveCraftCap, aptitude, affinity, aid, insightPromo, ownedMap, market,
                minScoreReq, new List<string>(), ref dummyA, ref dummyS, ref dummyQ);
            if (biasOnly != null)
            {
                targetAffixSatisfied = true;
                targetQualitySatisfied = dummyQ;
                return biasOnly;
            }
        }

        var fallbackPlan = SolveBoundedTierDp(cands, placedMap, mandatory, minPieces, maxPieces, targetTier,
            maxDistinctSlots, req, forge, kind, null, craftTier, effectiveCraftCap, aptitude, affinity, aid, insightPromo, ownedMap, market,
            minScoreReq, enforceBiasMajority: false, out bool fbQualOk);
        if (!fbQualOk && minScoreReq > int.MinValue)
        {
            targetQualitySatisfied = false;
        }
        return fallbackPlan;
    }

    private static IReadOnlyList<(string ItemId, int Quantity)>? SolveBoundedTierDp(
        List<CandItem> cands,
        Dictionary<string, int> placedMap,
        Dictionary<string, int> mandatory,
        int minPieces,
        int maxPieces,
        int targetTier,
        int maxDistinctSlots,
        OptimizationRequest req,
        ForgeModelDefinition forge,
        ForgeKindDefinition? kind,
        Dictionary<string, int>? fixedPrefix,
        int craftTier,
        int effectiveCraftCap,
        int aptitude,
        int affinity,
        int aid,
        bool insightPromo,
        Dictionary<string, int> ownedMap,
        MarketValuationContext market,
        int minScoreReq,
        bool enforceBiasMajority,
        out bool qualitySatisfied)
    {
        qualitySatisfied = true;

        var baseCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var kv in placedMap)
        {
            if (kv.Value > 0) baseCounts[kv.Key] = kv.Value;
        }
        foreach (var kv in mandatory)
        {
            if (kv.Value > 0) baseCounts[kv.Key] = Math.Max(baseCounts.GetValueOrDefault(kv.Key), kv.Value);
        }

        int basePieces = baseCounts.Values.Sum();
        int baseTierSum = baseCounts.Sum(kv => Math.Max(1, req.Content.Items.Find(kv.Key)?.Tier ?? 1) * kv.Value);
        int baseMain = baseCounts.Sum(kv => cands.Any(c => c.Def.Id == kv.Key && c.IsMain) ? kv.Value : 0);
        int baseBias = string.IsNullOrEmpty(req.TargetStatBias)
            ? 0
            : baseCounts.Sum(kv => cands.Any(c => c.Def.Id == kv.Key && c.BiasStat == req.TargetStatBias) ? kv.Value : 0);
        int baseScoreBonus = baseCounts.Sum(kv =>
        {
            CandItem ci = cands.FirstOrDefault(c => c.Def.Id == kv.Key);
            return ci.Def != null ? ScoreBonusPerPiece(ci, targetTier, forge) * kv.Value : 0;
        });
        double baseCost = baseCounts.Sum(kv =>
        {
            CandItem ci = cands.FirstOrDefault(c => c.Def.Id == kv.Key);
            return (ci.Def != null ? ci.EffectiveCost : 1.0) * kv.Value;
        });
        double baseDepletion = baseCounts.Sum(kv =>
        {
            CandItem ci = cands.FirstOrDefault(c => c.Def.Id == kv.Key);
            int avail = ci.Def != null ? ci.Available : 1;
            return kv.Value / (double)Math.Max(1, avail);
        });

        if (basePieces > maxPieces || baseCounts.Count > maxDistinctSlots)
        {
            return null;
        }

        int biasCap = enforceBiasMajority ? (maxPieces / 2 + 1) : 0;
        var outCands = ForgeRules.Candidates(req.Recipe.ForgeClass, ForgeRules.Capped(targetTier, effectiveCraftCap), req.Content.Items, req.Content.CombatModel.Gear ?? GearLinesDefinition.Empty, forge);
        ItemDefinition? outSample = outCands.FirstOrDefault();
        bool outputBearsQuality = outSample == null || ItemQualityRules.Bears(outSample, req.Content.CombatModel.Gear ?? GearLinesDefinition.Empty);
        bool usePareto = outputBearsQuality && (req.Mode != OptimizeMode.Economy || minScoreReq > int.MinValue);

        // The DP key saturates main counts at the largest main minimum any resolved tier can require
        // (game: forge.MainMinOf(class, tier) inside ForgeRules.PassesGate), so merged states are gate-equivalent.
        int dpMainCap = forge.Gated
            ? forge.MainMinTiersOf(req.Recipe.ForgeClass).Select(t => t.Pieces).Append(forge.MainMinOf(req.Recipe.ForgeClass)).Max()
            : 0;

        var dp = new Dictionary<(int Pieces, int TierSum, int Main, int Bias), List<DpState>>();
        var initKey = (basePieces, baseTierSum, Math.Min(dpMainCap, baseMain), Math.Min(biasCap, baseBias));
        dp[initKey] = new List<DpState>
        {
            new DpState(baseCost, baseScoreBonus, baseMain, baseCounts.Count, baseBias, baseDepletion, baseCounts)
        };

        foreach (CandItem c in cands)
        {
            int floor = baseCounts.GetValueOrDefault(c.Def.Id);
            int maxAdd = Math.Min(c.Available - floor, maxPieces - basePieces);
            if (maxAdd <= 0) continue;

            var nextDp = new Dictionary<(int Pieces, int TierSum, int Main, int Bias), List<DpState>>(dp.Count * 2);
            foreach (var kv in dp)
            {
                nextDp[kv.Key] = new List<DpState>(kv.Value);
            }

            bool isNewSlot = floor == 0;
            bool isTargetBias = !string.IsNullOrEmpty(req.TargetStatBias) && c.BiasStat == req.TargetStatBias;
            int candBonus = ScoreBonusPerPiece(c, targetTier, forge);

            foreach (var kv in dp)
            {
                foreach (DpState st in kv.Value)
                {
                    if (isNewSlot && st.DistinctCount >= maxDistinctSlots) continue;

                    for (int add = 1; add <= maxAdd; add++)
                    {
                        int np = kv.Key.Pieces + add;
                        if (np > maxPieces) break;
                        int nt = kv.Key.TierSum + c.Tier * add;
                        int rawMain = st.MainCount + (c.IsMain ? add : 0);
                        int nm = Math.Min(dpMainCap, rawMain);
                        int rawBias = st.BiasCount + (isTargetBias ? add : 0);
                        int nb = Math.Min(biasCap, rawBias);
                        double nc = st.Cost + c.EffectiveCost * add;
                        int nBonus = st.ScoreBonus + candBonus * add;
                        int nDistinct = st.DistinctCount + (isNewSlot ? 1 : 0);
                        double nDepletion = st.DepletionPenalty + add / (double)Math.Max(1, c.Available);
                        var nk = (np, nt, nm, nb);

                        if (!nextDp.TryGetValue(nk, out List<DpState>? frontier))
                        {
                            frontier = new List<DpState>(2);
                            nextDp[nk] = frontier;
                        }

                        if (!usePareto)
                        {
                            if (frontier.Count == 0)
                            {
                                var newCounts = new Dictionary<string, int>(st.Counts, StringComparer.Ordinal) { [c.Def.Id] = floor + add };
                                frontier.Add(new DpState(nc, nBonus, rawMain, nDistinct, rawBias, nDepletion, newCounts));
                            }
                            else
                            {
                                bool dominated = frontier.Any(e =>
                                    (e.Cost < nc - 1e-6 || (Math.Abs(e.Cost - nc) <= 1e-6 && e.DepletionPenalty <= nDepletion + 1e-9))
                                    && e.DistinctCount <= nDistinct);
                                if (!dominated)
                                {
                                    frontier.RemoveAll(e =>
                                        (nc < e.Cost - 1e-6 || (Math.Abs(nc - e.Cost) <= 1e-6 && nDepletion < e.DepletionPenalty - 1e-9))
                                        && nDistinct <= e.DistinctCount);
                                    var newCounts = new Dictionary<string, int>(st.Counts, StringComparer.Ordinal) { [c.Def.Id] = floor + add };
                                    frontier.Add(new DpState(nc, nBonus, rawMain, nDistinct, rawBias, nDepletion, newCounts));
                                    if (frontier.Count > 4)
                                    {
                                        frontier.Sort((a, b) =>
                                        {
                                            int cmp = a.Cost.CompareTo(b.Cost);
                                            return cmp != 0 ? cmp : a.DepletionPenalty.CompareTo(b.DepletionPenalty);
                                        });
                                        frontier.RemoveRange(4, frontier.Count - 4);
                                    }
                                }
                            }
                        }
                        else
                        {
                            bool dominated = frontier.Any(e =>
                                (e.Cost < nc - 1e-6 || (Math.Abs(e.Cost - nc) <= 1e-6 && e.DepletionPenalty <= nDepletion + 1e-9))
                                && e.ScoreBonus >= nBonus
                                && e.DistinctCount <= nDistinct);
                            if (dominated) continue;

                            frontier.RemoveAll(e =>
                                (nc < e.Cost - 1e-6 || (Math.Abs(nc - e.Cost) <= 1e-6 && nDepletion < e.DepletionPenalty - 1e-9))
                                && nBonus >= e.ScoreBonus
                                && nDistinct <= e.DistinctCount);

                            var newCounts = new Dictionary<string, int>(st.Counts, StringComparer.Ordinal) { [c.Def.Id] = floor + add };
                            frontier.Add(new DpState(nc, nBonus, rawMain, nDistinct, rawBias, nDepletion, newCounts));

                            if (frontier.Count > MaxParetoPerKey)
                            {
                                TrimFrontier(frontier, req.Mode);
                            }
                        }
                    }
                }
            }
            dp = nextDp;
        }

        bool strictNoUpgrade = req.TargetTier > 0 && targetTier < effectiveCraftCap;

        IReadOnlyList<(string ItemId, int Quantity)>? bestQualifying = null;
        double bestQualObj = double.NegativeInfinity;
        IReadOnlyList<(string ItemId, int Quantity)>? bestFallback = null;
        double bestFallbackObj = double.NegativeInfinity;

        EvaluateTerminal(requireExactTier: req.Mode == OptimizeMode.Economy || strictNoUpgrade);

        if (bestQualifying == null && bestFallback == null && req.Mode == OptimizeMode.Economy && !strictNoUpgrade)
        {
            EvaluateTerminal(requireExactTier: false);
        }

        if (bestQualifying != null)
        {
            qualitySatisfied = true;
            return bestQualifying;
        }

        if (minScoreReq > int.MinValue)
        {
            qualitySatisfied = false;
        }
        return bestFallback;

        void EvaluateTerminal(bool requireExactTier)
        {
            GearLinesDefinition gearLines = req.Content.CombatModel.Gear ?? GearLinesDefinition.Empty;
            foreach (var kv in dp)
            {
                int p = kv.Key.Pieces;
                if (p < minPieces || p > maxPieces) continue;

                if (fixedPrefix == null)
                {
                    int avgTier = kv.Key.TierSum / Math.Max(1, p);
                    if (avgTier < targetTier) continue;
                    if (requireExactTier && avgTier > targetTier) continue;
                }

                foreach (DpState st in kv.Value)
                {
                    if (enforceBiasMajority && st.BiasCount * 2 <= p) continue;

                    var candidateList = st.Counts.Select(x => (x.Key, x.Value)).ToList();
                    var evalList = fixedPrefix == null ? candidateList : MergeLists(fixedPrefix, candidateList);

                    // Game legality: tier-dependent main minimum + wonder minimum (no-op for ungated/slotted forges).
                    if (!ForgeRules.PassesGate(forge, req.Recipe.ForgeClass, evalList, req.Content.Items, gearLines)) continue;

                    if (kind != null && kind.SlotList.Count > 0)
                    {
                        var (reqMin, reqMax) = ForgeRules.BandFor(forge, req.Recipe.ForgeClass, evalList, req.Content.Items);
                        int evalPieces = ForgeRules.Pieces(evalList);
                        if (evalPieces < reqMin || evalPieces > reqMax) continue;
                    }

                    int actualTier = ActualResolvedTier(evalList, req, forge, effectiveCraftCap, out ItemDefinition? picked);
                    if (fixedPrefix != null && !(kind?.FixedTier ?? false))
                    {
                        if (actualTier < targetTier) continue;
                        if (requireExactTier && actualTier > targetTier) continue;
                    }

                    bool bears = picked != null && ItemQualityRules.Bears(picked, gearLines);
                    bool qualPass = !bears || minScoreReq <= int.MinValue ||
                        ForgeRules.Score(evalList, actualTier, craftTier, aptitude, req.Content.Items, forge, req.Recipe.ForgeClass, affinity, aid).Total >= minScoreReq;

                    double obj = ScoreObjective(req, forge, kind, evalList, actualTier, craftTier, effectiveCraftCap, aptitude, affinity, aid, insightPromo, ownedMap, market);
                    // Secondary tie-breaker on lower depletion penalty (tiny weight so it never overrides real cost/quality)
                    double objWithSurplus = obj - st.DepletionPenalty * 1e-4;

                    if (qualPass)
                    {
                        double qObj = (minScoreReq > int.MinValue && bears && req.Mode is OptimizeMode.Economy or OptimizeMode.Balanced)
                            ? -st.Cost * 1000.0 + objWithSurplus * 0.001
                            : objWithSurplus;
                        if (qObj > bestQualObj)
                        {
                            bestQualObj = qObj;
                            bestQualifying = candidateList;
                        }
                    }
                    else if (objWithSurplus > bestFallbackObj)
                    {
                        bestFallbackObj = objWithSurplus;
                        bestFallback = candidateList;
                    }
                }
            }
        }
    }

    private static int ActualResolvedTier(
        IReadOnlyList<(string ItemId, int Quantity)> inputs,
        OptimizationRequest req,
        ForgeModelDefinition forge,
        int effectiveCraftCap,
        out ItemDefinition? picked)
    {
        IContentCatalog content = req.Content;
        GearLinesDefinition gearLines = content.CombatModel.Gear ?? GearLinesDefinition.Empty;
        int rawTier = ForgeRules.TierOf(inputs, content.Items, forge, req.Recipe.ForgeClass);
        int cappedTier = ForgeRules.Capped(rawTier, effectiveCraftCap);
        IReadOnlyList<ItemDefinition> candidates = ForgeRules.Candidates(req.Recipe.ForgeClass, cappedTier, content.Items, gearLines, forge);
        picked = (!string.IsNullOrEmpty(req.PreferredOutputId)
            ? candidates.FirstOrDefault(c => c.Id == req.PreferredOutputId)
            : null) ?? candidates.FirstOrDefault();
        return picked?.Tier ?? cappedTier;
    }

    private static int ScoreBonusPerPiece(CandItem c, int targetTier, ForgeModelDefinition forge)
    {
        int rare = c.IsRare ? forge.RareMaterialScore : 0;
        int wonder = (c.IsWonder && c.Tier >= targetTier)
            ? (forge.WonderScore + (c.Tier - targetTier) * forge.WonderPerTierOverScore)
            : 0;
        int tierOver = Math.Max(0, c.Tier - targetTier) * forge.PerTierOverScore;
        return rare + wonder + tierOver;
    }

    private static void TrimFrontier(List<DpState> frontier, OptimizeMode mode)
    {
        frontier.Sort((a, b) =>
        {
            double scoreA = mode == OptimizeMode.Quality
                ? a.ScoreBonus * 100.0 - a.Cost
                : a.ScoreBonus * 10.0 - a.Cost;
            double scoreB = mode == OptimizeMode.Quality
                ? b.ScoreBonus * 100.0 - b.Cost
                : b.ScoreBonus * 10.0 - b.Cost;
            return scoreB.CompareTo(scoreA);
        });

        DpState cheapest = frontier.OrderBy(s => s.Cost).ThenBy(s => s.DepletionPenalty).First();
        DpState fewestSlots = frontier.OrderBy(s => s.DistinctCount).ThenBy(s => s.Cost).First();
        DpState highestBonus = frontier.OrderByDescending(s => s.ScoreBonus).ThenBy(s => s.Cost).First();

        if (frontier.Count > MaxParetoPerKey)
        {
            frontier.RemoveRange(MaxParetoPerKey, frontier.Count - MaxParetoPerKey);
            if (!frontier.Contains(cheapest)) frontier[^1] = cheapest;
            if (MaxParetoPerKey >= 2 && !frontier.Contains(fewestSlots)) frontier[^2] = fewestSlots;
            if (MaxParetoPerKey >= 3 && !frontier.Contains(highestBonus)) frontier[^3] = highestBonus;
        }
    }

    public static int MinScoreForQualityChance(
        ForgeModelDefinition forge,
        int minQuality,
        int minChancePct,
        bool insightPromo)
    {
        if (minQuality <= 0 || minQuality > 4)
        {
            return int.MinValue;
        }

        int effectiveMinQ = insightPromo && minQuality > 1 ? minQuality - 1 : minQuality;
        int threshold = effectiveMinQ switch
        {
            1 => forge.QualityBands.Count >= 1 ? forge.QualityBands[0] : 10,
            2 => forge.QualityBands.Count >= 2 ? forge.QualityBands[1] : 30,
            3 => forge.QualityBands.Count >= 3 ? forge.QualityBands[2] : 60,
            4 => forge.QualityBands.Count >= 4 ? forge.QualityBands[3] : 90,
            _ => 0
        };

        int half = Math.Max(0, forge.RandomSpan);
        int totalRolls = half * 2 + 1;
        double targetProb = Math.Clamp(minChancePct, 1, 100) / 100.0;

        for (int s = threshold - half; s <= threshold + half; s++)
        {
            int hits = Math.Max(0, Math.Min(totalRolls, s + half - threshold + 1));
            if ((double)hits / totalRolls + 1e-9 >= targetProb)
            {
                return s;
            }
        }
        return threshold + half;
    }

    private static double ScoreObjective(
        OptimizationRequest req,
        ForgeModelDefinition forge,
        ForgeKindDefinition? kind,
        IReadOnlyList<(string ItemId, int Quantity)> inputs,
        int resolvedTier,
        int craftTier,
        int effectiveCraftCap,
        int aptitude,
        int affinity,
        int aid,
        bool insightPromo,
        Dictionary<string, int> ownedMap,
        MarketValuationContext market)
    {
        IContentCatalog content = req.Content;
        GearLinesDefinition gearLines = content.CombatModel.Gear ?? GearLinesDefinition.Empty;
        string? specId = !string.IsNullOrEmpty(req.TargetSpecialtyItemId)
            ? GearSpecialtyRules.OfMaterial(gearLines, req.TargetSpecialtyItemId)?.Id
            : null;
        double effCost = MaterialValuer.TotalEffectiveCost(inputs, ownedMap, content, specId, market, req.Mode);
        int pieces = ForgeRules.Pieces(inputs);

        IReadOnlyList<ItemDefinition> candidates = ForgeRules.Candidates(req.Recipe.ForgeClass, ForgeRules.Capped(resolvedTier, effectiveCraftCap), content.Items, gearLines, forge);
        ItemDefinition? picked = (!string.IsNullOrEmpty(req.PreferredOutputId)
            ? candidates.FirstOrDefault(c => c.Id == req.PreferredOutputId)
            : null) ?? candidates.FirstOrDefault();

        bool bears = picked != null && ItemQualityRules.Bears(picked, gearLines);
        int units = Math.Max(
            ForgeUnits(kind, inputs, content.Items),
            Math.Max(1, ForgeRules.FurnaceYield(forge, kind, resolvedTier, req.ToolTier, craftTier, pieces, content.Items, gearLines)));

        if (!bears)
        {
            double expectedSaleNonQ = EstimateExpectedSaleStones(picked, content, 999, insightPromo, units, forge);
            if (req.Mode == OptimizeMode.Profit)
            {
                return (expectedSaleNonQ - effCost) * 100.0 - pieces * 0.02;
            }
            // Non-quality-bearing items (pouches, tools, array components, talisman blanks/ink): optimize cost per unit
            return -(effCost / units) * 1000.0 - pieces * 0.01;
        }

        ForgeScore score = ForgeRules.Score(inputs, resolvedTier, craftTier, aptitude, content.Items, forge, req.Recipe.ForgeClass, affinity, aid);
        bool isGearLike = picked != null && picked.Category is not ("pill" or "talisman");
        ComputeQualityStats(forge, content.ItemQuality, score.Total, insightPromo, out _, out double wastePct, out double topPct, out double expQual, out double expPriceMult, isGearLike);

        int potency = forge.PotencyOf(req.Recipe.ForgeClass, pieces);
        int topBand = forge.QualityBands.Count >= 4 ? forge.QualityBands[3] : 90;
        int effTopBand = insightPromo && forge.QualityBands.Count >= 3 ? forge.QualityBands[2] : topBand;
        bool qualityCapped = score.Total >= effTopBand + forge.RandomSpan;
        double cappedTopBonus = qualityCapped ? 100.0 : topPct;

        double successProb = Math.Max(0.05, 1.0 - wastePct / 100.0);
        double expectedSuccessUnits = Math.Max(0.05, units * successProb);
        double expectedSale = EstimateExpectedSaleStones(picked, content, score.Total, insightPromo, units, forge);

        if (req.Mode == OptimizeMode.Profit)
        {
            // Potency adds 0 sale value; optimize true expected net profit against economic cost
            double expectedNet = expectedSale - effCost;
            return expectedNet * 100.0 - pieces * 0.02;
        }

        if (req.Mode == OptimizeMode.Economy)
        {
            // Minimize expected economic cost per successful produced unit
            double costPerUnit = effCost / expectedSuccessUnits;
            return -costPerUnit * 1000.0 + expQual * 2.0 - wastePct * 1.0 - pieces * 0.01;
        }

        if (req.Mode == OptimizeMode.Quality)
        {
            return cappedTopBonus * 1000.0 + expQual * 500.0 + potency * 20.0 + units * 50.0 - wastePct * 200.0 - (effCost / expectedSuccessUnits) * 0.15 - pieces * 0.05;
        }

        // Balanced: tier-scaled expected sale & quality utility minus economic cost
        double qualityUtility = expectedSale * 1.0 + expQual * (12.0 * resolvedTier) + potency * 0.8 + units * 8.0 - wastePct * 1.5;
        return qualityUtility - effCost - pieces * 0.02;
    }

    private static OptimizationPlan EvaluatePlan(
        OptimizationRequest req,
        ForgeModelDefinition forge,
        ForgeKindDefinition? kind,
        IReadOnlyList<(string ItemId, int Quantity)> inputs,
        int craftTier,
        int effectiveCraftCap,
        int aptitude,
        int affinity,
        int aid,
        bool insightPromo,
        Dictionary<string, int> ownedMap,
        MarketValuationContext market,
        int vanillaBaseCost,
        List<MissingRequirement> missing,
        List<string> blockedItems,
        bool targetAffixSatisfied,
        bool targetSpecialtySatisfied,
        bool targetQualitySatisfied,
        string targetWarning)
    {
        IContentCatalog content = req.Content;
        int rawTier = ForgeRules.TierOf(inputs, content.Items, forge, req.Recipe.ForgeClass);
        int cappedTier = ForgeRules.Capped(rawTier, effectiveCraftCap);
        GearLinesDefinition gearLines = content.CombatModel.Gear ?? GearLinesDefinition.Empty;
        IReadOnlyList<ItemDefinition> candidates = ForgeRules.Candidates(req.Recipe.ForgeClass, cappedTier, content.Items, gearLines, forge);
        ItemDefinition? picked = (!string.IsNullOrEmpty(req.PreferredOutputId)
            ? candidates.FirstOrDefault(c => c.Id == req.PreferredOutputId)
            : null) ?? candidates.FirstOrDefault();

        int resolvedTier = picked?.Tier ?? cappedTier;
        bool bears = picked != null && ItemQualityRules.Bears(picked, gearLines);

        ForgeScore? score = bears && resolvedTier > 0
            ? ForgeRules.Score(inputs, resolvedTier, craftTier, aptitude, content.Items, forge, req.Recipe.ForgeClass, affinity, aid)
            : null;

        var odds = new Dictionary<int, double>();
        double wastePct = 0, topPct = 0, expQual = 0;
        if (score != null)
        {
            bool isGearLike = picked != null && picked.Category is not ("pill" or "talisman");
            ComputeQualityStats(forge, content.ItemQuality, score.Total, insightPromo, out odds, out wastePct, out topPct, out expQual, out _, isGearLike);
        }

        int pieces = ForgeRules.Pieces(inputs);
        int units = Math.Max(ForgeUnits(kind, inputs, content.Items),
            ForgeRules.FurnaceYield(forge, kind, resolvedTier, req.ToolTier, craftTier, pieces, content.Items, gearLines));
        int potency = forge.PotencyOf(req.Recipe.ForgeClass, pieces);

        bool isGear = picked != null && gearLines.ClassOf(picked) != null;
        string? secondLine = isGear ? ForgeRules.SecondLine(inputs, content.Items, forge) : null;
        var weights = isGear ? ForgeRules.Weights(inputs, content.Items, forge) : new Dictionary<string, int>();
        GearSpecialtyDefinition? specialty = (picked != null && GearSpecialtyRules.Takes(picked, gearLines))
            ? GearSpecialtyRules.FromPieces(inputs, gearLines)
            : null;

        int baseCost = MaterialValuer.TotalBaseCost(inputs, content.Items);
        double effCost = MaterialValuer.TotalEffectiveCost(inputs, ownedMap, content, specialty?.Id, market, req.Mode);

        double expectedSale = picked != null
            ? EstimateExpectedSaleStones(picked, content, score?.Total ?? 999, insightPromo, units, forge)
            : 0.0;
        double expectedNet = expectedSale - effCost;
        double successUnits = Math.Max(0.01, units * (1.0 - wastePct / 100.0));
        double costPerUnit = effCost / successUnits;

        var (maxBatches, maxBatchProducts) = ComputeMaxBatches(req, inputs);

        return new OptimizationPlan(
            CanCraft: true,
            Inputs: inputs,
            ResolvedTier: resolvedTier,
            RawTier: rawTier,
            OutputItemId: picked?.Id,
            Score: score,
            QualityOdds: odds,
            WastePct: wastePct,
            TopPct: topPct,
            ExpectedQuality: expQual,
            Units: units,
            PotencyPct: potency,
            TotalBaseCost: baseCost,
            TotalEffectiveCost: effCost,
            VanillaBaseCost: vanillaBaseCost,
            GuaranteedSecondLine: secondLine,
            GuaranteedSpecialty: specialty,
            StatWeights: weights,
            HasCraftInsightPromotion: insightPromo,
            Missing: missing,
            BlockedProtectedItems: blockedItems,
            TargetAffixSatisfied: targetAffixSatisfied,
            TargetSpecialtySatisfied: targetSpecialtySatisfied,
            TargetQualitySatisfied: targetQualitySatisfied,
            TargetWarning: targetWarning,
            ExpectedSaleStones: expectedSale,
            ExpectedNetProfit: expectedNet,
            CostPerSuccessUnit: costPerUnit,
            MaxBatches: maxBatches,
            MaxBatchProducts: maxBatchProducts);
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string ItemId, int Quality), int> SellPriceCache = new();

    public static double EstimateExpectedSaleStones(
        ItemDefinition? outputItem,
        IContentCatalog content,
        int scoreTotal,
        bool insightPromo,
        int units,
        ForgeModelDefinition forge)
    {
        if (outputItem == null) return 0.0;
        GearLinesDefinition gearLines = content.CombatModel.Gear ?? GearLinesDefinition.Empty;
        if (!ItemQualityRules.Bears(outputItem, gearLines))
        {
            int nonQSell = SellPriceCache.GetOrAdd((outputItem.Id, 0),
                k => Math.Max(0, MarketRules.SellPrice(outputItem, content.EconomyModel)));
            return nonQSell * Math.Max(1, units);
        }

        ComputeQualityStats(forge, content.ItemQuality, scoreTotal, insightPromo, out var odds, out _, out _, out _, out _);
        double expectedUnitSell = 0.0;
        foreach (var kv in odds)
        {
            if (kv.Key >= 1 && kv.Key <= 4)
            {
                int q = kv.Key;
                int qSell = SellPriceCache.GetOrAdd((outputItem.Id, q),
                    k => Math.Max(0, MarketRules.SellPrice(outputItem, content.EconomyModel, stack: new ItemStack(outputItem.Id, 1, Quality: k.Quality))));
                expectedUnitSell += qSell * (kv.Value / 100.0);
            }
        }
        return expectedUnitSell * Math.Max(1, units);
    }

    public static void ComputeQualityStats(
        ForgeModelDefinition forge,
        ItemQualityDefinition qualityTable,
        int scoreTotal,
        bool insightPromo,
        out Dictionary<int, double> odds,
        out double wastePct,
        out double topPct,
        out double expQual,
        out double expPriceMult,
        bool isGearLike = false)
    {
        odds = new Dictionary<int, double>();
        int half = Math.Max(0, forge.RandomSpan);
        int totalRolls = half * 2 + 1;
        for (int d = -half; d <= half; d++)
        {
            int q = ForgeRules.QualityOf(scoreTotal + d, forge);
            if (insightPromo && q >= 1 && q < 4)
            {
                q++;
            }
            odds[q] = odds.GetValueOrDefault(q) + 100.0 / totalRolls;
        }
        wastePct = odds.GetValueOrDefault(ForgeRules.Waste);
        topPct = odds.GetValueOrDefault(4);
        expQual = 0;
        expPriceMult = 0;
        IReadOnlyList<double> factors = isGearLike ? qualityTable.GearPriceFactors : qualityTable.PillPriceFactors;
        foreach (var kv in odds)
        {
            double p = kv.Value / 100.0;
            if (kv.Key >= 1)
            {
                expQual += kv.Key * p;
                int idx = Math.Clamp(kv.Key - 1, 0, factors.Count - 1);
                double mult = idx < factors.Count ? factors[idx] : 1.0;
                expPriceMult += mult * p;
            }
        }
    }

    private static int ResolveTargetTier(
        OptimizationRequest req,
        ForgeModelDefinition forge,
        ForgeKindDefinition? kind,
        int effectiveCraftCap,
        IReadOnlyList<CandItem> cands)
    {
        if (req.TargetTier > 0)
        {
            return Math.Min(req.TargetTier, effectiveCraftCap);
        }
        if (!string.IsNullOrEmpty(req.PreferredOutputId))
        {
            ItemDefinition? pref = req.Content.Items.Find(req.PreferredOutputId);
            if (pref != null && pref.Tier > 0)
            {
                return Math.Min(pref.Tier, effectiveCraftCap);
            }
        }
        if (kind?.FixedTier == true)
        {
            return 1;
        }
        int lowest = cands.Where(c => c.Available > 0).Select(c => c.Tier).DefaultIfEmpty(1).Min();
        return Math.Clamp(lowest, 1, effectiveCraftCap);
    }

    private static List<CandItem> BuildCandidates(
        IContentCatalog content,
        Dictionary<string, int> ownedMap,
        Dictionary<string, int> placedMap,
        Func<ItemDefinition, bool> filter,
        IReadOnlyList<string> mains,
        bool allowWonder,
        OptimizeMode mode,
        ModConfig config,
        string? targetSpecialtyId,
        HashSet<string> blockedItems,
        ForgeModelDefinition? forge = null,
        bool ignoreProtection = false,
        MarketValuationContext? market = null)
    {
        var list = new List<CandItem>();
        foreach (var kv in ownedMap)
        {
            ItemDefinition? def = content.Items.Find(kv.Key);
            if (def == null || !filter(def)) continue;
            int placed = placedMap.GetValueOrDefault(kv.Key);
            bool blocked = false;
            int avail = ignoreProtection
                ? kv.Value
                : MaterialValuer.AvailableCount(def, kv.Value, placed, allowWonder, mode, config, out blocked);
            if (blocked) blockedItems.Add(def.Id);
            if (avail <= 0) continue;
            bool isMain = ItemTaxonomy.IsWonderMaterial(def) || mains.Contains(def.CraftClass, StringComparer.Ordinal);
            string? biasStat = (forge ?? content.CraftModel.ForgeRules).BiasOf(def.CraftClass);
            string? specId = GearSpecialtyRules.OfMaterial(content.CombatModel.Gear ?? GearLinesDefinition.Empty, def.Id)?.Id;
            list.Add(new CandItem(
                def, Math.Max(1, def.Tier), kv.Value, placed, avail,
                MaterialValuer.EffectiveCost(def, kv.Value, content, targetSpecialtyId, market, mode),
                Math.Max(0, def.BaseValueStones),
                isMain, ItemTaxonomy.IsWonderMaterial(def), def.Rarity == "rare",
                biasStat, specId, blocked));
        }
        return list;
    }

    private static List<CandItem> PruneCandidates(
        List<CandItem> cands,
        Dictionary<string, int> mandatory,
        string? targetStatBias,
        string? targetSpecialtyItemId,
        int maxPiecesNeeded)
    {
        var kept = new Dictionary<string, CandItem>(StringComparer.Ordinal);
        foreach (CandItem c in cands)
        {
            if (c.Placed > 0 || mandatory.ContainsKey(c.Def.Id) || c.Def.Id == targetSpecialtyItemId)
            {
                kept[c.Def.Id] = c;
            }
        }
        int need = Math.Max(1, maxPiecesNeeded);
        foreach (var grp in cands.GroupBy(c => (c.Tier, c.IsMain, c.BiasStat == targetStatBias, c.IsWonder, c.IsRare)))
        {
            int cumAvail = 0;
            int count = 0;
            bool firstCoversNeed = grp.OrderBy(x => x.EffectiveCost).ThenByDescending(x => x.Available).First().Available >= need;
            foreach (CandItem c in grp.OrderBy(x => x.EffectiveCost).ThenByDescending(x => x.Available))
            {
                kept.TryAdd(c.Def.Id, c);
                cumAvail += c.Available;
                count++;
                if (cumAvail >= need && (count >= 2 || firstCoversNeed))
                {
                    break;
                }
            }
            // Also keep the cheapest single-stack item with Available >= need (or largest stack) to avoid slot-cap infeasibility
            CandItem? singleStack = grp
                .Where(x => x.Available >= need)
                .OrderBy(x => x.EffectiveCost)
                .Cast<CandItem?>()
                .FirstOrDefault()
                ?? grp.OrderByDescending(x => x.Available).ThenBy(x => x.EffectiveCost).Cast<CandItem?>().FirstOrDefault();
            if (singleStack is CandItem ss)
            {
                kept.TryAdd(ss.Def.Id, ss);
            }
        }
        return kept.Values.ToList();
    }

    private static int DistinctCount(Dictionary<string, int> a, Dictionary<string, int> b)
    {
        var set = new HashSet<string>(a.Keys, StringComparer.Ordinal);
        foreach (string k in b.Keys) set.Add(k);
        return set.Count;
    }

    private static List<(string ItemId, int Quantity)> MergeLists(
        Dictionary<string, int> fixedPrefix,
        IReadOnlyList<(string ItemId, int Quantity)> tail)
    {
        var map = new Dictionary<string, int>(fixedPrefix, StringComparer.Ordinal);
        foreach (var (id, qty) in tail)
        {
            map[id] = map.GetValueOrDefault(id) + qty;
        }
        return map.Select(kv => (kv.Key, kv.Value)).ToList();
    }

    public static IReadOnlyList<(string ItemId, int Quantity)> FilterRefineMaterials(
        WorldCharacter owner,
        IContentCatalog content,
        int materialTier,
        int neededPieces,
        IReadOnlyList<(string ItemId, int Quantity)> fallback)
    {
        var owned = owner.Items
            .Where(s => s.Quantity > 0 && ItemOperations.CountsById(s) && content.Items.Find(s.ItemId) is ItemDefinition d
                && ForgeRules.IsMaterial(d, content.CraftModel.ForgeRules) && !ItemTaxonomy.IsWonderMaterial(d)
                && d.Tier == materialTier && d.CraftClass.Length > 0 && !ModConfig.Current.IsProtected(d.Id))
            .GroupBy(s => s.ItemId, StringComparer.Ordinal)
            .Select(g => (Item: content.Items.Find(g.Key)!, Qty: g.Sum(x => x.Quantity)))
            .OrderBy(x => MaterialValuer.EffectiveCost(x.Item, x.Qty, content))
            .ToList();

        var picks = new List<(string, int)>();
        int rem = neededPieces;
        foreach (var (item, qty) in owned)
        {
            if (rem <= 0) break;
            int reserve = ModConfig.Current.GetReserveFor(item.Id);
            int avail = Math.Max(0, qty - reserve);
            if (avail <= 0) continue;
            int take = Math.Min(rem, avail);
            picks.Add((item.Id, take));
            rem -= take;
        }
        return rem == 0 ? picks : Array.Empty<(string, int)>();
    }
}
