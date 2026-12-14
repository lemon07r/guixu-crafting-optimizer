using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using Xgame.Application.Contracts;
using Xgame.Application.Crafting;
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
        public string LastPlanKey = "";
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
    private static readonly AccessTools.FieldRef<BuildingRoomScene, int>? RoomBagTierRef =
        PatchUtil.SafeFieldRef<BuildingRoomScene, int>("_bagTier");
    private static readonly AccessTools.FieldRef<BuildingRoomScene, string>? RoomForgePickRef =
        PatchUtil.SafeFieldRef<BuildingRoomScene, string>("_forgePick");
    private static readonly AccessTools.FieldRef<BuildingRoomScene, HBoxContainer?>? RoomAlchemyFrugalBarRef =
        PatchUtil.SafeFieldRef<BuildingRoomScene, HBoxContainer?>("_alchemyFrugalBar");

    private static readonly MethodInfo? RoomRequestRefresh = AccessTools.Method(typeof(BuildingRoomScene), "RequestRoomRefresh");
    private static readonly MethodInfo? RoomForgeRequest = AccessTools.Method(typeof(BuildingRoomScene), "ForgeRequest");
    private static readonly MethodInfo? RoomMaterialPool = AccessTools.Method(typeof(BuildingRoomScene), "MaterialPool");
    private static readonly MethodInfo? RoomAlchemyPlaced = AccessTools.Method(typeof(BuildingRoomScene), "AlchemyPlaced");
    private static readonly MethodInfo? RoomFillAlchemy = AccessTools.Method(typeof(BuildingRoomScene), "FillAlchemy");
    private static readonly MethodInfo? RoomFillForge = AccessTools.Method(typeof(BuildingRoomScene), "FillForge");

    private static readonly AccessTools.FieldRef<CraftingService, IContentCatalog>? CraftingContentRef =
        PatchUtil.SafeFieldRef<CraftingService, IContentCatalog>("content");

    [ThreadStatic]
    private static BuildingRoomScene? _activeRoom;

    public static void Apply(Harmony harmony)
    {
        PatchUtil.TryPatch(harmony,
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

        PatchUtil.TryPatch(harmony,
            AccessTools.Method(typeof(BuildingRoomScene), "AddForgeNeeds"),
            typeof(CraftingUiPatches), postfix: nameof(AfterAddForgeNeeds));
    }

    private static OptimizeMode EffectiveMode => ActiveState.ModeOverride ?? ModConfig.Current.Mode;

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
        if (CraftOptimizer.BypassTopUpPatch || !ModConfig.Current.Enabled || !ModConfig.Current.ReplaceVanillaFill || wonder)
        {
            return true;
        }
        OptimizeMode mode = EffectiveMode;
        if (mode == OptimizeMode.Vanilla || CraftingContentRef == null)
        {
            return true;
        }

        try
        {
            IContentCatalog content = CraftingContentRef(__instance);
            int targetTier = ActiveState.TargetTierOverride > 0
                ? ActiveState.TargetTierOverride
                : (requiredTier > 0 ? requiredTier : preferredTier);
            if (frugal && mode == OptimizeMode.Balanced)
            {
                mode = OptimizeMode.Economy;
            }

            string? prefOut = null;
            int toolTier = 0;
            bool commissioned = false;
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
                    commissioned = RoomCommissionedRef?.Invoke(_activeRoom) ?? false;
                }
            }

            var req = new OptimizationRequest(
                World: world,
                Owner: owner,
                Content: content,
                Recipe: recipe,
                Placed: placed,
                MaxDistinctSlots: Math.Max(1, slots),
                Mode: mode,
                TargetTier: targetTier,
                ToolTier: toolTier,
                Commissioned: commissioned,
                PreferredOutputId: string.IsNullOrEmpty(prefOut) ? null : prefOut,
                TargetStatBias: ActiveState.TargetStatBias,
                TargetSpecialtyItemId: ActiveState.TargetSpecialtyItemId,
                Frugal: frugal,
                ComputeVanillaSavings: false);
            OptimizationPlan plan = CraftOptimizer.Optimize(req);

            if (plan.CanCraft && plan.Inputs.Count > 0)
            {
                __result = plan.Inputs;
                return false;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("GUIXU_CRAFTING_OPT_TOPUP_ERR: " + ex.Message);
        }
        return true;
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
            if (content.CraftModel.Refine is not GearRefineDefinition rules) return;
            int itemTier = content.Items.Find(stack.ItemId)?.Tier ?? 1;
            int matTier = kind == GearRefineKind.TierUp ? itemTier + 1 : itemTier;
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
            if (!ModConfig.Current.IsProtected(__result)) return;
            int itemTier = content.Items.Find(stack.ItemId)?.Tier ?? 1;
            int matTier = kind == GearRefineKind.TierUp ? itemTier + 1 : itemTier;
            string? alt = person.Items
                .Where(s => s.Quantity > ModConfig.Current.ReserveMinStock
                    && content.Items.Find(s.ItemId) is ItemDefinition d
                    && ItemTaxonomy.IsWonderMaterial(d) && d.Tier == matTier && !ModConfig.Current.IsProtected(d.Id))
                .Select(s => content.Items.Find(s.ItemId)!)
                .OrderBy(d => MaterialValuer.EffectiveCost(d, 1, content))
                .FirstOrDefault()?.Id;
            if (!string.IsNullOrEmpty(alt))
            {
                __result = alt;
            }
        }
        catch { }
    }

    private static void AfterBuildAlchemyTray(BuildingRoomScene __instance)
    {
        if (!ModConfig.Current.Enabled || RoomContextRef == null || RoomRecipeRef == null || RoomAlchemyFrugalBarRef == null) return;
        _activeRoom = __instance;
        try
        {
            HBoxContainer? bar = RoomAlchemyFrugalBarRef(__instance);
            if (bar == null || !GodotObject.IsInstanceValid(bar)) return;

            ScreenContext ctx = RoomContextRef(__instance);
            WorldSnapshot? world = ctx.GetActiveWorld();
            CraftingRecipeDefinition? recipe = RoomRecipeRef(__instance);
            bool showForgeBar = world != null && recipe != null && recipe.IsForge;

            // RoomRegion("tray", true, ...) persists children across refreshes: always toggle visibility and read live state in handlers!
            Button modeBtn = EnsureToolbarButton(bar, "CraftOptModeBtn", () =>
            {
                CycleMode();
                if (GodotObject.IsInstanceValid(__instance)) RoomRequestRefresh?.Invoke(__instance, null);
            });
            modeBtn.Visible = showForgeBar;

            Button tierBtn = EnsureToolbarButton(bar, "CraftOptTierBtn", () =>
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

            Button srcBtn = EnsureToolbarButton(bar, "CraftOptSourceBtn", () =>
            {
                if (!GodotObject.IsInstanceValid(__instance)) return;
                ScreenContext c = RoomContextRef(__instance);
                WorldSnapshot? w = c.GetActiveWorld();
                CraftingRecipeDefinition? r = RoomRecipeRef(__instance);
                if (w != null && r != null)
                {
                    OpenSourcingFor(__instance, w, c.Content, r, GetAlchemyPlaced(__instance));
                }
            });
            srcBtn.Visible = showForgeBar;

            Button cfgBtn = EnsureToolbarButton(bar, "CraftOptCfgBtn", () =>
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

            if (!showForgeBar) return;

            modeBtn.Text = UiTextHelper.ModeName(EffectiveMode);
            PatchUtil.SetTooltip(modeBtn, UiTextHelper.L("筹算模式", "Optimizer Mode"),
                UiTextHelper.L("点击切换：省料 / 均衡 / 极品 / 原版", "Click to cycle: Economy / Balanced / Quality / Vanilla"));

            tierBtn.Text = ActiveState.TargetTierOverride > 0
                ? UiTextHelper.TierName(ActiveState.TargetTierOverride)
                : UiTextHelper.L("自动品", "Auto T");
            PatchUtil.SetTooltip(tierBtn, UiTextHelper.L("目标品阶", "Target Grade"),
                UiTextHelper.L("切换目标成品品阶（自动或一～五品）", "Cycle target output grade (Auto or T1-T5)"));

            srcBtn.Text = UiTextHelper.L("寻材", "Source");
            PatchUtil.SetTooltip(srcBtn, UiTextHelper.L("寻材与缺料清单", "Material Sourcing"),
                UiTextHelper.L("查看缺料坊市价格、库存、采集点与路程天数", "Compare shop prices, stock, gathering sites & travel days"));

            cfgBtn.Text = "F6";
            PatchUtil.SetTooltip(cfgBtn, UiTextHelper.L("炼制筹算设置", "Optimizer Settings"),
                UiTextHelper.L("打开设置与珍材保护面板 (F6)", "Open settings & material protection (F6)"));
        }
        catch (Exception ex)
        {
            Console.WriteLine("GUIXU_CRAFTING_OPT_ALCHEMY_TRAY_ERR: " + ex.Message);
        }
    }

    private static void AfterBuildAlchemyFooter(BuildingRoomScene __instance, WorldSnapshot world)
    {
        if (!ModConfig.Current.Enabled || !ModConfig.Current.ShowPreviews || RoomContextRef == null || RoomRecipeRef == null) return;
        _activeRoom = __instance;
        try
        {
            Control? actionPanel = PatchUtil.FindByName<Control>(__instance, "RoomAlchemyAction");
            if (actionPanel == null) return;

            ScreenContext ctx = RoomContextRef(__instance);
            CraftingRecipeDefinition? recipe = RoomRecipeRef(__instance);
            if (recipe == null || !recipe.IsForge) return;

            var placed = GetAlchemyPlaced(__instance);
            WorldCharacter pool = (RoomMaterialPool?.Invoke(__instance, new object[] { world }) as WorldCharacter) ?? world.PlayerCharacter;
            int toolTier = RoomToolRef?.Invoke(__instance)?.Tier ?? 0;
            bool commissioned = RoomCommissionedRef?.Invoke(__instance) ?? false;

            var plan = CraftOptimizer.Optimize(new OptimizationRequest(
                world, pool, ctx.Content, recipe, placed, 6, EffectiveMode,
                ActiveState.TargetTierOverride, toolTier, Commissioned: commissioned));

            ForgeModelDefinition forge = ctx.Content.CraftModel.ForgeOf(recipe.CraftDiscipline) ?? ctx.Content.CraftModel.ForgeRules;
            string tip = CraftPreviewBuilder.BuildTooltip(plan, EffectiveMode, ctx.Content, forge, recipe);
            Control? press = PatchUtil.FindByName<Control>(actionPanel, "RoomAlchemyPress") ?? actionPanel;
            PatchUtil.SetTooltip(press, UiTextHelper.L("炼制筹算预测", "Crafting Optimizer Preview"), tip);
        }
        catch { }
    }

    private static void AfterBuildForgeWorkspace(BuildingRoomScene __instance, WorldSnapshot world)
    {
        if (!ModConfig.Current.Enabled || RoomContextRef == null || RoomWorkRecipeRef == null) return;
        _activeRoom = __instance;
        try
        {
            VBoxContainer? ws = PatchUtil.FindByName<VBoxContainer>(__instance, "RoomCraftWorkspace");
            HBoxContainer? topMiddle = ws != null ? PatchUtil.FindByName<HBoxContainer>(ws, "RoomForgeTopMiddle") : null;
            if (ws == null || topMiddle == null) return;

            ScreenContext ctx = RoomContextRef(__instance);
            CraftingRecipeDefinition? recipe = RoomWorkRecipeRef(__instance);
            if (recipe == null || !recipe.IsForge) return;

            var placed = Array.Empty<(string ItemId, int Quantity)>();
            int slots = 6;
            string? prefPick = RoomForgePickRef?.Invoke(__instance);
            if (RoomForgeRequest?.Invoke(__instance, null) is WorkshopCraftRequest req)
            {
                placed = req.Inputs.Select(i => (i.ItemId, i.Quantity)).ToArray();
            }

            WorldCharacter pool = (RoomMaterialPool?.Invoke(__instance, new object[] { world }) as WorldCharacter) ?? world.PlayerCharacter;
            int toolTier = RoomToolRef?.Invoke(__instance)?.Tier ?? 0;
            bool commissioned = RoomCommissionedRef?.Invoke(__instance) ?? false;

            // Compact Optimizer Row inside RoomForgeTopMiddle
            var modeBtn = MakeSmallButton("CraftOptModeBtn", UiTextHelper.ModeName(EffectiveMode), () =>
            {
                CycleMode();
                RoomRequestRefresh?.Invoke(__instance, null);
            }, EffectiveMode != OptimizeMode.Vanilla);
            PatchUtil.SetTooltip(modeBtn, UiTextHelper.L("筹算模式", "Optimizer Mode"),
                UiTextHelper.L("点击切换：省料 / 均衡 / 极品 / 原版", "Cycle: Economy / Balanced / Quality / Vanilla"));
            topMiddle.AddChild(modeBtn);

            var tierBtn = MakeSmallButton("CraftOptTierBtn",
                ActiveState.TargetTierOverride > 0 ? UiTextHelper.TierName(ActiveState.TargetTierOverride) : UiTextHelper.L("自动品", "Auto T"),
                () =>
                {
                    CycleTier(world.PlayerCharacter.TierOf(recipe.CraftDiscipline));
                    RoomRequestRefresh?.Invoke(__instance, null);
                }, ActiveState.TargetTierOverride > 0);
            PatchUtil.SetTooltip(tierBtn, UiTextHelper.L("目标品阶", "Target Grade"),
                UiTextHelper.L("切换目标成品品阶（自动或一～五品）", "Cycle target output grade"));
            topMiddle.AddChild(tierBtn);

            // Stat Bias & Regional Specialty buttons for Artificing gear
            ForgeModelDefinition forge = ctx.Content.CraftModel.ForgeOf(recipe.CraftDiscipline) ?? ctx.Content.CraftModel.ForgeRules;
            if (recipe.CraftDiscipline == "炼器")
            {
                string statLabel = string.IsNullOrEmpty(ActiveState.TargetStatBias)
                    ? UiTextHelper.L("副词:自动", "Affix:Auto")
                    : UiTextHelper.L("副:", "Aff:") + CraftPreviewBuilder.StatLabel(ActiveState.TargetStatBias);
                var statBtn = MakeSmallButton("CraftOptStatBtn", statLabel, () =>
                {
                    CycleStatBias(forge);
                    RoomRequestRefresh?.Invoke(__instance, null);
                }, !string.IsNullOrEmpty(ActiveState.TargetStatBias));
                PatchUtil.SetTooltip(statBtn, UiTextHelper.L("定向副词条 (>50%)", "Target Line 2 Affix (>50%)"),
                    UiTextHelper.L("切换 >50% 必出副词条属性方向", "Cycle >50% guaranteed Line 2 stat bias"));
                topMiddle.AddChild(statBtn);

                string specLabel = string.IsNullOrEmpty(ActiveState.TargetSpecialtyItemId)
                    ? UiTextHelper.L("前缀:无", "Region:None")
                    : UiTextHelper.L("前缀:", "Reg:") + UiTextHelper.T(GearSpecialtyRules.OfMaterial(ctx.Content.CombatModel.Gear ?? GearLinesDefinition.Empty, ActiveState.TargetSpecialtyItemId)?.Origin ?? "特产");
                var specBtn = MakeSmallButton("CraftOptSpecBtn", specLabel, () =>
                {
                    CycleSpecialty(pool, ctx.Content);
                    RoomRequestRefresh?.Invoke(__instance, null);
                }, !string.IsNullOrEmpty(ActiveState.TargetSpecialtyItemId));
                PatchUtil.SetTooltip(specBtn, UiTextHelper.L("定向地域前缀 (>50%)", "Target Regional Prefix (>50%)"),
                    UiTextHelper.L("切换背包已有地域特产材料，自动凑齐 >50% 必出地域前缀", "Cycle owned regional specialty materials (>50% guaranteed prefix)"));
                topMiddle.AddChild(specBtn);
            }

            if (ModConfig.Current.ShowPreviews)
            {
                var plan = CraftOptimizer.Optimize(new OptimizationRequest(
                    world, pool, ctx.Content, recipe, placed, slots, EffectiveMode,
                    ActiveState.TargetTierOverride, toolTier, Commissioned: commissioned,
                    PreferredOutputId: string.IsNullOrEmpty(prefPick) ? null : prefPick,
                    TargetStatBias: ActiveState.TargetStatBias,
                    TargetSpecialtyItemId: ActiveState.TargetSpecialtyItemId));

                var pillBtn = MakeSmallButton("CraftOptPillBtn", CraftPreviewBuilder.BuildPillText(plan, EffectiveMode, ctx.Content), () =>
                {
                    OpenSourcingFor(__instance, world, ctx.Content, recipe, placed);
                }, plan.CanCraft && plan.VanillaBaseCost > plan.TotalBaseCost);
                PatchUtil.SetTooltip(pillBtn, UiTextHelper.L("炼制筹算预测", "Crafting Optimizer Preview"),
                    CraftPreviewBuilder.BuildTooltip(plan, EffectiveMode, ctx.Content, forge, recipe));
                topMiddle.AddChild(pillBtn);
            }
            else
            {
                var srcBtn = MakeSmallButton("CraftOptSourceBtn", UiTextHelper.L("寻材", "Source"), () =>
                {
                    OpenSourcingFor(__instance, world, ctx.Content, recipe, placed);
                });
                PatchUtil.SetTooltip(srcBtn, UiTextHelper.L("寻材与缺料清单", "Material Sourcing"),
                    UiTextHelper.L("查看坊市价格、库存与采集点", "Compare shop prices, stock & gathering sites"));
                topMiddle.AddChild(srcBtn);
            }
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
            var btn = MakeSmallButton("CraftOptNeedsSourceBtn", UiTextHelper.L("筹算寻材", "Opt Source"), () =>
            {
                OpenSourcingFor(__instance, world, ctx.Content, recipe, Array.Empty<(string, int)>());
            });
            PatchUtil.SetTooltip(btn, UiTextHelper.L("寻材与缺料清单", "Material Sourcing"),
                UiTextHelper.L("查看缺料坊市价格、库存、采集点与路程天数", "Compare shop prices, stock, gathering sites & travel days"));
            footer.AddChild(btn);
        }
        catch { }
    }

    private static void OpenSourcingFor(
        BuildingRoomScene room,
        WorldSnapshot world,
        IContentCatalog content,
        CraftingRecipeDefinition recipe,
        IReadOnlyList<(string ItemId, int Quantity)> placed)
    {
        WorldCharacter pool = (RoomMaterialPool?.Invoke(room, new object[] { world }) as WorldCharacter) ?? world.PlayerCharacter;
        var plan = CraftOptimizer.Optimize(new OptimizationRequest(
            world, pool, content, recipe, placed, 6, EffectiveMode, ActiveState.TargetTierOverride,
            TargetStatBias: ActiveState.TargetStatBias, TargetSpecialtyItemId: ActiveState.TargetSpecialtyItemId,
            ComputeVanillaSavings: false));

        var extra = new List<string>();
        if (plan.Missing.Count == 0 && placed.Count > 0)
        {
            extra.AddRange(placed.Select(p => p.ItemId));
        }
        else if (plan.Missing.Count == 0)
        {
            // Show top owned/relevant materials for recipe
            var forge = content.CraftModel.ForgeOf(recipe.CraftDiscipline) ?? content.CraftModel.ForgeRules;
            var kind = forge.KindOf(recipe.ForgeClass);
            if (kind != null && kind.SlotList.Count > 0)
            {
                extra.AddRange(content.Items.All.Where(i => kind.SlotList[0].Accepts(i)).Take(4).Select(i => i.Id));
            }
        }

        SourcingSummary summary = MaterialSourcingService.BuildSummary(world, content, plan.Missing, extra);
        SourcingModal.Show(room, world, content, summary, () =>
        {
            if (GodotObject.IsInstanceValid(room))
            {
                RoomRequestRefresh?.Invoke(room, null);
            }
        });
    }

    private static IReadOnlyList<(string ItemId, int Quantity)> GetAlchemyPlaced(BuildingRoomScene room)
    {
        return RoomAlchemyPlaced?.Invoke(room, null) as IReadOnlyList<(string, int)>
            ?? Array.Empty<(string, int)>();
    }

    private static Button EnsureToolbarButton(HBoxContainer bar, string name, Action onPressed)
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
        if (golden) InkSkin.Golden(btn); else InkSkin.VenueButton(btn);
        btn.Pressed += onPressed;
        return btn;
    }

    private static void CycleMode()
    {
        OptimizeMode cur = EffectiveMode;
        ActiveState.ModeOverride = cur switch
        {
            OptimizeMode.Economy => OptimizeMode.Balanced,
            OptimizeMode.Balanced => OptimizeMode.Quality,
            OptimizeMode.Quality => OptimizeMode.Vanilla,
            _ => OptimizeMode.Economy
        };
        ActiveState.LastPlan = null;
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
