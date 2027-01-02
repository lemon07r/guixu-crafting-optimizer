using System;
using System.Collections.Generic;
using System.Linq;
using Xgame.Application.Contracts;
using Xgame.Application.Modding;
using Xgame.Domain.World;

namespace CraftingOptimizer;

/// <summary>A plan's product and materials. The name is worked out when shown, so it follows the language.</summary>
public sealed record SavedPlan(string ItemId, string RecipeName, int Tier, int Units, IReadOnlyList<(string ItemId, int Quantity)> Needs)
{
    /// <summary>Every ingredient of the plan, also when Needs holds only what is short. Tells apart plans for the same product.</summary>
    public string Tray { get; init; } = string.Empty;

    public string Name(IContentCatalog content) =>
        $"{UiTextHelper.TierName(Tier)} {(ItemId.Length > 0 ? UiTextHelper.ItemName(content, ItemId) : UiTextHelper.T(RecipeName))} ×{Units}";

    public static SavedPlan Of(PlannedRecipeEntry entry, string recipeName, bool onlyShort = false) => new(
        entry.Plan.OutputItemId ?? string.Empty, recipeName, entry.Plan.ResolvedTier, entry.TotalUnits,
        entry.Ingredients.Where(i => !onlyShort || i.MissingQty > 0).Select(i => (i.ItemId, i.TotalNeed)).ToArray())
    {
        Tray = string.Join("|", entry.Ingredients.Select(i => $"{i.ItemId}:{i.TotalNeed}").Order(StringComparer.Ordinal))
    };
}

/// <summary>
/// Plans set aside for this session, so that the next plan treats their materials as taken. Nothing in the game changes.
/// The shopping list adds their needs when it is built, so the two cannot drift apart.
/// </summary>
public static class PlanReservations
{
    private static readonly List<SavedPlan> Entries = new();

    public static int Revision { get; private set; }

    public static IReadOnlyList<SavedPlan> Plans => Entries;

    public static void Add(WorldSnapshot world, SavedPlan plan)
    {
        ShoppingBasket.EnsureWorld(world);
        ShoppingBasket.Unlist(plan);
        Entries.Add(plan);
        Revision++;
    }

    public static void Release(SavedPlan plan)
    {
        int at = Entries.FindIndex(p => ReferenceEquals(p, plan));
        if (at < 0) return;
        Entries.RemoveAt(at);
        Revision++;
    }

    public static void Clear()
    {
        if (Entries.Count == 0) return;
        Entries.Clear();
        Revision++;
    }

    public static Dictionary<string, int> Taken() => Entries.SelectMany(p => p.Needs)
        .GroupBy(n => n.ItemId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Sum(n => n.Quantity), StringComparer.Ordinal);

    /// <summary>Loading a save, also an earlier one of the same world, drops the reservations and the shopping list.</summary>
    public static void WatchTimeline()
    {
        ModApi.Events.WorldLoaded += _ => ShoppingBasket.Forget();
        ModApi.Events.WorldUnloaded += _ => ShoppingBasket.Forget();
    }
}
