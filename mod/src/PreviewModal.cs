using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Xgame.Application.Contracts;
using Xgame.Domain.World;
using Xgame.GodotPresentation.Ui;

namespace CraftingOptimizer;

internal static class PreviewModal
{
    private static CanvasLayer? _layer;
    private static PanelContainer? _panel;
    private static VBoxContainer? _body;

    private static int _tabIndex; // 0 = Preview, 1 = Compare Modes
    private static bool _showPlaced = true;
    private static bool _showTechnical;

    public static void Show(
        Control host,
        OptimizationRequest baseReq,
        OptimizationPlan placedPlan,
        OptimizationPlan proposedPlan,
        IReadOnlyDictionary<OptimizeMode, OptimizationPlan> modeComparison,
        Action<OptimizeMode, bool>? onApplyMode = null)
    {
        EnsureBuilt(host);
        if (_panel == null || _body == null) return;

        // Default to Placed if placed has items, else Proposed
        if (placedPlan.Inputs.Count == 0 && _showPlaced)
        {
            _showPlaced = false;
        }

        Rebuild(host, baseReq, placedPlan, proposedPlan, modeComparison, onApplyMode);
        _panel.Visible = true;
    }

    private static void EnsureBuilt(Control host)
    {
        if (_layer != null && GodotObject.IsInstanceValid(_layer)) return;

        Node root = host.GetTree().Root;
        var layer = new CanvasLayer { Name = "CraftingOptPreviewLayer", Layer = 144 };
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
            OffsetLeft = -520f,
            OffsetRight = 520f,
            OffsetTop = -380f,
            OffsetBottom = 380f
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
            Text = UiTextHelper.L("炼制结果预览与方案对比", "Crafting Outcome Preview & Mode Comparison"),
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
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        outer.AddChild(scroll);

        var body = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        body.AddThemeConstantOverride("separation", 8);
        scroll.AddChild(body);
        _body = body;
    }

    private static void Rebuild(
        Control host,
        OptimizationRequest baseReq,
        OptimizationPlan placedPlan,
        OptimizationPlan proposedPlan,
        IReadOnlyDictionary<OptimizeMode, OptimizationPlan> modeComparison,
        Action<OptimizeMode, bool>? onApplyMode)
    {
        if (_body == null) return;
        foreach (Node child in _body.GetChildren())
        {
            child.QueueFree();
        }

        // Tab Bar
        var tabRow = new HBoxContainer();
        tabRow.AddThemeConstantOverride("separation", 8);
        _body.AddChild(tabRow);

        var tabPreview = MakeButton(UiTextHelper.L("成品预览", "Outcome Preview"), _tabIndex == 0);
        tabPreview.Pressed += () => { _tabIndex = 0; Rebuild(host, baseReq, placedPlan, proposedPlan, modeComparison, onApplyMode); };
        tabRow.AddChild(tabPreview);

        var tabCompare = MakeButton(UiTextHelper.L("四模式对比", "Compare Modes"), _tabIndex == 1);
        tabCompare.Pressed += () => { _tabIndex = 1; Rebuild(host, baseReq, placedPlan, proposedPlan, modeComparison, onApplyMode); };
        tabRow.AddChild(tabCompare);

        if (_tabIndex == 0)
        {
            var spacer = new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            tabRow.AddChild(spacer);

            var placedBtn = MakeButton(UiTextHelper.L($"已放材料 ({placedPlan.Inputs.Sum(x => x.Quantity)}件)", $"Placed ({placedPlan.Inputs.Sum(x => x.Quantity)})"), _showPlaced);
            placedBtn.Pressed += () => { _showPlaced = true; Rebuild(host, baseReq, placedPlan, proposedPlan, modeComparison, onApplyMode); };
            tabRow.AddChild(placedBtn);

            var proposedBtn = MakeButton(UiTextHelper.L($"筹算方案 ({UiTextHelper.ModeName(baseReq.Mode)})", $"Proposed ({UiTextHelper.ModeName(baseReq.Mode)})"), !_showPlaced);
            proposedBtn.Pressed += () => { _showPlaced = false; Rebuild(host, baseReq, placedPlan, proposedPlan, modeComparison, onApplyMode); };
            tabRow.AddChild(proposedBtn);

            OptimizationPlan activePlan = _showPlaced ? placedPlan : proposedPlan;
            RichCraftPreview rich = CraftPreviewBuilder.BuildRichPreview(activePlan, baseReq);
            RenderRichPreview(host, baseReq, activePlan, rich, onApplyMode);
        }
        else
        {
            RenderModeComparison(host, baseReq, modeComparison, onApplyMode);
        }
    }

    private static void RenderRichPreview(
        Control host,
        OptimizationRequest baseReq,
        OptimizationPlan plan,
        RichCraftPreview rich,
        Action<OptimizeMode, bool>? onApplyMode)
    {
        if (_body == null) return;

        if (!rich.IsValid)
        {
            AddSectionHeader(UiTextHelper.L("无法预览成品", "Cannot Preview Output"), InkSkin.Rooms.Warning);
            AddInfoLine(rich.InvalidReason, InkSkin.Rooms.Warning);
            foreach (var w in rich.Warnings)
            {
                AddInfoLine("• " + w, InkSkin.Rooms.Muted);
            }
            return;
        }

        // Product Header Card
        string gradeTxt = rich.ResolvedTier > 0 ? UiTextHelper.TierName(rich.ResolvedTier) : "";
        string yieldTxt = rich.Units > 1 ? $" ×{rich.Units}" : "";
        string potencyTxt = rich.PotencyPct > 0 ? $" (+{rich.PotencyPct}%)" : "";
        AddSectionHeader($"{gradeTxt} {rich.OutputName}{yieldTxt}{potencyTxt}  ·  {rich.ClassName}", InkSkin.Rooms.Gold);

        AddKvRow(
            UiTextHelper.L("工期 / 可炼炉数", "Time / Craftable Batches"),
            UiTextHelper.L($"{rich.Days} 日  ·  当前可用材料可炼 {rich.MaxBatches} 炉（共 {rich.MaxBatchProducts} 件）",
                $"{rich.Days}d  ·  {rich.MaxBatches} batch(es) craftable ({rich.MaxBatchProducts} units)"));

        // Ingredients summary
        string ingTxt = string.Join(" · ", plan.Inputs.Select(i => $"{UiTextHelper.ItemName(baseReq.Content, i.ItemId)} ×{i.Quantity}"));
        AddKvRow(UiTextHelper.L("用料明细", "Ingredients"), ingTxt);

        // Guaranteed Outcomes
        if (rich.GuaranteedStats.Count > 0 || rich.ConsumableEffects.Count > 0)
        {
            AddSectionHeader(UiTextHelper.L("必定属性与效果（已确认）", "Guaranteed Stats & Effects"), InkSkin.Rooms.Positive);
            foreach (PreviewStatLine st in rich.GuaranteedStats)
            {
                AddKvRow($"[{st.Tag}] {st.Label}",
                    UiTextHelper.L($"期望 {st.ValueRange}  |  顶阶 {st.TopRange}", $"Exp {st.ValueRange}  |  Top {st.TopRange}"),
                    InkSkin.Rooms.Positive);
            }
            foreach (PreviewConsumableEffect eff in rich.ConsumableEffects)
            {
                AddKvRow(eff.Description,
                    UiTextHelper.L($"期望 {eff.ExpectedScaled}  |  顶阶 {eff.TopScaled}", $"Exp {eff.ExpectedScaled}  |  Top {eff.TopScaled}"),
                    InkSkin.Rooms.Positive);
            }
        }

        // Quality Probabilities & Random Rolls
        if (rich.QualityOdds.Count > 0)
        {
            string insightTag = rich.HasCraftInsightPromotion ? UiTextHelper.L("（已计匠心+1档）", " (incl. Craft Insight +1)") : "";
            AddSectionHeader(UiTextHelper.L($"成色概率与随机词条{insightTag}", $"Quality Odds & Random Rolls{insightTag}"), InkSkin.Rooms.Text);

            var oddsFlow = new HBoxContainer();
            oddsFlow.AddThemeConstantOverride("separation", 14);
            _body.AddChild(oddsFlow);

            foreach (var kv in rich.QualityOdds.OrderBy(k => k.Key))
            {
                string qName = UiTextHelper.QualityName(baseReq.Content, kv.Key);
                var lbl = new Label { Text = $"{qName}: {kv.Value:0.#}%" };
                UiType.Apply(lbl, UiType.Tier.Body);
                lbl.AddThemeColorOverride("font_color", kv.Key == -1 ? InkSkin.Rooms.Warning : kv.Key >= 3 ? InkSkin.Rooms.Positive : InkSkin.Rooms.Text);
                oddsFlow.AddChild(lbl);
            }

            if (rich.RandomLineOdds.Count > 0)
            {
                string topRandom = string.Join(" · ", rich.RandomLineOdds.Take(4).Select(x => $"{UiTextHelper.StatName(x.Stat)} {x.Pct:0.#}%"));
                AddKvRow(UiTextHelper.L("随机词条权重", "Random Line Odds"), topRandom);
            }
            if (rich.PossibleTopAffixCount > 0)
            {
                AddKvRow(UiTextHelper.L("顶阶特词条", "Top Quality Affix"),
                    UiTextHelper.L($"出顶阶时从 {rich.PossibleTopAffixCount} 种装备特词条中随机 1 条",
                        $"Grants 1 random affix from {rich.PossibleTopAffixCount} gear affixes on Top quality"));
            }
        }

        // Equipped Gear Comparison
        if (rich.GearCompare != null)
        {
            AddSectionHeader(UiTextHelper.L("与当前装备对比（按期望成色）", "Equipped Gear Comparison (Expected Quality)"), InkSkin.Rooms.Gold);
            if (!string.IsNullOrEmpty(rich.GearCompare.Error))
            {
                AddInfoLine(rich.GearCompare.Error, InkSkin.Rooms.Muted);
            }
            else
            {
                if (rich.GearCompare.ReplacedNames.Count > 0)
                {
                    AddKvRow(UiTextHelper.L("替换装备", "Replaces"), string.Join(", ", rich.GearCompare.ReplacedNames));
                }
                if (rich.GearCompare.Deltas.Count > 0)
                {
                    string deltaStr = string.Join(" · ", rich.GearCompare.Deltas.Select(d =>
                        $"{UiTextHelper.StatName(d.Stat)} {(d.Delta >= 0 ? "+" : "")}{d.Delta:0.#}"));
                    bool netPositive = rich.GearCompare.Deltas.Sum(d => d.Delta) >= 0;
                    AddKvRow(UiTextHelper.L("属性变化", "Stat Delta"), deltaStr, netPositive ? InkSkin.Rooms.Positive : InkSkin.Rooms.Warning);
                }
                else
                {
                    AddInfoLine(UiTextHelper.L("无显著属性变化", "No net stat change"), InkSkin.Rooms.Muted);
                }
            }
        }

        // Economics
        if (ModConfig.Current.ShowProfitEstimate)
        {
            AddSectionHeader(UiTextHelper.L("成本与期望收益", "Economics"), InkSkin.Rooms.Text);
            string profitStr = rich.ExpectedSaleStones > 0
                ? UiTextHelper.L($"期望售价 {rich.ExpectedSaleStones:0} | 期望净赚 {(rich.ExpectedNetProfit >= 0 ? "+" : "")}{rich.ExpectedNetProfit:0} 灵石",
                    $"Est. Sell {rich.ExpectedSaleStones:0} | Net {(rich.ExpectedNetProfit >= 0 ? "+" : "")}{rich.ExpectedNetProfit:0} stones")
                : UiTextHelper.L("不可售 / 无市场售价", "Not sold / no market price");
            AddKvRow(UiTextHelper.L("用料估值 / 单件成本", "Input Value / Cost per Unit"),
                UiTextHelper.L($"{rich.TotalBaseCost} 灵石（单件 {rich.CostPerSuccessUnit:0.#}）", $"{rich.TotalBaseCost} ({rich.CostPerSuccessUnit:0.#}/unit)"));
            AddKvRow(UiTextHelper.L("期望收益", "Expected Return"), profitStr,
                rich.ExpectedNetProfit >= 0 ? InkSkin.Rooms.Positive : InkSkin.Rooms.Warning);
        }

        // Warnings
        foreach (string w in rich.Warnings)
        {
            AddInfoLine("⚠ " + w, InkSkin.Rooms.Warning);
        }

        // Collapsible Technical Score Breakdown
        var techBtn = MakeButton(_showTechnical
            ? UiTextHelper.L("▾ 隐藏技术分明细", "▾ Hide Technical Calculation")
            : UiTextHelper.L("▸ 查看技术分明细", "▸ Show Technical Calculation"), false);
        techBtn.Pressed += () =>
        {
            _showTechnical = !_showTechnical;
            Rebuild(host, baseReq, _showPlaced ? plan : CraftPreviewBuilder.EvaluatePlaced(baseReq),
                _showPlaced ? CraftOptimizer.Optimize(baseReq) : plan,
                CraftOptimizer.CompareModes(baseReq), onApplyMode);
        };
        _body.AddChild(techBtn);

        if (_showTechnical && rich.Score is ForgeScore sc)
        {
            AddKvRow(UiTextHelper.L("品质总分", "Score Breakdown"),
                $"{sc.Total} = 料{sc.Input} + 技{sc.Skill} + 资{sc.Aptitude} + 奇{sc.Wonder} + 跨{sc.TierOver} + 根{sc.Affinity} + 辅{sc.Aid} + 稀{sc.Rare}");
            AddKvRow(UiTextHelper.L("随机区间与档位", "Roll Span & Bands"),
                $"±{rich.RandomSpan} → [{sc.Total - rich.RandomSpan}..{sc.Total + rich.RandomSpan}]  |  Bands: {string.Join("/", rich.QualityBands)}");
        }

        if (!_showPlaced && onApplyMode != null)
        {
            var applyBtn = MakeButton(UiTextHelper.L("应用此筹算方案到锻台", "Apply Proposed Plan to Tray"), true);
            applyBtn.Pressed += () =>
            {
                if (_panel != null) _panel.Visible = false;
                onApplyMode(baseReq.Mode, true);
            };
            _body.AddChild(applyBtn);
        }
    }

    private static void RenderModeComparison(
        Control host,
        OptimizationRequest baseReq,
        IReadOnlyDictionary<OptimizeMode, OptimizationPlan> modeComparison,
        Action<OptimizeMode, bool>? onApplyMode)
    {
        if (_body == null) return;

        foreach (OptimizeMode mode in new[] { OptimizeMode.Economy, OptimizeMode.Balanced, OptimizeMode.Quality, OptimizeMode.Profit })
        {
            if (!modeComparison.TryGetValue(mode, out OptimizationPlan? plan)) continue;

            var card = new PanelContainer();
            card.AddThemeStyleboxOverride("panel", new StyleBoxFlat { BgColor = InkSkin.Rooms.Cell, BorderColor = InkSkin.Rooms.Border, BorderWidthBottom = 1, BorderWidthTop = 1, BorderWidthLeft = 1, BorderWidthRight = 1 });
            _body.AddChild(card);

            var pad = new MarginContainer();
            pad.AddThemeConstantOverride("margin_left", 14);
            pad.AddThemeConstantOverride("margin_top", 10);
            pad.AddThemeConstantOverride("margin_right", 14);
            pad.AddThemeConstantOverride("margin_bottom", 10);
            card.AddChild(pad);

            var row = new HBoxContainer();
            row.AddThemeConstantOverride("separation", 12);
            pad.AddChild(row);

            var info = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
            info.AddThemeConstantOverride("separation", 4);
            row.AddChild(info);

            string titleTxt = $"{UiTextHelper.ModeName(mode)}" + (mode == baseReq.Mode ? UiTextHelper.L(" [当前]", " [Active]") : "");
            var titleLbl = new Label { Text = titleTxt };
            UiType.Apply(titleLbl, UiType.Tier.Action);
            titleLbl.AddThemeColorOverride("font_color", mode == baseReq.Mode ? InkSkin.Rooms.Gold : InkSkin.Rooms.Text);
            info.AddChild(titleLbl);

            if (!plan.CanCraft)
            {
                var errLbl = new Label { Text = plan.Missing.FirstOrDefault()?.Reason ?? UiTextHelper.L("材料不足", "Cannot craft") };
                UiType.Apply(errLbl, UiType.Tier.Caption);
                errLbl.AddThemeColorOverride("font_color", InkSkin.Rooms.Warning);
                info.AddChild(errLbl);
            }
            else
            {
                string outName = !string.IsNullOrEmpty(plan.OutputItemId)
                    ? UiTextHelper.ItemName(baseReq.Content, plan.OutputItemId)
                    : UiTextHelper.T(baseReq.Recipe.DisplayName);
                string stats = UiTextHelper.L(
                    $"{UiTextHelper.TierName(plan.ResolvedTier)} {outName} ×{plan.Units} | 顶{plan.TopPct:0}% | 废{plan.WastePct:0.#}% | 估值{plan.TotalBaseCost} | 净利{(plan.ExpectedNetProfit >= 0 ? "+" : "")}{plan.ExpectedNetProfit:0} | 可炼{plan.MaxBatches}炉",
                    $"T{plan.ResolvedTier} {outName} ×{plan.Units} | Top {plan.TopPct:0}% | Waste {plan.WastePct:0.#}% | Val {plan.TotalBaseCost} | Net {(plan.ExpectedNetProfit >= 0 ? "+" : "")}{plan.ExpectedNetProfit:0} | ×{plan.MaxBatches}");
                var statLbl = new Label { Text = stats };
                UiType.Apply(statLbl, UiType.Tier.Caption);
                statLbl.AddThemeColorOverride("font_color", InkSkin.Rooms.Text);
                info.AddChild(statLbl);

                string mats = string.Join(" · ", plan.Inputs.Select(i => $"{UiTextHelper.ItemName(baseReq.Content, i.ItemId)} ×{i.Quantity}"));
                var matLbl = new Label { Text = mats, AutowrapMode = TextServer.AutowrapMode.WordSmart };
                UiType.Apply(matLbl, UiType.Tier.Caption);
                matLbl.AddThemeColorOverride("font_color", InkSkin.Rooms.Muted);
                info.AddChild(matLbl);
            }

            if (plan.CanCraft && onApplyMode != null)
            {
                var applyBtn = MakeButton(UiTextHelper.L("选用", "Apply"), mode == baseReq.Mode);
                applyBtn.CustomMinimumSize = new Vector2(84f, 36f);
                applyBtn.Pressed += () =>
                {
                    if (_panel != null) _panel.Visible = false;
                    onApplyMode(mode, true);
                };
                row.AddChild(applyBtn);
            }
        }
    }

    private static Button MakeButton(string text, bool active)
    {
        var btn = new Button
        {
            Text = text,
            FocusMode = Control.FocusModeEnum.None,
            CustomMinimumSize = new Vector2(0f, 34f)
        };
        UiType.Apply(btn, UiType.Tier.Caption);
        InkSkin.VenueButton(btn);
        if (active) btn.AddThemeColorOverride("font_color", InkSkin.Rooms.Gold);
        return btn;
    }

    private static void AddSectionHeader(string text, Color color)
    {
        if (_body == null) return;
        var lbl = new Label { Text = text };
        UiType.Apply(lbl, UiType.Tier.Action);
        lbl.AddThemeColorOverride("font_color", color);
        _body.AddChild(lbl);
    }

    private static void AddInfoLine(string text, Color color)
    {
        if (_body == null) return;
        var lbl = new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart };
        UiType.Apply(lbl, UiType.Tier.Caption);
        lbl.AddThemeColorOverride("font_color", color);
        _body.AddChild(lbl);
    }

    private static void AddKvRow(string key, string val, Color? valColor = null)
    {
        if (_body == null) return;
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 10);
        _body.AddChild(row);

        var kLbl = new Label { Text = key + ":", CustomMinimumSize = new Vector2(180f, 0f) };
        UiType.Apply(kLbl, UiType.Tier.Caption);
        kLbl.AddThemeColorOverride("font_color", InkSkin.Rooms.Muted);
        row.AddChild(kLbl);

        var vLbl = new Label
        {
            Text = val,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        UiType.Apply(vLbl, UiType.Tier.Caption);
        vLbl.AddThemeColorOverride("font_color", valColor ?? InkSkin.Rooms.Text);
        row.AddChild(vLbl);
    }
}
