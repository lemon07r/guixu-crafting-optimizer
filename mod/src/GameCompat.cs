using System;
using System.Linq;
using System.Reflection;
using Godot;
using Xgame.Application.Contracts;
using Xgame.Application.Crafting;
using Xgame.Application.World;
using Xgame.Domain.Content;
using Xgame.Domain.World;
using Xgame.GodotPresentation.Ui;

namespace CraftingOptimizer;

// Workshop ships one DLL to every game branch. Game members that an older branch lacks are used only through here.
internal static class GameCompat
{
    private static readonly MethodInfo? GoldenMethod = typeof(InkSkin).GetMethods().FirstOrDefault(m =>
        m.Name == "Golden" && m.GetParameters() is { Length: > 0 } p && p[0].ParameterType == typeof(Button) && p.Skip(1).All(x => x.HasDefaultValue));

    private static readonly PropertyInfo? SkipPillFireProperty = typeof(UiPreferences).GetProperty("SkipPillFire");

    private static readonly Type? Familiarity = typeof(CraftingService).Assembly.GetType("Xgame.Application.Cognition.ItemFamiliarity");

    private static readonly Func<WorldSnapshot, IContentCatalog, string, string, bool>? KnowsMethod =
        Familiarity?.GetMethod("Knows", new[] { typeof(WorldSnapshot), typeof(IContentCatalog), typeof(string), typeof(string) })
            ?.CreateDelegate<Func<WorldSnapshot, IContentCatalog, string, string, bool>>();

    private static readonly Func<ItemDefinition, string>? UnknownNameMethod =
        Familiarity?.GetMethod("UnknownName", new[] { typeof(ItemDefinition) })?.CreateDelegate<Func<ItemDefinition, string>>();

    // 2.3.0 refuses materials the player has not appraised. Older branches have no such rule.
    public static bool Knows(WorldSnapshot world, IContentCatalog content, string itemId) =>
        KnowsMethod?.Invoke(world, content, world.PlayerPersonId, itemId) ?? true;

    public static string UnknownName(ItemDefinition item) => UnknownNameMethod?.Invoke(item) ?? item.DisplayName;

    private static readonly Func<LocationSlotDefinition, ItemDefinition?, bool>? HidesWhenSoldOutMethod =
        typeof(MarketRules).GetMethod("HidesWhenSoldOut", new[] { typeof(LocationSlotDefinition), typeof(ItemDefinition) })
            ?.CreateDelegate<Func<LocationSlotDefinition, ItemDefinition?, bool>>();

    // Books at a large town's counters, restocked once a year.
    public static bool HidesWhenSoldOut(LocationSlotDefinition slot, ItemDefinition item) =>
        HidesWhenSoldOutMethod?.Invoke(slot, item) ?? ((slot.Pool?.HasCity ?? false) && item.Category == "book");

    // Older branches have no Fire Control at all, which reads as skipped.
    public static bool SkipPillFire => SkipPillFireProperty == null || SkipPillFireProperty.GetValue(null) is true;

    public static void Golden(Button button)
    {
        if (GoldenMethod == null)
        {
            InkSkin.VenueButton(button);
            return;
        }
        GoldenMethod.Invoke(null, GoldenMethod.GetParameters().Select((p, i) => i == 0 ? button : p.DefaultValue).ToArray());
    }
}
