using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Xgame.Application.Contracts;
using Xgame.Application.Crafting;
using Xgame.Domain.Content;
using Xgame.Domain.World;
using Xgame.GodotPresentation.Ui;

namespace CraftingOptimizer;

internal static class PlannerModal
{
    private static ModalShell? _shell;

    private static int _targetTier;
    private static int _batchCount = 1;
    private static PlannerScope _scope = PlannerScope.ObtainableNow;
    private static string? _targetBias;
    private static string? _targetSpecId;
    private static int _selectedIdx;
    private static int _roomToolTier;

    // A solve takes longer than this, so a frame normally holds one.
    private const double FrameBudgetMs = 8.0;
    private static readonly PlannerSession Session = new();
    private static SceneTree? _tree;
    private static Action? _render;
    private static Action? _refresh;
    private static string _failure = string.Empty;

    public static void Hide() => _shell?.Hide();

    public static void Show(
        Control host,
        WorldSnapshot world,
        IContentCatalog content,
        CraftingRecipeDefinition recipe,
        int maxDistinctSlots,
        int initialTier,
        int toolTier,
        CommissionTerms? commission,
        string? preferredOutputId,
        Func<OptimizationPlan, OptimizeMode, string>? onApplyToTray = null,
        Func<WorldSnapshot?>? liveWorld = null,
        int roomToolTier = 0)
    {
        EnsureBuilt(host);
        if (_shell == null) return;

        _targetTier = initialTier;
        _roomToolTier = roomToolTier;
        _selectedIdx = 0;
        Recalculate(host, world, content, recipe, maxDistinctSlots, toolTier, commission, preferredOutputId, onApplyToTray, liveWorld);
        _shell.Show();
    }

    /// <summary>Plans again when a setting changes while the window is open.</summary>
    internal static void SettingsChanged()
    {
        if (_shell?.IsOpen == true) _refresh?.Invoke();
    }

    private static void Stop()
    {
        StopTicking();
        _render = null;
        _refresh = null;
        Session.Cancel();
    }

    private static void StopTicking()
    {
        if (_tree != null && GodotObject.IsInstanceValid(_tree)) _tree.ProcessFrame -= Tick;
        _tree = null;
    }

    private static void Tick()
    {
        try
        {
            if (!Session.Step(FrameBudgetMs) && Session.Running) return;
        }
        catch (Exception ex)
        {
            Console.WriteLine("GUIXU_CRAFTING_OPT_PLAN_ERR: " + ex.Message);
            _failure = UiTextHelper.L("筹算出错，请重新打开此窗口。", "Planning failed. Open this window again.");
        }
        StopTicking();
        if (_shell?.IsOpen == true) _render?.Invoke();
    }

    /// <summary>Plans for the live world, tray tool and settings. Returns at once; the window shows that it is calculating.</summary>
    private static void Recalculate(
        Control host,
        WorldSnapshot world,
        IContentCatalog content,
        CraftingRecipeDefinition recipe,
        int maxDistinctSlots,
        int toolTier,
        CommissionTerms? commission,
        string? preferredOutputId,
        Func<OptimizationPlan, OptimizeMode, string>? onApplyToTray,
        Func<WorldSnapshot?>? liveWorld)
    {
        _refresh = () => Recalculate(host, world, content, recipe, maxDistinctSlots, toolTier, commission, preferredOutputId, onApplyToTray, liveWorld);
        world = liveWorld?.Invoke() ?? world;
        _failure = string.Empty;
        ModConfig config = ModConfig.Current;
        ShoppingBasket.EnsureWorld(world);
        var (tier, batches, scope, bias, specialty) = (_targetTier, _batchCount, _scope, _targetBias, _targetSpecId);
        Session.Request(
            (world, content, recipe, maxDistinctSlots, toolTier, commission, preferredOutputId, (CraftingUiPatches.SettingsRevision, PlanReservations.Revision), (tier, batches, scope, bias, specialty)),
            () => RecipePlannerService.PlanSteps(
                world, content, recipe, maxDistinctSlots, tier, batches, scope, bias, specialty,
                config.MinQualityTarget, config.MinQualityChancePct, toolTier, commission, preferredOutputId, _roomToolTier));
        _render = () => Rebuild(host, world, content, recipe, maxDistinctSlots, toolTier, commission, preferredOutputId, onApplyToTray, liveWorld);
        if (Session.Running && _tree == null)
        {
            _tree = host.GetTree();
            _tree.ProcessFrame += Tick;
        }
        _render();
    }

    private static void EnsureBuilt(Control host)
    {
        if (_shell != null && GodotObject.IsInstanceValid(_shell.Layer)) return;

        Node root = host.GetTree().Root;
        _shell = ModalShell.Build(
            root,
            "CraftingOptPlannerLayer",
            UiTextHelper.L("配方筹算规划（跨库存寻优）", "Optimal Recipe Planner"),
            anchorLeft: 0.08f,
            anchorRight: 0.92f,
            anchorTop: 0.07f,
            anchorBottom: 0.93f,
            onClose: Stop);
    }

    private static void Rebuild(
        Control host,
        WorldSnapshot world,
        IContentCatalog content,
        CraftingRecipeDefinition recipe,
        int maxDistinctSlots,
        int toolTier,
        CommissionTerms? commission,
        string? preferredOutputId,
        Func<OptimizationPlan, OptimizeMode, string>? onApplyToTray,
        Func<WorldSnapshot?>? liveWorld)
    {
        if (_shell == null || _refresh is not { } Refresh) return;
        VBoxContainer body = _shell.Body;
        foreach (Node child in body.GetChildren())
        {
            body.RemoveChild(child);
            child.QueueFree();
        }


        // The game names a recipe after its weapon class or pill effect, so say what the name is.
        body.AddChild(ModalShell.MakeWrapLabel(UiTextHelper.L("类别：", "Category: ") + UiTextHelper.T(recipe.DisplayName), UiType.Tier.Action, InkSkin.Rooms.Gold));

        // Controls Bar: Grade + Batch + Scope (wrapping HFlowContainer)
        var ctrlRow = ModalShell.MakeFlow(8, 8);
        body.AddChild(ctrlRow);

        void Caption(string text)
        {
            var label = new Label { Text = text, VerticalAlignment = VerticalAlignment.Center };
            UiType.Apply(label, UiType.Tier.Caption);
            label.AddThemeColorOverride("font_color", InkSkin.Rooms.Muted);
            ctrlRow.AddChild(label);
        }

        // Grade buttons (Auto + 1..maxTier)
        var products = new CraftingService(content).RecipeProducts(recipe);
        var tiers = products.Select(p => Math.Max(1, p.Tier)).Distinct().OrderBy(t => t).ToList();
        if (tiers.Count > 1)
        {
            Caption(UiTextHelper.L("目标品阶：", "Target tier:"));
            var autoBtn = MakeBtn(UiTextHelper.L("自动品", "Auto"), _targetTier == 0);
            autoBtn.Pressed += () => { _targetTier = 0; _selectedIdx = 0; Refresh(); };
            ctrlRow.AddChild(autoBtn);

            foreach (int t in tiers.Take(6))
            {
                var tBtn = MakeBtn(UiTextHelper.TierName(t), _targetTier == t);
                tBtn.Pressed += () => { _targetTier = t; _selectedIdx = 0; Refresh(); };
                ctrlRow.AddChild(tBtn);
            }
        }

        // Batch count
        Caption(UiTextHelper.L("炉数：", "Batches:"));
        foreach (int b in new[] { 1, 3, 5, 10 })
        {
            var bBtn = MakeBtn($"×{b}", _batchCount == b);
            bBtn.Pressed += () => { _batchCount = b; Refresh(); };
            ctrlRow.AddChild(bBtn);
        }

        // Scope toggle
        var scopeBtn = MakeBtn(
            _scope == PlannerScope.ObtainableNow
                ? UiTextHelper.L("当前可得", "Obtainable")
                : UiTextHelper.L("全图鉴推演", "All Catalog"),
            _scope == PlannerScope.TheoreticalAll);
        scopeBtn.Pressed += () =>
        {
            _scope = _scope == PlannerScope.ObtainableNow ? PlannerScope.TheoreticalAll : PlannerScope.ObtainableNow;
            _selectedIdx = 0;
            Refresh();
        };
        ctrlRow.AddChild(scopeBtn);

        // Target Affix & Regional Specialty Explorer (include home warehouse via MaterialPoolAt)
        var ownedMap = new Dictionary<string, int>(StringComparer.Ordinal);
        WorldCharacter matPool = new CraftingService(content).MaterialPoolAt(world, world.PlayerPersonId, world.PlayerCharacter.LocationId);
        foreach (ItemStack s in matPool.Items)
        {
            if (s.Quantity > 0 && ItemOperations.CountsById(s)) ownedMap[s.ItemId] = ownedMap.GetValueOrDefault(s.ItemId) + s.Quantity;
        }

        var biases = RecipePlannerService.ListExplorableBiases(content, recipe, ownedMap);
        var specs = RecipePlannerService.ListExplorableSpecialties(content, recipe, ownedMap);

        if (biases.Count > 0 || specs.Count > 0)
        {
            var targetRow = ModalShell.MakeFlow(8, 8);
            body.AddChild(targetRow);

            if (biases.Count > 0)
            {
                var biasCycle = MakeBtn(
                    UiTextHelper.L("第二条: ", "Line2: ") + (string.IsNullOrEmpty(_targetBias) ? UiTextHelper.L("不限", "Any") : UiTextHelper.StatName(_targetBias)),
                    !string.IsNullOrEmpty(_targetBias));
                biasCycle.Pressed += () =>
                {
                    if (string.IsNullOrEmpty(_targetBias))
                    {
                        _targetBias = biases[0].Id;
                    }
                    else
                    {
                        int idx = biases.ToList().FindIndex(b => b.Id == _targetBias);
                        _targetBias = (idx >= 0 && idx + 1 < biases.Count) ? biases[idx + 1].Id : null;
                    }
                    _selectedIdx = 0;
                    Refresh();
                };
                targetRow.AddChild(biasCycle);
            }

            if (specs.Count > 0)
            {
                string curSpecName = specs.FirstOrDefault(s => s.Id == _targetSpecId)?.Name ?? UiTextHelper.L("不限", "Any");
                var specCycle = MakeBtn(
                    UiTextHelper.L("产区词缀: ", "Regional: ") + curSpecName,
                    !string.IsNullOrEmpty(_targetSpecId));
                specCycle.Pressed += () =>
                {
                    if (string.IsNullOrEmpty(_targetSpecId))
                    {
                        _targetSpecId = specs[0].Id;
                    }
                    else
                    {
                        int idx = specs.ToList().FindIndex(s => s.Id == _targetSpecId);
                        _targetSpecId = (idx >= 0 && idx + 1 < specs.Count) ? specs[idx + 1].Id : null;
                    }
                    _selectedIdx = 0;
                    Refresh();
                };
                targetRow.AddChild(specCycle);
            }
        }

        if (PlanReservations.Plans.Count > 0)
        {
            var heldRow = ModalShell.MakeFlow(8, 8);
            body.AddChild(heldRow);
            var heldLabel = new Label { Text = UiTextHelper.L("已预留（点击释放）：", "Reserved (click to release):"), VerticalAlignment = VerticalAlignment.Center };
            UiType.Apply(heldLabel, UiType.Tier.Caption);
            heldLabel.AddThemeColorOverride("font_color", InkSkin.Rooms.Muted);
            heldRow.AddChild(heldLabel);
            foreach (SavedPlan held in PlanReservations.Plans)
            {
                var heldBtn = MakeBtn($"{held.Name(content)} ✕", true);
                PatchUtil.SetTooltip(heldBtn, UiTextHelper.L("释放此方案", "Release this plan"),
                    UiTextHelper.L("材料重新可用，并从采购清单中减去。动手炼制此方案前先释放。", "Its materials become available again and leave the shopping list. Release it before you craft it."));
                heldBtn.Pressed += () => { PlanReservations.Release(held); Refresh(); };
                heldRow.AddChild(heldBtn);
            }
        }

        if (Session.Result is not { } result)
        {
            body.AddChild(ModalShell.MakeWrapLabel(
                _failure.Length > 0 ? _failure : UiTextHelper.L("正在筹算……", "Calculating…"),
                UiType.Tier.Body, _failure.Length > 0 ? InkSkin.Rooms.Warning : InkSkin.Rooms.Text));
            return;
        }

        if (result.Compatibility.Kind != TargetCompatKind.None && !string.IsNullOrEmpty(result.Compatibility.Message))
        {
            body.AddChild(ModalShell.MakeWrapLabel(
                result.Compatibility.Message,
                UiType.Tier.Caption,
                result.Compatibility.Kind == TargetCompatKind.Incompatible ? InkSkin.Rooms.Warning : InkSkin.Rooms.Positive));
        }

        if (result.Entries.Count == 0)
        {
            body.AddChild(ModalShell.MakeWrapLabel(
                UiTextHelper.L("此条件下无可用配方（可尝试切换「全图鉴推演」或放宽目标）。",
                    "No valid plan found for these constraints (try 'All Catalog' or relax targets)."),
                UiType.Tier.Body, InkSkin.Rooms.Warning));
            return;
        }

        if (_selectedIdx >= result.Entries.Count) _selectedIdx = 0;

        // Plan Selector Cards
        var planList = ModalShell.MakeFlow(8, 8);
        body.AddChild(planList);

        for (int i = 0; i < result.Entries.Count; i++)
        {
            int idx = i;
            PlannedRecipeEntry e = result.Entries[i];
            string chip = $"{e.Label}\n" +
                UiTextHelper.L($"顶{e.LowestTopPct:0}% | 缺{e.TotalMissingCount}", $"Top {e.LowestTopPct:0}% | Miss {e.TotalMissingCount}");
            var pBtn = MakeBtn(chip, i == _selectedIdx);
            pBtn.CustomMinimumSize = new Vector2(180f, 68f);
            pBtn.Pressed += () => { _selectedIdx = idx; _render?.Invoke(); };
            planList.AddChild(pBtn);
        }

        // Selected Plan Details
        PlannedRecipeEntry sel = result.Entries[_selectedIdx];
        string outName = !string.IsNullOrEmpty(sel.Plan.OutputItemId)
            ? UiTextHelper.ItemName(content, sel.Plan.OutputItemId)
            : UiTextHelper.T(recipe.DisplayName);

        // Trays of a mixed run have their own odds and guarantees, listed below.
        bool mixed = sel.Batches.Count > 1;
        string odds = mixed ? string.Empty : UiTextHelper.L("（", " (") + RecipePlannerService.OddsText(sel.Plan) + UiTextHelper.L("）", ")");
        body.AddChild(ModalShell.MakeWrapLabel(
            UiTextHelper.L("方案：", "Plan: ") + $"{sel.Label} → {UiTextHelper.TierName(sel.Plan.ResolvedTier)} {outName} ×{sel.TotalUnits}{odds}",
            UiType.Tier.Action, InkSkin.Rooms.Gold));

        if (!mixed && RecipePlannerService.GuaranteeText(sel.Plan) is { Length: > 0 } guaranteed)
        {
            body.AddChild(ModalShell.MakeWrapLabel(guaranteed, UiType.Tier.Caption, InkSkin.Rooms.Positive));
        }

        foreach (string note in WearAdvice.For(world, content, recipe, sel.Plan.OutputItemId, commission != null, _targetTier))
        {
            body.AddChild(ModalShell.MakeWrapLabel(note, UiType.Tier.Caption, InkSkin.Rooms.Positive));
        }

        if (!string.IsNullOrEmpty(sel.MultiBatchNote))
        {
            body.AddChild(ModalShell.MakeWrapLabel(sel.MultiBatchNote, UiType.Tier.Caption, InkSkin.Rooms.Positive));
        }

        // Ingredient Breakdown with direct Source button
        Dictionary<string, int> reservedShare = sel.Ingredients.ToDictionary(x => x.ItemId, x => x.ReservedShort, StringComparer.Ordinal);
        foreach (PlannedIngredient ing in sel.Ingredients)
        {
            var row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            row.AddThemeConstantOverride("separation", 8);
            body.AddChild(row);

            string missPart = ing.MissingQty > 0
                ? UiTextHelper.L($"缺 {ing.MissingQty} (约{ing.EstAcquisitionStones}灵石)", $"Miss {ing.MissingQty} (~{ing.EstAcquisitionStones}s)")
                : UiTextHelper.L("已齐备", "Owned");
            var iLbl = ModalShell.MakeWrapLabel(
                $"  • {(ing.Named ? UiTextHelper.TierName(ing.Tier) + " " : "")}{ing.ItemName} ×{ing.TotalNeed}  |  {UiTextHelper.L($"可用 {ing.OwnedUsable}", $"Usable {ing.OwnedUsable}")}"
                    + (ing.Reserve > 0 ? UiTextHelper.L($"（另留 {ing.Reserve}）", $" (keeps {ing.Reserve})") : "") + $"  |  {missPart}",
                UiType.Tier.Caption,
                ing.MissingQty > 0 ? InkSkin.Rooms.Text : InkSkin.Rooms.Positive);
            row.AddChild(iLbl);

            var srcBtn = MakeBtn(UiTextHelper.L("寻材", "Source"), false);
            srcBtn.CustomMinimumSize = new Vector2(96f, 44f);
            int sourceQty = ing.MissingQty > 0 ? ing.MissingQty + ing.ReservedShort : 1;
            srcBtn.Pressed += () =>
            {
                var single = MaterialSourcingService.BuildSingleItemSummary(world, content, ing.ItemId, sourceQty, ModConfig.Current.SourcingSortMode);
                SourcingModal.Show(host, world, content, single, Refresh, s => MaterialSourcingService.BuildSingleItemSummary(world, content, ing.ItemId, sourceQty, s), reservedShare);
            };
            row.AddChild(srcBtn);
        }

        if (sel.Ingredients.Any(i => i.MissingQty > 0 && i.ReservedShort > 0))
        {
            body.AddChild(ModalShell.MakeWrapLabel(
                UiTextHelper.L("这里的缺量与灵石只算本方案；寻材路线会连同已预留方案所需的相同材料一起计算。",
                    "Missing amounts and stones here are for this plan only. Source also covers what reserved plans need of the same materials."),
                UiType.Tier.Caption, InkSkin.Rooms.Muted));
        }

        foreach (string u in sel.UnmetRequirements)
        {
            body.AddChild(ModalShell.MakeWrapLabel("⚠ " + u, UiType.Tier.Caption, InkSkin.Rooms.Warning));
        }

        // Footer Action Buttons
        var foot = ModalShell.MakeFlow(10, 8);
        body.AddChild(foot);

        if (sel.TotalMissingCount > 0)
        {
            var missingReqs = sel.Ingredients
                .Where(i => i.MissingQty > 0)
                .Select(i => new MissingRequirement(i.ItemName, i.Tier, i.MissingQty + i.ReservedShort, new[] { i.ItemId }, false))
                .ToList();

            var srcAllBtn = MakeBtn(UiTextHelper.L($"一键寻缺料 (约 {sel.EstMissingStones} 灵石)", $"Source Missing (~{sel.EstMissingStones}s)"), true);
            srcAllBtn.Pressed += () =>
            {
                var sum = MaterialSourcingService.BuildSummary(world, content, missingReqs, null, ModConfig.Current.SourcingSortMode);
                SourcingModal.Show(host, world, content, sum, Refresh, s => MaterialSourcingService.BuildSummary(world, content, missingReqs, null, s), reservedShare);
            };
            foot.AddChild(srcAllBtn);

            var addBasketBtn = MakeBtn(UiTextHelper.L("加入采购清单", "Add Missing to List"), false);
            addBasketBtn.Pressed += () =>
            {
                // The list subtracts owned stock itself.
                ShoppingBasket.AddPlan(world, SavedPlan.Of(sel, recipe.DisplayName, onlyShort: true));
                SourcingModal.ShowBasket(host, world, content, Refresh);
            };
            foot.AddChild(addBasketBtn);
        }

        var reserveBtn = MakeBtn(UiTextHelper.L("预留此方案", "Reserve This Plan"), false);
        PatchUtil.SetTooltip(reserveBtn, UiTextHelper.L("为整套装备统一备料", "Plan a whole set from one stock"),
            UiTextHelper.L("之后的筹算会把这些材料当作已用掉，并全部列入采购清单（清单会扣除现有库存）。仅本次游戏有效。",
                "Later plans treat these materials as used, and all of them go on the shopping list, which subtracts what you own. Lasts until you close the game."));
        reserveBtn.Pressed += () =>
        {
            Refresh();
            if (!ReferenceEquals(Session.Result, result))
            {
                _shell?.ShowRefusal(UiTextHelper.L("情况有变，正在重新筹算，请再选一次。", "Something has changed. Planning again; please choose once more."));
                return;
            }
            PlanReservations.Add(world, SavedPlan.Of(sel, recipe.DisplayName));
            _selectedIdx = 0;
            Refresh();
        };
        foot.AddChild(reserveBtn);

        if (sel.CanApplyDirectly && onApplyToTray != null)
        {
            var applyBtn = MakeBtn(mixed
                ? UiTextHelper.L("用第一种配料替换整盘", "Replace Tray with First Mix")
                : UiTextHelper.L("用此方案替换整盘", "Replace Tray with Plan"), true);
            PatchUtil.SetTooltip(applyBtn, UiTextHelper.L("替换整盘原料", "Replaces the whole tray"),
                UiTextHelper.L("料盘里现有的材料会全部取下，包括手动放入的，再放入此方案。", "Takes everything out of the tray, including what you placed by hand, then places this plan."));
            applyBtn.Pressed += () =>
            {
                // The session drops its result when the world or a setting has changed since.
                Refresh();
                if (!ReferenceEquals(Session.Result, result))
                {
                    _shell?.ShowRefusal(UiTextHelper.L("情况有变，正在重新筹算，请再选一次。", "Something has changed. Planning again; please choose once more."));
                    return;
                }
                string refusal = onApplyToTray(sel.Plan, sel.Mode);
                if (refusal.Length == 0) Hide();
                else _shell?.ShowRefusal(refusal);
            };
            foot.AddChild(applyBtn);
        }
    }

    private static Button MakeBtn(string text, bool active)
    {
        var btn = new Button
        {
            Text = text,
            FocusMode = Control.FocusModeEnum.None,
            CustomMinimumSize = new Vector2(0f, 44f)
        };
        UiType.Apply(btn, UiType.Tier.Caption);
        InkSkin.VenueButton(btn);
        if (active) btn.AddThemeColorOverride("font_color", InkSkin.Rooms.Gold);
        return btn;
    }
}
