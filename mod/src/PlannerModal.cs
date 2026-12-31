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

    public static bool IsOpen => _shell?.IsOpen == true;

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
        Action<OptimizationPlan>? onApplyToTray = null)
    {
        EnsureBuilt(host);
        if (_shell == null) return;

        _targetTier = initialTier;
        _selectedIdx = 0;
        Rebuild(host, world, content, recipe, maxDistinctSlots, toolTier, commission, preferredOutputId, onApplyToTray);
        _shell.Show();
    }

    private static void EnsureBuilt(Control host)
    {
        if (_shell != null && GodotObject.IsInstanceValid(_shell.Layer)) return;

        Node root = host.GetTree().Root;
        _shell = ModalShell.Build(
            root,
            "CraftingOptPlannerLayer",
            145,
            UiTextHelper.L("配方筹算规划（跨库存寻优）", "Optimal Recipe Planner"),
            anchorLeft: 0.08f,
            anchorRight: 0.92f,
            anchorTop: 0.07f,
            anchorBottom: 0.93f);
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
        Action<OptimizationPlan>? onApplyToTray)
    {
        if (_shell == null) return;
        VBoxContainer body = _shell.Body;
        foreach (Node child in body.GetChildren())
        {
            body.RemoveChild(child);
            child.QueueFree();
        }

        void Refresh() => Rebuild(host, world, content, recipe, maxDistinctSlots, toolTier, commission, preferredOutputId, onApplyToTray);

        // Controls Bar: Recipe + Grade + Batch + Scope (wrapping HFlowContainer)
        var ctrlRow = ModalShell.MakeFlow(8, 8);
        body.AddChild(ctrlRow);

        var rLbl = new Label { Text = UiTextHelper.T(recipe.DisplayName), VerticalAlignment = VerticalAlignment.Center };
        UiType.Apply(rLbl, UiType.Tier.Action);
        rLbl.AddThemeColorOverride("font_color", InkSkin.Rooms.Gold);
        ctrlRow.AddChild(rLbl);

        // Grade buttons (Auto + 1..maxTier)
        var products = new CraftingService(content).RecipeProducts(recipe);
        var tiers = products.Select(p => Math.Max(1, p.Tier)).Distinct().OrderBy(t => t).ToList();
        if (tiers.Count > 1)
        {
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

        PlannerResult result = RecipePlannerService.Plan(
            world, content, recipe, maxDistinctSlots, _targetTier, _batchCount, _scope,
            _targetBias, _targetSpecId,
            ModConfig.Current.MinQualityTarget, ModConfig.Current.MinQualityChancePct,
            toolTier, commission, preferredOutputId);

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
                UiTextHelper.L($"顶{e.Plan.TopPct:0}% | 缺{e.TotalMissingCount}", $"Top {e.Plan.TopPct:0}% | Miss {e.TotalMissingCount}");
            var pBtn = MakeBtn(chip, i == _selectedIdx);
            pBtn.CustomMinimumSize = new Vector2(180f, 68f);
            pBtn.Pressed += () => { _selectedIdx = idx; Refresh(); };
            planList.AddChild(pBtn);
        }

        // Selected Plan Details
        PlannedRecipeEntry sel = result.Entries[_selectedIdx];
        string outName = !string.IsNullOrEmpty(sel.Plan.OutputItemId)
            ? UiTextHelper.ItemName(content, sel.Plan.OutputItemId)
            : UiTextHelper.T(recipe.DisplayName);

        body.AddChild(ModalShell.MakeWrapLabel(
            UiTextHelper.L(
                $"方案：{sel.Label} → {UiTextHelper.TierName(sel.Plan.ResolvedTier)} {outName} ×{sel.Plan.Units * sel.BatchCount}（顶阶 {sel.Plan.TopPct:0}% · 均阶 {sel.Plan.ExpectedQuality:0.0} · 废品 {sel.Plan.WastePct:0.#}%）",
                $"Plan: {sel.Label} -> T{sel.Plan.ResolvedTier} {outName} ×{sel.Plan.Units * sel.BatchCount} (Top {sel.Plan.TopPct:0}% · Avg {sel.Plan.ExpectedQuality:0.0} · Waste {sel.Plan.WastePct:0.#}%)"),
            UiType.Tier.Action, InkSkin.Rooms.Gold));

        if (!string.IsNullOrEmpty(sel.Plan.GuaranteedSecondLine) || sel.Plan.GuaranteedSpecialty != null)
        {
            var gParts = new List<string>();
            if (!string.IsNullOrEmpty(sel.Plan.GuaranteedSecondLine))
                gParts.Add(UiTextHelper.L($"必定第二条：{UiTextHelper.StatName(sel.Plan.GuaranteedSecondLine)}", $"Line 2: {UiTextHelper.StatName(sel.Plan.GuaranteedSecondLine)}"));
            if (sel.Plan.GuaranteedSpecialty != null)
                gParts.Add(UiTextHelper.L($"地域前缀：{sel.Plan.GuaranteedSpecialty.Origin}·{sel.Plan.GuaranteedSpecialty.Name}", $"Prefix: {sel.Plan.GuaranteedSpecialty.Origin}·{sel.Plan.GuaranteedSpecialty.Name}"));
            body.AddChild(ModalShell.MakeWrapLabel(string.Join("  |  ", gParts), UiType.Tier.Caption, InkSkin.Rooms.Positive));
        }

        if (!string.IsNullOrEmpty(sel.MultiBatchNote))
        {
            body.AddChild(ModalShell.MakeWrapLabel(sel.MultiBatchNote, UiType.Tier.Caption, InkSkin.Rooms.Positive));
        }

        // Ingredient Breakdown with direct Source button
        foreach (PlannedIngredient ing in sel.Ingredients)
        {
            var row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            row.AddThemeConstantOverride("separation", 8);
            body.AddChild(row);

            string missPart = ing.MissingQty > 0
                ? UiTextHelper.L($"缺 {ing.MissingQty} (约{ing.EstAcquisitionStones}灵石)", $"Miss {ing.MissingQty} (~{ing.EstAcquisitionStones}s)")
                : UiTextHelper.L("已齐备", "Owned");
            var iLbl = ModalShell.MakeWrapLabel(
                $"  • {UiTextHelper.TierName(ing.Tier)} {ing.ItemName} ×{ing.TotalNeed}  |  {UiTextHelper.L($"有 {ing.OwnedUsable}", $"Own {ing.OwnedUsable}")}  |  {missPart}",
                UiType.Tier.Caption,
                ing.MissingQty > 0 ? InkSkin.Rooms.Text : InkSkin.Rooms.Positive);
            row.AddChild(iLbl);

            var srcBtn = MakeBtn(UiTextHelper.L("寻材", "Source"), false);
            srcBtn.CustomMinimumSize = new Vector2(96f, 44f);
            srcBtn.Pressed += () =>
            {
                var single = MaterialSourcingService.BuildSingleItemSummary(world, content, ing.ItemId, Math.Max(1, ing.MissingQty), ModConfig.Current.SourcingSortMode);
                SourcingModal.Show(host, world, content, single, null, s => MaterialSourcingService.BuildSingleItemSummary(world, content, ing.ItemId, Math.Max(1, ing.MissingQty), s));
            };
            row.AddChild(srcBtn);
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
                .Select(i => new MissingRequirement(i.ItemName, i.Tier, i.MissingQty, new[] { i.ItemId }, false))
                .ToList();

            var srcAllBtn = MakeBtn(UiTextHelper.L($"一键寻缺料 (约 {sel.EstMissingStones} 灵石)", $"Source Missing (~{sel.EstMissingStones}s)"), true);
            srcAllBtn.Pressed += () =>
            {
                var sum = MaterialSourcingService.BuildSummary(world, content, missingReqs, null, ModConfig.Current.SourcingSortMode);
                SourcingModal.Show(host, world, content, sum, null, s => MaterialSourcingService.BuildSummary(world, content, missingReqs, null, s));
            };
            foot.AddChild(srcAllBtn);

            var addBasketBtn = MakeBtn(UiTextHelper.L("加入采购清单", "Add Missing to List"), false);
            addBasketBtn.Pressed += () =>
            {
                ShoppingBasket.AddMissing(missingReqs, outName);
                SourcingModal.ShowBasket(host, world, content);
            };
            foot.AddChild(addBasketBtn);
        }

        if (sel.CanApplyDirectly && onApplyToTray != null)
        {
            var applyBtn = MakeBtn(UiTextHelper.L("直接填入锻台", "Apply to Crafting Tray"), true);
            applyBtn.Pressed += () =>
            {
                Hide();
                onApplyToTray(sel.Plan);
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
