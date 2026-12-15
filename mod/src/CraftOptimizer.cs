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
    bool IgnoreProtection = false);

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

    private const int MaxParetoPerKey = 6;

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
        int aptitude = req.Aptitude > 0 ? req.Aptitude : req.Owner.Profile.CraftAptitudes.GetValueOrDefault(req.Recipe.CraftDiscipline);
        int affinity = req.AffinityScore > 0 ? req.AffinityScore : CraftAffinityRules.QualityPoints(req.Owner, content.CraftModel, req.Recipe.CraftDiscipline);
        int aid = req.AidScore > 0 ? req.AidScore : CraftAffinityRules.AidQualityPoints(req.Owner, content.Items, content.Effects, content.Engravings, content.CultivationMethods, content.CombatMethods, req.Recipe.CraftDiscipline);

        bool insightPromo = !req.Commissioned
            && RealmCoreRules.HasInsight(req.Owner, "craft")
            && SoulInsightService.Mastered(req.Owner, req.Recipe.CraftDiscipline, content);

        var ownedMap = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (ItemStack s in req.Owner.Items)
        {
            if (s.Quantity > 0)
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
        var warnings = new List<string>();
        bool targetAffixSatisfied = true;
        bool targetSpecialtySatisfied = true;
        bool targetQualitySatisfied = true;

        var compat = CheckTargetCompatibility(content, req.Recipe, req.TargetStatBias, req.TargetSpecialtyItemId);
        if (compat.Kind == TargetCompatKind.Incompatible)
        {
            warnings.Add(compat.Message);
        }

        IReadOnlyList<(string ItemId, int Quantity)>? bestInputs = (kind != null && kind.SlotList.Count > 0)
            ? OptimizeSlotted(req, forge, kind, craftTier, aptitude, affinity, aid, insightPromo,
                ownedMap, placedMap, effectivePlaced, missing, blockedItems, warnings,
                ref targetQualitySatisfied)
            : OptimizeUnslotted(req, forge, kind, craftTier, aptitude, affinity, aid, insightPromo,
                ownedMap, placedMap, missing, blockedItems, warnings,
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
                TotalEffectiveCost: MaterialValuer.TotalEffectiveCost(effectivePlaced, ownedMap, content),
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

        return EvaluatePlan(req, forge, kind, bestInputs, craftTier, aptitude, affinity, aid, insightPromo,
            ownedMap, vanillaBaseCost, missing, blockedItems.ToList(),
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
            if (s.Quantity > 0) ownedMap[s.ItemId] = ownedMap.GetValueOrDefault(s.ItemId) + s.Quantity;
        }

        int craftTier = req.CraftTier > 0 ? req.CraftTier : req.Owner.TierOf(req.Recipe.CraftDiscipline);
        int rawTier = ForgeRules.TierOf(perBatch, content.Items, forge, req.Recipe.ForgeClass);
        int resolvedTier = ForgeRules.Capped(rawTier, craftTier);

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
            // If player manually placed some of this item in the tray, allow at least 1 batch if avail >= needQty or placed covers it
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

    private static int ForgeUnits(ForgeKindDefinition? kind, IReadOnlyList<(string ItemId, int Quantity)> placed, ItemCatalogDefinition items)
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
        int aptitude,
        int affinity,
        int aid,
        bool insightPromo,
        Dictionary<string, int> ownedMap,
        Dictionary<string, int> placedMap,
        IReadOnlyList<(string ItemId, int Quantity)> effectivePlaced,
        List<MissingRequirement> missing,
        HashSet<string> blockedItems,
        List<string> warnings,
        ref bool targetQualitySatisfied)
    {
        IContentCatalog content = req.Content;
        ItemCatalogDefinition items = content.Items;
        string classId = req.Recipe.ForgeClass;

        var fixedInputs = new Dictionary<string, int>(StringComparer.Ordinal);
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
                fixedInputs[id] = fixedInputs.GetValueOrDefault(id) + qty;
            }
        }

        // Fill non-filling slots across eligible candidates up to slot.Min (and AllClasses if set)
        foreach (ForgeSlotDefinition slot in nonFillingSlots)
        {
            int need = Math.Max(1, slot.Min);
            if (slot.AllClasses)
            {
                foreach (string cc in slot.ClassList)
                {
                    bool hasClass = fixedInputs.Keys.Any(id => items.Find(id)?.CraftClass == cc);
                    if (hasClass) continue;
                    var candsCc = BuildCandidates(content, ownedMap, placedMap,
                        d => slot.Accepts(d) && d.CraftClass == cc,
                        Array.Empty<string>(), slot.Wonder, req.Mode, ModConfig.Current, null, blockedItems, ignoreProtection: req.IgnoreProtection);
                    CandItem? bestCc = candsCc.OrderBy(c => c.EffectiveCost).ThenBy(c => c.Tier).Cast<CandItem?>().FirstOrDefault();
                    if (bestCc is not CandItem picked || (fixedInputs.GetValueOrDefault(picked.Def.Id) == 0 && DistinctCount(fixedInputs, placedForFilling) >= req.MaxDistinctSlots))
                    {
                        missing.Add(new MissingRequirement(cc, 0, 1,
                            items.All.Where(d => slot.Accepts(d) && d.CraftClass == cc).Select(d => d.Id).Take(6).ToList(),
                            candsCc.Any(c => c.BlockedByProtection),
                            UiTextHelper.L("槽位需要此类别材料", "Slot requires item of this class")));
                        return null;
                    }
                    fixedInputs[picked.Def.Id] = fixedInputs.GetValueOrDefault(picked.Def.Id) + 1;
                }
            }

            int cur = fixedInputs
                .Where(kv => items.Find(kv.Key) is ItemDefinition d && slot.Accepts(d))
                .Sum(kv => kv.Value);
            if (cur >= need) continue;

            var cands = BuildCandidates(content, ownedMap, placedMap,
                d => slot.Accepts(d),
                Array.Empty<string>(),
                allowWonder: slot.Wonder,
                req.Mode, ModConfig.Current, targetSpecialtyId: null, blockedItems, ignoreProtection: req.IgnoreProtection);

            int rem = need - cur;
            foreach (CandItem c in cands.OrderByDescending(c => fixedInputs.ContainsKey(c.Def.Id))
                         .ThenBy(c => c.EffectiveCost)
                         .ThenBy(c => c.Tier))
            {
                if (rem <= 0) break;
                int already = fixedInputs.GetValueOrDefault(c.Def.Id);
                int canAdd = Math.Max(0, c.Available - already);
                if (canAdd <= 0) continue;
                if (already == 0 && DistinctCount(fixedInputs, placedForFilling) >= req.MaxDistinctSlots) continue;
                int take = Math.Min(rem, canAdd);
                fixedInputs[c.Def.Id] = already + take;
                rem -= take;
            }
            if (rem > 0)
            {
                missing.Add(new MissingRequirement(slot.Role, 0, rem,
                    items.All.Where(slot.Accepts).Select(d => d.Id).Take(8).ToList(),
                    cands.Any(c => c.BlockedByProtection),
                    cands.Any(c => c.BlockedByProtection)
                        ? UiTextHelper.L("部分材料受保护或预留限制", "Blocked by protection/reserve")
                        : UiTextHelper.L("材料数量不足", "Insufficient stock")));
                return null;
            }
        }

        if (fillingSlots.Count == 0)
        {
            return fixedInputs.Select(kv => (kv.Key, kv.Value)).ToList();
        }

        ForgeSlotDefinition fillSlot = fillingSlots[0];
        var fillCands = BuildCandidates(content, ownedMap, placedMap,
            d => fillSlot.Accepts(d),
            Array.Empty<string>(),
            allowWonder: fillSlot.Wonder,
            req.Mode, ModConfig.Current, targetSpecialtyId: null, blockedItems, ignoreProtection: req.IgnoreProtection);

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

        int targetTier = ResolveTargetTier(req, forge, kind, craftTier, effectiveCands);
        int fixedPieces = fixedInputs.Values.Sum();
        var (bandMin, bandMax) = ForgeRules.BandAt(forge, classId, targetTier, items);
        int capMax = forge.CapOf(classId);
        int minFill = Math.Max(fillSlot.Min, Math.Max(1, bandMin - fixedPieces));
        int maxFill = req.Frugal
            ? minFill
            : Math.Max(minFill, (req.Mode is OptimizeMode.Quality or OptimizeMode.Profit && forge.ExtraPieces > 0 ? capMax : bandMax) - fixedPieces);

        var mandatoryClassItems = new Dictionary<string, int>(StringComparer.Ordinal);
        if (fillSlot.AllClasses)
        {
            foreach (string cc in fillSlot.ClassList)
            {
                bool alreadySatisfied = placedForFilling.Keys.Any(id => items.Find(id)?.CraftClass == cc);
                if (alreadySatisfied) continue;
                CandItem? pick = effectiveCands
                    .Where(c => c.Def.CraftClass == cc && c.Available > 0)
                    .OrderBy(c => Math.Abs(c.Tier - targetTier))
                    .ThenBy(c => c.EffectiveCost)
                    .Cast<CandItem?>()
                    .FirstOrDefault();
                if (pick is not CandItem picked)
                {
                    missing.Add(new MissingRequirement(cc, targetTier, 1,
                        items.All.Where(d => d.CraftClass == cc).Select(d => d.Id).Take(6).ToList(),
                        blockedItems.Count > 0,
                        UiTextHelper.L("缺少必需材料类别", "Missing required material class")));
                    return null;
                }
                mandatoryClassItems[picked.Def.Id] = mandatoryClassItems.GetValueOrDefault(picked.Def.Id) + 1;
            }
        }

        int distinctBudget = Math.Max(0, req.MaxDistinctSlots - fixedInputs.Count);
        var pruned = PruneCandidates(effectiveCands, mandatoryClassItems, targetStatBias: null, targetSpecialtyItemId: null, maxFill);

        int minScoreReq = MinScoreForQualityChance(forge, req.MinQualityTarget, req.MinQualityChancePct, insightPromo);
        var result = SolveBoundedTierDp(
            pruned, placedForFilling, mandatoryClassItems,
            minFill, maxFill, targetTier, minMain: 0, distinctBudget,
            req, forge, kind, fixedInputs, craftTier, aptitude, affinity, aid, insightPromo, ownedMap,
            minScoreReq, enforceBiasMajority: false, out bool qualOk);

        if (result != null && !qualOk)
        {
            targetQualitySatisfied = false;
            string qName = UiTextHelper.QualityName(content, req.MinQualityTarget);
            warnings.Add(UiTextHelper.L(
                $"当前材料无法达到「{qName} ≥{req.MinQualityChancePct}%」，已回退至最高可达方案。",
                $"Cannot reach '{qName} >= {req.MinQualityChancePct}%' with available stock; showing best reachable."));
            if (req.StrictTargets)
            {
                return null;
            }
        }

        if (result == null)
        {
            int curAvail = effectiveCands.Sum(c => c.Available);
            string reason = fillCands.Any(c => c.BlockedByProtection)
                ? UiTextHelper.L("部分材料受保护或预留限制", "Blocked by material protection/reserve")
                : curAvail < minFill
                    ? UiTextHelper.L($"总数量不足（需要 {minFill}，可用 {curAvail}）", $"Insufficient quantity (need {minFill}, avail {curAvail})")
                    : UiTextHelper.L("无法满足品阶或槽位限制", "Cannot satisfy grade or distinct-slot constraints");
            missing.Add(new MissingRequirement(fillSlot.Role, targetTier, Math.Max(1, minFill - curAvail),
                items.All.Where(d => fillSlot.Accepts(d) && d.Tier >= targetTier).Select(d => d.Id).Take(8).ToList(),
                fillCands.Any(c => c.BlockedByProtection),
                reason));
            return null;
        }

        var combined = new Dictionary<string, int>(fixedInputs, StringComparer.Ordinal);
        foreach (var (id, qty) in result)
        {
            combined[id] = combined.GetValueOrDefault(id) + qty;
        }
        return combined.Where(kv => kv.Value > 0).Select(kv => (kv.Key, kv.Value)).ToList();
    }

    private static IReadOnlyList<(string ItemId, int Quantity)>? OptimizeUnslotted(
        OptimizationRequest req,
        ForgeModelDefinition forge,
        ForgeKindDefinition? kind,
        int craftTier,
        int aptitude,
        int affinity,
        int aid,
        bool insightPromo,
        Dictionary<string, int> ownedMap,
        Dictionary<string, int> placedMap,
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

        var allCands = BuildCandidates(content, ownedMap, placedMap,
            d => ForgeRules.IsMaterial(d, forge),
            mains,
            allowWonder: true,
            req.Mode, ModConfig.Current, req.TargetSpecialtyItemId, blockedItems, forge, req.IgnoreProtection);

        int targetTier = ResolveTargetTier(req, forge, kind, craftTier, allCands);
        int wonderMin = forge.WonderMinOf(classId, targetTier);
        bool allowWonder = wonderMin > 0
            || (req.AllowOptionalWondersOverride ?? (req.Mode == OptimizeMode.Quality && ModConfig.Current.AllowOptionalWondersInQuality));

        blockedItems.Clear();
        var cands = BuildCandidates(content, ownedMap, placedMap,
            d => ForgeRules.IsMaterial(d, forge),
            mains,
            allowWonder,
            req.Mode, ModConfig.Current, req.TargetSpecialtyItemId, blockedItems, forge, req.IgnoreProtection);

        var (minPieces, maxPieces) = forge.BandOf(classId);
        if (req.Frugal)
        {
            maxPieces = minPieces;
        }
        int mainMin = forge.MainMinOf(classId);

        var mandatory = new Dictionary<string, int>(StringComparer.Ordinal);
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
                    .OrderBy(c => c.Tier)
                    .ThenBy(c => c.EffectiveCost);
                foreach (CandItem w in wCands)
                {
                    if (needW <= 0) break;
                    int canAdd = w.Available - w.Placed;
                    int take = Math.Min(needW, canAdd);
                    mandatory[w.Def.Id] = mandatory.GetValueOrDefault(w.Def.Id) + take;
                    needW -= take;
                }
                if (needW > 0)
                {
                    missing.Add(new MissingRequirement(ForgeNeed.WonderRole, targetTier, needW,
                        items.All.Where(d => ItemTaxonomy.IsWonderMaterial(d) && d.CraftClass.Length > 0 && d.Tier >= targetTier).Select(d => d.Id).Take(6).ToList(),
                        cands.Any(c => c.IsWonder && c.BlockedByProtection),
                        UiTextHelper.L($"需要至少 {wonderMin} 件 {targetTier} 品天材地宝", $"Requires {wonderMin}x Tier {targetTier}+ wonder material")));
                    return null;
                }
            }
        }

        var pruned = PruneCandidates(cands, mandatory, req.TargetStatBias, req.TargetSpecialtyItemId, maxPieces);
        int minScoreReq = MinScoreForQualityChance(forge, req.MinQualityTarget, req.MinQualityChancePct, insightPromo);

        var result = SolveUnslottedWithTargets(
            pruned, placedMap, mandatory, minPieces, maxPieces, targetTier, mainMin, req.MaxDistinctSlots,
            req, forge, kind, craftTier, aptitude, affinity, aid, insightPromo, ownedMap,
            minScoreReq, warnings, ref targetAffixSatisfied, ref targetSpecialtySatisfied, ref targetQualitySatisfied);

        if (result == null)
        {
            int availTotal = cands.Sum(c => c.Available);
            int availMain = cands.Where(c => c.IsMain).Sum(c => c.Available);
            int availTierPlus = cands.Where(c => c.Tier >= targetTier).Sum(c => c.Available);

            if (availMain < mainMin)
            {
                missing.Add(new MissingRequirement(ForgeNeed.MainRole, targetTier, mainMin - availMain,
                    items.All.Where(d => mains.Contains(d.CraftClass, StringComparer.Ordinal) && d.Tier >= targetTier).Select(d => d.Id).Take(8).ToList(),
                    cands.Any(c => c.IsMain && c.BlockedByProtection),
                    UiTextHelper.L($"主料不足（需要 {mainMin}，可用 {availMain}）", $"Insufficient main materials (need {mainMin}, avail {availMain})")));
            }
            if (availTotal < minPieces)
            {
                missing.Add(new MissingRequirement(ForgeNeed.TotalRole, targetTier, minPieces - availTotal,
                    items.All.Where(d => ForgeRules.IsMaterial(d, forge) && d.Tier >= targetTier).Select(d => d.Id).Take(8).ToList(),
                    cands.Any(c => c.BlockedByProtection),
                    cands.Any(c => c.BlockedByProtection)
                        ? UiTextHelper.L("部分材料受保护或预留限制", "Blocked by protection/reserve")
                        : UiTextHelper.L($"总料不足（需要 {minPieces}，可用 {availTotal}）", $"Insufficient total materials (need {minPieces}, avail {availTotal})")));
            }
            else if (availTierPlus == 0 && missing.Count == 0)
            {
                missing.Add(new MissingRequirement(ForgeNeed.TotalRole, targetTier, minPieces,
                    items.All.Where(d => ForgeRules.IsMaterial(d, forge) && d.Tier >= targetTier).Select(d => d.Id).Take(8).ToList(),
                    cands.Any(c => c.BlockedByProtection),
                    UiTextHelper.L($"缺少 {targetTier} 品及以上材料（低品料均品阶不足）", $"No Tier {targetTier}+ materials available to reach grade")));
            }
            else if (missing.Count == 0 && cands.Count > req.MaxDistinctSlots)
            {
                missing.Add(new MissingRequirement(ForgeNeed.TotalRole, targetTier, minPieces,
                    items.All.Where(d => ForgeRules.IsMaterial(d, forge) && d.Tier >= targetTier).Select(d => d.Id).Take(8).ToList(),
                    cands.Any(c => c.BlockedByProtection),
                    UiTextHelper.L($"受限于 {req.MaxDistinctSlots} 个材料格位，单一品种堆叠不足", $"Fragmented across >{req.MaxDistinctSlots} distinct slots")));
            }
            return null;
        }

        return result;
    }

    private static IReadOnlyList<(string ItemId, int Quantity)>? SolveUnslottedWithTargets(
        List<CandItem> cands,
        Dictionary<string, int> placedMap,
        Dictionary<string, int> mandatory,
        int minPieces,
        int maxPieces,
        int targetTier,
        int mainMin,
        int maxDistinctSlots,
        OptimizationRequest req,
        ForgeModelDefinition forge,
        ForgeKindDefinition? kind,
        int craftTier,
        int aptitude,
        int affinity,
        int aid,
        bool insightPromo,
        Dictionary<string, int> ownedMap,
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
            var plan = SolveBoundedTierDp(cands, placedMap, mandatory, minPieces, maxPieces, targetTier, mainMin,
                maxDistinctSlots, req, forge, kind, null, craftTier, aptitude, affinity, aid, insightPromo, ownedMap,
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

        // Try satisfying both specialty and bias (or whichever is requested) across total piece counts N in [minPieces..maxPieces]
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

            var candidatePlan = SolveBoundedTierDp(cands, placedMap, forced, totalN, totalN, targetTier, mainMin,
                maxDistinctSlots, req, forge, kind, null, craftTier, aptitude, affinity, aid, insightPromo, ownedMap,
                minScoreReq, enforceBiasMajority: hasBiasTarget, out bool qualOk);
            if (candidatePlan == null) continue;

            double obj = ScoreObjective(req, forge, kind, candidatePlan, targetTier, craftTier, aptitude, affinity, aid, insightPromo, ownedMap);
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

        // Neither full combination succeeded: record explicit warning and check if strict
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

        // Fallback gracefully: if both were requested and specialty alone is possible, prefer specialty-only or bias-only before unconstrained
        if (hasSpecialtyTarget && hasBiasTarget)
        {
            var specOnly = SolveUnslottedWithTargets(
                cands, placedMap, mandatory, minPieces, maxPieces, targetTier, mainMin, maxDistinctSlots,
                req with { TargetStatBias = null }, forge, kind, craftTier, aptitude, affinity, aid, insightPromo, ownedMap,
                minScoreReq, new List<string>(), ref targetAffixSatisfied, ref targetSpecialtySatisfied, ref targetQualitySatisfied);
            if (specOnly != null)
            {
                targetSpecialtySatisfied = true;
                return specOnly;
            }
        }

        var fallbackPlan = SolveBoundedTierDp(cands, placedMap, mandatory, minPieces, maxPieces, targetTier, mainMin,
            maxDistinctSlots, req, forge, kind, null, craftTier, aptitude, affinity, aid, insightPromo, ownedMap,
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
        int minMain,
        int maxDistinctSlots,
        OptimizationRequest req,
        ForgeModelDefinition forge,
        ForgeKindDefinition? kind,
        Dictionary<string, int>? fixedPrefix,
        int craftTier,
        int aptitude,
        int affinity,
        int aid,
        bool insightPromo,
        Dictionary<string, int> ownedMap,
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

        if (basePieces > maxPieces || baseCounts.Count > maxDistinctSlots)
        {
            return null;
        }

        int biasCap = enforceBiasMajority ? (maxPieces / 2 + 1) : 0;
        bool usePareto = req.Mode != OptimizeMode.Economy || minScoreReq > int.MinValue;

        var dp = new Dictionary<(int Pieces, int TierSum, int Main, int Bias), List<DpState>>();
        var initKey = (basePieces, baseTierSum, Math.Min(minMain, baseMain), Math.Min(biasCap, baseBias));
        dp[initKey] = new List<DpState>
        {
            new DpState(baseCost, baseScoreBonus, baseMain, baseCounts.Count, baseBias, baseCounts)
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
                        int nm = Math.Min(minMain, rawMain);
                        int rawBias = st.BiasCount + (isTargetBias ? add : 0);
                        int nb = Math.Min(biasCap, rawBias);
                        double nc = st.Cost + c.EffectiveCost * add;
                        int nBonus = st.ScoreBonus + candBonus * add;
                        int nDistinct = st.DistinctCount + (isNewSlot ? 1 : 0);
                        var nk = (np, nt, nm, nb);

                        if (!nextDp.TryGetValue(nk, out List<DpState>? frontier))
                        {
                            frontier = new List<DpState>(2);
                            nextDp[nk] = frontier;
                        }

                        if (!usePareto)
                        {
                            // Economy without quality target: keep cheapest, plus lowest DistinctCount if near slot cap
                            if (frontier.Count == 0)
                            {
                                var newCounts = new Dictionary<string, int>(st.Counts, StringComparer.Ordinal) { [c.Def.Id] = floor + add };
                                frontier.Add(new DpState(nc, nBonus, rawMain, nDistinct, rawBias, newCounts));
                            }
                            else
                            {
                                bool dominated = frontier.Any(e => e.Cost <= nc + 1e-6 && e.DistinctCount <= nDistinct);
                                if (!dominated)
                                {
                                    frontier.RemoveAll(e => nc <= e.Cost + 1e-6 && nDistinct <= e.DistinctCount);
                                    var newCounts = new Dictionary<string, int>(st.Counts, StringComparer.Ordinal) { [c.Def.Id] = floor + add };
                                    frontier.Add(new DpState(nc, nBonus, rawMain, nDistinct, rawBias, newCounts));
                                    if (frontier.Count > 3)
                                    {
                                        frontier.Sort((a, b) => a.Cost.CompareTo(b.Cost));
                                        frontier.RemoveRange(3, frontier.Count - 3);
                                    }
                                }
                            }
                        }
                        else
                        {
                            bool dominated = frontier.Any(e =>
                                e.Cost <= nc + 1e-6 &&
                                e.ScoreBonus >= nBonus &&
                                e.DistinctCount <= nDistinct);
                            if (dominated) continue;

                            frontier.RemoveAll(e =>
                                nc <= e.Cost + 1e-6 &&
                                nBonus >= e.ScoreBonus &&
                                nDistinct <= e.DistinctCount);

                            var newCounts = new Dictionary<string, int>(st.Counts, StringComparer.Ordinal) { [c.Def.Id] = floor + add };
                            frontier.Add(new DpState(nc, nBonus, rawMain, nDistinct, rawBias, newCounts));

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

        // Strict output-tier guard: when req.TargetTier > 0 and TargetTier < craftTier, output tier would jump if avgTier > targetTier
        bool strictNoUpgrade = req.TargetTier > 0 && targetTier < craftTier;

        IReadOnlyList<(string ItemId, int Quantity)>? bestQualifying = null;
        double bestQualObj = double.NegativeInfinity;
        IReadOnlyList<(string ItemId, int Quantity)>? bestFallback = null;
        double bestFallbackObj = double.NegativeInfinity;

        EvaluateTerminal(requireExactTier: req.Mode == OptimizeMode.Economy || strictNoUpgrade);

        // Only relax avgTier > targetTier in Economy when TargetTier wasn't strictly capping below craftTier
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
            foreach (var kv in dp)
            {
                int p = kv.Key.Pieces;
                if (p < minPieces || p > maxPieces) continue;
                int avgTier = kv.Key.TierSum / Math.Max(1, p);
                if (avgTier < targetTier) continue;
                if (requireExactTier && avgTier > targetTier) continue;

                foreach (DpState st in kv.Value)
                {
                    if (st.MainCount < minMain) continue;
                    if (enforceBiasMajority && st.BiasCount * 2 <= p) continue;

                    var candidateList = st.Counts.Select(x => (x.Key, x.Value)).ToList();
                    var evalList = fixedPrefix == null ? candidateList : MergeLists(fixedPrefix, candidateList);

                    ForgeScore score = ForgeRules.Score(evalList, targetTier, craftTier, aptitude, req.Content.Items, forge, req.Recipe.ForgeClass, affinity, aid);
                    double obj = ScoreObjective(req, forge, kind, evalList, targetTier, craftTier, aptitude, affinity, aid, insightPromo, ownedMap);

                    if (score.Total >= minScoreReq)
                    {
                        // When a quality target is active in Economy/Balanced, minimize cost among qualifying states
                        double qObj = (minScoreReq > int.MinValue && req.Mode is OptimizeMode.Economy or OptimizeMode.Balanced)
                            ? -st.Cost * 1000.0 + obj * 0.001
                            : obj;
                        if (qObj > bestQualObj)
                        {
                            bestQualObj = qObj;
                            bestQualifying = candidateList;
                        }
                    }
                    else if (obj > bestFallbackObj)
                    {
                        bestFallbackObj = obj;
                        bestFallback = candidateList;
                    }
                }
            }
        }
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
        // Keep a diverse set: cheapest, highest ScoreBonus, and best trade-off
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
        // Always ensure cheapest is retained
        DpState cheapest = frontier.OrderBy(s => s.Cost).First();
        if (frontier.Count > MaxParetoPerKey)
        {
            frontier.RemoveRange(MaxParetoPerKey, frontier.Count - MaxParetoPerKey);
            if (!frontier.Contains(cheapest))
            {
                frontier[^1] = cheapest;
            }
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

        // Find smallest score S in [threshold - half .. threshold + half] where P(S + d >= threshold) >= targetProb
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
        int targetTier,
        int craftTier,
        int aptitude,
        int affinity,
        int aid,
        bool insightPromo,
        Dictionary<string, int> ownedMap)
    {
        IContentCatalog content = req.Content;
        GearLinesDefinition gearLines = content.CombatModel.Gear ?? GearLinesDefinition.Empty;
        string? specId = !string.IsNullOrEmpty(req.TargetSpecialtyItemId)
            ? GearSpecialtyRules.OfMaterial(gearLines, req.TargetSpecialtyItemId)?.Id
            : null;
        double effCost = MaterialValuer.TotalEffectiveCost(inputs, ownedMap, content, specId);
        int baseCost = MaterialValuer.TotalBaseCost(inputs, content.Items);
        int pieces = ForgeRules.Pieces(inputs);

        ForgeScore score = ForgeRules.Score(inputs, targetTier, craftTier, aptitude, content.Items, forge, req.Recipe.ForgeClass, affinity, aid);
        ComputeQualityStats(forge, content.ItemQuality, score.Total, insightPromo, out _, out double wastePct, out double topPct, out double expQual, out double expPriceMult);

        int potency = forge.PotencyOf(req.Recipe.ForgeClass, pieces);
        int units = Math.Max(1, ForgeRules.FurnaceYield(forge, kind, targetTier, req.ToolTier, craftTier, pieces, content.Items, gearLines));

        // Waste saturation avoidance: once Top is 100% guaranteed and neither potency nor yield scales further, cap quality reward
        int topBand = forge.QualityBands.Count >= 4 ? forge.QualityBands[3] : 90;
        int effTopBand = insightPromo && forge.QualityBands.Count >= 3 ? forge.QualityBands[2] : topBand;
        bool qualityCapped = score.Total >= effTopBand + forge.RandomSpan;
        double cappedTopBonus = qualityCapped ? 100.0 : topPct;

        if (req.Mode == OptimizeMode.Profit)
        {
            IReadOnlyList<ItemDefinition> candidates = ForgeRules.Candidates(req.Recipe.ForgeClass, ForgeRules.Capped(targetTier, craftTier), content.Items, gearLines, forge);
            ItemDefinition? picked = (!string.IsNullOrEmpty(req.PreferredOutputId)
                ? candidates.FirstOrDefault(c => c.Id == req.PreferredOutputId)
                : null) ?? candidates.FirstOrDefault();
            double expectedSale = EstimateExpectedSaleStones(picked, content, score.Total, insightPromo, units, forge);
            double expectedNet = expectedSale - baseCost;
            return expectedNet * 100.0 - effCost * 0.5 - pieces * 0.02;
        }

        return req.Mode switch
        {
            OptimizeMode.Economy => -effCost * 1000.0 + expQual * 10.0 - wastePct * 5.0 - pieces * 0.01,
            OptimizeMode.Quality => cappedTopBonus * 1000.0 + expQual * 500.0 + potency * 20.0 + units * 50.0 - wastePct * 200.0 - effCost * 0.15 - pieces * 0.05,
            _ => (expPriceMult * 100.0 + expQual * 25.0 + potency * 1.5 + units * 10.0 - wastePct * 2.5) - effCost * 0.65 - pieces * 0.02
        };
    }

    private static OptimizationPlan EvaluatePlan(
        OptimizationRequest req,
        ForgeModelDefinition forge,
        ForgeKindDefinition? kind,
        IReadOnlyList<(string ItemId, int Quantity)> inputs,
        int craftTier,
        int aptitude,
        int affinity,
        int aid,
        bool insightPromo,
        Dictionary<string, int> ownedMap,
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
        int cappedTier = ForgeRules.Capped(rawTier, craftTier);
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
            ComputeQualityStats(forge, content.ItemQuality, score.Total, insightPromo, out odds, out wastePct, out topPct, out expQual, out _);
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
        double effCost = MaterialValuer.TotalEffectiveCost(inputs, ownedMap, content, specialty?.Id);

        double expectedSale = picked != null
            ? EstimateExpectedSaleStones(picked, content, score?.Total ?? 999, insightPromo, units, forge)
            : 0.0;
        double expectedNet = expectedSale - baseCost;
        double successUnits = Math.Max(0.01, units * (1.0 - wastePct / 100.0));
        double costPerUnit = baseCost / successUnits;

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

    public static double EstimateExpectedSaleStones(
        ItemDefinition? outputItem,
        IContentCatalog content,
        int scoreTotal,
        bool insightPromo,
        int units,
        ForgeModelDefinition forge)
    {
        if (outputItem == null) return 0.0;
        int baseSell = Math.Max(0, MarketRules.SellPrice(outputItem, content.EconomyModel));
        if (baseSell <= 0) return 0.0;

        GearLinesDefinition gearLines = content.CombatModel.Gear ?? GearLinesDefinition.Empty;
        if (!ItemQualityRules.Bears(outputItem, gearLines))
        {
            return baseSell * Math.Max(1, units);
        }

        ComputeQualityStats(forge, content.ItemQuality, scoreTotal, insightPromo, out var odds, out _, out _, out _, out _);
        bool isPillOrTalisman = outputItem.Category is "pill" or "talisman";
        IReadOnlyList<double> factors = isPillOrTalisman
            ? content.ItemQuality.PillPriceFactors
            : content.ItemQuality.GearPriceFactors;

        double expectedMult = 0.0;
        foreach (var kv in odds)
        {
            if (kv.Key >= 1 && kv.Key <= 4)
            {
                int idx = Math.Clamp(kv.Key - 1, 0, factors.Count - 1);
                double f = idx < factors.Count ? factors[idx] : 1.0;
                expectedMult += f * (kv.Value / 100.0);
            }
        }
        return baseSell * expectedMult * Math.Max(1, units);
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
        out double expPriceMult)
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
        foreach (var kv in odds)
        {
            double p = kv.Value / 100.0;
            if (kv.Key >= 1)
            {
                expQual += kv.Key * p;
                int idx = Math.Clamp(kv.Key - 1, 0, qualityTable.PillPriceFactors.Count - 1);
                double mult = idx < qualityTable.PillPriceFactors.Count ? qualityTable.PillPriceFactors[idx] : 1.0;
                expPriceMult += mult * p;
            }
        }
    }

    private static int ResolveTargetTier(
        OptimizationRequest req,
        ForgeModelDefinition forge,
        ForgeKindDefinition? kind,
        int craftTier,
        IReadOnlyList<CandItem> cands)
    {
        if (req.TargetTier > 0)
        {
            return Math.Min(req.TargetTier, Math.Max(1, craftTier));
        }
        if (!string.IsNullOrEmpty(req.PreferredOutputId))
        {
            ItemDefinition? pref = req.Content.Items.Find(req.PreferredOutputId);
            if (pref != null && pref.Tier > 0)
            {
                return Math.Min(pref.Tier, Math.Max(1, craftTier));
            }
        }
        if (kind?.FixedTier == true)
        {
            return 1;
        }
        int lowest = cands.Where(c => c.Available > 0).Select(c => c.Tier).DefaultIfEmpty(1).Min();
        return Math.Clamp(lowest, 1, Math.Max(1, craftTier));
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
        bool ignoreProtection = false)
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
                MaterialValuer.EffectiveCost(def, kv.Value, content, targetSpecialtyId),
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
        foreach (var grp in cands.GroupBy(c => (c.Tier, c.IsMain, c.BiasStat == targetStatBias, c.IsWonder, c.IsRare)))
        {
            int cumAvail = 0;
            int count = 0;
            foreach (CandItem c in grp.OrderBy(x => x.EffectiveCost).ThenByDescending(x => x.Available))
            {
                kept.TryAdd(c.Def.Id, c);
                cumAvail += c.Available;
                count++;
                if (count >= 2 && cumAvail >= Math.Max(1, maxPiecesNeeded))
                {
                    break;
                }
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

    private static IReadOnlyList<(string ItemId, int Quantity)> MergeLists(
        Dictionary<string, int> prefix,
        List<(string Key, int Value)> tail)
    {
        var map = new Dictionary<string, int>(prefix, StringComparer.Ordinal);
        foreach (var (k, v) in tail)
        {
            map[k] = map.GetValueOrDefault(k) + v;
        }
        return map.Select(kv => (kv.Key, kv.Value)).ToList();
    }

    // Gear Refining material preservation helper (never returns protected fallback when short!)
    public static IReadOnlyList<(string ItemId, int Quantity)> FilterRefineMaterials(
        WorldCharacter owner,
        IContentCatalog content,
        int materialTier,
        int neededPieces,
        IReadOnlyList<(string ItemId, int Quantity)> fallback)
    {
        var owned = owner.Items
            .Where(s => s.Quantity > 0 && content.Items.Find(s.ItemId) is ItemDefinition d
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
