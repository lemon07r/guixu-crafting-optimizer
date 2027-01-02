using System;
using System.Linq;
using System.Reflection;
using Godot;
using Xgame.GodotPresentation.Ui;

namespace CraftingOptimizer;

// Workshop ships one DLL to every game branch. Game members that an older branch lacks are used only through here.
internal static class GameCompat
{
    private static readonly MethodInfo? GoldenMethod = typeof(InkSkin).GetMethods().FirstOrDefault(m =>
        m.Name == "Golden" && m.GetParameters() is { Length: > 0 } p && p[0].ParameterType == typeof(Button) && p.Skip(1).All(x => x.HasDefaultValue));

    private static readonly PropertyInfo? SkipPillFireProperty = typeof(UiPreferences).GetProperty("SkipPillFire");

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
