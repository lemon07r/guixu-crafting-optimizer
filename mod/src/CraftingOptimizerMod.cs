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
    private static bool _wasF8Pressed;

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

            if (ModConfig.Current.Enabled && ModConfig.Current.EnableHoveredItemSourceHotkey && Input.IsKeyPressed(Key.F8))
            {
                if (_wasF8Pressed) return;
                _wasF8Pressed = true;

                Viewport? vp = __instance.GetViewport();
                Control? focused = vp?.GuiGetFocusOwner();
                if (focused is LineEdit or TextEdit) return;

                string? itemId = CraftingUiPatches.GetHoveredItemId();
                ScreenContext? ctx = BootstrapRouterRef?.Invoke(__instance)?.Context;
                var world = ctx?.GetActiveWorld();
                if (!string.IsNullOrEmpty(itemId) && world != null && ctx != null && ctx.Content.Items.Find(itemId) != null)
                {
                    var sum = MaterialSourcingService.BuildSingleItemSummary(world, ctx.Content, itemId, 0, ModConfig.Current.SourcingSortMode);
                    SourcingModal.Show(__instance, world, ctx.Content, sum, null,
                        s => MaterialSourcingService.BuildSingleItemSummary(world, ctx.Content, itemId, 0, s));
                }
            }
            else
            {
                _wasF8Pressed = false;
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
