using System;
using System.Collections.Generic;
using System.Linq;
using Xgame.Application.Contracts;
using Xgame.Domain.World;

namespace CraftingOptimizer;

public sealed record ReservedPlan(string Name, IReadOnlyList<(string ItemId, int Quantity)> Needs);

/// <summary>
/// Plans set aside for this session, so that the next plan treats their materials as taken. Nothing in the game changes.
/// Their full needs go on the shopping list, which subtracts owned stock once.
/// </summary>
public static class PlanReservations
{
    private static Guid _worldId;
    private static readonly List<ReservedPlan> Entries = new();

    public static int Revision { get; private set; }

    public static IReadOnlyList<ReservedPlan> Plans => Entries;

    public static void EnsureWorld(WorldSnapshot world)
    {
        if (_worldId != world.WorldId) Clear();
        _worldId = world.WorldId;
    }

    public static void Add(WorldSnapshot world, string name, IEnumerable<PlannedIngredient> ingredients)
    {
        EnsureWorld(world);
        var plan = new ReservedPlan(name, ingredients.Select(i => (i.ItemId, i.TotalNeed)).ToArray());
        Entries.Add(plan);
        Revision++;
        foreach (var (id, qty) in plan.Needs) ShoppingBasket.Add(id, qty, name, world);
    }

    public static void Release(ReservedPlan plan)
    {
        if (!Entries.Remove(plan)) return;
        Revision++;
        foreach (var (id, qty) in plan.Needs) ShoppingBasket.Take(id, qty);
    }

    public static void Clear()
    {
        if (Entries.Count == 0) return;
        Entries.Clear();
        Revision++;
    }

    public static Dictionary<string, int> Taken() => Entries.SelectMany(p => p.Needs)
        .GroupBy(n => n.ItemId, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Sum(n => n.Quantity), StringComparer.Ordinal);
}
