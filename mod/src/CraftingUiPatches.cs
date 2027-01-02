using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using Xgame.Application.Contracts;
using Xgame.Application.Crafting;
using Xgame.Application.Items;
using Xgame.Application.World;
using Xgame.Domain.Content;
using Xgame.Domain.World;
using Xgame.GodotPresentation.Navigation;
using Xgame.GodotPresentation.Ui;

namespace CraftingOptimizer;

internal static class CraftingUiPatches
{
    internal sealed class RoomState
    {
        public OptimizeMode? ModeOverride;
        public int TargetTierOverride; // 0 = auto
        public string? TargetStatBias;
        public string? TargetSpecialtyItemId;
        public OptimizationPlan? LastPlan;
    }

    internal static readonly RoomState ActiveState = new();

    private static readonly AccessTools.FieldRef<BuildingRoomScene, ScreenContext>? RoomContextRef =
        PatchUtil.SafeFieldRef<BuildingRoomScene, ScreenContext>("_context");
    private static readonly AccessTools.FieldRef<BuildingRoomScene, CraftingRecipeDefinition?>? RoomRecipeRef =
        PatchUtil.SafeFieldRef<BuildingRoomScene, CraftingRecipeDefinition?>("_recipe");
    private static readonly AccessTools.FieldRef<BuildingRoomScene, CraftingRecipeDefinition?>? RoomWorkRecipeRef =
        PatchUtil.SafeFieldRef<BuildingRoomScene, CraftingRecipeDefinition?>("_workRecipe");
    private static readonly AccessTools.FieldRef<BuildingRoomScene, CraftToolChoice?>? RoomToolRef =
        PatchUtil.SafeFieldRef<BuildingRoomScene, CraftToolChoice?>("_tool");
    private static readonly AccessTools.FieldRef<BuildingRoomScene, bool>? RoomCommissionedRef =
        PatchUtil.SafeFieldRef<BuildingRoomScene, bool>("_commissioned");
    private static readonly AccessTools.FieldRef<BuildingRoomScene, string>? RoomForgePickRef =
        PatchUtil.SafeFieldRef<BuildingRoomScene, string>("_forgePick");
    private static readonly AccessTools.FieldRef<BuildingRoomScene, Control?>? RoomAlchemyFrugalBarRef =
        PatchUtil.SafeFieldRef<BuildingRoomScene, Control?>("_alchemyFrugalBar");
    private static readonly AccessTools.FieldRef<BuildingRoomScene, List<(string ItemId, int Quantity)?>>? RoomAlchemyInputsRef =
        PatchUtil.SafeFieldRef<BuildingRoomScene, List<(string ItemId, int Quantity)?>>("_inputs");
    private static readonly AccessTools.FieldRef<BuildingRoomScene, List<(string ItemId, int Quantity)?>>? RoomForgeInputsRef =
        PatchUtil.SafeFieldRef<BuildingRoomScene, List<(string ItemId, int Quantity)?>>("_forgeInputs");
    private static readonly AccessTools.FieldRef<BuildingRoomScene, LocationSlotDefinition?>? RoomSlotRef =
        PatchUtil.SafeFieldRef<BuildingRoomScene, LocationSlotDefinition?>("_slot");
    private static readonly PropertyInfo? RoomForgeTrayStaleProp =
        AccessTools.Property(typeof(BuildingRoomScene), "ForgeTrayStale");
    private static readonly AccessTools.FieldRef<BuildingRoomScene, bool>? RoomAuxWonderRef =
        PatchUtil.SafeFieldRef<BuildingRoomScene, bool>("_auxWonder");
    private static readonly AccessTools.FieldRef<BuildingRoomScene, bool>? RoomBusyRef =
        PatchUtil.SafeFieldRef<BuildingRoomScene, bool>("_busy");
    private static readonly AccessTools.FieldRef<BuildingRoomScene, bool>? RoomTrayRef =
        PatchUtil.SafeFieldRef<BuildingRoomScene, bool>("_tray");

    private static readonly AccessTools.FieldRef<ItemCodexWindow, ScreenContext>? CodexContextRef =
        PatchUtil.SafeFieldRef<ItemCodexWindow, ScreenContext>("_context");
    private static readonly PropertyInfo? CodexCurrentProp =
        AccessTools.Property(typeof(ItemCodexWindow), "Current");
    private static readonly PropertyInfo? RoomCapacityProp =
        AccessTools.Property(typeof(BuildingRoomScene), "Capacity");
    private static readonly PropertyInfo? RoomForgeCapacityProp =
        AccessTools.Property(typeof(BuildingRoomScene), "ForgeCapacity");

    private static readonly MethodInfo? RoomRequestRefresh = AccessTools.Method(typeof(BuildingRoomScene), "RequestRoomRefresh");
    private static readonly MethodInfo? RoomForgeRequest = AccessTools.Method(typeof(BuildingRoomScene), "ForgeRequest");
    private static readonly MethodInfo? RoomMaterialPool = AccessTools.Method(typeof(BuildingRoomScene), "MaterialPool");
    private static readonly MethodInfo? RoomAlchemyPlaced = AccessTools.Method(typeof(BuildingRoomScene), "AlchemyPlaced");
    private static readonly MethodInfo? RoomHomeUpgradeHere = AccessTools.Method(typeof(BuildingRoomScene), "HomeUpgradeHere");
    private static readonly MethodInfo? RoomRefineStack = AccessTools.Method(typeof(BuildingRoomScene), "RefineStack");
    private static readonly MethodInfo? RoomRefineRequest = AccessTools.Method(typeof(BuildingRoomScene), "RefineRequest");
    private static readonly MethodInfo? RoomMarkForgeTray = AccessTools.Method(typeof(BuildingRoomScene), "MarkForgeTray");
    private static readonly MethodInfo? RoomForgeTargetSlot = AccessTools.Method(typeof(BuildingRoomScene), "ForgeTargetSlot", new[] { typeof(string), typeof(int) });
    private static readonly MethodInfo? RoomAlchemyTargetSlot = AccessTools.Method(typeof(BuildingRoomScene), "AlchemyTargetSlot", new[] { typeof(string), typeof(int) });

    private static readonly AccessTools.FieldRef<CraftingService, IContentCatalog>? CraftingContentRef =
        ResolveCraftingContentRef();

    private static AccessTools.FieldRef<CraftingService, IContentCatalog>? ResolveCraftingContentRef()
    {
        foreach (string candidate in new[] { "<content>P", "_content", "content" })
        {
            FieldInfo? f = AccessTools.Field(typeof(CraftingService), candidate);
            if (f != null && typeof(IContentCatalog).IsAssignableFrom(f.FieldType))
            {
                return PatchUtil.SafeFieldRef<CraftingService, IContentCatalog>(f.Name);
            }
        }
        FieldInfo? fallback = typeof(CraftingService)
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .FirstOrDefault(f => typeof(IContentCatalog).IsAssignableFrom(f.FieldType));
        if (fallback != null)
        {
            return PatchUtil.SafeFieldRef<CraftingService, IContentCatalog>(fallback.Name);
        }
        Console.WriteLine("GUIXU_CRAFTING_OPT_MISSING_FIELD: CraftingService.<content>P");
        return null;
    }

    [ThreadStatic]
    private static BuildingRoomScene? _activeRoom;
    [ThreadStatic]
    private static List<(string ItemId, int Quantity)?>? _savedForgeInputs;
    [ThreadStatic]
    private static List<(string ItemId, int Quantity)?>? _savedAlchemyInputs;

    private static string? _lastHoveredItemId;
    private static WeakReference<ItemTooltip>? _lastTooltip;
    private static bool _lastTooltipDisclosed;

    // Redoing the whole tray needs two hooks: Fill clears the tray, then ForgeTopUp plans the new one.
    internal static bool CanRedoForge;
    internal static bool CanRedoAlchemy;

    internal static int SettingsRevision { get; private set; }

    public static void Apply(Harmony harmony)
    {
        bool topUp = PatchUtil.TryPatch(harmony,
            AccessTools.Method(typeof(CraftingService), nameof(CraftingService.ForgeTopUp)),
            typeof(CraftingUiPatches), prefix: nameof(BeforeForgeTopUp));

        PatchUtil.TryPatch(harmony,
            AccessTools.Method(typeof(GearRefineService), nameof(GearRefineService.AutoMaterials)),
            typeof(CraftingUiPatches), postfix: nameof(AfterRefineAutoMaterials));

        PatchUtil.TryPatch(harmony,
            AccessTools.Method(typeof(GearRefineService), nameof(GearRefineService.AutoWonder)),
            typeof(CraftingUiPatches), postfix: nameof(AfterRefineAutoWonder));

        PatchUtil.TryPatch(harmony,
            AccessTools.Method(typeof(BuildingRoomScene), "BuildAlchemyTray"),
            typeof(CraftingUiPatches), postfix: nameof(AfterBuildAlchemyTray));

        PatchUtil.TryPatch(harmony,
            AccessTools.Method(typeof(BuildingRoomScene), "BuildAlchemyFooter"),
            typeof(CraftingUiPatches), postfix: nameof(AfterBuildAlchemyFooter));

        PatchUtil.TryPatch(harmony,
            AccessTools.Method(typeof(BuildingRoomScene), "BuildForgeWorkspace"),
            typeof(CraftingUiPatches), postfix: nameof(AfterBuildForgeWorkspace));

        bool fillForge = PatchUtil.TryPatch(harmony,
            AccessTools.Method(typeof(BuildingRoomScene), "FillForge"),
            typeof(CraftingUiPatches), prefix: nameof(BeforeFillForge), finalizer: nameof(AfterFillForge));

        bool fillAlchemy = PatchUtil.TryPatch(harmony,
            AccessTools.Method(typeof(BuildingRoomScene), "FillAlchemy"),
            typeof(CraftingUiPatches), prefix: nameof(BeforeFillAlchemy), finalizer: nameof(AfterFillAlchemy));

        SetRedoHooks(topUp, fillForge && RoomForgeInputsRef != null, fillAlchemy && RoomAlchemyInputsRef != null);

        PatchUtil.TryPatch(harmony,
            AccessTools.Method(typeof(BuildingRoomScene), "AddForgeNeeds"),
            typeof(CraftingUiPatches), postfix: nameof(AfterAddForgeNeeds));

        PatchUtil.TryPatch(harmony,
            AccessTools.Method(typeof(BuildingRoomScene), "BuildHomeUpgrade"),
            typeof(CraftingUiPatches), postfix: nameof(AfterBuildHomeUpgrade));

        PatchUtil.TryPatch(harmony,
            AccessTools.Method(typeof(BuildingRoomScene), "BuildRefineWorkspace"),
            typeof(CraftingUiPatches), postfix: nameof(AfterBuildRefineWorkspace));

        PatchUtil.TryPatch(harmony,
            AccessTools.Method(typeof(BuildingRoomScene), "BuildEngravingWorkspace"),
            typeof(CraftingUiPatches), postfix: nameof(AfterBuildEngravingWorkspace));

        PatchUtil.TryPatch(harmony,
            AccessTools.Method(typeof(ItemCodexWindow), "BuildPage"),
            typeof(CraftingUiPatches), postfix: nameof(AfterCodexBuildPage));

        PatchUtil.TryPatch(harmony,
            AccessTools.Method(typeof(ItemTooltip), nameof(ItemTooltip.Present)),
            typeof(CraftingUiPatches), postfix: nameof(AfterTooltipPresent));

        PatchUtil.TryPatch(harmony,
            AccessTools.Method(typeof(ItemTooltip), nameof(ItemTooltip.PresentItem)),
            typeof(CraftingUiPatches), postfix: nameof(AfterTooltipPresentItem));
    }

    internal static void SetRedoHooks(bool topUp, bool fillForge, bool fillAlchemy)
    {
        CanRedoForge = topUp && fillForge;
        CanRedoAlchemy = topUp && fillAlchemy;
    }

    private static bool WantsFullTray(bool installed) => installed
        && (ModConfig.Current.FullTrayReoptimize || (!UiTextHelper.DisableGodotIcalls && Input.IsKeyPressed(Key.Shift)));

    internal static OptimizeMode EffectiveMode => ActiveState.ModeOverride ?? ModConfig.Current.Mode;

    /// <summary>The item whose tooltip is on screen, known to the player or not.</summary>
    public static string? HoveredItemId =>
        !string.IsNullOrEmpty(_lastHoveredItemId) && _lastTooltip != null && _lastTooltip.TryGetTarget(out ItemTooltip? tip)
            && GodotObject.IsInstanceValid(tip) && tip.IsVisibleInTree() ? _lastHoveredItemId : null;

    public static bool MayNameHovered(WorldSnapshot world, IContentCatalog content) =>
        HoveredItemId is { } id && MayName(world, content, id, _lastTooltipDisclosed);

    /// <summary>Whether the tooltip itself shows what the item is: the player knows it, or a shop tells.</summary>
    internal static bool MayName(WorldSnapshot world, IContentCatalog content, string itemId, bool disclosed) =>
        disclosed || GameCompat.Knows(world, content, itemId);

    private static OptimizationRequest BuildCraftContext(
        WorldSnapshot? world,
        WorldCharacter owner,
        IContentCatalog content,
        CraftingRecipeDefinition recipe,
        IReadOnlyList<(string ItemId, int Quantity)> placed,
        int maxDistinctSlots,
        OptimizeMode mode,
        int targetTier,
        int toolTier,
        CommissionTerms? commission,
        string? preferredOutputId,
        bool frugal,
        bool computeVanillaSavings)
    {
        return new OptimizationRequest(
            World: world,
            Owner: owner,
            Content: content,
            Recipe: recipe,
            Placed: placed,
            MaxDistinctSlots: Math.Max(1, maxDistinctSlots),
            Mode: mode,
            TargetTier: targetTier,
            ToolTier: commission?.ToolTier ?? toolTier,
            Commissioned: commission != null,
            PreferredOutputId: string.IsNullOrEmpty(preferredOutputId) ? null : preferredOutputId,
            TargetStatBias: ActiveState.TargetStatBias,
            TargetSpecialtyItemId: ActiveState.TargetSpecialtyItemId,
            Frugal: frugal,
            ComputeVanillaSavings: computeVanillaSavings,
            MinQualityTarget: ModConfig.Current.MinQualityTarget,
            MinQualityChancePct: ModConfig.Current.MinQualityChancePct,
            FullTrayReoptimize: ModConfig.Current.FullTrayReoptimize,
            StrictTargets: ModConfig.Current.StrictTargets) { Commission = commission };
    }

    private static int BestRoomTool(BuildingRoomScene room, WorldSnapshot world, IContentCatalog content, CraftingRecipeDefinition recipe) =>
        RoomSlotRef?.Invoke(room) is { } facility
            ? new CraftingService(content).Tools(world, world.PlayerCharacter, facility, recipe).Select(t => t.Tier).DefaultIfEmpty(0).Max()
            : 0;

    private static CommissionTerms? CommissionFor(BuildingRoomScene room, WorldSnapshot world, IContentCatalog content, CraftingRecipeDefinition recipe)
    {
        if (!(RoomCommissionedRef?.Invoke(room) ?? false)) return null;
        return RoomSlotRef?.Invoke(room) is { } facility
            ? CommissionTerms.At(world, content, facility, recipe)
            : new CommissionTerms(0, 0, null);
    }

    // The game ignores a tray left over from another recipe class and clears it on Fill.
    private static IReadOnlyList<(string ItemId, int Quantity)> ProposalTray(BuildingRoomScene room, IReadOnlyList<(string ItemId, int Quantity)> placed, bool isAlchemy) =>
        !isAlchemy && RoomForgeTrayStaleProp?.GetValue(room) is true ? Array.Empty<(string, int)>() : placed;

    internal static void SettingsChanged()
    {
        SettingsRevision++;
        ActiveState.LastPlan = null;
        _alchemyPreview = default;
        if (_activeRoom != null && GodotObject.IsInstanceValid(_activeRoom) && _activeRoom.IsInsideTree())
        {
            RoomRequestRefresh?.Invoke(_activeRoom, null);
        }
        PlannerModal.SettingsChanged();
    }

    private static int GetRoomSlots(BuildingRoomScene room, IContentCatalog content, bool isAlchemy)
    {
        int? propVal = (isAlchemy ? RoomCapacityProp : RoomForgeCapacityProp)?.GetValue(room) as int?;
        if (propVal.HasValue && propVal.Value > 0)
        {
            return propVal.Value;
        }
        int toolTier = Math.Max(1, RoomToolRef?.Invoke(room)?.Tier ?? 1);
        return Math.Max(1, content.CraftModel.Bench.SlotsForToolTier(toolTier));
    }

    private static bool IsBusy(BuildingRoomScene room) => RoomBusyRef?.Invoke(room) ?? false;

    /// <summary>Whether Fill is answered by this mod. Otherwise the game fills by its own rules, so the tray must not be cleared for it.</summary>
    internal static bool SolverFills(bool auxWonder) =>
        ModConfig.Current.Enabled && ModConfig.Current.ReplaceVanillaFill && !auxWonder && EffectiveMode != OptimizeMode.Vanilla && CraftingContentRef != null;

    private static bool BeforeFillForge(BuildingRoomScene __instance)
    {
        _savedForgeInputs = null;
        if (SolverFills(auxWonder: false) && WantsFullTray(CanRedoForge)
            && RoomForgeInputsRef != null && !IsBusy(__instance) && RoomForgeTrayStaleProp?.GetValue(__instance) is not true)
        {
            var inputs = RoomForgeInputsRef(__instance);
            _savedForgeInputs = new List<(string ItemId, int Quantity)?>(inputs);
            for (int i = 0; i < inputs.Count; i++) inputs[i] = null;
        }
        return true;
    }

    private static void AfterFillForge(BuildingRoomScene __instance, Exception? __exception)
    {
        var saved = _savedForgeInputs;
        _savedForgeInputs = null;
        if (saved != null && RoomForgeInputsRef != null) RestoreTray(RoomForgeInputsRef(__instance), saved, __exception != null);
    }

    /// <summary>Puts the old tray back when Fill failed halfway or found nothing to place.</summary>
    internal static void RestoreTray(List<(string ItemId, int Quantity)?> inputs, IReadOnlyList<(string ItemId, int Quantity)?> saved, bool failed)
    {
        if (!failed && inputs.Any(x => x.HasValue)) return;
        int slots = Math.Max(inputs.Count, saved.Count);
        inputs.Clear();
        inputs.AddRange(saved);
        while (inputs.Count < slots) inputs.Add(null);
    }

    private static bool BeforeFillAlchemy(BuildingRoomScene __instance)
    {
        _savedAlchemyInputs = null;
        if (SolverFills(RoomAuxWonderRef?.Invoke(__instance) ?? true) && WantsFullTray(CanRedoAlchemy)
            && RoomAlchemyInputsRef != null && !IsBusy(__instance))
        {
            var inputs = RoomAlchemyInputsRef(__instance);
            _savedAlchemyInputs = new List<(string ItemId, int Quantity)?>(inputs);
            for (int i = 0; i < inputs.Count; i++) inputs[i] = null;
        }
        return true;
    }

    private static void AfterFillAlchemy(BuildingRoomScene __instance, Exception? __exception)
    {
        var saved = _savedAlchemyInputs;
        _savedAlchemyInputs = null;
        if (saved != null && RoomAlchemyInputsRef != null) RestoreTray(RoomAlchemyInputsRef(__instance), saved, __exception != null);
    }

    private static bool BeforeForgeTopUp(
        CraftingService __instance,
        WorldCharacter owner,
        CraftingRecipeDefinition recipe,
        IReadOnlyList<(string ItemId, int Quantity)> placed,
        int slots,
        bool wonder,
        int preferredTier,
        int requiredTier,
        bool frugal,
        ref IReadOnlyList<(string ItemId, int Quantity)> __result)
    {
        if (CraftOptimizer.BypassTopUpPatch || !SolverFills(wonder))
        {
            return true;
        }
        OptimizeMode mode = EffectiveMode;

        try
        {
            IContentCatalog content = CraftingContentRef!(__instance);
            int targetTier = ActiveState.TargetTierOverride > 0
                ? ActiveState.TargetTierOverride
                : (requiredTier > 0 ? requiredTier : preferredTier);

            string? prefOut = null;
            int toolTier = 0;
            CommissionTerms? commission = null;
            WorldSnapshot? world = null;
            if (_activeRoom != null && GodotObject.IsInstanceValid(_activeRoom)
                && _activeRoom.IsInsideTree() && _activeRoom.Visible && RoomContextRef != null)
            {
                ScreenContext ctx = RoomContextRef(_activeRoom);
                WorldSnapshot? activeWorld = ctx.GetActiveWorld();
                if (activeWorld != null && activeWorld.PlayerPersonId == owner.PersonId)
                {
                    world = activeWorld;
                    prefOut = RoomForgePickRef?.Invoke(_activeRoom);
                    toolTier = RoomToolRef?.Invoke(_activeRoom)?.Tier ?? 0;
                    commission = CommissionFor(_activeRoom, activeWorld, content, recipe);
                }
            }

            // Without the room's Fill hook the old tray stays, so a plan that ignores it would be added on top.
            bool redo = WantsFullTray(recipe.CraftDiscipline == "炼丹" ? CanRedoAlchemy : CanRedoForge);
            var req = BuildCraftContext(world, owner, content, recipe, placed, slots, mode, targetTier,
                toolTier, commission, prefOut, frugal, computeVanillaSavings: false) with { FullTrayReoptimize = redo };
            OptimizationPlan plan = CraftOptimizer.Optimize(req);
            ActiveState.LastPlan = plan;

            // Never fall back to vanilla ForgeTopUp when !plan.CanCraft, as vanilla ignores protection/reserves!
            __result = (plan.CanCraft && plan.Inputs.Count > 0) ? plan.Inputs : placed;
            return false;
        }
        catch (Exception ex)
        {
            Console.WriteLine("GUIXU_CRAFTING_OPT_TOPUP_ERR: " + ex.Message);
            __result = placed;
            return false;
        }
    }

    private static void AfterRefineAutoMaterials(
        WorldCharacter person,
        GearRefineKind kind,
        ItemStack stack,
        IContentCatalog content,
        ref IReadOnlyList<(string ItemId, int Quantity)> __result)
    {
        if (!ModConfig.Current.Enabled || __result.Count == 0) return;
        try
        {
            if (content.CraftModel.Refine is not GearRefineDefinition) return;
            int matTier = GearRefineRules.MaterialTier(kind, GearRefineRules.TierOf(stack, content.Items.Find(stack.ItemId)));
            int needed = __result.Sum(x => x.Quantity);
            __result = CraftOptimizer.FilterRefineMaterials(person, content, matTier, needed, __result);
        }
        catch { }
    }

    private static void AfterRefineAutoWonder(
        WorldCharacter person,
        GearRefineKind kind,
        ItemStack stack,
        int target,
        IContentCatalog content,
        ref string __result)
    {
        if (!ModConfig.Current.Enabled || string.IsNullOrEmpty(__result)) return;
        try
        {
            bool optionalWonder = GearRefineRules.WonderOptional(kind) && !GearRefineRules.NeedsWonder(kind, stack, target);
            int curCount = ItemOperations.CountOf(person, __result);
            if (optionalWonder && ModConfig.Current.ProtectWonders)
            {
                __result = string.Empty;
                return;
            }

            bool blocked = ModConfig.Current.IsProtected(__result)
                || curCount <= ModConfig.Current.GetReserveFor(__result);

            if (!blocked) return;

            int itemTier = content.Items.Find(stack.ItemId)?.Tier ?? 1;
            int matTier = kind == GearRefineKind.TierUp ? itemTier + 1 : itemTier;
            string? alt = person.Items
                .Where(s => s.Quantity > 0 && content.Items.Find(s.ItemId) is ItemDefinition d
                    && ItemTaxonomy.IsWonderMaterial(d) && d.Tier == matTier && !ModConfig.Current.IsProtected(d.Id))
                .GroupBy(s => s.ItemId, StringComparer.Ordinal)
                .Where(g => g.Sum(x => x.Quantity) > ModConfig.Current.GetReserveFor(g.Key))
                .Select(g => content.Items.Find(g.Key)!)
                .OrderBy(d => MaterialValuer.EffectiveCost(d, 1, content))
                .FirstOrDefault()?.Id;

            __result = !string.IsNullOrEmpty(alt) ? alt : string.Empty;
        }
        catch { }
    }

    private static void AfterBuildAlchemyTray(BuildingRoomScene __instance)
    {
        if (RoomContextRef == null || RoomRecipeRef == null || RoomAlchemyFrugalBarRef == null) return;
        _activeRoom = __instance;
        if (!ModConfig.Current.Enabled)
        {
            if (PatchUtil.FindByName<Control>(__instance, "CraftOptAlchemyBar") is { } oldBar) oldBar.Visible = false;
            RestoreTooltip(PatchUtil.FindByName<Button>(__instance, "RoomFrugalFill"));
            RestoreAlchemyTooltips(__instance);
            return;
        }
        try
        {
            Control? frugalBar = RoomAlchemyFrugalBarRef(__instance);
            if (frugalBar == null || !GodotObject.IsInstanceValid(frugalBar)) return;

            UpdateFrugalTooltip(frugalBar);

            // The toggle bar moves between two rows as the window resizes; the header column holds both.
            Control? trayHost = PatchUtil.FindByName<VBoxContainer>(__instance, "RoomAlchemyHeader");
            if (trayHost == null || !GodotObject.IsInstanceValid(trayHost)) return;

            ScreenContext ctx = RoomContextRef(__instance);
            WorldSnapshot? world = ctx.GetActiveWorld();
            CraftingRecipeDefinition? recipe = RoomRecipeRef(__instance);
            bool showForgeBar = world != null && recipe != null && recipe.IsForge;

            HFlowContainer? optBar = trayHost.GetNodeOrNull<HFlowContainer>("CraftOptAlchemyBar");
            if (optBar == null || !GodotObject.IsInstanceValid(optBar))
            {
                optBar = new HFlowContainer
                {
                    Name = "CraftOptAlchemyBar",
                    Alignment = FlowContainer.AlignmentMode.Center,
                    SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                    MouseFilter = Control.MouseFilterEnum.Ignore
                };
                optBar.AddThemeConstantOverride("h_separation", 4);
                optBar.AddThemeConstantOverride("v_separation", 4);
                trayHost.AddChild(optBar);
                trayHost.MoveChild(optBar, 0);
            }

            optBar.Visible = showForgeBar;

            // Direct compact mode chips
            foreach (OptimizeMode m in new[] { OptimizeMode.Economy, OptimizeMode.Balanced, OptimizeMode.Quality, OptimizeMode.Profit })
            {
                OptimizeMode capM = m;
                Button mBtn = EnsureToolbarButton(optBar, "CraftOptMode_" + m, () =>
                {
                    ActiveState.ModeOverride = capM;
                    ActiveState.LastPlan = null;
                    if (GodotObject.IsInstanceValid(__instance)) RoomRequestRefresh?.Invoke(__instance, null);
                });
                mBtn.Visible = showForgeBar;
                if (showForgeBar)
                {
                    mBtn.Text = UiTextHelper.ShortModeName(m);
                    StyleSmallButton(mBtn, EffectiveMode == m);
                    PatchUtil.SetTooltip(mBtn, UiTextHelper.ModeName(m),
                        UiTextHelper.L("切换优化策略（与「省料」上限正交叠加）", "Switch optimizer mode (orthogonal to Save Mats)"));
                }
            }

            Button tierBtn = EnsureToolbarButton(optBar, "CraftOptTierBtn", () =>
            {
                if (!GodotObject.IsInstanceValid(__instance)) return;
                WorldSnapshot? w = RoomContextRef(__instance).GetActiveWorld();
                CraftingRecipeDefinition? r = RoomRecipeRef(__instance);
                if (w != null && r != null)
                {
                    CycleTier(w.PlayerCharacter.TierOf(r.CraftDiscipline));
                    RoomRequestRefresh?.Invoke(__instance, null);
                }
            });
            tierBtn.Visible = showForgeBar;

            Button prevBtn = EnsureToolbarButton(optBar, "CraftOptPreviewBtn", () =>
            {
                if (!GodotObject.IsInstanceValid(__instance)) return;
                ScreenContext c = RoomContextRef(__instance);
                WorldSnapshot? w = c.GetActiveWorld();
                CraftingRecipeDefinition? r = RoomRecipeRef(__instance);
                if (w != null && r != null)
                {
                    OpenPreviewFor(__instance, w, c.Content, r, GetAlchemyPlaced(__instance), GetRoomSlots(__instance, c.Content, isAlchemy: true), isAlchemy: true);
                }
            });
            prevBtn.Visible = showForgeBar;

            Button planBtn = EnsureToolbarButton(optBar, "CraftOptPlanBtn", () =>
            {
                if (!GodotObject.IsInstanceValid(__instance)) return;
                ScreenContext c = RoomContextRef(__instance);
                WorldSnapshot? w = c.GetActiveWorld();
                CraftingRecipeDefinition? r = RoomRecipeRef(__instance);
                if (w != null && r != null)
                {
                    OpenPlannerFor(__instance, w, c.Content, r, GetRoomSlots(__instance, c.Content, isAlchemy: true), isAlchemy: true);
                }
            });
            planBtn.Visible = showForgeBar;

            Button srcBtn = EnsureToolbarButton(optBar, "CraftOptSourceBtn", () =>
            {
                if (!GodotObject.IsInstanceValid(__instance)) return;
                ScreenContext c = RoomContextRef(__instance);
                WorldSnapshot? w = c.GetActiveWorld();
                CraftingRecipeDefinition? r = RoomRecipeRef(__instance);
                if (w != null && r != null)
                {
                    OpenSourcingFor(__instance, w, c.Content, r, GetAlchemyPlaced(__instance), GetRoomSlots(__instance, c.Content, isAlchemy: true));
                }
            });
            srcBtn.Visible = showForgeBar;

            Button cfgBtn = EnsureToolbarButton(optBar, "CraftOptCfgBtn", () =>
            {
                if (!GodotObject.IsInstanceValid(__instance)) return;
                var bootstrap = __instance.GetTree().Root.GetChildren()
                    .OfType<Xgame.GodotPresentation.Bootstrap.GameBootstrap>()
                    .FirstOrDefault();
                if (bootstrap != null)
                {
                    ScreenContext c = RoomContextRef(__instance);
                    OptimizerPanel.Toggle(bootstrap, c.GetActiveWorld(), c.Content);
                }
            });
            cfgBtn.Visible = showForgeBar;

            if (!showForgeBar || world == null || recipe == null) return;

            tierBtn.Text = ActiveState.TargetTierOverride > 0
                ? UiTextHelper.TierName(ActiveState.TargetTierOverride)
                : UiTextHelper.L("自动品", "Auto T");
            StyleSmallButton(tierBtn, ActiveState.TargetTierOverride > 0);
            PatchUtil.SetTooltip(tierBtn, UiTextHelper.L("目标品阶", "Target Grade"),
                UiTextHelper.L("切换目标成品品阶（自动或一～五品）", "Cycle target output grade"));

            if (string.IsNullOrEmpty(prevBtn.Text) || !ModConfig.Current.ShowPreviews) prevBtn.Text = UiTextHelper.L("预览", "Preview");
            planBtn.Text = UiTextHelper.L("筹算", "Plan");
            srcBtn.Text = ShoppingBasket.Count > 0
                ? UiTextHelper.L($"寻材({ShoppingBasket.Count})", $"Source({ShoppingBasket.Count})")
                : UiTextHelper.L("寻材", "Source");
            cfgBtn.Text = CraftingOptimizerMod.MainHotkeyLabel;
            PatchUtil.SetTooltip(planBtn, UiTextHelper.L("配方筹算规划", "Optimal Recipe Planner"),
                UiTextHelper.L("跨库存推演最优配方、对比替代方案与缺料寻材", "Plan optimal recipes beyond current inventory"));
            PatchUtil.SetTooltip(srcBtn, UiTextHelper.L("寻材与采购清单", "Material Sourcing"),
                UiTextHelper.L("查看缺料坊市、传送/路程、采集点与采购清单", "View shops, travel/teleport, gather sites & shopping list"));
            PatchUtil.SetTooltip(cfgBtn, UiTextHelper.L("炼制筹算设置", "Optimizer Settings"),
                UiTextHelper.L($"打开设置、成色目标与珍材保护 ({CraftingOptimizerMod.MainHotkeyLabel})", $"Open settings, quality target & material protection ({CraftingOptimizerMod.MainHotkeyLabel})"));
            AfterBuildAlchemyFooter(__instance, world);
        }
        catch (Exception ex)
        {
            Console.WriteLine("GUIXU_CRAFTING_OPT_ALCHEMY_TRAY_ERR: " + ex.Message);
        }
    }

    private static (ulong Frame, string Key, string Tip, string Pill) _alchemyPreview;

    // Runs from the tray and the footer: the game rebuilds the footer only when the tray's contents change.
    private static void AfterBuildAlchemyFooter(BuildingRoomScene __instance, WorldSnapshot world)
    {
        if (!ModConfig.Current.Enabled || RoomContextRef == null || RoomRecipeRef == null) return;
        _activeRoom = __instance;
        if (!ModConfig.Current.ShowPreviews)
        {
            RestoreAlchemyTooltips(__instance);
            return;
        }
        try
        {
            Control? actionPanel = PatchUtil.FindByName<Control>(__instance, "RoomAlchemyAction");
            if (actionPanel == null) return;

            ScreenContext ctx = RoomContextRef(__instance);
            CraftingRecipeDefinition? recipe = RoomRecipeRef(__instance);
            if (recipe == null || !recipe.IsForge) return;

            var placed = GetAlchemyPlaced(__instance);
            ulong frame = Engine.GetProcessFrames();
            string key = recipe.Id + "|" + string.Join(",", placed.Select(p => p.ItemId + ":" + p.Quantity));
            if (_alchemyPreview.Frame != frame || _alchemyPreview.Key != key)
            {
                WorldCharacter pool = (RoomMaterialPool?.Invoke(__instance, new object[] { world }) as WorldCharacter) ?? world.PlayerCharacter;
                int toolTier = RoomToolRef?.Invoke(__instance)?.Tier ?? 0;
                CommissionTerms? commission = CommissionFor(__instance, world, ctx.Content, recipe);

                var req = BuildCraftContext(world, pool, ctx.Content, recipe, placed, GetRoomSlots(__instance, ctx.Content, isAlchemy: true), EffectiveMode,
                    ActiveState.TargetTierOverride, toolTier, commission, null, UiPreferences.CraftFrugalFill, computeVanillaSavings: true);
                OptimizationPlan plan = CraftOptimizer.Optimize(req);
                OptimizationPlan placedPlan = CraftPreviewBuilder.EvaluatePlaced(req);

                ForgeModelDefinition forge = ctx.Content.CraftModel.ForgeOf(recipe.CraftDiscipline) ?? ctx.Content.CraftModel.ForgeRules;
                _alchemyPreview = (frame, key,
                    CraftPreviewBuilder.BuildTooltip(plan, EffectiveMode, ctx.Content, forge, recipe, req, placedPlan),
                    CraftPreviewBuilder.BuildPillText(placed.Count > 0 && placedPlan.CanCraft ? placedPlan : plan, EffectiveMode, ctx.Content));
            }
            string tip = _alchemyPreview.Tip;
            Control? press = PatchUtil.FindByName<Control>(actionPanel, "RoomAlchemyPress") ?? actionPanel;
            RememberTooltip(press);
            PatchUtil.SetTooltip(press, UiTextHelper.L("炼制筹算预测", "Crafting Optimizer Preview"), tip);

            Button? prevBtn = PatchUtil.FindByName<Button>(__instance, "CraftOptPreviewBtn");
            if (prevBtn != null)
            {
                prevBtn.Text = _alchemyPreview.Pill;
                PatchUtil.SetTooltip(prevBtn, UiTextHelper.L("炼制结果预览", "Crafting Outcome Preview"), tip);
            }
        }
        catch { }
    }

    private const string OwnTooltipMeta = "craft_opt_own_tooltip";
    private const string OwnTitleMeta = "craft_opt_own_title";

    private static void RestoreAlchemyTooltips(BuildingRoomScene room)
    {
        if (PatchUtil.FindByName<Button>(room, "CraftOptPreviewBtn") is { } preview) preview.TooltipText = "";
        Control? action = PatchUtil.FindByName<Control>(room, "RoomAlchemyAction");
        Control? press = action == null ? null : PatchUtil.FindByName<Control>(action, "RoomAlchemyPress") ?? action;
        RestoreTooltip(press);
    }

    private static void RememberTooltip(Control control)
    {
        if (control.HasMeta(OwnTooltipMeta)) return;
        control.SetMeta(OwnTooltipMeta, control.TooltipText);
        control.SetMeta(OwnTitleMeta, control.HasMeta("tooltip_title") ? control.GetMeta("tooltip_title") : "");
    }

    private static void RestoreTooltip(Control? control)
    {
        if (control == null || !control.HasMeta(OwnTooltipMeta)) return;
        control.TooltipText = control.GetMeta(OwnTooltipMeta).AsString();
        string title = control.GetMeta(OwnTitleMeta).AsString();
        if (title.Length > 0) control.SetMeta("tooltip_title", title); else control.RemoveMeta("tooltip_title");
        control.RemoveMeta(OwnTooltipMeta);
        control.RemoveMeta(OwnTitleMeta);
    }

    private static void AfterBuildForgeWorkspace(BuildingRoomScene __instance, WorldSnapshot world)
    {
        _activeRoom = __instance;
        if (!ModConfig.Current.Enabled || RoomContextRef == null || RoomWorkRecipeRef == null) return;
        try
        {
            Control? ws = PatchUtil.FindByName<Control>(__instance, "RoomCraftWorkspace");
            VBoxContainer? column = ws as VBoxContainer ?? ws?.GetChildren().OfType<VBoxContainer>().FirstOrDefault();
            if (ws == null || column == null) return;

            UpdateFrugalTooltip(ws);

            ScreenContext ctx = RoomContextRef(__instance);
            CraftingRecipeDefinition? recipe = RoomWorkRecipeRef(__instance);
            if (recipe == null || !recipe.IsForge) return;

            var placed = Array.Empty<(string ItemId, int Quantity)>();
            int slots = GetRoomSlots(__instance, ctx.Content, isAlchemy: false);
            string? prefPick = RoomForgePickRef?.Invoke(__instance);
            if (RoomForgeRequest?.Invoke(__instance, null) is WorkshopCraftRequest wreq)
            {
                placed = wreq.Inputs.Select(i => (i.ItemId, i.Quantity)).ToArray();
            }

            WorldCharacter pool = (RoomMaterialPool?.Invoke(__instance, new object[] { world }) as WorldCharacter) ?? world.PlayerCharacter;
            int toolTier = RoomToolRef?.Invoke(__instance)?.Tier ?? 0;
            CommissionTerms? commission = CommissionFor(__instance, world, ctx.Content, recipe);

            if (PatchUtil.FindByName<Control>(column, "CraftOptForgeFlow") != null) return;
            var flow = new HFlowContainer
            {
                Name = "CraftOptForgeFlow",
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
                Alignment = FlowContainer.AlignmentMode.Center,
                MouseFilter = Control.MouseFilterEnum.Ignore
            };
            flow.AddThemeConstantOverride("h_separation", 4);
            flow.AddThemeConstantOverride("v_separation", 4);
            column.AddChild(flow);
            column.MoveChild(flow, 0);

            // Direct mode selector chips
            foreach (OptimizeMode m in new[] { OptimizeMode.Economy, OptimizeMode.Balanced, OptimizeMode.Quality, OptimizeMode.Profit })
            {
                OptimizeMode capM = m;
                var mBtn = MakeSmallButton("CraftOptMode_" + m, UiTextHelper.ShortModeName(m), () =>
                {
                    ActiveState.ModeOverride = capM;
                    ActiveState.LastPlan = null;
                    RoomRequestRefresh?.Invoke(__instance, null);
                }, EffectiveMode == m);
                PatchUtil.SetTooltip(mBtn, UiTextHelper.ModeName(m),
                    UiTextHelper.L("切换优化策略（与「省料」正交叠加）", "Switch optimizer mode (orthogonal to Save Mats)"));
                flow.AddChild(mBtn);
            }

            var tierBtn = MakeSmallButton("CraftOptTierBtn",
                ActiveState.TargetTierOverride > 0 ? UiTextHelper.TierName(ActiveState.TargetTierOverride) : UiTextHelper.L("自动品", "Auto T"),
                () =>
                {
                    CycleTier(world.PlayerCharacter.TierOf(recipe.CraftDiscipline));
                    RoomRequestRefresh?.Invoke(__instance, null);
                }, ActiveState.TargetTierOverride > 0);
            PatchUtil.SetTooltip(tierBtn, UiTextHelper.L("目标品阶", "Target Grade"),
                UiTextHelper.L("切换目标成品品阶（自动或一～五品）", "Cycle target output grade"));
            flow.AddChild(tierBtn);

            ForgeModelDefinition forge = ctx.Content.CraftModel.ForgeOf(recipe.CraftDiscipline) ?? ctx.Content.CraftModel.ForgeRules;
            if (recipe.CraftDiscipline == "炼器")
            {
                string statLabel = string.IsNullOrEmpty(ActiveState.TargetStatBias)
                    ? UiTextHelper.L("副词:自动", "Affix:Auto")
                    : UiTextHelper.L("副:", "Aff:") + UiTextHelper.StatName(ActiveState.TargetStatBias);
                var statBtn = MakeSmallButton("CraftOptStatBtn", statLabel, () =>
                {
                    CycleStatBias(forge);
                    RoomRequestRefresh?.Invoke(__instance, null);
                }, !string.IsNullOrEmpty(ActiveState.TargetStatBias));
                PatchUtil.SetTooltip(statBtn, UiTextHelper.L("定向副词条 (>50%)", "Target Line 2 Affix (>50%)"),
                    UiTextHelper.L("切换 >50% 必出副词条属性方向", "Cycle >50% guaranteed Line 2 stat bias"));
                flow.AddChild(statBtn);

                string specLabel = string.IsNullOrEmpty(ActiveState.TargetSpecialtyItemId)
                    ? UiTextHelper.L("前缀:无", "Reg:None")
                    : UiTextHelper.L("前缀:", "Reg:") + UiTextHelper.T(GearSpecialtyRules.OfMaterial(ctx.Content.CombatModel.Gear ?? GearLinesDefinition.Empty, ActiveState.TargetSpecialtyItemId)?.Origin ?? "特产");
                var specBtn = MakeSmallButton("CraftOptSpecBtn", specLabel, () =>
                {
                    CycleSpecialty(pool, ctx.Content);
                    RoomRequestRefresh?.Invoke(__instance, null);
                }, !string.IsNullOrEmpty(ActiveState.TargetSpecialtyItemId));
                PatchUtil.SetTooltip(specBtn, UiTextHelper.L("定向地域前缀 (>50%)", "Target Regional Prefix (>50%)"),
                    UiTextHelper.L("切换背包已有地域特产材料（可在「筹算」中探索未拥有产区）", "Cycle owned regional specialty materials (explore all in Plan)"));
                flow.AddChild(specBtn);
            }

            if (ModConfig.Current.ShowPreviews)
            {
                var req = BuildCraftContext(world, pool, ctx.Content, recipe, placed, slots, EffectiveMode,
                    ActiveState.TargetTierOverride, toolTier, commission, prefPick, UiPreferences.CraftFrugalFill, computeVanillaSavings: true);
                OptimizationPlan plan = CraftOptimizer.Optimize(req with { Placed = ProposalTray(__instance, placed, isAlchemy: false) });
                OptimizationPlan placedPlan = CraftPreviewBuilder.EvaluatePlaced(req);

                string pillTxt = CraftPreviewBuilder.BuildPillText(placed.Length > 0 && placedPlan.CanCraft ? placedPlan : plan, EffectiveMode, ctx.Content);
                var pillBtn = MakeSmallButton("CraftOptPillBtn", pillTxt, () =>
                {
                    OpenPreviewFor(__instance, world, ctx.Content, recipe, placed, slots, isAlchemy: false);
                }, plan.CanCraft && plan.VanillaBaseCost > plan.TotalBaseCost);
                PatchUtil.SetTooltip(pillBtn, UiTextHelper.L("炼制筹算预测", "Crafting Optimizer Preview"),
                    CraftPreviewBuilder.BuildTooltip(plan, EffectiveMode, ctx.Content, forge, recipe, req, placedPlan));
                flow.AddChild(pillBtn);
            }

            var planBtn = MakeSmallButton("CraftOptPlanBtn", UiTextHelper.L("筹算", "Plan"), () =>
            {
                OpenPlannerFor(__instance, world, ctx.Content, recipe, slots, isAlchemy: false);
            });
            PatchUtil.SetTooltip(planBtn, UiTextHelper.L("配方筹算规划", "Optimal Recipe Planner"),
                UiTextHelper.L("跨库存推演最优配方、对比替代方案与缺料寻材", "Plan optimal recipes beyond current inventory"));
            flow.AddChild(planBtn);

            string srcLabel = ShoppingBasket.Count > 0
                ? UiTextHelper.L($"寻材({ShoppingBasket.Count})", $"Source({ShoppingBasket.Count})")
                : UiTextHelper.L("寻材", "Source");
            var srcBtn = MakeSmallButton("CraftOptSourceBtn", srcLabel, () =>
            {
                OpenSourcingFor(__instance, world, ctx.Content, recipe, placed, slots);
            });
            PatchUtil.SetTooltip(srcBtn, UiTextHelper.L("寻材与采购清单", "Material Sourcing"),
                UiTextHelper.L("查看坊市、传送/路程、采集点与采购清单", "View shops, travel/teleport, gather sites & shopping list"));
            flow.AddChild(srcBtn);
        }
        catch (Exception ex)
        {
            Console.WriteLine("GUIXU_CRAFTING_OPT_FORGE_WS_ERR: " + ex.Message);
        }
    }

    private static void AfterAddForgeNeeds(BuildingRoomScene __instance, VBoxContainer footer, CraftingRecipeDefinition recipe, WorldSnapshot world)
    {
        if (!ModConfig.Current.Enabled || RoomContextRef == null) return;
        try
        {
            if (PatchUtil.FindByName<Button>(footer, "CraftOptNeedsSourceBtn") != null) return;
            ScreenContext ctx = RoomContextRef(__instance);
            var row = new HBoxContainer();
            row.AddThemeConstantOverride("separation", 6);
            footer.AddChild(row);

            var srcBtn = MakeSmallButton("CraftOptNeedsSourceBtn", UiTextHelper.L("筹算寻材", "Opt Source"), () =>
            {
                OpenSourcingFor(__instance, world, ctx.Content, recipe, Array.Empty<(string, int)>(), GetRoomSlots(__instance, ctx.Content, isAlchemy: false));
            });
            PatchUtil.SetTooltip(srcBtn, UiTextHelper.L("寻材与缺料清单", "Material Sourcing"),
                UiTextHelper.L("查看缺料坊市价格、库存、采集点与路程天数", "Compare shop prices, stock, gathering sites & travel days"));
            row.AddChild(srcBtn);

            var planBtn = MakeSmallButton("CraftOptNeedsPlanBtn", UiTextHelper.L("配方筹算", "Plan Recipe"), () =>
            {
                OpenPlannerFor(__instance, world, ctx.Content, recipe, GetRoomSlots(__instance, ctx.Content, isAlchemy: false), isAlchemy: false);
            });
            PatchUtil.SetTooltip(planBtn, UiTextHelper.L("配方筹算规划", "Optimal Recipe Planner"),
                UiTextHelper.L("跨库存推演最优配方、查看所需材料与缺料成本", "Plan optimal recipes beyond current inventory"));
            row.AddChild(planBtn);
        }
        catch { }
    }

    private static void AfterBuildHomeUpgrade(BuildingRoomScene __instance, WorldSnapshot world)
    {
        if (!ModConfig.Current.Enabled || RoomContextRef == null || RoomHomeUpgradeHere == null) return;
        try
        {
            GridContainer? matGrid = PatchUtil.FindByName<GridContainer>(__instance, "RoomUpgradeMaterials");
            if (matGrid == null || matGrid.GetParent() is not Control parent) return;
            if (PatchUtil.FindByName<Button>(parent, "CraftOptUpgradeSourceBtn") != null) return;

            var tup = RoomHomeUpgradeHere.Invoke(__instance, new object[] { world });
            if (tup == null) return;
            // Tuple<(string, HomeUpgradeCheck)?>
            var tupleVal = ((string Site, HomeUpgradeCheck Check)?)tup;
            if (!tupleVal.HasValue) return;
            HomeUpgradeCheck check = tupleVal.Value.Check;
            if (check.AtMax || check.Needs.Count == 0) return;

            ScreenContext ctx = RoomContextRef(__instance);
            var btn = MakeSmallButton("CraftOptUpgradeSourceBtn", UiTextHelper.L("寻升级材料", "Source Upgrade Mats"), () =>
            {
                var levels = ctx.Content.CraftModel.HomeUpgrade?.Find(check.BlockId)?.Levels;
                var mats = (levels != null && levels.Count > 0 && check.Level < levels.Count)
                    ? levels[check.Level].Materials
                    : null;

                var reqs = new List<MissingRequirement>();
                var named = mats?.Select(m => m.ItemId).Where(id => !string.IsNullOrEmpty(id)).ToList();
                for (int i = 0; i < check.Needs.Count; i++)
                {
                    HomeUpgradeNeed need = check.Needs[i];
                    int shortQty = Math.Max(0, need.Need - need.Have);
                    if (shortQty <= 0) continue;

                    IReadOnlyList<string> accepted;
                    int tier = 0;
                    if (mats != null && i < mats.Count)
                    {
                        accepted = !string.IsNullOrEmpty(mats[i].ItemId)
                            ? new[] { mats[i].ItemId }
                            : MaterialWhereabouts.ClassItems(ctx.Content, mats[i].ClassId, mats[i].Tier);
                        tier = mats[i].Tier;
                    }
                    else if (!string.IsNullOrEmpty(need.IconItemId))
                    {
                        accepted = new[] { need.IconItemId };
                    }
                    else
                    {
                        accepted = Array.Empty<string>();
                    }
                    if (accepted.Count > 0)
                    {
                        reqs.Add(new MissingRequirement(need.Name, tier, shortQty, accepted, false));
                    }
                }

                var extra = reqs.Count == 0
                    ? check.Needs.Select(n => n.IconItemId).Where(id => !string.IsNullOrEmpty(id)).ToList()
                    : null;
                var sum = MaterialSourcingService.BuildSummary(world, ctx.Content, reqs, extra, ModConfig.Current.SourcingSortMode, disclosed: named);
                SourcingModal.Show(__instance, world, ctx.Content, sum, null,
                    s => MaterialSourcingService.BuildSummary(world, ctx.Content, reqs, extra, s, disclosed: named));
            });

            int idx = matGrid.GetIndex();
            parent.AddChild(btn);
            parent.MoveChild(btn, idx + 1);
        }
        catch { }
    }

    private static void AfterBuildRefineWorkspace(BuildingRoomScene __instance, WorldSnapshot world)
    {
        if (!ModConfig.Current.Enabled || RoomContextRef == null) return;
        try
        {
            Control? ws = PatchUtil.FindByName<Control>(__instance, "RoomRefineWorkspace");
            Button? fillBtn = ws != null ? PatchUtil.FindByName<Button>(ws, "RoomRefineFill") : null;
            if (ws == null || fillBtn == null || fillBtn.GetParent() is not HBoxContainer topBar) return;
            if (PatchUtil.FindByName<Button>(topBar, "CraftOptRefineSourceBtn") != null) return;

            ScreenContext ctx = RoomContextRef(__instance);
            var btn = MakeSmallButton("CraftOptRefineSourceBtn", UiTextHelper.L("寻材", "Source"), () =>
            {
                var stack = RoomRefineStack?.Invoke(__instance, new object[] { world }) as ItemStack;
                var reqObj = RoomRefineRequest?.Invoke(__instance, null) as GearRefineRequest;
                if (stack == null || reqObj == null) return;

                var preview = GearRefineService.Preview(world, ctx.Content, world.PlayerPersonId, reqObj);
                var reqs = new List<MissingRequirement>();
                int matTier = preview.MaterialTier;
                var matIds = ctx.Content.Items.All
                    .Where(d => d.Tier == matTier && d.Rarity != "wonder" && ForgeRules.IsMaterial(d, ctx.Content.CraftModel.ForgeRules))
                    .OrderByDescending(d => GameCompat.Knows(world, ctx.Content, d.Id))
                    .Select(d => d.Id).Take(6).ToList();
                int placedQty = reqObj.Materials.Sum(m => m.Quantity);
                if (preview.Pieces > placedQty && matIds.Count > 0)
                {
                    reqs.Add(new MissingRequirement(UiTextHelper.L("炼器料", "Refine Mat"), matTier, preview.Pieces - placedQty, matIds, false));
                }
                if (preview.NeedsWonder && string.IsNullOrEmpty(reqObj.WonderItemId))
                {
                    var wIds = ctx.Content.Items.All
                        .Where(d => d.Tier == matTier && ItemTaxonomy.IsWonderMaterial(d))
                        .OrderByDescending(d => GameCompat.Knows(world, ctx.Content, d.Id))
                        .Select(d => d.Id).Take(6).ToList();
                    if (wIds.Count > 0)
                    {
                        reqs.Add(new MissingRequirement(UiTextHelper.L("天材地宝", "Wonder"), matTier, 1, wIds, false));
                    }
                }
                var extra = reqs.Count == 0 ? matIds : null;
                var sum = MaterialSourcingService.BuildSummary(world, ctx.Content, reqs, extra, ModConfig.Current.SourcingSortMode);
                SourcingModal.Show(__instance, world, ctx.Content, sum, null,
                    s => MaterialSourcingService.BuildSummary(world, ctx.Content, reqs, extra, s));
            });

            int idx = fillBtn.GetIndex();
            topBar.AddChild(btn);
            topBar.MoveChild(btn, idx);
        }
        catch { }
    }

    private static void AfterBuildEngravingWorkspace(BuildingRoomScene __instance, WorldSnapshot world, ItemStack? equipment)
    {
        if (!ModConfig.Current.Enabled || RoomContextRef == null || equipment == null || EngravingRules.PatternLocked(equipment)) return;
        try
        {
            Control? ws = PatchUtil.FindByName<Control>(__instance, "RoomEngravingWorkspace");
            Button? grindBtn = ws != null ? PatchUtil.FindByName<Button>(ws, "RoomEngraveGrind") : null;
            if (ws == null || grindBtn == null || grindBtn.GetParent() is not HBoxContainer topBar) return;
            if (PatchUtil.FindByName<Button>(topBar, "CraftOptEngraveSourceBtn") != null) return;

            ScreenContext ctx = RoomContextRef(__instance);
            var btn = MakeSmallButton("CraftOptEngraveSourceBtn", UiTextHelper.L("寻材", "Source"), () =>
            {
                int tier = EngravingRules.MaxTierFor(equipment, ctx.Content.Items);
                var costs = ctx.Content.Engravings.CostFor(tier);
                WorldCharacter pool = (RoomMaterialPool?.Invoke(__instance, new object[] { world }) as WorldCharacter) ?? world.PlayerCharacter;
                var reqs = new List<MissingRequirement>();
                foreach (var c in costs)
                {
                    int have = ItemOperations.CountOf(pool, c.ItemId);
                    int shortQ = Math.Max(0, c.Quantity - have);
                    if (shortQ > 0)
                    {
                        reqs.Add(new MissingRequirement(UiTextHelper.ItemName(ctx.Content, c.ItemId), tier, shortQ, new[] { c.ItemId }, false));
                    }
                }
                var named = costs.Select(c => c.ItemId).ToList();
                var extra = reqs.Count == 0 ? costs.Select(c => c.ItemId).ToList() : null;
                var sum = MaterialSourcingService.BuildSummary(world, ctx.Content, reqs, extra, ModConfig.Current.SourcingSortMode, disclosed: named);
                SourcingModal.Show(__instance, world, ctx.Content, sum, null,
                    s => MaterialSourcingService.BuildSummary(world, ctx.Content, reqs, extra, s, disclosed: named));
            });

            int idx = grindBtn.GetIndex();
            topBar.AddChild(btn);
            topBar.MoveChild(btn, idx);
        }
        catch { }
    }

    private static void AfterCodexBuildPage(ItemCodexWindow __instance, ref Control __result)
    {
        if (!ModConfig.Current.Enabled || CodexContextRef == null) return;
        try
        {
            if (PatchUtil.FindByName<Button>(__result, "CodexOptSourceBtn") != null) return;
            Button? watchBtn = PatchUtil.FindByName<Button>(__result, "CodexWatch");
            if (watchBtn == null || watchBtn.GetParent() is not Control parent) return;

            var srcBtn = new Button
            {
                Name = "CodexOptSourceBtn",
                Text = UiTextHelper.L("寻材", "Source"),
                FocusMode = Control.FocusModeEnum.None,
                CustomMinimumSize = new Vector2(96f, 48f),
                SizeFlagsVertical = Control.SizeFlags.ShrinkBegin
            };
            UiType.Apply(srcBtn, UiType.Tier.Body);
            InkSkin.VenueButton(srcBtn);
            PatchUtil.SetTooltip(srcBtn, UiTextHelper.L("寻材", "Material Sourcing"),
                UiTextHelper.L("查看该物品坊市、采集点、来源与采购清单", "View shops, gather sites, sources & shopping list"));
            srcBtn.Pressed += () =>
            {
                string? itemId = CodexCurrentProp?.GetValue(__instance) as string;
                if (string.IsNullOrEmpty(itemId)) return;
                ScreenContext ctx = CodexContextRef(__instance);
                WorldSnapshot? w = ctx.GetActiveWorld();
                if (w == null) return;
                var sum = MaterialSourcingService.BuildSingleItemSummary(w, ctx.Content, itemId, 0, ModConfig.Current.SourcingSortMode, disclosed: true);
                SourcingModal.Show(__instance, w, ctx.Content, sum, null,
                    s => MaterialSourcingService.BuildSingleItemSummary(w, ctx.Content, itemId, 0, s, disclosed: true));
            };

            if (parent is BoxContainer box)
            {
                box.AddChild(srcBtn);
            }
            else if (parent is MarginContainer margin)
            {
                // MarginContainer stacks children on top of each other; wrap CodexWatch + Source in a VBoxContainer.
                var stack = new VBoxContainer
                {
                    Name = "CodexOptActionBox",
                    SizeFlagsVertical = Control.SizeFlags.ShrinkBegin
                };
                stack.AddThemeConstantOverride("separation", 12);
                margin.RemoveChild(watchBtn);
                stack.AddChild(watchBtn);
                stack.AddChild(srcBtn);
                margin.AddChild(stack);
            }
            else if (parent.GetParent() is BoxContainer grandBox)
            {
                int idx = parent.GetIndex();
                grandBox.AddChild(srcBtn);
                grandBox.MoveChild(srcBtn, idx + 1);
            }
        }
        catch { }
    }

    private static void AfterTooltipPresent(ItemTooltip __instance, string internalId)
    {
        _lastTooltipDisclosed = false;
        if (!string.IsNullOrEmpty(internalId))
        {
            _lastHoveredItemId = internalId;
            _lastTooltip = new WeakReference<ItemTooltip>(__instance);
        }
        else if (_lastTooltip != null && _lastTooltip.TryGetTarget(out ItemTooltip? tip) && ReferenceEquals(tip, __instance))
        {
            _lastHoveredItemId = null;
        }
    }

    // PresentItem calls Present, so this runs last.
    private static void AfterTooltipPresentItem(bool shopGood) => _lastTooltipDisclosed = shopGood;

    private static void OpenPreviewFor(
        BuildingRoomScene room,
        WorldSnapshot world,
        IContentCatalog content,
        CraftingRecipeDefinition recipe,
        IReadOnlyList<(string ItemId, int Quantity)> placed,
        int slots,
        bool isAlchemy)
    {
        WorldCharacter pool = (RoomMaterialPool?.Invoke(room, new object[] { world }) as WorldCharacter) ?? world.PlayerCharacter;
        int toolTier = RoomToolRef?.Invoke(room)?.Tier ?? 0;
        CommissionTerms? commission = CommissionFor(room, world, content, recipe);
        string? prefPick = RoomForgePickRef?.Invoke(room);

        var req = BuildCraftContext(world, pool, content, recipe, placed, slots, EffectiveMode,
            ActiveState.TargetTierOverride, toolTier, commission, prefPick, UiPreferences.CraftFrugalFill, computeVanillaSavings: true);

        OptimizationPlan placedPlan = CraftPreviewBuilder.EvaluatePlaced(req);
        OptimizationRequest proposal = req with { Placed = ProposalTray(room, placed, isAlchemy) };
        OptimizationPlan proposedPlan = CraftOptimizer.Optimize(proposal);
        var comparison = CraftOptimizer.CompareModes(proposal);

        PreviewModal.Show(room, req, placedPlan, proposedPlan, comparison, (chosenMode, shown, fillNow) =>
        {
            ActiveState.ModeOverride = chosenMode;
            ActiveState.LastPlan = null;
            string refusal = fillNow ? ApplyPlanToRoom(room, recipe, shown, chosenMode, isAlchemy) : string.Empty;
            if (GodotObject.IsInstanceValid(room)) RoomRequestRefresh?.Invoke(room, null);
            return refusal;
        });
    }

    private static void OpenPlannerFor(
        BuildingRoomScene room,
        WorldSnapshot world,
        IContentCatalog content,
        CraftingRecipeDefinition recipe,
        int slots,
        bool isAlchemy)
    {
        int toolTier = RoomToolRef?.Invoke(room)?.Tier ?? 0;
        CommissionTerms? commission = CommissionFor(room, world, content, recipe);
        string? prefPick = RoomForgePickRef?.Invoke(room);

        PlannerModal.Show(room, world, content, recipe, slots, ActiveState.TargetTierOverride,
            toolTier, commission, prefPick, (plan, mode) => ApplyPlanToRoom(room, recipe, plan, mode, isAlchemy),
            () => GodotObject.IsInstanceValid(room) ? RoomContextRef?.Invoke(room).GetActiveWorld() : null, BestRoomTool(room, world, content, recipe));
    }

    /// <summary>Returns why the plan cannot be placed, or an empty string. The tray changes only on success.</summary>
    private static string ApplyPlanToRoom(BuildingRoomScene room, CraftingRecipeDefinition recipe, OptimizationPlan plan, OptimizeMode mode, bool isAlchemy)
    {
        string unavailable = UiTextHelper.L("炼制房间已变化，请重新打开。", "The crafting room has changed. Open this window again.");
        if (!GodotObject.IsInstanceValid(room) || (isAlchemy ? RoomAlchemyInputsRef : RoomForgeInputsRef) is not { } listRef
            || RoomContextRef == null || RoomSlotRef?.Invoke(room) is not { } facility
            || (isAlchemy ? RoomRecipeRef : RoomWorkRecipeRef)?.Invoke(room)?.Id != recipe.Id) return unavailable;
        if (IsBusy(room)) return UiTextHelper.L("正在炼制，完成后再放料。", "Crafting is in progress. Try again when it ends.");
        try
        {
            ScreenContext ctx = RoomContextRef(room);
            if (ctx.GetActiveWorld() is not { } world) return unavailable;
            var placedNow = ProposalTray(room, listRef(room).Where(x => x.HasValue).Select(x => x!.Value).ToList(), isAlchemy);
            var (tray, refusal) = TrayBuilder.Build(world, ctx.Content, facility.Id, recipe, plan.Inputs, GetRoomSlots(room, ctx.Content, isAlchemy),
                RoomToolRef?.Invoke(room), RoomCommissionedRef?.Invoke(room) ?? false, isAlchemy ? null : RoomForgePickRef?.Invoke(room), placedNow, mode);
            if (tray == null) return refusal;

            List<(string ItemId, int Quantity)?> inputs = listRef(room);
            inputs.Clear();
            inputs.AddRange(tray);
        }
        catch (Exception ex)
        {
            Console.WriteLine("GUIXU_CRAFTING_OPT_APPLY_ERR: " + ex.Message);
            return unavailable;
        }
        if (isAlchemy)
        {
            if (RoomTrayRef != null) RoomTrayRef(room) = true;
        }
        else
        {
            RoomMarkForgeTray?.Invoke(room, null);
        }
        RoomRequestRefresh?.Invoke(room, null);
        return string.Empty;
    }

    private static void OpenSourcingFor(
        BuildingRoomScene room,
        WorldSnapshot world,
        IContentCatalog content,
        CraftingRecipeDefinition recipe,
        IReadOnlyList<(string ItemId, int Quantity)> placed,
        int slots)
    {
        WorldCharacter pool = (RoomMaterialPool?.Invoke(room, new object[] { world }) as WorldCharacter) ?? world.PlayerCharacter;
        int toolTier = RoomToolRef?.Invoke(room)?.Tier ?? 0;
        CommissionTerms? commission = CommissionFor(room, world, content, recipe);
        string? prefPick = RoomForgePickRef?.Invoke(room);

        var req = BuildCraftContext(world, pool, content, recipe, placed, slots, EffectiveMode,
            ActiveState.TargetTierOverride, toolTier, commission, prefPick, UiPreferences.CraftFrugalFill, computeVanillaSavings: false);
        var plan = CraftOptimizer.Optimize(req);
        // A tray that blocks the target is not a shortage: ask what the recipe itself lacks.
        if (!plan.CanCraft && placed.Count > 0)
        {
            plan = CraftOptimizer.Optimize(req with { Placed = Array.Empty<(string, int)>() });
        }

        var extra = new List<string>();
        if (plan.Missing.Count == 0 && placed.Count > 0)
        {
            extra.AddRange(placed.Select(p => p.ItemId));
        }
        else if (plan.Missing.Count == 0)
        {
            var forge = content.CraftModel.ForgeOf(recipe.CraftDiscipline) ?? content.CraftModel.ForgeRules;
            var kind = forge.KindOf(recipe.ForgeClass);
            if (kind != null && kind.SlotList.Count > 0)
            {
                extra.AddRange(content.Items.All.Where(i => kind.SlotList[0].Accepts(i)).Take(4).Select(i => i.Id));
            }
        }

        SourcingSummary summary = MaterialSourcingService.BuildSummary(world, content, plan.Missing, extra, ModConfig.Current.SourcingSortMode, fillReserve: true);
        SourcingModal.Show(room, world, content, summary, () =>
        {
            if (GodotObject.IsInstanceValid(room))
            {
                RoomRequestRefresh?.Invoke(room, null);
            }
        }, sort => MaterialSourcingService.BuildSummary(world, content, plan.Missing, extra, sort, fillReserve: true));
    }

    private static void UpdateFrugalTooltip(Control root)
    {
        Button? frugalBtn = PatchUtil.FindByName<Button>(root, "RoomFrugalFill");
        if (frugalBtn != null && GodotObject.IsInstanceValid(frugalBtn))
        {
            RememberTooltip(frugalBtn);
            frugalBtn.TooltipText = UiTextHelper.L(
                "勾上后，一键放入只放起炼最少件数，正交叠加于「省/衡/质/利」策略之上。",
                "When checked, auto-fill caps ingredients to minimum required pieces (orthogonal to Econ/Bal/Qual/Profit modes).");
        }
    }

    private static IReadOnlyList<(string ItemId, int Quantity)> GetAlchemyPlaced(BuildingRoomScene room)
    {
        return RoomAlchemyPlaced?.Invoke(room, null) as IReadOnlyList<(string, int)>
            ?? Array.Empty<(string, int)>();
    }

    private static Button EnsureToolbarButton(Container bar, string name, Action onPressed)
    {
        Button? existing = bar.GetNodeOrNull<Button>(name);
        if (existing != null && GodotObject.IsInstanceValid(existing))
        {
            return existing;
        }
        Button btn = MakeSmallButton(name, "", onPressed);
        bar.AddChild(btn);
        return btn;
    }

    private static void StyleSmallButton(Button btn, bool golden)
    {
        if (golden) GameCompat.Golden(btn); else InkSkin.VenueButton(btn);
    }

    private static Button MakeSmallButton(string name, string text, Action onPressed, bool golden = false)
    {
        var btn = new Button
        {
            Name = name,
            Text = text,
            FocusMode = Control.FocusModeEnum.None,
            CustomMinimumSize = new Vector2(0f, 28f)
        };
        UiType.Apply(btn, UiType.Tier.Micro);
        StyleSmallButton(btn, golden);
        btn.Pressed += onPressed;
        return btn;
    }

    private static void CycleTier(int craftTier)
    {
        int maxT = Math.Clamp(craftTier, 1, 5);
        ActiveState.TargetTierOverride = ActiveState.TargetTierOverride >= maxT ? 0 : ActiveState.TargetTierOverride + 1;
        ActiveState.LastPlan = null;
    }

    private static void CycleStatBias(ForgeModelDefinition forge)
    {
        var stats = forge.Bias.Values.Distinct(StringComparer.Ordinal).OrderBy(s => s, StringComparer.Ordinal).ToList();
        if (stats.Count == 0) return;
        if (string.IsNullOrEmpty(ActiveState.TargetStatBias))
        {
            ActiveState.TargetStatBias = stats[0];
        }
        else
        {
            int idx = stats.IndexOf(ActiveState.TargetStatBias);
            ActiveState.TargetStatBias = (idx < 0 || idx + 1 >= stats.Count) ? null : stats[idx + 1];
        }
        ActiveState.LastPlan = null;
    }

    private static void CycleSpecialty(WorldCharacter pool, IContentCatalog content)
    {
        var ownedSpecs = pool.Items
            .Where(s => s.Quantity > 0 && GearSpecialtyRules.OfMaterial(content.CombatModel.Gear ?? GearLinesDefinition.Empty, s.ItemId) != null)
            .Select(s => s.ItemId)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();
        if (ownedSpecs.Count == 0)
        {
            ActiveState.TargetSpecialtyItemId = null;
            return;
        }
        if (string.IsNullOrEmpty(ActiveState.TargetSpecialtyItemId))
        {
            ActiveState.TargetSpecialtyItemId = ownedSpecs[0];
        }
        else
        {
            int idx = ownedSpecs.IndexOf(ActiveState.TargetSpecialtyItemId);
            ActiveState.TargetSpecialtyItemId = (idx < 0 || idx + 1 >= ownedSpecs.Count) ? null : ownedSpecs[idx + 1];
        }
        ActiveState.LastPlan = null;
    }
}
