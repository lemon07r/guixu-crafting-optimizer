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
    private static Key _takenKey;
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
            AccessTools.Method(typeof(RightClickBack), nameof(RightClickBack._Input), new[] { typeof(InputEvent) }),
            typeof(CraftingOptimizerMod), prefix: nameof(BeforeRightClickBackInput));

        PatchUtil.TryPatch(_harmony,
            AccessTools.Method(typeof(ScreenRouter), nameof(ScreenRouter.Navigate), new[] { typeof(ScreenId) }),
            typeof(CraftingOptimizerMod), prefix: nameof(BeforeScreenNavigate));

        try
        {
            PlanReservations.WatchTimeline();
        }
        catch (Exception ex)
        {
            Console.WriteLine("GUIXU_CRAFTING_OPT_TIMELINE_ERR: " + ex.Message);
        }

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

    internal static bool Matches(HotkeyBinding hk, Key key, bool ctrl, bool shift, bool alt, bool textFocused) =>
        key == hk.Key && ctrl == hk.Ctrl && shift == hk.Shift && alt == hk.Alt && (!textFocused || hk.Ctrl || hk.Alt);

    internal enum SourceKeyAction { LeaveToGame, Open, Close, Ignore }

    /// <summary>What the source key does. Anything but LeaveToGame must keep the press from the game, whose quick load is F9 too.</summary>
    internal static SourceKeyAction DecideSourceKey(bool enabled, string? hoveredId, bool mayName, bool sourcingOpen, string? shownId)
    {
        if (!enabled) return SourceKeyAction.LeaveToGame;
        if (string.IsNullOrEmpty(hoveredId)) return sourcingOpen ? SourceKeyAction.Close : SourceKeyAction.LeaveToGame;
        // The player aimed at an item, so a quick load would be a nasty surprise even when there is nothing to show.
        if (!mayName) return SourceKeyAction.Ignore;
        return sourcingOpen && string.Equals(shownId, hoveredId, StringComparison.Ordinal) ? SourceKeyAction.Close : SourceKeyAction.Open;
    }

    /// <summary>
    /// Runs inside the key event, before the game's shortcuts (SystemPage._UnhandledInput). True when the mod takes the press.
    /// Without this hook the hotkeys do nothing, so they can never run together with a quick load.
    /// </summary>
    private static bool TakeHotkey(RightClickBack node, InputEventKey key)
    {
        if (!key.Pressed) return false;
        if (key.Echo) return key.Keycode == _takenKey;
        _takenKey = Key.None;
        if (node.GetParent() is not GameBootstrap host || BootstrapRouterRef?.Invoke(host) is not { } router) return false;
        bool textFocused = node.GetViewport()?.GuiGetFocusOwner() is LineEdit or TextEdit;
        bool Is(HotkeyBinding hk, bool alt) => Matches(hk, key.Keycode, key.CtrlPressed || key.MetaPressed, key.ShiftPressed, alt, textFocused);

        ScreenContext ctx = router.Context;
        // The game's battle bench has its own F6 window.
        if (Is(GetActiveMainHotkey(), key.AltPressed) && !(router.InBench && key.Keycode == Key.F6))
        {
            Take(node, key);
            OptimizerPanel.Toggle(host, ctx?.GetActiveWorld(), ctx?.Content);
            return true;
        }

        // Players may have to hold Alt to see an item's tooltip, and the game's quick load ignores modifiers.
        HotkeyBinding source = GetActiveSourceHotkey();
        if (!Is(source, key.AltPressed && source.Alt)) return false;
        var world = ctx?.GetActiveWorld();
        string? itemId = world == null || ctx?.Content.Items.Find(CraftingUiPatches.HoveredItemId ?? "") == null ? null : CraftingUiPatches.HoveredItemId;
        SourceKeyAction action = DecideSourceKey(ModConfig.Current.Enabled && ModConfig.Current.EnableHoveredItemSourceHotkey,
            itemId, itemId != null && CraftingUiPatches.MayNameHovered(world!, ctx!.Content), SourcingModal.IsOpen, SourcingModal.ActiveSingleItemId);
        if (action == SourceKeyAction.LeaveToGame) return false;
        Take(node, key);
        if (action == SourceKeyAction.Close) SourcingModal.Hide();
        if (action == SourceKeyAction.Open)
        {
            SourcingModal.Show(host, world!, ctx!.Content, MaterialSourcingService.BuildSingleItemSummary(world!, ctx.Content, itemId!, 0, ModConfig.Current.SourcingSortMode, disclosed: true), null,
                s => MaterialSourcingService.BuildSingleItemSummary(world!, ctx.Content, itemId!, 0, s, disclosed: true));
        }
        return true;
    }

    private static void Take(Node node, InputEventKey key)
    {
        _takenKey = key.Keycode;
        node.GetViewport()?.SetInputAsHandled();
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
        if (__0 is InputEventKey pressed)
        {
            try
            {
                if (TakeHotkey(__instance, pressed))
                {
                    __instance.GetViewport()?.SetInputAsHandled();
                    return false;
                }
            }
            catch (Exception ex)
            {
                // Take ran before the work that failed, so the game still does not see the press.
                Console.WriteLine("GUIXU_CRAFTING_OPT_HOTKEY_ERR: " + ex.Message);
                return _takenKey != pressed.Keycode;
            }
        }
        if (_swallowRightRelease && __0 is InputEventMouseButton { ButtonIndex: MouseButton.Right, Pressed: false })
        {
            _swallowRightRelease = false;
            __instance.GetViewport()?.SetInputAsHandled();
            return false;
        }
        if (!ModalShell.AnyOpen) return true;

        if (__0 is InputEventKey { Pressed: true, Echo: false, Keycode: Key.Escape })
        {
            ModalShell.HideTopmost();
            __instance.GetViewport()?.SetInputAsHandled();
            return false;
        }
        if (__0 is InputEventMouseButton { ButtonIndex: MouseButton.Right, Pressed: true }
            && UiPreferences.Current.RightClickBack)
        {
            ModalShell.HideTopmost();
            _swallowRightRelease = true;
            __instance.GetViewport()?.SetInputAsHandled();
            return false;
        }
        return true;
    }

    private static void BeforeScreenNavigate() => CloseAllModals();
}
