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
    private static CanvasLayer? _layer;
    private static PanelContainer? _panel;
    private static VBoxContainer? _body;

    private static int _targetTier;
    private static int _batchCount = 1;
    private static PlannerScope _scope = PlannerScope.ObtainableNow;
    private static string? _targetBias;
    private static string? _targetSpecId;
    private static int _selectedIdx;

    public static void Show(
        Control host,
        WorldSnapshot world,
        IContentCatalog content,
        CraftingRecipeDefinition recipe,
        int maxDistinctSlots,
        int initialTier,
        int toolTier,
        bool commissioned,
        string? preferredOutputId,
        Action<OptimizationPlan>? onApplyToTray = null)
    {
        EnsureBuilt(host);
        if (_panel == null || _body == null) return;

        _targetTier = initialTier;
        _selectedIdx = 0;
        Rebuild(host, world, content, recipe, maxDistinctSlots, toolTier, commissioned, preferredOutputId, onApplyToTray);
        _panel.Visible = true;
    }

    private static void EnsureBuilt(Control host)
    {
        if (_layer != null && GodotObject.IsInstanceValid(_layer)) return;

        Node root = host.GetTree().Root;
        var layer = new CanvasLayer { Name = "CraftingOptPlannerLayer", Layer = 145 };
        root.AddChild(layer);
        _layer = layer;

        var theme = new Theme { DefaultFontSize = UiType.Size(UiType.Tier.Body) };
        if (UiFonts.Body != null) theme.DefaultFont = UiFonts.Body;

        var panel = new PanelContainer
        {
            Visible = false,
            Theme = theme,
            MouseFilter = Control.MouseFilterEnum.Stop,
            AnchorLeft = 0.5f,
            AnchorRight = 0.5f,
            AnchorTop = 0.5f,
            AnchorBottom = 0.5f,
            OffsetLeft = -580f,
            OffsetRight = 580f,
            OffsetTop = -410f,
            OffsetBottom = 410f
        };
        panel.AddThemeStyleboxOverride("panel", InkSkin.SharedPanel());
        layer.AddChild(panel);
        _panel = panel;

        var padding = new MarginContainer();
        padding.AddThemeConstantOverride("margin_left", 28);
        padding.AddThemeConstantOverride("margin_top", 20);
        padding.AddThemeConstantOverride("margin_right", 28);
        padding.AddThemeConstantOverride("margin_bottom", 20);
        panel.AddChild(padding);

        var outer = new VBoxContainer();
        outer.AddThemeConstantOverride("separation", 10);
        padding.AddChild(outer);

        var header = new HBoxContainer();
        header.AddThemeConstantOverride("separation", 10);
        outer.AddChild(header);

        var title = new Label
        {
            Text = UiTextHelper.L("配方筹算规划（跨库存寻优）", "Optimal Recipe Planner"),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            VerticalAlignment = VerticalAlignment.Center
        };
        UiType.Apply(title, UiType.Tier.Title);
        title.AddThemeColorOverride("font_color", InkSkin.Rooms.Gold);
        header.AddChild(title);

        var close = new Button
        {
            Text = "×",
            FocusMode = Control.FocusModeEnum.None,
            CustomMinimumSize = new Vector2(40f, 40f)
        };
        UiType.Apply(close, UiType.Tier.Action);
        InkSkin.VenueButton(close);
        close.Pressed += () => { if (_panel != null) _panel.Visible = false; };
        header.AddChild(close);

        var scroll = new ScrollContainer
        {
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
        };
        outer.AddChild(scroll);

        _body = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        _body.AddThemeConstantOverride("separation", 8);
        scroll.AddChild(_body);
    }

    private static void Rebuild(
        Control host,
        WorldSnapshot world,
        IContentCatalog content,
        CraftingRecipeDefinition recipe,
        int maxDistinctSlots,
        int toolTier,
        bool commissioned,
        string? preferredOutputId,
        Action<OptimizationPlan>? onApplyToTray)
    {
        if (_body == null) return;
        foreach (Node child in _body.GetChildren()) child.QueueFree();

        void Refresh() => Rebuild(host, world, content, recipe, maxDistinctSlots, toolTier, commissioned, preferredOutputId, onApplyToTray);

        // Controls Bar: Grade + Batch + Scope
        var ctrlRow = new HBoxContainer();
        ctrlRow.AddThemeConstantOverride("separation", 6);
        _body.AddChild(ctrlRow);

        var rLbl = new Label { Text = UiTextHelper.T(recipe.DisplayName) };
        UiType.Apply(rLbl, UiType.Tier.Action);
        rLbl.AddThemeColorOverride("font_color", InkSkin.Rooms.Gold);
        ctrlRow.AddChild(rLbl);

        ctrlRow.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });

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
            if (s.Quantity > 0) ownedMap[s.ItemId] = ownedMap.GetValueOrDefault(s.ItemId) + s.Quantity;
        }

        var biases = RecipePlannerService.ListExplorableBiases(content, recipe, ownedMap);
        var specs = RecipePlannerService.ListExplorableSpecialties(content, recipe, ownedMap);

        if (biases.Count > 0 || specs.Count > 0)
        {
            var targetRow = new HBoxContainer();
            targetRow.AddThemeConstantOverride("separation", 8);
            _body.AddChild(targetRow);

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
            toolTier, commissioned, preferredOutputId);

        if (result.Compatibility.Kind != TargetCompatKind.None && !string.IsNullOrEmpty(result.Compatibility.Message))
        {
            var cLbl = new Label { Text = result.Compatibility.Message, AutowrapMode = TextServer.AutowrapMode.WordSmart };
            UiType.Apply(cLbl, UiType.Tier.Caption);
            cLbl.AddThemeColorOverride("font_color",
                result.Compatibility.Kind == TargetCompatKind.Incompatible ? InkSkin.Rooms.Warning : InkSkin.Rooms.Positive);
            _body.AddChild(cLbl);
        }

        if (result.Entries.Count == 0)
        {
            var empty = new Label
            {
                Text = UiTextHelper.L("此条件下无可用配方（可尝试切换「全图鉴推演」或放宽目标）。",
                    "No valid plan found for these constraints (try 'All Catalog' or relax targets).")
            };
            UiType.Apply(empty, UiType.Tier.Body);
            empty.AddThemeColorOverride("font_color", InkSkin.Rooms.Warning);
            _body.AddChild(empty);
            return;
        }

        if (_selectedIdx >= result.Entries.Count) _selectedIdx = 0;

        // Plan Selector Cards
        var planList = new HBoxContainer();
        planList.AddThemeConstantOverride("separation", 6);
        _body.AddChild(planList);

        for (int i = 0; i < result.Entries.Count; i++)
        {
            int idx = i;
            PlannedRecipeEntry e = result.Entries[i];
            string chip = $"{e.Label}\n" +
                UiTextHelper.L($"顶{e.Plan.TopPct:0}% | 缺{e.TotalMissingCount}", $"Top {e.Plan.TopPct:0}% | Miss {e.TotalMissingCount}");
            var pBtn = MakeBtn(chip, i == _selectedIdx);
            pBtn.CustomMinimumSize = new Vector2(130f, 52f);
            pBtn.Pressed += () => { _selectedIdx = idx; Refresh(); };
            planList.AddChild(pBtn);
        }

        // Selected Plan Details
        PlannedRecipeEntry sel = result.Entries[_selectedIdx];
        string outName = !string.IsNullOrEmpty(sel.Plan.OutputItemId)
            ? UiTextHelper.ItemName(content, sel.Plan.OutputItemId)
            : UiTextHelper.T(recipe.DisplayName);

        var outLbl = new Label
        {
            Text = UiTextHelper.L(
                $"方案：{sel.Label} → {UiTextHelper.TierName(sel.Plan.ResolvedTier)} {outName} ×{sel.Plan.Units * sel.BatchCount}（顶阶 {sel.Plan.TopPct:0}% · 均阶 {sel.Plan.ExpectedQuality:0.0} · 废品 {sel.Plan.WastePct:0.#}%）",
                $"Plan: {sel.Label} -> T{sel.Plan.ResolvedTier} {outName} ×{sel.Plan.Units * sel.BatchCount} (Top {sel.Plan.TopPct:0}% · Avg {sel.Plan.ExpectedQuality:0.0} · Waste {sel.Plan.WastePct:0.#}%)")
        };
        UiType.Apply(outLbl, UiType.Tier.Action);
        outLbl.AddThemeColorOverride("font_color", InkSkin.Rooms.Gold);
        _body.AddChild(outLbl);

        if (!string.IsNullOrEmpty(sel.Plan.GuaranteedSecondLine) || sel.Plan.GuaranteedSpecialty != null)
        {
            var gParts = new List<string>();
            if (!string.IsNullOrEmpty(sel.Plan.GuaranteedSecondLine))
                gParts.Add(UiTextHelper.L($"必定第二条：{UiTextHelper.StatName(sel.Plan.GuaranteedSecondLine)}", $"Line 2: {UiTextHelper.StatName(sel.Plan.GuaranteedSecondLine)}"));
            if (sel.Plan.GuaranteedSpecialty != null)
                gParts.Add(UiTextHelper.L($"地域前缀：{sel.Plan.GuaranteedSpecialty.Origin}·{sel.Plan.GuaranteedSpecialty.Name}", $"Prefix: {sel.Plan.GuaranteedSpecialty.Origin}·{sel.Plan.GuaranteedSpecialty.Name}"));
            var gLbl = new Label { Text = string.Join("  |  ", gParts) };
            UiType.Apply(gLbl, UiType.Tier.Caption);
            gLbl.AddThemeColorOverride("font_color", InkSkin.Rooms.Positive);
            _body.AddChild(gLbl);
        }

        if (!string.IsNullOrEmpty(sel.MultiBatchNote))
        {
            var mbLbl = new Label { Text = sel.MultiBatchNote };
            UiType.Apply(mbLbl, UiType.Tier.Caption);
            mbLbl.AddThemeColorOverride("font_color", InkSkin.Rooms.Positive);
            _body.AddChild(mbLbl);
        }

        // Ingredient Breakdown with direct Source button
        foreach (PlannedIngredient ing in sel.Ingredients)
        {
            var row = new HBoxContainer();
            row.AddThemeConstantOverride("separation", 8);
            _body.AddChild(row);

            string missPart = ing.MissingQty > 0
                ? UiTextHelper.L($"缺 {ing.MissingQty} (约{ing.EstAcquisitionStones}灵石)", $"Miss {ing.MissingQty} (~{ing.EstAcquisitionStones}s)")
                : UiTextHelper.L("已齐备", "Owned");
            var iLbl = new Label
            {
                Text = $"  • {UiTextHelper.TierName(ing.Tier)} {ing.ItemName} ×{ing.TotalNeed}  |  {UiTextHelper.L($"有 {ing.OwnedUsable}", $"Own {ing.OwnedUsable}")}  |  {missPart}",
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
            };
            UiType.Apply(iLbl, UiType.Tier.Caption);
            iLbl.AddThemeColorOverride("font_color", ing.MissingQty > 0 ? InkSkin.Rooms.Text : InkSkin.Rooms.Positive);
            row.AddChild(iLbl);

            var srcBtn = MakeBtn(UiTextHelper.L("寻材", "Source"), false);
            srcBtn.CustomMinimumSize = new Vector2(68f, 28f);
            srcBtn.Pressed += () =>
            {
                var single = MaterialSourcingService.BuildSingleItemSummary(world, content, ing.ItemId, Math.Max(1, ing.MissingQty), ModConfig.Current.SourcingSortMode);
                SourcingModal.Show(host, world, content, single, null, s => MaterialSourcingService.BuildSingleItemSummary(world, content, ing.ItemId, Math.Max(1, ing.MissingQty), s));
            };
            row.AddChild(srcBtn);
        }

        foreach (string u in sel.UnmetRequirements)
        {
            var uLbl = new Label { Text = "⚠ " + u, AutowrapMode = TextServer.AutowrapMode.WordSmart };
            UiType.Apply(uLbl, UiType.Tier.Caption);
            uLbl.AddThemeColorOverride("font_color", InkSkin.Rooms.Warning);
            _body.AddChild(uLbl);
        }

        // Footer Action Buttons
        var foot = new HBoxContainer();
        foot.AddThemeConstantOverride("separation", 10);
        _body.AddChild(foot);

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
                if (_panel != null) _panel.Visible = false;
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
            CustomMinimumSize = new Vector2(0f, 32f)
        };
        UiType.Apply(btn, UiType.Tier.Caption);
        InkSkin.VenueButton(btn);
        if (active) btn.AddThemeColorOverride("font_color", InkSkin.Rooms.Gold);
        return btn;
    }
}
