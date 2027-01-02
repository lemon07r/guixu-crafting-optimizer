using System;
using System.Collections.Generic;
using System.Linq;
using Xgame.Application.Contracts;
using Xgame.Application.Crafting;
using Xgame.Application.Items;
using Xgame.Domain.Content;
using Xgame.Domain.World;

namespace CraftingOptimizer;

/// <summary>Lays a plan out as a full tray and asks the game whether it would start, without touching the room.</summary>
public static class TrayBuilder
{
    public static (IReadOnlyList<(string ItemId, int Quantity)?>? Tray, string Refusal) Build(
        WorldSnapshot world,
        IContentCatalog content,
        string facilitySlotId,
        CraftingRecipeDefinition recipe,
        IReadOnlyList<(string ItemId, int Quantity)> inputs,
        int capacity,
        CraftToolChoice? tool,
        bool commissioned,
        string? pick,
        IReadOnlyList<(string ItemId, int Quantity)> placedNow,
        OptimizeMode mode)
    {
        ForgeModelDefinition forge = content.CraftModel.ForgeOf(recipe.CraftDiscipline) ?? content.CraftModel.ForgeRules;
        var tray = ForgeRules.ArrangeTray(ForgeRules.TrayRoles(forge.KindOf(recipe.ForgeClass), capacity), inputs, content.Items);
        if (tray.Sum(x => x?.Quantity ?? 0) != inputs.Sum(x => x.Quantity))
        {
            return (null, UiTextHelper.L("当前工具的料位放不下此方案。", "This plan does not fit the current tool's tray."));
        }
        var owned = new CraftingService(content).MaterialPoolAt(world, world.PlayerPersonId, world.PlayerCharacter.LocationId).Items
            .Where(s => s.Quantity > 0 && ItemOperations.CountsById(s))
            .GroupBy(s => s.ItemId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(s => s.Quantity), StringComparer.Ordinal);
        if (Restriction(content, recipe, owned, inputs, placedNow, mode) is { Length: > 0 } restricted) return (null, restricted);
        var placed = tray.Where(x => x.HasValue).Select(x => x!.Value).ToList();
        AlchemyPreparation check = new CraftingService(content).CheckWorkshop(world, world.PlayerPersonId,
            new WorkshopCraftRequest(facilitySlotId, recipe.Id, CraftingService.ForgeSelections(placed), tool, commissioned, string.IsNullOrEmpty(pick) ? null : pick));
        return check.CanStart ? (tray, string.Empty) : (null, UiTextHelper.T(check.Reason));
    }

    /// <summary>
    /// Names the first material that the player's own settings keep out of the tray now, or returns an empty string.
    /// What the player placed by hand stays allowed, as it does for Fill.
    /// </summary>
    public static string Restriction(
        IContentCatalog content,
        CraftingRecipeDefinition recipe,
        IReadOnlyDictionary<string, int> owned,
        IReadOnlyList<(string ItemId, int Quantity)> inputs,
        IReadOnlyList<(string ItemId, int Quantity)> placedNow,
        OptimizeMode mode)
    {
        ModConfig config = ModConfig.Current;
        ForgeModelDefinition forge = content.CraftModel.ForgeOf(recipe.CraftDiscipline) ?? content.CraftModel.ForgeRules;
        ForgeKindDefinition? kind = forge.KindOf(recipe.ForgeClass);
        bool optional = mode == OptimizeMode.Quality && config.AllowOptionalWondersInQuality;
        bool tierNeedsWonder = forge.WonderMinOf(recipe.ForgeClass, ForgeRules.TierOf(inputs, content.Items, forge, recipe.ForgeClass)) > 0;
        foreach (var (id, quantity) in inputs)
        {
            if (content.Items.Find(id) is not { } def) continue;
            bool allowWonder = optional || tierNeedsWonder || (kind?.SlotList.Any(s => s.Wonder && s.Accepts(def)) ?? false);
            int byHand = placedNow.Where(x => x.ItemId == id).Sum(x => x.Quantity);
            int count = owned.GetValueOrDefault(id);
            // Too little stock is for the game to report.
            if (quantity > count || quantity <= MaterialValuer.AvailableCount(def, count, byHand, allowWonder, mode, config, out _)) continue;
            string name = UiTextHelper.T(def.DisplayName);
            int reserve = config.GetReserveFor(id);
            return !config.IsProtected(id) && quantity > count - reserve
                ? UiTextHelper.L($"「{name}」设定保留 {reserve} 件，现有 {count} 件。", $"{name}: you keep {reserve} and have {count}.")
                : UiTextHelper.L($"「{name}」受珍材保护。", $"{name} is protected by your settings.");
        }
        return string.Empty;
    }
}
