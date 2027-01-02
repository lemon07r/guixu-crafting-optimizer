using System;
using System.Collections.Generic;
using System.Linq;
using Xgame.Application.Contracts;
using Xgame.Application.Crafting;
using Xgame.Application.Items;
using Xgame.Domain.Content;
using Xgame.Domain.World;

namespace CraftingOptimizer;

/// <summary>
/// Whether the player could wear the result now, by the game's own over-grade rule, and the upgrade route around it.
/// Kept apart because older branches may lack these types, and there only this class may fail to load.
/// </summary>
internal static class WearAdvice
{
    /// <summary>Empty for anything that is not worn gear. The goal is the grade the player asked for, 0 when only the result counts.</summary>
    public static IReadOnlyList<string> For(
        WorldSnapshot? world, IContentCatalog content, CraftingRecipeDefinition recipe, string? itemId, bool commissioned, int goalTier = 0)
    {
        if (world == null || string.IsNullOrEmpty(itemId)) return Array.Empty<string>();
        try
        {
            return Lines(world, content, recipe, itemId, commissioned, goalTier);
        }
        catch (Exception ex) when (ex is TypeLoadException or MissingMemberException)
        {
            return Array.Empty<string>();
        }
    }

    private static IReadOnlyList<string> Lines(
        WorldSnapshot world, IContentCatalog content, CraftingRecipeDefinition recipe, string itemId, bool commissioned, int goalTier)
    {
        GearLinesDefinition gear = content.CombatModel.Gear ?? GearLinesDefinition.Empty;
        if (content.Items.Find(itemId) is not { } item || gear.ClassOf(item) == null) return Array.Empty<string>();

        WorldCharacter player = world.PlayerCharacter;
        ItemStack Piece(int tier, bool own) => new ItemStack(itemId, 1, EntryId: "wear_check", EntryKind: "instance") with
        {
            NatalTier = tier,
            Provenance = own ? new[] { new ItemProvenanceStep(ItemProvenanceStep.Crafted, string.Empty, world.CurrentDate, player.PersonId) } : null
        };
        OvertierVerdict Verdict(int tier, bool own) => OvertierGearRules.VerdictOf(player, Piece(tier, own), content.Items, content.CultivationModel);

        var lines = new List<string>();
        int made = Math.Max(1, item.Tier);
        OvertierVerdict own = Verdict(made, true), hired = Verdict(made, false);
        lines.Add(own == hired
            ? UiTextHelper.L("穿戴：", "Wear: ") + Text(own)
            : UiTextHelper.L("穿戴：自制", "Wear: self-made ") + Text(own) + UiTextHelper.L("；委托", "; commissioned ") + Text(hired));

        // All Catalog plans with a skill the player may not have, so ask for the real one. Books go by product, not by recipe.
        int books = new CraftingService(content).RecipeCapOf(player, recipe, item);
        int reachable = Math.Max(1, Math.Min(player.TierOf(recipe.CraftDiscipline), books));
        int goal = Math.Max(made, goalTier);
        if (goal >= 2 && goal <= content.CraftModel.Commissioning.MaxTier && content.CraftModel.Refine is { } refine
            && Verdict(goal, true) == OvertierVerdict.Free && Verdict(goal, false) != OvertierVerdict.Free
            && (commissioned || reachable < goal)
            && GearRefineRules.Refinable(Piece(1, true), item, gear)
            && new CraftingService(content).RecipeProducts(recipe).Any(p => Math.Max(1, p.Tier) == 1))
        {
            int[] steps = Enumerable.Range(2, goal - 1).ToArray();
            int stones = steps.Sum(content.Engravings.FeeFor);
            string pieces = string.Join(" + ", steps.Select(t => $"{UiTextHelper.TierName(t)} ×{refine.TierUpPiecesFor(t)}"));
            bool sure = steps.All(t => refine.TierUpBasePct(t) >= 100);
            lines.Add(UiTextHelper.L(
                $"升品路线：自制 1 品，再请炼器坊升到 {goal} 品，做好就能穿。升品共 {stones} 灵石，用料 {pieces}，{(sure ? "必成" : "可能失败")}，成色每次降一档（最低档不再降；每次加一件与新品阶相同的天材地宝则不降）。{(books == 0 ? "自制需先习得图纸。" : "")}",
                $"Upgrade route: make Tier 1 yourself, then pay a forge to upgrade it to Tier {goal}; you can wear it at once. Upgrades: {stones} stones, materials {pieces}, {(sure ? "always succeed" : "may fail")}, quality drops one step each time, never below the lowest; adding a Wonder of the new tier keeps it.{(books == 0 ? " You need the recipe first." : "")}"));
        }
        return lines;
    }

    private static string Text(OvertierVerdict verdict) => verdict switch
    {
        OvertierVerdict.Free => UiTextHelper.L("现在就能穿", "wearable now"),
        OvertierVerdict.NeedsRefining => UiTextHelper.L($"需先炼化 {OvertierGearRules.RefineDays} 日", $"needs {OvertierGearRules.RefineDays} days of refining"),
        OvertierVerdict.ArraysShort => UiTextHelper.L("阵法品阶不够，暂不能炼化", "cannot be refined until your Formation skill matches its grade"),
        _ => UiTextHelper.L("穿不上（高出两个境界）", "sealed (two realms above you)")
    };
}
