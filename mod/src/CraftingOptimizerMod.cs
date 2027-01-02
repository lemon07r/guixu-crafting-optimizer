using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Godot;
using HarmonyLib;
using Xgame.GodotPresentation.Bootstrap;
using Xgame.GodotPresentation.Navigation;
using Xgame.GodotPresentation.Ui;
using Xgame.Infrastructure.Modding;

namespace CraftingOptimizer;

public sealed class CraftingOptimizerMod
{
    public readonly record struct HotkeyBinding(Key Key, bool Ctrl, bool Shift, bool Alt, string Label);

    private static readonly HotkeyBinding DefaultMainHotkey = new(Key.F6, false, false, false, "F6");
    private static readonly HotkeyBinding DefaultSourceHotkey = new(Key.F9, false, false, false, "F9");

    private static Harmony? _harmony;
    private static string _cachedMainSpec = string.Empty;
    private static HotkeyBinding _cachedMain = DefaultMainHotkey;
    private static string _cachedSourceSpec = string.Empty;
    private static HotkeyBinding _cachedSource = DefaultSourceHotkey;
    private static bool _wasMainPressed;
    private static bool _wasSourcePressed;
    private static bool _swallowRightRelease;

    private static readonly AccessTools.FieldRef<GameBootstrap, ScreenRouter?>? BootstrapRouterRef =
        PatchUtil.SafeFieldRef<GameBootstrap, ScreenRouter?>("_screenRouter");

    [ModInitializer]
    public static void Init()
    {
        string modRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? ".", ".."));
        ModConfig.Load(modRoot);
        _cachedMain = ParseHotkey(ModConfig.Current.Hotkey, DefaultMainHotkey);
        _cachedMainSpec = ModConfig.Current.Hotkey ?? "";
        _cachedSource = ParseHotkey(ModConfig.Current.SourceHotkey, DefaultSourceHotkey);
        _cachedSourceSpec = ModConfig.Current.SourceHotkey ?? "";

        _harmony = new Harmony("crafting.optimizer");
        GuixuModShared.OldGameNotice.Install(_harmony, modRoot);
        CraftingUiPatches.Apply(_harmony);

        PatchUtil.TryPatch(_harmony,
            AccessTools.Method(typeof(GameBootstrap), "_Process"),
            typeof(CraftingOptimizerMod), postfix: nameof(OnBootstrapProcess));

        PatchUtil.TryPatch(_harmony,
            AccessTools.Method(typeof(RightClickBack), nameof(RightClickBack._Input), new[] { typeof(InputEvent) }),
            typeof(CraftingOptimizerMod), prefix: nameof(BeforeRightClickBackInput));

        PatchUtil.TryPatch(_harmony,
            AccessTools.Method(typeof(ScreenRouter), nameof(ScreenRouter.Navigate), new[] { typeof(ScreenId) }),
            typeof(CraftingOptimizerMod), prefix: nameof(BeforeScreenNavigate));

        Console.WriteLine("GUIXU_CRAFTING_OPT_READY: crafting.optimizer");
    }

    public static string MainHotkeyLabel => GetActiveMainHotkey().Label;
    public static string SourceHotkeyLabel => GetActiveSourceHotkey().Label;

    public static HotkeyBinding ParseHotkey(string? raw, HotkeyBinding fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        bool ctrl = false, shift = false, alt = false;
        Key key = Key.None;
        foreach (string part in raw.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase)
                || part.Equals("Control", StringComparison.OrdinalIgnoreCase)
                || part.Equals("Meta", StringComparison.OrdinalIgnoreCase)
                || part.Equals("Cmd", StringComparison.OrdinalIgnoreCase)
                || part.Equals("Super", StringComparison.OrdinalIgnoreCase))
            {
                ctrl = true;
                continue;
            }
            if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase))
            {
                shift = true;
                continue;
            }
            if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase))
            {
                alt = true;
                continue;
            }
            if (key != Key.None) return fallback;
            if (int.TryParse(part, out _)
                || !Enum.TryParse<Key>(part, ignoreCase: true, out Key parsed)
                || parsed == Key.None
                || !Enum.IsDefined(parsed))
            {
                return fallback;
            }
            key = parsed;
        }
        if (key == Key.None) return fallback;

        var parts = new List<string>(4);
        if (ctrl) parts.Add("Ctrl");
        if (shift) parts.Add("Shift");
        if (alt) parts.Add("Alt");
        parts.Add(key.ToString());
        return new HotkeyBinding(key, ctrl, shift, alt, string.Join("+", parts));
    }

    private static HotkeyBinding GetActiveMainHotkey()
    {
        string spec = ModConfig.Current.Hotkey ?? "";
        if (!string.Equals(_cachedMainSpec, spec, StringComparison.Ordinal))
        {
            _cachedMain = ParseHotkey(spec, DefaultMainHotkey);
            _cachedMainSpec = spec;
        }
        return _cachedMain;
    }

    private static HotkeyBinding GetActiveSourceHotkey()
    {
        string spec = ModConfig.Current.SourceHotkey ?? "";
        if (!string.Equals(_cachedSourceSpec, spec, StringComparison.Ordinal))
        {
            _cachedSource = ParseHotkey(spec, DefaultSourceHotkey);
            _cachedSourceSpec = spec;
        }
        return _cachedSource;
    }

    private static bool IsChordPressed(HotkeyBinding hk, bool textFocused)
    {
        if (textFocused && !hk.Ctrl && !hk.Alt) return false;
        bool ctrlOrMeta = Input.IsKeyPressed(Key.Ctrl) || Input.IsKeyPressed(Key.Meta);
        bool shift = Input.IsKeyPressed(Key.Shift);
        bool alt = Input.IsKeyPressed(Key.Alt);
        return Input.IsKeyPressed(hk.Key)
            && ctrlOrMeta == hk.Ctrl
            && shift == hk.Shift
            && alt == hk.Alt;
    }

    private static void OnBootstrapProcess(GameBootstrap __instance, double delta)
    {
        try
        {
            Control? focused = __instance.GetViewport()?.GuiGetFocusOwner();
            bool textFocused = focused is LineEdit or TextEdit;

            HotkeyBinding mainHk = GetActiveMainHotkey();
            bool mainPressed = IsChordPressed(mainHk, textFocused);
            if (mainPressed && !_wasMainPressed)
            {
                ScreenContext? ctx = BootstrapRouterRef?.Invoke(__instance)?.Context;
                OptimizerPanel.Toggle(__instance, ctx?.GetActiveWorld(), ctx?.Content);
            }
            _wasMainPressed = mainPressed;

            if (ModConfig.Current.Enabled && ModConfig.Current.EnableHoveredItemSourceHotkey)
            {
                HotkeyBinding srcHk = GetActiveSourceHotkey();
                bool srcPressed = IsChordPressed(srcHk, textFocused);
                if (srcPressed && !_wasSourcePressed)
                {
                    string? itemId = CraftingUiPatches.GetHoveredItemId();
                    if (string.IsNullOrEmpty(itemId))
                    {
                        if (SourcingModal.IsOpen)
                        {
                            SourcingModal.Hide();
                        }
                    }
                    else if (SourcingModal.IsOpen && string.Equals(SourcingModal.ActiveSingleItemId, itemId, StringComparison.Ordinal))
                    {
                        SourcingModal.Hide();
                    }
                    else
                    {
                        ScreenContext? ctx = BootstrapRouterRef?.Invoke(__instance)?.Context;
                        var world = ctx?.GetActiveWorld();
                        if (world != null && ctx != null && ctx.Content.Items.Find(itemId) != null)
                        {
                            var sum = MaterialSourcingService.BuildSingleItemSummary(world, ctx.Content, itemId, 0, ModConfig.Current.SourcingSortMode);
                            SourcingModal.Show(__instance, world, ctx.Content, sum, null,
                                s => MaterialSourcingService.BuildSingleItemSummary(world, ctx.Content, itemId, 0, s));
                        }
                    }
                }
                _wasSourcePressed = srcPressed;
            }
            else
            {
                _wasSourcePressed = false;
            }
        }
        catch { }
    }

    internal static bool IsAnyModalOpen() =>
        PlannerModal.IsOpen || PreviewModal.IsOpen || SourcingModal.IsOpen || OptimizerPanel.IsOpen;

    internal static bool CloseTopmostModal()
    {
        if (PlannerModal.IsOpen) { PlannerModal.Hide(); return true; }
        if (PreviewModal.IsOpen) { PreviewModal.Hide(); return true; }
        if (SourcingModal.IsOpen) { SourcingModal.Hide(); return true; }
        if (OptimizerPanel.IsOpen) { OptimizerPanel.Hide(); return true; }
        return false;
    }

    internal static void CloseAllModals()
    {
        PlannerModal.Hide();
        PreviewModal.Hide();
        SourcingModal.Hide();
        OptimizerPanel.Hide();
        _swallowRightRelease = false;
    }

    private static bool BeforeRightClickBackInput(RightClickBack __instance, InputEvent __0)
    {
        if (_swallowRightRelease && __0 is InputEventMouseButton { ButtonIndex: MouseButton.Right, Pressed: false })
        {
            _swallowRightRelease = false;
            __instance.GetViewport()?.SetInputAsHandled();
            return false;
        }
        if (!IsAnyModalOpen()) return true;

        if (__0 is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape })
        {
            CloseTopmostModal();
            __instance.GetViewport()?.SetInputAsHandled();
            return false;
        }
        if (__0 is InputEventMouseButton { ButtonIndex: MouseButton.Right, Pressed: true }
            && UiPreferences.Current.RightClickBack)
        {
            CloseTopmostModal();
            _swallowRightRelease = true;
            __instance.GetViewport()?.SetInputAsHandled();
            return false;
        }
        return true;
    }

    private static void BeforeScreenNavigate() => CloseAllModals();
}
