using System;
using System.IO;
using System.Reflection;
using Godot;
using HarmonyLib;
using Xgame.GodotPresentation.Bootstrap;
using Xgame.GodotPresentation.Navigation;
using Xgame.Infrastructure.Modding;

namespace CraftingOptimizer;

public sealed class CraftingOptimizerMod
{
    private static Harmony? _harmony;
    private static Key _hotkey = Key.F6;
    private static bool _wasPressed;

    private static readonly AccessTools.FieldRef<GameBootstrap, ScreenRouter?>? BootstrapRouterRef =
        PatchUtil.SafeFieldRef<GameBootstrap, ScreenRouter?>("_screenRouter");

    [ModInitializer]
    public static void Init()
    {
        string modRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? ".", ".."));
        ModConfig.Load(modRoot);
        _hotkey = ParseHotkey(ModConfig.Current.Hotkey);

        _harmony = new Harmony("crafting.optimizer");
        CraftingUiPatches.Apply(_harmony);

        PatchUtil.TryPatch(_harmony,
            AccessTools.Method(typeof(GameBootstrap), "_Process"),
            typeof(CraftingOptimizerMod), postfix: nameof(OnBootstrapProcess));

        Console.WriteLine("GUIXU_CRAFTING_OPT_READY: crafting.optimizer");
    }

    private static void OnBootstrapProcess(GameBootstrap __instance, double delta)
    {
        try
        {
            if (Input.IsKeyPressed(_hotkey))
            {
                if (_wasPressed) return;
                _wasPressed = true;

                Viewport? vp = __instance.GetViewport();
                Control? focused = vp?.GuiGetFocusOwner();
                if (focused is LineEdit or TextEdit)
                {
                    return;
                }

                ScreenContext? ctx = BootstrapRouterRef?.Invoke(__instance)?.Context;
                OptimizerPanel.Toggle(__instance, ctx?.GetActiveWorld(), ctx?.Content);
            }
            else
            {
                _wasPressed = false;
            }
        }
        catch { }
    }

    private static Key ParseHotkey(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw) && Enum.TryParse<Key>(raw.Trim(), ignoreCase: true, out Key key))
        {
            return key;
        }
        return Key.F6;
    }
}
