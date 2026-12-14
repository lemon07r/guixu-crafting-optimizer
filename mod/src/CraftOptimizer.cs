using System;
using System.Collections.Generic;
using System.Linq;
using Xgame.Application.Contracts;
using Xgame.Application.Crafting;
using Xgame.Application.Cultivation;
using Xgame.Domain.Content;
using Xgame.Domain.Cultivation;
using Xgame.Domain.World;

namespace CraftingOptimizer;

public sealed record MissingRequirement(
    string Role,
    int Tier,
    int ShortQty,
    IReadOnlyList<string> AcceptedItemIds,
    bool BlockedByProtection);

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
    bool ComputeVanillaSavings = true);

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
    IReadOnlyList<string> BlockedProtectedItems);

public static class CraftOptimizer
{
    [ThreadStatic]
    internal static bool BypassTopUpPatch;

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

        // Owned counts per item
        var ownedMap = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (ItemStack s in req.Owner.Items)
        {
            if (s.Quantity > 0)
            {
                ownedMap[s.ItemId] = ownedMap.GetValueOrDefault(s.ItemId) + s.Quantity;
            }
        }
        var placedMap = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (id, qty) in req.Placed)
        {
            if (qty > 0)
            {
                placedMap[id] = placedMap.GetValueOrDefault(id) + qty;
            }
        }

        // Vanilla comparison baseline
        int vanillaBaseCost = 0;
        if (req.ComputeVanillaSavings)
        {
            BypassTopUpPatch = true;
            try
            {
                var craftingSvc = new CraftingService(content);
                var vanilla = craftingSvc.ForgeTopUp(req.Owner, req.Recipe, req.Placed, req.MaxDistinctSlots,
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

        IReadOnlyList<(string ItemId, int Quantity)>? bestInputs = null;
        var missing = new List<MissingRequirement>();
        var blockedItems = new HashSet<string>(StringComparer.Ordinal);

        if (kind != null && kind.SlotList.Count > 0)
        {
            bestInputs = OptimizeSlotted(req, forge, kind, craftTier, aptitude, affinity, aid, insightPromo,
                ownedMap, placedMap, missing, blockedItems);
        }
        else
        {
            bestInputs = OptimizeUnslotted(req, forge, kind, craftTier, aptitude, affinity, aid, insightPromo,
                ownedMap, placedMap, missing, blockedItems);
        }

        if (bestInputs == null || bestInputs.Count == 0)
        {
            return new OptimizationPlan(
                CanCraft: false,
                Inputs: req.Placed,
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
                TotalBaseCost: MaterialValuer.TotalBaseCost(req.Placed, content.Items),
                TotalEffectiveCost: MaterialValuer.TotalEffectiveCost(req.Placed, ownedMap, content),
                VanillaBaseCost: vanillaBaseCost,
                GuaranteedSecondLine: null,
                GuaranteedSpecialty: null,
                StatWeights: new Dictionary<string, int>(),
                HasCraftInsightPromotion: insightPromo,
                Missing: missing,
                BlockedProtectedItems: blockedItems.ToList());
        }

        return EvaluatePlan(req, forge, kind, bestInputs, craftTier, aptitude, affinity, aid, insightPromo,
            ownedMap, vanillaBaseCost, missing, blockedItems.ToList());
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
        List<MissingRequirement> missing,
        HashSet<string> blockedItems)
    {
        IContentCatalog content = req.Content;
        ItemCatalogDefinition items = content.Items;
        string classId = req.Recipe.ForgeClass;

        // Partition placed into non-filling vs filling slots
        var fixedInputs = new Dictionary<string, int>(StringComparer.Ordinal);
        var placedForFilling = new Dictionary<string, int>(StringComparer.Ordinal);

        // First assign placed items to slots via ForgeRules.Fit or manual match
        var nonFillingSlots = kind.SlotList.Where(s => !ForgeSlotDefinition.Fills(kind, s)).ToList();
        var fillingSlots = kind.SlotList.Where(s => ForgeSlotDefinition.Fills(kind, s)).ToList();

        foreach (var (id, qty) in req.Placed)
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

        // Fill non-filling slots with cheapest eligible materials
        foreach (ForgeSlotDefinition slot in nonFillingSlots)
        {
            int need = Math.Max(1, slot.Min);
            int cur = fixedInputs
                .Where(kv => items.Find(kv.Key) is ItemDefinition d && slot.Accepts(d))
                .Sum(kv => kv.Value);
            if (cur >= need) continue;

            var cands = BuildCandidates(content, ownedMap, placedMap,
                d => slot.Accepts(d),
                mains: Array.Empty<string>(),
                allowWonder: slot.Wonder,
                req.Mode, ModConfig.Current, targetSpecialtyId: null, blockedItems);

            int rem = need - cur;
            foreach (CandItem c in cands.OrderByDescending(c => fixedInputs.ContainsKey(c.Def.Id))
                         .ThenBy(c => c.EffectiveCost)
                         .ThenBy(c => c.Tier))
            {
                if (rem <= 0) break;
                int already = fixedInputs.GetValueOrDefault(c.Def.Id);
                int canAdd = Math.Max(0, c.Available - already);
                if (canAdd <= 0) continue;
                int take = Math.Min(rem, canAdd);
                if (already == 0 && DistinctCount(fixedInputs, placedForFilling) >= req.MaxDistinctSlots) continue;
                fixedInputs[c.Def.Id] = already + take;
                rem -= take;
            }
            if (rem > 0)
            {
                missing.Add(new MissingRequirement(slot.Role, 0, rem,
                    items.All.Where(slot.Accepts).Select(d => d.Id).Take(8).ToList(),
                    cands.Any(c => c.BlockedByProtection)));
                return null;
            }
        }

        if (fillingSlots.Count == 0)
        {
            // Batch / fixed-slot recipe (e.g. talisman batch)
            if (kind.Batch && req.Mode != OptimizeMode.Economy)
            {
                // Keep placed/min portions
            }
            return fixedInputs.Select(kv => (kv.Key, kv.Value)).ToList();
        }

        // Optimize filling slot(s)
        ForgeSlotDefinition fillSlot = fillingSlots[0];
        var fillCands = BuildCandidates(content, ownedMap, placedMap,
            d => fillSlot.Accepts(d),
            mains: Array.Empty<string>(),
            allowWonder: fillSlot.Wonder,
            req.Mode, ModConfig.Current, targetSpecialtyId: null, blockedItems);

        // Subtract any already allocated to fixedInputs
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
        int maxFill = Math.Max(minFill, (req.Mode == OptimizeMode.Quality && forge.ExtraPieces > 0 ? capMax : bandMax) - fixedPieces);

        // Mandatory AllClasses items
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
                    blockedItems.Count > 0));
                return null;
            }
            mandatoryClassItems[picked.Def.Id] = mandatoryClassItems.GetValueOrDefault(picked.Def.Id) + 1;
            }
        }

        int distinctBudget = Math.Max(0, req.MaxDistinctSlots - fixedInputs.Count);
        var result = SolveBoundedTierDp(
            effectiveCands, placedForFilling, mandatoryClassItems,
            minFill, maxFill, targetTier, minMain: 0, distinctBudget,
            req, forge, kind, fixedInputs, craftTier, aptitude, affinity, aid, insightPromo, ownedMap);

        if (result == null)
        {
            int curAvail = effectiveCands.Sum(c => c.Available);
            missing.Add(new MissingRequirement(fillSlot.Role, targetTier, Math.Max(1, minFill - curAvail),
                items.All.Where(d => fillSlot.Accepts(d) && d.Tier >= targetTier).Select(d => d.Id).Take(8).ToList(),
                fillCands.Any(c => c.BlockedByProtection)));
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
        HashSet<string> blockedItems)
    {
        IContentCatalog content = req.Content;
        ItemCatalogDefinition items = content.Items;
        string classId = req.Recipe.ForgeClass;
        GearLinesDefinition gearLines = content.CombatModel.Gear ?? GearLinesDefinition.Empty;
        IReadOnlyList<string> mains = forge.MainClassesOf(classId, gearLines);

        // Determine target tier first using all valid candidates
        var allCands = BuildCandidates(content, ownedMap, placedMap,
            d => ForgeRules.IsMaterial(d, forge),
            mains,
            allowWonder: true,
            req.Mode, ModConfig.Current, req.TargetSpecialtyItemId, blockedItems, forge);

        int targetTier = ResolveTargetTier(req, forge, kind, craftTier, allCands);
        int wonderMin = forge.WonderMinOf(classId, targetTier);
        bool allowWonder = wonderMin > 0 || (req.Mode == OptimizeMode.Quality && ModConfig.Current.AllowOptionalWondersInQuality);

        // Re-filter with proper wonder policy
        blockedItems.Clear();
        var cands = BuildCandidates(content, ownedMap, placedMap,
            d => ForgeRules.IsMaterial(d, forge),
            mains,
            allowWonder,
            req.Mode, ModConfig.Current, req.TargetSpecialtyItemId, blockedItems, forge);

        var (minPieces, maxPieces) = forge.BandOf(classId);
        int mainMin = forge.MainMinOf(classId);

        // Handle mandatory Wonders first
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
                        cands.Any(c => c.IsWonder && c.BlockedByProtection)));
                    return null;
                }
            }
        }

        // Prune candidates to keep DP fast (< 2ms): keep placed, mandatory, targetSpecialty, plus top 2 cheapest per bucket
        var pruned = PruneCandidates(cands, mandatory, req.TargetStatBias, req.TargetSpecialtyItemId);

        var result = SolveUnslottedWithTargets(
            pruned, placedMap, mandatory, minPieces, maxPieces, targetTier, mainMin, req.MaxDistinctSlots,
            req, forge, kind, craftTier, aptitude, affinity, aid, insightPromo, ownedMap);

        if (result == null)
        {
            int availTotal = cands.Sum(c => c.Available);
            int availMain = cands.Where(c => c.IsMain).Sum(c => c.Available);
            if (availMain < mainMin)
            {
                missing.Add(new MissingRequirement(ForgeNeed.MainRole, targetTier, mainMin - availMain,
                    items.All.Where(d => mains.Contains(d.CraftClass, StringComparer.Ordinal) && d.Tier >= targetTier).Select(d => d.Id).Take(8).ToList(),
                    cands.Any(c => c.IsMain && c.BlockedByProtection)));
            }
            if (availTotal < minPieces)
            {
                missing.Add(new MissingRequirement(ForgeNeed.TotalRole, targetTier, minPieces - availTotal,
                    items.All.Where(d => ForgeRules.IsMaterial(d, forge) && d.Tier >= targetTier).Select(d => d.Id).Take(8).ToList(),
                    cands.Any(c => c.BlockedByProtection)));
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
        Dictionary<string, int> ownedMap)
    {
        // If no stat/specialty target, single DP call
        if (string.IsNullOrEmpty(req.TargetSpecialtyItemId) && string.IsNullOrEmpty(req.TargetStatBias))
        {
            return SolveBoundedTierDp(cands, placedMap, mandatory, minPieces, maxPieces, targetTier, mainMin,
                maxDistinctSlots, req, forge, kind, null, craftTier, aptitude, affinity, aid, insightPromo, ownedMap);
        }

        // Enforce >50% majority for TargetSpecialtyItemId and/or TargetStatBias by iterating valid total piece counts N in [minPieces..maxPieces]
        IReadOnlyList<(string ItemId, int Quantity)>? bestPlan = null;
        double bestObj = double.NegativeInfinity;

        for (int totalN = minPieces; totalN <= maxPieces; totalN++)
        {
            int majorityNeed = totalN / 2 + 1;
            var forced = new Dictionary<string, int>(mandatory, StringComparer.Ordinal);
            foreach (var kv in placedMap)
            {
                forced[kv.Key] = Math.Max(forced.GetValueOrDefault(kv.Key), kv.Value);
            }

            if (!string.IsNullOrEmpty(req.TargetSpecialtyItemId))
            {
                CandItem specCand = cands.FirstOrDefault(c => c.Def.Id == req.TargetSpecialtyItemId);
                if (specCand.Def == null || specCand.Available < majorityNeed)
                {
                    continue;
                }
                forced[specCand.Def.Id] = Math.Max(forced.GetValueOrDefault(specCand.Def.Id), majorityNeed);
            }

            if (!string.IsNullOrEmpty(req.TargetStatBias))
            {
                int curBias = forced
                    .Where(kv => cands.Any(c => c.Def.Id == kv.Key && c.BiasStat == req.TargetStatBias))
                    .Sum(kv => kv.Value);
                int needBias = Math.Max(0, majorityNeed - curBias);
                if (needBias > 0)
                {
                    foreach (CandItem bc in cands.Where(c => c.BiasStat == req.TargetStatBias)
                                 .OrderBy(c => Math.Abs(c.Tier - targetTier))
                                 .ThenBy(c => c.EffectiveCost))
                    {
                        if (needBias <= 0) break;
                        int already = forced.GetValueOrDefault(bc.Def.Id);
                        int add = Math.Min(needBias, Math.Max(0, bc.Available - already));
                        if (add > 0)
                        {
                            forced[bc.Def.Id] = already + add;
                            needBias -= add;
                        }
                    }
                    if (needBias > 0) continue;
                }
            }

            if (forced.Values.Sum() > totalN || forced.Count > maxDistinctSlots)
            {
                continue;
            }

            var candidatePlan = SolveBoundedTierDp(cands, placedMap, forced, totalN, totalN, targetTier, mainMin,
                maxDistinctSlots, req, forge, kind, null, craftTier, aptitude, affinity, aid, insightPromo, ownedMap);
            if (candidatePlan == null) continue;

            double obj = ScoreObjective(req, forge, kind, candidatePlan, targetTier, craftTier, aptitude, affinity, aid, insightPromo, ownedMap);
            if (obj > bestObj)
            {
                bestObj = obj;
                bestPlan = candidatePlan;
            }
        }

        // If target was impossible with available stock, fall back gracefully without target so player still gets a valid plan
        return bestPlan ?? SolveBoundedTierDp(cands, placedMap, mandatory, minPieces, maxPieces, targetTier, mainMin,
            maxDistinctSlots, req, forge, kind, null, craftTier, aptitude, affinity, aid, insightPromo, ownedMap);
    }

    private sealed record DpState(
        double Cost,
        int MainCount,
        int DistinctCount,
        Dictionary<string, int> Counts);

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
        Dictionary<string, int> ownedMap)
    {
        // Build base floor from placed + mandatory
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
        double baseCost = baseCounts.Sum(kv =>
        {
            CandItem ci = cands.FirstOrDefault(c => c.Def.Id == kv.Key);
            return (ci.Def != null ? ci.EffectiveCost : 1.0) * kv.Value;
        });

        if (basePieces > maxPieces || baseCounts.Count > maxDistinctSlots)
        {
            return null;
        }

        // DP state keyed by (pieces, tierSum, mainCapped) -> cheapest DpState
        var dp = new Dictionary<(int Pieces, int TierSum, int Main), DpState>();
        var initKey = (basePieces, baseTierSum, Math.Min(minMain, baseMain));
        dp[initKey] = new DpState(baseCost, baseMain, baseCounts.Count, baseCounts);

        foreach (CandItem c in cands)
        {
            int floor = baseCounts.GetValueOrDefault(c.Def.Id);
            int maxAdd = Math.Min(c.Available - floor, maxPieces - basePieces);
            if (maxAdd <= 0) continue;

            var nextDp = new Dictionary<(int Pieces, int TierSum, int Main), DpState>(dp);
            bool isNewSlot = floor == 0;

            foreach (var kv in dp)
            {
                DpState st = kv.Value;
                if (isNewSlot && st.DistinctCount >= maxDistinctSlots) continue;

                for (int add = 1; add <= maxAdd; add++)
                {
                    int np = kv.Key.Pieces + add;
                    if (np > maxPieces) break;
                    int nt = kv.Key.TierSum + c.Tier * add;
                    int rawMain = st.MainCount + (c.IsMain ? add : 0);
                    int nm = Math.Min(minMain, rawMain);
                    double nc = st.Cost + c.EffectiveCost * add;
                    var nk = (np, nt, nm);

                    if (!nextDp.TryGetValue(nk, out DpState? existing) || nc < existing.Cost - 1e-6)
                    {
                        var newCounts = new Dictionary<string, int>(st.Counts, StringComparer.Ordinal)
                        {
                            [c.Def.Id] = floor + add
                        };
                        nextDp[nk] = new DpState(nc, rawMain, st.DistinctCount + (isNewSlot ? 1 : 0), newCounts);
                    }
                }
            }
            dp = nextDp;
        }

        // Select best terminal state hitting targetTier (or highest reachable <= targetTier if targetTier unreachable)
        IReadOnlyList<(string ItemId, int Quantity)>? best = null;
        double bestObj = double.NegativeInfinity;

        foreach (var kv in dp)
        {
            int p = kv.Key.Pieces;
            if (p < minPieces || p > maxPieces) continue;
            if (kv.Value.MainCount < minMain) continue;

            int avgTier = kv.Key.TierSum / Math.Max(1, p);
            if (avgTier < targetTier) continue;
            // In Economy mode, prefer exact targetTier (do not overpay for higher tier)
            if (req.Mode == OptimizeMode.Economy && avgTier > targetTier) continue;

            var candidateList = kv.Value.Counts.Select(x => (x.Key, x.Value)).ToList();
            var evalList = fixedPrefix == null
                ? candidateList
                : MergeLists(fixedPrefix, candidateList);

            double obj = ScoreObjective(req, forge, kind, evalList, targetTier, craftTier, aptitude, affinity, aid, insightPromo, ownedMap);
            if (obj > bestObj)
            {
                bestObj = obj;
                best = candidateList;
            }
        }

        // If exact targetTier had no match (e.g. only higher-tier mats available in Economy), relax avgTier > targetTier
        if (best == null && req.Mode == OptimizeMode.Economy)
        {
            foreach (var kv in dp)
            {
                int p = kv.Key.Pieces;
                if (p < minPieces || p > maxPieces || kv.Value.MainCount < minMain) continue;
                int avgTier = kv.Key.TierSum / Math.Max(1, p);
                if (avgTier < targetTier) continue;
                var candidateList = kv.Value.Counts.Select(x => (x.Key, x.Value)).ToList();
                var evalList = fixedPrefix == null ? candidateList : MergeLists(fixedPrefix, candidateList);
                double obj = ScoreObjective(req, forge, kind, evalList, targetTier, craftTier, aptitude, affinity, aid, insightPromo, ownedMap);
                if (obj > bestObj)
                {
                    bestObj = obj;
                    best = candidateList;
                }
            }
        }

        return best;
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
        double effCost = MaterialValuer.TotalEffectiveCost(inputs, ownedMap, content,
            !string.IsNullOrEmpty(req.TargetSpecialtyItemId)
                ? GearSpecialtyRules.OfMaterial(gearLines, req.TargetSpecialtyItemId)?.Id
                : null);
        int pieces = ForgeRules.Pieces(inputs);

        ForgeScore score = ForgeRules.Score(inputs, targetTier, craftTier, aptitude, content.Items, forge, req.Recipe.ForgeClass, affinity, aid);
        ComputeQualityStats(forge, content.ItemQuality, score.Total, insightPromo, out _, out double wastePct, out double topPct, out double expQual, out double expPriceMult);

        int potency = forge.PotencyOf(req.Recipe.ForgeClass, pieces);

        return req.Mode switch
        {
            OptimizeMode.Economy => -effCost * 1000.0 + expQual * 10.0 - wastePct * 5.0 - pieces * 0.01,
            OptimizeMode.Quality => topPct * 1000.0 + expQual * 500.0 + potency * 20.0 - wastePct * 200.0 - effCost * 0.1 - pieces * 0.05,
            _ => (expPriceMult * 100.0 + expQual * 25.0 + potency * 1.5 - wastePct * 2.5) - effCost * 0.65 - pieces * 0.02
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
        List<string> blockedItems)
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
        int units = ForgeRules.FurnaceYield(forge, kind, resolvedTier, req.ToolTier, craftTier, pieces, content.Items, gearLines);
        int potency = forge.PotencyOf(req.Recipe.ForgeClass, pieces);

        bool isGear = picked != null && gearLines.ClassOf(picked) != null;
        string? secondLine = isGear ? ForgeRules.SecondLine(inputs, content.Items, forge) : null;
        var weights = isGear ? ForgeRules.Weights(inputs, content.Items, forge) : new Dictionary<string, int>();
        GearSpecialtyDefinition? specialty = (picked != null && GearSpecialtyRules.Takes(picked, gearLines))
            ? GearSpecialtyRules.FromPieces(inputs, gearLines)
            : null;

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
            TotalBaseCost: MaterialValuer.TotalBaseCost(inputs, content.Items),
            TotalEffectiveCost: MaterialValuer.TotalEffectiveCost(inputs, ownedMap, content, specialty?.Id),
            VanillaBaseCost: vanillaBaseCost,
            GuaranteedSecondLine: secondLine,
            GuaranteedSpecialty: specialty,
            StatWeights: weights,
            HasCraftInsightPromotion: insightPromo,
            Missing: missing,
            BlockedProtectedItems: blockedItems);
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
        ForgeModelDefinition? forge = null)
    {
        var list = new List<CandItem>();
        foreach (var kv in ownedMap)
        {
            ItemDefinition? def = content.Items.Find(kv.Key);
            if (def == null || !filter(def)) continue;
            int placed = placedMap.GetValueOrDefault(kv.Key);
            int avail = MaterialValuer.AvailableCount(def, kv.Value, placed, allowWonder, mode, config, out bool blocked);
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
        string? targetSpecialtyItemId)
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
            foreach (CandItem c in grp.OrderBy(x => x.EffectiveCost).Take(2))
            {
                kept.TryAdd(c.Def.Id, c);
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

    // Gear Refining material preservation helper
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
            int avail = Math.Max(0, qty - ModConfig.Current.ReserveMinStock);
            if (avail <= 0) continue;
            int take = Math.Min(rem, avail);
            picks.Add((item.Id, take));
            rem -= take;
        }
        return rem == 0 ? picks : fallback;
    }
}
