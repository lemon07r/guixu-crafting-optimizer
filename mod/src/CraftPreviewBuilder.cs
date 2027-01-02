using System;
using System.Collections.Generic;
using System.Linq;
using Xgame.Application.Contracts;
using Xgame.Application.Crafting;
using Xgame.Application.Cultivation;
using Xgame.Application.Items;
using Xgame.Domain.Combat;
using Xgame.Domain.Content;
using Xgame.Domain.Cultivation;
using Xgame.Domain.World;
using Xgame.GodotPresentation.Ui;

namespace CraftingOptimizer;

public sealed record PreviewStatLine(
    string Label,
    string ValueRange,
    string TopRange,
    string Tag,
    bool IsGuaranteed);

public sealed record PreviewConsumableEffect(
    string Description,
    string ExpectedScaled,
    string TopScaled);

public sealed record PreviewGearCompare(
    IReadOnlyList<string> ReplacedNames,
    IReadOnlyList<(string Stat, double Delta)> Deltas,
    string? Error);

public sealed record RichCraftPreview(
    bool IsValid,
    string InvalidReason,
    string? OutputItemId,
    string OutputName,
    string ClassName,
    int ResolvedTier,
    int RawTier,
    int Units,
    int PotencyPct,
    int Days,
    int MaxBatches,
    int MaxBatchProducts,
    bool IsGear,
    IReadOnlyList<PreviewStatLine> GuaranteedStats,
    IReadOnlyList<PreviewConsumableEffect> ConsumableEffects,
    IReadOnlyDictionary<int, double> QualityOdds,
    double WastePct,
    double TopPct,
    double ExpectedQuality,
    IReadOnlyList<(string Stat, double Pct)> RandomLineOdds,
    int PossibleTopAffixCount,
    PreviewGearCompare? GearCompare,
    int TotalBaseCost,
    double ExpectedSaleStones,
    double ExpectedNetProfit,
    double CostPerSuccessUnit,
    ForgeScore? Score,
    int RandomSpan,
    IReadOnlyList<int> QualityBands,
    bool HasCraftInsightPromotion,
    IReadOnlyList<string> Warnings)
{
    public IReadOnlyList<string> WearNotes { get; init; } = Array.Empty<string>();
}

public static class CraftPreviewBuilder
{
    public static OptimizationPlan EvaluatePlaced(OptimizationRequest req)
    {
        IContentCatalog content = req.Content;
        ForgeModelDefinition forge = content.CraftModel.ForgeOf(req.Recipe.CraftDiscipline) ?? content.CraftModel.ForgeRules;
        ForgeKindDefinition? kind = forge.KindOf(req.Recipe.ForgeClass);
        GearLinesDefinition gearLines = content.CombatModel.Gear ?? GearLinesDefinition.Empty;

        var (aptitude, affinity, aid) = req.Hand();
        bool insightPromo = !req.Commissioned
            && RealmCoreRules.HasInsight(req.Owner, "craft")
            && SoulInsightService.Mastered(req.Owner, req.Recipe.CraftDiscipline, content);

        var ownedMap = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (ItemStack s in req.Owner.Items)
        {
            if (s.Quantity > 0 && ItemOperations.CountsById(s)) ownedMap[s.ItemId] = ownedMap.GetValueOrDefault(s.ItemId) + s.Quantity;
        }

        var missing = new List<MissingRequirement>();
        bool canCraft = true;

        if (req.Placed.Count == 0)
        {
            canCraft = false;
        }
        else if (kind != null && kind.SlotList.Count > 0)
        {
            ForgeFit fit = ForgeRules.Fit(kind, req.Placed, content.Items);
            if (!fit.Ok)
            {
                canCraft = false;
                missing.Add(new MissingRequirement(req.Recipe.DisplayName, 0, 1, Array.Empty<string>(), false, UiTextHelper.T(fit.Problem)));
            }
            else
            {
                var (minP, maxP) = CraftOptimizer.PieceLimits(forge, req.Recipe.ForgeClass, req.Placed, content.Items);
                int pieces = ForgeRules.Pieces(req.Placed);
                if (pieces < minP || pieces > maxP)
                {
                    canCraft = false;
                    missing.Add(new MissingRequirement(ForgeNeed.TotalRole, 0, Math.Max(0, minP - pieces), Array.Empty<string>(), false,
                        pieces < minP
                            ? UiTextHelper.L($"还差 {minP - pieces} 件材料", $"Need {minP - pieces} more pieces")
                            : UiTextHelper.L($"超出上限 {pieces - maxP} 件", $"Exceeds max by {pieces - maxP}")));
                }
            }
        }
        else
        {
            var (minP, maxP) = forge.BandOf(req.Recipe.ForgeClass);
            int pieces = ForgeRules.Pieces(req.Placed);
            if (pieces < minP)
            {
                canCraft = false;
                missing.Add(new MissingRequirement(ForgeNeed.TotalRole, 0, minP - pieces, Array.Empty<string>(), false,
                    UiTextHelper.L($"还差 {minP - pieces} 件材料", $"Need {minP - pieces} more pieces")));
            }
            else if (pieces > maxP)
            {
                canCraft = false;
                missing.Add(new MissingRequirement(ForgeNeed.TotalRole, 0, 0, Array.Empty<string>(), false,
                    UiTextHelper.L($"超出上限 {pieces - maxP} 件", $"Exceeds max by {pieces - maxP}")));
            }

            if (!ForgeRules.PassesGate(forge, req.Recipe.ForgeClass, req.Placed, content.Items, gearLines))
            {
                canCraft = false;
                int wondersShort = ForgeRules.WondersShort(forge, req.Recipe.ForgeClass, req.Placed, content.Items);
                if (wondersShort > 0)
                {
                    missing.Add(new MissingRequirement(ForgeNeed.WonderRole, 0, wondersShort, Array.Empty<string>(), false,
                        UiTextHelper.L($"缺少 {wondersShort} 件天材地宝", $"Need {wondersShort} wonder material(s)")));
                }
                else
                {
                    missing.Add(new MissingRequirement(ForgeNeed.MainRole, 0, 1, Array.Empty<string>(), false,
                        UiTextHelper.L("主料数量不足", "Insufficient main materials")));
                }
            }
        }

        if (!canCraft) return Refused();

        int effectiveCraftCap = req.Commissioned ? 9 : Math.Max(1, req.HandTier(1));
        WorldCharacter? reader = !req.Commissioned && RecipeBooks.IsPlayer(req.Owner) ? req.Owner : null;
        MarketValuationContext market = req.MarketContext ?? new MarketValuationContext(req.World, content);
        int rawTier = ForgeRules.TierOf(req.Placed, content.Items, forge, req.Recipe.ForgeClass);
        int cappedTier = ForgeRules.Capped(rawTier, effectiveCraftCap);
        ItemDefinition? picked = market.ProductOf(forge, req.Recipe.ForgeClass, cappedTier, req.PreferredOutputId, reader);
        if (picked == null && market.ProductOf(forge, req.Recipe.ForgeClass, cappedTier, req.PreferredOutputId, null) is ItemDefinition unread)
        {
            missing.Add(new MissingRequirement(req.Recipe.DisplayName, unread.Tier, 1, Array.Empty<string>(), false,
                UiTextHelper.L("尚未习得此配方必需的图纸/方子", "The required recipe book is not learned yet")));
            return Refused();
        }
        int toolLimit = req.ToolTierLimit;
        if ((picked?.Tier ?? cappedTier) > toolLimit)
        {
            missing.Add(new MissingRequirement(req.Recipe.DisplayName, picked?.Tier ?? cappedTier, 1, Array.Empty<string>(), false,
                req.Commission != null ? CraftOptimizer.CommissionLimitNote(toolLimit)
                    : UiTextHelper.L($"工具最多做到 {toolLimit} 品", $"This tool reaches Tier {toolLimit} at most")));
            return Refused();
        }

        int resolvedTier = picked?.Tier ?? cappedTier;
        bool bears = picked != null && ItemQualityRules.Bears(picked, gearLines);
        ForgeScore? score = bears && resolvedTier > 0
            ? ForgeRules.Score(req.Placed, resolvedTier, req.HandTier(resolvedTier), aptitude, content.Items, forge, req.Recipe.ForgeClass, affinity, aid)
            : null;

        var odds = new Dictionary<int, double>();
        double wastePct = 0, topPct = 0, expQual = 0;
        if (score != null)
        {
            CraftOptimizer.ComputeQualityStats(forge, content.ItemQuality, score.Total, insightPromo, out odds, out wastePct, out topPct, out expQual, out _);
        }

        int piecesCount = ForgeRules.Pieces(req.Placed);
        int units = Math.Max(CraftOptimizer.ForgeUnits(kind, req.Placed, content.Items),
            ForgeRules.FurnaceYield(forge, kind, resolvedTier, req.ToolTier, req.HandTier(resolvedTier), piecesCount, content.Items, gearLines));
        int potency = forge.PotencyOf(req.Recipe.ForgeClass, piecesCount);
        bool isGear = picked != null && gearLines.ClassOf(picked) != null;
        string? secondLine = isGear ? ForgeRules.SecondLine(req.Placed, content.Items, forge) : null;
        var weights = isGear ? ForgeRules.Weights(req.Placed, content.Items, forge) : new Dictionary<string, int>();
        GearSpecialtyDefinition? specialty = (picked != null && GearSpecialtyRules.Takes(picked, gearLines))
            ? GearSpecialtyRules.FromPieces(req.Placed, gearLines)
            : null;

        int baseCost = MaterialValuer.TotalBaseCost(req.Placed, content.Items);
        double effCost = MaterialValuer.TotalEffectiveCost(req.Placed, ownedMap, content, specialty?.Id, market, req.Mode);
        double expectedSale = picked != null
            ? CraftOptimizer.EstimateExpectedSaleStones(picked, content, score?.Total ?? 999, insightPromo, units, forge)
            : 0.0;
        double cost = effCost + req.CommissionFee(resolvedTier);
        double expectedNet = expectedSale - cost;
        double successUnits = Math.Max(0.01, units * (1.0 - wastePct / 100.0));
        var (maxBatches, maxBatchProducts) = CraftOptimizer.ComputeMaxBatches(req, req.Placed);

        return new OptimizationPlan(
            CanCraft: true,
            Inputs: req.Placed,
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
            VanillaBaseCost: 0,
            GuaranteedSecondLine: secondLine,
            GuaranteedSpecialty: specialty,
            StatWeights: weights,
            HasCraftInsightPromotion: insightPromo,
            Missing: missing,
            BlockedProtectedItems: Array.Empty<string>(),
            ExpectedSaleStones: expectedSale,
            ExpectedNetProfit: expectedNet,
            CostPerSuccessUnit: cost / successUnits,
            MaxBatches: maxBatches,
            MaxBatchProducts: maxBatchProducts);

        OptimizationPlan Refused() => new OptimizationPlan(
                CanCraft: false,
                Inputs: req.Placed,
                ResolvedTier: 0,
                RawTier: ForgeRules.TierOf(req.Placed, content.Items, forge, req.Recipe.ForgeClass),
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
                VanillaBaseCost: 0,
                GuaranteedSecondLine: null,
                GuaranteedSpecialty: null,
                StatWeights: new Dictionary<string, int>(),
                HasCraftInsightPromotion: insightPromo,
                Missing: missing,
                BlockedProtectedItems: Array.Empty<string>());
    }

    /// <summary>The plain value, then what net profit counts: dearer for scarce or widely used materials and for failures.</summary>
    public static string CostText(RichCraftPreview rich, int fee) => UiTextHelper.L(
        $"{rich.TotalBaseCost} 灵石 | 每件成品 {rich.CostPerSuccessUnit:0.#}，计入稀缺、他用、废品{(fee > 0 ? "与委托费" : "")}（净赚按此算）",
        $"{rich.TotalBaseCost} stones | {rich.CostPerSuccessUnit:0.#} per good unit after scarcity, other uses{(fee > 0 ? ", failures and the commission fee" : " and failures")} (Net uses this)");

    public static RichCraftPreview BuildRichPreview(OptimizationPlan plan, OptimizationRequest req)
    {
        IContentCatalog content = req.Content;
        ForgeModelDefinition forge = content.CraftModel.ForgeOf(req.Recipe.CraftDiscipline) ?? content.CraftModel.ForgeRules;
        GearLinesDefinition gearLines = content.CombatModel.Gear ?? GearLinesDefinition.Empty;

        if (!plan.CanCraft)
        {
            string reason = plan.Missing.FirstOrDefault(m => !string.IsNullOrEmpty(m.Reason))?.Reason
                ?? UiTextHelper.L("当前材料不足以起炼", "Cannot start craft with current materials");
            var warn = new List<string>();
            if (!string.IsNullOrEmpty(plan.TargetWarning)) warn.Add(plan.TargetWarning);
            if (plan.BlockedProtectedItems.Count > 0)
            {
                warn.Add(UiTextHelper.L(
                    $"已保护/预留 {plan.BlockedProtectedItems.Count} 种材料未动用",
                    $"{plan.BlockedProtectedItems.Count} protected/reserved material(s) preserved"));
            }
            return new RichCraftPreview(
                IsValid: false,
                InvalidReason: reason,
                OutputItemId: null,
                OutputName: UiTextHelper.T(req.Recipe.DisplayName),
                ClassName: UiTextHelper.T(req.Recipe.CraftDiscipline),
                ResolvedTier: 0,
                RawTier: plan.RawTier,
                Units: 0,
                PotencyPct: 0,
                Days: 0,
                MaxBatches: 0,
                MaxBatchProducts: 0,
                IsGear: false,
                GuaranteedStats: Array.Empty<PreviewStatLine>(),
                ConsumableEffects: Array.Empty<PreviewConsumableEffect>(),
                QualityOdds: new Dictionary<int, double>(),
                WastePct: 0,
                TopPct: 0,
                ExpectedQuality: 0,
                RandomLineOdds: Array.Empty<(string, double)>(),
                PossibleTopAffixCount: 0,
                GearCompare: null,
                TotalBaseCost: plan.TotalBaseCost,
                ExpectedSaleStones: 0,
                ExpectedNetProfit: 0,
                CostPerSuccessUnit: 0,
                Score: null,
                RandomSpan: forge.RandomSpan,
                QualityBands: forge.QualityBands,
                HasCraftInsightPromotion: plan.HasCraftInsightPromotion,
                Warnings: warn);
        }

        ItemDefinition? picked = !string.IsNullOrEmpty(plan.OutputItemId)
            ? content.Items.Find(plan.OutputItemId)
            : null;
        string outName = picked != null ? UiTextHelper.T(picked.DisplayName) : UiTextHelper.T(req.Recipe.DisplayName);
        GearClassDefinition? gearClass = picked != null ? gearLines.ClassOf(picked) : null;
        bool isGear = gearClass != null;
        string className = gearClass != null ? UiTextHelper.T(gearClass.Name) : UiTextHelper.T(req.Recipe.CraftDiscipline);

        int expQ = plan.ExpectedQuality >= 1.0
            ? Math.Clamp((int)Math.Round(plan.ExpectedQuality, MidpointRounding.AwayFromZero), 1, 4)
            : content.ItemQuality.DefaultQuality;
        var (lowExp, highExp) = content.ItemQuality.RollRange(expQ);
        var (lowTop, highTop) = content.ItemQuality.RollRange(4);

        var guaranteedStats = new List<PreviewStatLine>();
        var consumableEffects = new List<PreviewConsumableEffect>();

        if (picked != null && isGear && gearClass != null)
        {
            string primaryStat = gearClass.First;
            guaranteedStats.Add(new PreviewStatLine(
                UiTextHelper.StatName(primaryStat),
                FormatStatRange(primaryStat, gearLines, plan.ResolvedTier, lowExp, highExp),
                FormatStatRange(primaryStat, gearLines, plan.ResolvedTier, lowTop, highTop),
                UiTextHelper.L("主词条", "Primary"),
                IsGuaranteed: true));

            if (SwordGearRules.IsSword(picked))
            {
                GearPoints pts = SwordGearRules.PointsAt(picked, plan.ResolvedTier);
                if (pts.Focus > 0)
                {
                    guaranteedStats.Add(new PreviewStatLine(UiTextHelper.StatName("focus"), $"+{pts.Focus:0.#}", $"+{pts.Focus:0.#}", UiTextHelper.L("固有", "Intrinsic"), true));
                }
                if (pts.Spirit > 0)
                {
                    guaranteedStats.Add(new PreviewStatLine(UiTextHelper.StatName("spirit"), $"+{pts.Spirit:0.#}", $"+{pts.Spirit:0.#}", UiTextHelper.L("固有", "Intrinsic"), true));
                }
            }

            if (!string.IsNullOrEmpty(plan.GuaranteedSecondLine))
            {
                guaranteedStats.Add(new PreviewStatLine(
                    UiTextHelper.StatName(plan.GuaranteedSecondLine),
                    FormatStatRange(plan.GuaranteedSecondLine, gearLines, plan.ResolvedTier, lowExp, highExp),
                    FormatStatRange(plan.GuaranteedSecondLine, gearLines, plan.ResolvedTier, lowTop, highTop),
                    UiTextHelper.L("第二条 (>50%)", "Line 2 (>50%)"),
                    IsGuaranteed: true));
            }

            if (plan.GuaranteedSpecialty != null)
            {
                var sp = plan.GuaranteedSpecialty;
                double sLow = GearSpecialtyRules.Amount(sp, plan.ResolvedTier, lowExp, gearLines);
                double sHigh = GearSpecialtyRules.Amount(sp, plan.ResolvedTier, highExp, gearLines);
                double tLow = GearSpecialtyRules.Amount(sp, plan.ResolvedTier, lowTop, gearLines);
                double tHigh = GearSpecialtyRules.Amount(sp, plan.ResolvedTier, highTop, gearLines);
                guaranteedStats.Add(new PreviewStatLine(
                    $"{UiTextHelper.T(sp.Origin)}·{UiTextHelper.T(sp.Name)} ({UiTextHelper.StatName(sp.Stat)})",
                    FormatAmountRange(sp.Stat, sLow, sHigh),
                    FormatAmountRange(sp.Stat, tLow, tHigh),
                    UiTextHelper.L("地域前缀 (>50%)", "Regional (>50%)"),
                    IsGuaranteed: true));
            }
        }
        else if (picked?.Use?.EffectIds != null)
        {
            foreach (string effId in picked.Use.EffectIds)
            {
                EffectDefinition? eff = content.Effects.Find(effId);
                if (eff == null) continue;
                EffectDefinition expEff = ItemQualityRules.ScaleUse(eff, expQ, content.ItemQuality);
                EffectDefinition topEff = ItemQualityRules.ScaleUse(eff, 4, content.ItemQuality);
                string desc = !string.IsNullOrEmpty(eff.DisplayName) ? UiTextHelper.T(eff.DisplayName) : (!string.IsNullOrEmpty(eff.Note) ? UiTextHelper.T(eff.Note) : eff.Kind);
                consumableEffects.Add(new PreviewConsumableEffect(
                    desc,
                    FormatEffectValue(expEff),
                    FormatEffectValue(topEff)));
            }
        }

        // Random line odds
        var randomOdds = new List<(string Stat, double Pct)>();
        if (plan.StatWeights.Count > 0)
        {
            int totalW = Math.Max(1, plan.StatWeights.Values.Sum());
            foreach (var kv in plan.StatWeights.OrderByDescending(x => x.Value))
            {
                randomOdds.Add((kv.Key, kv.Value * 100.0 / totalW));
            }
        }

        int affixPoolCount = isGear ? content.Affixes.TakeableBy("gear").Count() : 0;

        // Equipped gear comparison via GearReadout.Against
        PreviewGearCompare? gearCompare = null;
        if (picked != null && isGear && gearClass != null && req.Owner != null)
        {
            try
            {
                int midExp = (lowExp + highExp) / 2;
                var lines = new List<GearLine> { new GearLine(gearClass.First, midExp) };
                if (expQ >= 2 && !string.IsNullOrEmpty(plan.GuaranteedSecondLine))
                {
                    lines.Add(new GearLine(plan.GuaranteedSecondLine, midExp));
                }
                var synth = new ItemStack(
                    picked.Id, 1, Ascended: false, EntryId: string.Empty, EntryKind: "instance",
                    Quality: expQ, OriginLocationId: string.Empty, CreatedAt: null,
                    CraftMark: plan.GuaranteedSpecialty?.Id ?? string.Empty,
                    CraftRoll: plan.GuaranteedSpecialty != null ? midExp : 0,
                    Lines: lines);

                GearReadout.Compare? cmp = GearReadout.Against(req.Owner, synth, content);
                if (cmp != null)
                {
                    var replacedNames = cmp.Replaced
                        .Select(r => UiTextHelper.ItemName(content, r.ItemId))
                        .ToList();
                    gearCompare = new PreviewGearCompare(
                        replacedNames,
                        cmp.Deltas,
                        string.IsNullOrEmpty(cmp.Error) ? null : UiTextHelper.T(cmp.Error));
                }
            }
            catch
            {
                gearCompare = null;
            }
        }

        int days = forge.DaysFor(req.Recipe.ForgeClass, Math.Max(1, plan.ResolvedTier), content.CraftModel.Bench.DaysFor);

        var warnings = new List<string>();
        if (!string.IsNullOrEmpty(plan.TargetWarning)) warnings.Add(plan.TargetWarning);
        if (plan.WastePct >= RecipePlannerService.HighWastePct) warnings.Add(RecipePlannerService.WasteWarning(plan.WastePct));
        if (plan.RawTier > plan.ResolvedTier)
        {
            warnings.Add(UiTextHelper.L(
                $"材料均品 {plan.RawTier} 品，受技艺/工具封顶为 {plan.ResolvedTier} 品。",
                $"Raw material tier {plan.RawTier} capped to Tier {plan.ResolvedTier} by skill/tool."));
        }
        if (plan.BlockedProtectedItems.Count > 0)
        {
            warnings.Add(UiTextHelper.L(
                $"已保护/预留 {plan.BlockedProtectedItems.Count} 种材料未动用。",
                $"{plan.BlockedProtectedItems.Count} protected/reserved material(s) preserved."));
        }

        return new RichCraftPreview(
            IsValid: true,
            InvalidReason: string.Empty,
            OutputItemId: picked?.Id,
            OutputName: outName,
            ClassName: className,
            ResolvedTier: plan.ResolvedTier,
            RawTier: plan.RawTier,
            Units: plan.Units,
            PotencyPct: plan.PotencyPct,
            Days: days,
            MaxBatches: plan.MaxBatches,
            MaxBatchProducts: plan.MaxBatchProducts,
            IsGear: isGear,
            GuaranteedStats: guaranteedStats,
            ConsumableEffects: consumableEffects,
            QualityOdds: plan.QualityOdds,
            WastePct: plan.WastePct,
            TopPct: plan.TopPct,
            ExpectedQuality: plan.ExpectedQuality,
            RandomLineOdds: randomOdds,
            PossibleTopAffixCount: affixPoolCount,
            GearCompare: gearCompare,
            TotalBaseCost: plan.TotalBaseCost,
            ExpectedSaleStones: plan.ExpectedSaleStones,
            ExpectedNetProfit: plan.ExpectedNetProfit,
            CostPerSuccessUnit: plan.CostPerSuccessUnit,
            Score: plan.Score,
            RandomSpan: forge.RandomSpan,
            QualityBands: forge.QualityBands,
            HasCraftInsightPromotion: plan.HasCraftInsightPromotion,
            Warnings: warnings)
        {
            WearNotes = WearAdvice.For(req.World, content, req.Recipe, plan.OutputItemId, req.Commissioned, req.TargetTier)
        };
    }

    public static string BuildPillText(OptimizationPlan plan, OptimizeMode mode, IContentCatalog content)
    {
        if (mode == OptimizeMode.Vanilla)
        {
            return UiTextHelper.L("筹算: 原版", "Opt: Vanilla");
        }
        if (!plan.CanCraft)
        {
            int shortSum = plan.Missing.Sum(m => m.ShortQty);
            return shortSum > 0
                ? UiTextHelper.L($"预览: 缺{shortSum}料", $"Preview: Short {shortSum}")
                : UiTextHelper.L("预览: 材料不足", "Preview: Short");
        }

        string tierPart = plan.ResolvedTier > 0 ? $" {UiTextHelper.TierName(plan.ResolvedTier)}" : "";
        string qualPart = plan.QualityOdds.Count > 0 ? $" · {(plan.WastePct >= RecipePlannerService.HighWastePct ? UiTextHelper.L($"废{plan.WastePct:0}%", $"Waste {plan.WastePct:0}%") : UiTextHelper.L($"顶{plan.TopPct:0}%", $"Top {plan.TopPct:0}%"))}" : "";
        string batchPart = plan.MaxBatches > 0 ? $" · ×{plan.MaxBatches}" : "";
        return UiTextHelper.L($"预览:{tierPart}{qualPart}{batchPart}", $"Preview:{tierPart}{qualPart}{batchPart}");
    }

    public static string BuildTooltip(
        OptimizationPlan plan,
        OptimizeMode mode,
        IContentCatalog content,
        ForgeModelDefinition forge,
        CraftingRecipeDefinition recipe,
        OptimizationRequest? req = null,
        OptimizationPlan? placedPlan = null)
    {
        var lb = new UiTextHelper.LedgerBuilder(24);

        if (ModConfig.Current.ShowPlacedPreviewCard && placedPlan != null && placedPlan.Inputs.Count > 0)
        {
            lb.Group(UiTextHelper.L("当前已放材料预览", "Placed Tray Preview"));
            if (placedPlan.CanCraft)
            {
                string pOut = !string.IsNullOrEmpty(placedPlan.OutputItemId)
                    ? UiTextHelper.ItemName(content, placedPlan.OutputItemId)
                    : UiTextHelper.T(recipe.DisplayName);
                lb.Row(TooltipLedger.Tone.Gain, UiTextHelper.L("当前成品", "Placed Output"),
                    $"{UiTextHelper.TierName(placedPlan.ResolvedTier)} {pOut}" + (placedPlan.Units > 1 ? $" ×{placedPlan.Units}" : ""));
                if (placedPlan.QualityOdds.Count > 0)
                {
                    lb.Row(TooltipLedger.Tone.Plain, UiTextHelper.L("当前成色", "Placed Quality"),
                        UiTextHelper.L($"顶{placedPlan.TopPct:0}% · 均{(placedPlan.ExpectedQuality):0.0} · 废{placedPlan.WastePct:0.#}%",
                            $"Top {placedPlan.TopPct:0}% · Avg {placedPlan.ExpectedQuality:0.0} · Waste {placedPlan.WastePct:0.#}%"));
                }
            }
            else
            {
                string reason = placedPlan.Missing.FirstOrDefault()?.Reason ?? UiTextHelper.L("未凑齐一炉", "Incomplete tray");
                lb.Row(TooltipLedger.Tone.Loss, UiTextHelper.L("当前状态", "Placed Status"), reason);
            }
        }

        if (!plan.CanCraft)
        {
            lb.Group(UiTextHelper.L($"筹算方案（{UiTextHelper.ModeName(mode)}）— 无法起炼", $"Optimizer ({UiTextHelper.ModeName(mode)}) — Short"));
            foreach (MissingRequirement m in plan.Missing)
            {
                string tierTxt = m.Tier > 0 ? $" ({UiTextHelper.TierName(m.Tier)}+)" : "";
                string protNote = m.BlockedByProtection
                    ? UiTextHelper.L(" [受保护/预留]", " [protected]")
                    : "";
                lb.Row(TooltipLedger.Tone.Loss, UiTextHelper.T(m.Role) + tierTxt,
                    !string.IsNullOrEmpty(m.Reason) ? m.Reason : UiTextHelper.L($"缺 ×{m.ShortQty}{protNote}", $"Need ×{m.ShortQty}{protNote}"));
            }
            if (!string.IsNullOrEmpty(plan.TargetWarning))
            {
                lb.Tail(plan.TargetWarning);
            }
            return lb.Build();
        }

        lb.Group(UiTextHelper.L($"筹算方案（{UiTextHelper.ModeName(mode)}）", $"Proposed Plan ({UiTextHelper.ModeName(mode)})"));
        string outName = !string.IsNullOrEmpty(plan.OutputItemId)
            ? UiTextHelper.ItemName(content, plan.OutputItemId)
            : UiTextHelper.T(recipe.DisplayName);
        string yieldTxt = plan.Units > 1 ? $" ×{plan.Units}" : "";
        lb.Row(TooltipLedger.Tone.Gain, UiTextHelper.L("成品", "Output"),
            $"{UiTextHelper.TierName(plan.ResolvedTier)} {outName}{yieldTxt}");

        int saved = plan.VanillaBaseCost - plan.TotalBaseCost;
        string costVal = saved > 0
            ? UiTextHelper.L($"{plan.TotalBaseCost} 估值（较原版省 {saved}）", $"{plan.TotalBaseCost} val (saves {saved})")
            : UiTextHelper.L($"{plan.TotalBaseCost} 估值", $"{plan.TotalBaseCost} val");
        lb.Row(saved > 0 ? TooltipLedger.Tone.Gain : TooltipLedger.Tone.Plain,
            UiTextHelper.L("用料估值", "Input Value"), costVal);

        if (ModConfig.Current.ShowProfitEstimate && plan.ExpectedSaleStones > 0)
        {
            lb.Row(plan.ExpectedNetProfit >= 0 ? TooltipLedger.Tone.Gain : TooltipLedger.Tone.Loss,
                UiTextHelper.L("期望收益", "Est. Profit"),
                $"{(plan.ExpectedNetProfit >= 0 ? "+" : "")}{plan.ExpectedNetProfit:0} ({UiTextHelper.L("售价", "Sell")} {plan.ExpectedSaleStones:0})");
        }

        if (plan.MaxBatches > 0)
        {
            lb.Row(TooltipLedger.Tone.Plain, UiTextHelper.L("可炼炉数", "Craftable"),
                UiTextHelper.L($"{plan.MaxBatches} 炉（共 {plan.MaxBatchProducts} 件）", $"{plan.MaxBatches} batch ({plan.MaxBatchProducts} units)"));
        }

        if (!string.IsNullOrEmpty(plan.GuaranteedSecondLine))
        {
            lb.Row(TooltipLedger.Tone.Gain, UiTextHelper.L("必定第二条", "Guaranteed Line 2"),
                UiTextHelper.StatName(plan.GuaranteedSecondLine));
        }

        if (plan.GuaranteedSpecialty != null)
        {
            lb.Row(TooltipLedger.Tone.Gain, UiTextHelper.L("必定地域前缀", "Regional Prefix"),
                $"「{UiTextHelper.T(plan.GuaranteedSpecialty.Origin)}·{UiTextHelper.T(plan.GuaranteedSpecialty.Name)}」({UiTextHelper.StatName(plan.GuaranteedSpecialty.Stat)})");
        }

        if (plan.QualityOdds.Count > 0)
        {
            string insightTag = plan.HasCraftInsightPromotion ? UiTextHelper.L("（匠心+1）", " (+1 Insight)") : "";
            lb.Group(UiTextHelper.L($"成色概率{insightTag}", $"Quality Odds{insightTag}"));
            foreach (var kv in plan.QualityOdds.OrderBy(k => k.Key))
            {
                string qName = UiTextHelper.QualityName(content, kv.Key);
                var tone = kv.Key == ForgeRules.Waste ? TooltipLedger.Tone.Loss
                    : kv.Key >= 3 ? TooltipLedger.Tone.Gain : TooltipLedger.Tone.Plain;
                lb.Row(tone, qName, $"{kv.Value:0.#}%");
            }
        }

        if (!string.IsNullOrEmpty(plan.TargetWarning))
        {
            lb.Tail(plan.TargetWarning);
        }
        else
        {
            lb.Tail(UiTextHelper.L("点击打开完整预览与模式对比", "Click for full preview & mode compare"));
        }

        return lb.Build();
    }

    private static string FormatStatRange(string stat, GearLinesDefinition gearLines, int tier, int lowRoll, int highRoll)
    {
        double vLow = gearLines.LineAmount(stat, tier, lowRoll);
        double vHigh = gearLines.LineAmount(stat, tier, highRoll);
        return FormatAmountRange(stat, vLow, vHigh);
    }

    private static string FormatAmountRange(string stat, double low, double high)
    {
        bool isPct = stat is "crit" or "crit_damage" or "lifesteal" or "status_resist";
        if (Math.Abs(high - low) < 0.05)
        {
            return isPct ? $"{low:0.#}%" : $"{low:0.#}";
        }
        return isPct ? $"{low:0.#}%~{high:0.#}%" : $"{low:0.#}~{high:0.#}";
    }

    private static string FormatEffectValue(EffectDefinition eff)
    {
        if (eff.Amount != 0 && eff.AmountPct != 0)
        {
            return $"{eff.Amount} ({eff.AmountPct:0.#}%)";
        }
        if (eff.Amount != 0) return eff.Amount.ToString();
        if (eff.AmountPct != 0) return $"{eff.AmountPct:0.#}%";
        return eff.DurationDays > 0 ? UiTextHelper.L($"{eff.DurationDays} 日", $"{eff.DurationDays}d") : "-";
    }

    public static string StatLabel(string statKey) => UiTextHelper.StatName(statKey);
}
