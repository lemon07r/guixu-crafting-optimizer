using System;
using System.Collections.Generic;
using System.Linq;
using Xgame.Application.Contracts;
using Xgame.Domain.Content;
using Xgame.Domain.World;
using Xgame.GodotPresentation.Ui;

namespace CraftingOptimizer;

public static class CraftPreviewBuilder
{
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
                ? UiTextHelper.L($"筹算: 缺{shortSum}料", $"Opt: -{shortSum} mats")
                : UiTextHelper.L("筹算: 材料不足", "Opt: Missing mats");
        }

        string modeLabel = UiTextHelper.ModeName(mode);
        string tierPart = plan.ResolvedTier > 0 ? $" {UiTextHelper.TierName(plan.ResolvedTier)}" : "";
        string qualPart = plan.QualityOdds.Count > 0 ? $" · {UiTextHelper.L($"顶{plan.TopPct:0}%", $"Top {plan.TopPct:0}%")}" : "";
        int saved = plan.VanillaBaseCost - plan.TotalBaseCost;
        string savePart = saved > 0
            ? $" · {UiTextHelper.L($"省{saved}值", $"-{saved} val")}"
            : "";
        return $"{modeLabel}{tierPart}{qualPart}{savePart}";
    }

    public static string BuildTooltip(
        OptimizationPlan plan,
        OptimizeMode mode,
        IContentCatalog content,
        ForgeModelDefinition forge,
        CraftingRecipeDefinition recipe)
    {
        var lb = new UiTextHelper.LedgerBuilder(22);

        if (!plan.CanCraft)
        {
            lb.Group(UiTextHelper.L("炼制筹算 — 无法起炼", "Crafting Optimizer — Missing Materials"));
            foreach (MissingRequirement m in plan.Missing)
            {
                string tierTxt = m.Tier > 0 ? $" ({UiTextHelper.TierName(m.Tier)}+)" : "";
                string protNote = m.BlockedByProtection
                    ? UiTextHelper.L(" [受材料保护限制]", " [blocked by protection]")
                    : "";
                lb.Row(TooltipLedger.Tone.Loss, UiTextHelper.T(m.Role) + tierTxt,
                    UiTextHelper.L($"缺 ×{m.ShortQty}{protNote}", $"Need ×{m.ShortQty}{protNote}"));
            }
            if (plan.BlockedProtectedItems.Count > 0)
            {
                string names = string.Join(", ", plan.BlockedProtectedItems.Take(4).Select(id => UiTextHelper.ItemName(content, id)));
                lb.Tail(UiTextHelper.L($"已保护未动用：{names}", $"Protected: {names}"));
            }
            return lb.Build();
        }

        // ── Guaranteed Outcomes ──
        lb.Group(UiTextHelper.L("必定结果（已确认）", "Guaranteed Outcomes"));
        string outName = !string.IsNullOrEmpty(plan.OutputItemId)
            ? UiTextHelper.ItemName(content, plan.OutputItemId)
            : UiTextHelper.T(recipe.DisplayName);
        string yieldTxt = plan.Units > 1 ? $" ×{plan.Units}" : "";
        string tierCapNote = plan.RawTier > plan.ResolvedTier
            ? UiTextHelper.L($" (原{plan.RawTier}品→受技艺/丹方封顶)", $" (raw T{plan.RawTier} capped)")
            : "";
        lb.Row(TooltipLedger.Tone.Gain, UiTextHelper.L("成品", "Output"),
            $"{UiTextHelper.TierName(plan.ResolvedTier)} {outName}{yieldTxt}{tierCapNote}");

        int saved = plan.VanillaBaseCost - plan.TotalBaseCost;
        string costVal = saved > 0
            ? UiTextHelper.L($"{plan.TotalBaseCost} 灵石估值（较原版省 {saved}）", $"{plan.TotalBaseCost} val (saves {saved} vs vanilla)")
            : UiTextHelper.L($"{plan.TotalBaseCost} 灵石估值", $"{plan.TotalBaseCost} base val");
        lb.Row(saved > 0 ? TooltipLedger.Tone.Gain : TooltipLedger.Tone.Plain,
            UiTextHelper.L("用料估值", "Material Cost"), costVal);

        if (plan.Score is ForgeScore sc)
        {
            lb.Row(TooltipLedger.Tone.Plain, UiTextHelper.L("成色总分", "Forge Score"),
                $"{sc.Total} (料{sc.Input}+技{sc.Skill}+资{sc.Aptitude}+奇{sc.Wonder}+跨{sc.TierOver}+根{sc.Affinity}+辅{sc.Aid}+稀{sc.Rare})");

            // Distance to next threshold
            int nextBand = forge.QualityBands.FirstOrDefault(b => b - forge.RandomSpan > sc.Total && b > sc.Total);
            int lockTop = forge.QualityBands.LastOrDefault() + forge.RandomSpan;
            if (sc.Total >= lockTop)
            {
                lb.Row(TooltipLedger.Tone.Gain, UiTextHelper.L("成色锁定", "Quality Lock"),
                    UiTextHelper.L("100% 顶阶（再加料无收益）", "100% Top (saturated)"));
            }
            else if (plan.WastePct <= 0)
            {
                lb.Row(TooltipLedger.Tone.Gain, UiTextHelper.L("废品风险", "Waste Risk"), "0%");
            }
        }

        if (plan.PotencyPct > 0)
        {
            lb.Row(TooltipLedger.Tone.Gain, UiTextHelper.L("加料威力", "Extra Potency"), $"+{plan.PotencyPct}%");
        }

        if (!string.IsNullOrEmpty(plan.GuaranteedSecondLine))
        {
            lb.Row(TooltipLedger.Tone.Gain, UiTextHelper.L("必定副词条 (>50%)", "Guaranteed Line 2 (>50%)"),
                StatLabel(plan.GuaranteedSecondLine));
        }

        if (plan.GuaranteedSpecialty != null)
        {
            lb.Row(TooltipLedger.Tone.Gain, UiTextHelper.L("必定地域前缀 (>50%)", "Guaranteed Regional Prefix"),
                $"「{UiTextHelper.T(plan.GuaranteedSpecialty.Origin)}·{UiTextHelper.T(plan.GuaranteedSpecialty.Name)}」({StatLabel(plan.GuaranteedSpecialty.Stat)})");
        }

        // ── Random / Probabilistic Outcomes ──
        if (plan.QualityOdds.Count > 0)
        {
            string insightTag = plan.HasCraftInsightPromotion
                ? UiTextHelper.L("（已计匠心+1档）", " (incl. Craft Insight +1)")
                : "";
            lb.Group(UiTextHelper.L($"随机概率分布{insightTag}", $"Random Roll Odds{insightTag}"));
            foreach (var kv in plan.QualityOdds.OrderBy(k => k.Key))
            {
                string qName = kv.Key == ForgeRules.Waste
                    ? UiTextHelper.L("废品", "Waste")
                    : UiTextHelper.T(content.ItemQuality.NameOf(kv.Key));
                var tone = kv.Key == ForgeRules.Waste ? TooltipLedger.Tone.Loss
                    : kv.Key >= 3 ? TooltipLedger.Tone.Gain : TooltipLedger.Tone.Plain;
                lb.Row(tone, qName, $"{kv.Value:0.#}%");
            }
        }

        if (plan.StatWeights.Count > 0)
        {
            int totalW = Math.Max(1, plan.StatWeights.Values.Sum());
            var topStats = plan.StatWeights
                .Where(kv => kv.Value > 1)
                .OrderByDescending(kv => kv.Value)
                .Take(3)
                .Select(kv => $"{StatLabel(kv.Key)} {kv.Value * 100.0 / totalW:0.#}%")
                .ToList();
            if (topStats.Count > 0)
            {
                lb.Row(TooltipLedger.Tone.Plain,
                    UiTextHelper.L("高权重随机词条", "Top Random Line Odds"),
                    string.Join(" · ", topStats));
            }
        }

        if (plan.BlockedProtectedItems.Count > 0)
        {
            lb.Tail(UiTextHelper.L(
                $"已保护 {plan.BlockedProtectedItems.Count} 种珍稀/锁定材料（F6 可调）",
                $"{plan.BlockedProtectedItems.Count} protected material(s) preserved (F6)"));
        }

        return lb.Build();
    }

    public static string StatLabel(string statKey) => statKey switch
    {
        "max_vitality" => UiTextHelper.L("气血", "Vitality"),
        "attack_power" => UiTextHelper.L("杀伐", "Might"),
        "spell_attack" => UiTextHelper.L("道法", "Dao"),
        "defense" => UiTextHelper.L("护体", "Defense"),
        "spell_defense" => UiTextHelper.L("法抗", "Spell Def"),
        "swiftness" => UiTextHelper.L("遁速", "Swiftness"),
        "crit_chance" => UiTextHelper.L("会心", "Crit"),
        "crit_damage" => UiTextHelper.L("爆伤", "Crit Dmg"),
        "lifesteal" => UiTextHelper.L("吸血", "Lifesteal"),
        "status_resist" => UiTextHelper.L("抗性", "Resist"),
        "control_capacity" => UiTextHelper.L("念力", "Mind"),
        "mana" => UiTextHelper.L("灵力", "Mana"),
        _ => statKey
    };
}
