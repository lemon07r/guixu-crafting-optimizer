using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Xgame.Application.Contracts;
using Xgame.Domain.Content;
using Xgame.Domain.World;
using Xgame.GodotPresentation.Bootstrap;
using Xgame.GodotPresentation.Ui;

namespace CraftingOptimizer;

internal static class OptimizerPanel
{
    private static CanvasLayer? _layer;
    private static PanelContainer? _panel;
    private static VBoxContainer? _body;

    public static void Toggle(GameBootstrap host, WorldSnapshot? world, IContentCatalog? content)
    {
        EnsureBuilt(host);
        if (_panel == null) return;
        if (_panel.Visible)
        {
            _panel.Visible = false;
            return;
        }
        Rebuild(host, world, content);
        _panel.Visible = true;
    }

    private static void EnsureBuilt(GameBootstrap host)
    {
        if (_layer != null && GodotObject.IsInstanceValid(_layer)) return;

        var layer = new CanvasLayer { Name = "CraftingOptimizerLayer", Layer = 144 };
        host.AddChild(layer);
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
            OffsetLeft = -480f,
            OffsetRight = 480f,
            OffsetTop = -380f,
            OffsetBottom = 380f
        };
        panel.AddThemeStyleboxOverride("panel", InkSkin.SharedPanel());
        layer.AddChild(panel);
        _panel = panel;

        var padding = new MarginContainer();
        padding.AddThemeConstantOverride("margin_left", 32);
        padding.AddThemeConstantOverride("margin_top", 24);
        padding.AddThemeConstantOverride("margin_right", 32);
        padding.AddThemeConstantOverride("margin_bottom", 24);
        panel.AddChild(padding);

        var outer = new VBoxContainer();
        outer.AddThemeConstantOverride("separation", 10);
        padding.AddChild(outer);

        var header = new HBoxContainer();
        header.AddThemeConstantOverride("separation", 10);
        outer.AddChild(header);

        var title = new Label
        {
            Text = UiTextHelper.L("炼制筹算 — 设置与珍材保护 (F6)", "Crafting Optimizer — Settings & Preservation (F6)"),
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
            CustomMinimumSize = new Vector2(44f, 44f)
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

    private static void Rebuild(GameBootstrap host, WorldSnapshot? world, IContentCatalog? content)
    {
        if (_body == null) return;
        foreach (Node child in _body.GetChildren()) child.QueueFree();

        ModConfig cfg = ModConfig.Current;

        // Mode bar
        var modeRow = new HBoxContainer();
        modeRow.AddThemeConstantOverride("separation", 8);
        _body.AddChild(modeRow);
        var modeLbl = new Label
        {
            Text = UiTextHelper.L("默认配料策略：", "Default Mode:"),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        UiType.Apply(modeLbl, UiType.Tier.Body);
        modeRow.AddChild(modeLbl);

        foreach (OptimizeMode m in new[] { OptimizeMode.Economy, OptimizeMode.Balanced, OptimizeMode.Quality, OptimizeMode.Vanilla })
        {
            var mb = new Button
            {
                Text = UiTextHelper.ModeName(m),
                FocusMode = Control.FocusModeEnum.None,
                CustomMinimumSize = new Vector2(96f, 36f)
            };
            UiType.Apply(mb, UiType.Tier.Caption);
            if (cfg.Mode == m) InkSkin.Golden(mb); else InkSkin.VenueButton(mb);
            mb.Pressed += () => { cfg.Mode = m; cfg.Save(); Rebuild(host, world, content); };
            modeRow.AddChild(mb);
        }

        AddToggle(host, world, content, UiTextHelper.L("启用炼制筹算", "Enable Crafting Optimizer"),
            () => cfg.Enabled, v => cfg.Enabled = v);
        AddToggle(host, world, content, UiTextHelper.L("接管原生「一键放入」", "Replace Vanilla Fill Recipe"),
            () => cfg.ReplaceVanillaFill, v => cfg.ReplaceVanillaFill = v);
        AddToggle(host, world, content, UiTextHelper.L("自动保护天材地宝（非必需不消耗）", "Protect Wonders (unless gate requires)"),
            () => cfg.ProtectWonders, v => cfg.ProtectWonders = v);
        AddToggle(host, world, content, UiTextHelper.L("省料模式下保护稀有材料", "Protect Rare Materials in Economy Mode"),
            () => cfg.ProtectRareInEconomy, v => cfg.ProtectRareInEconomy = v);
        AddToggle(host, world, content, UiTextHelper.L("极品模式下允许可选奇物冲顶", "Allow Optional Wonders in Quality Mode"),
            () => cfg.AllowOptionalWondersInQuality, v => cfg.AllowOptionalWondersInQuality = v);
        AddToggle(host, world, content, UiTextHelper.L("显示成色/词条/收益预测", "Show Crafting Outcome Previews"),
            () => cfg.ShowPreviews, v => cfg.ShowPreviews = v);
        AddToggle(host, world, content, UiTextHelper.L("寻材显示未发现的坊市与采集点", "Reveal Undiscovered Sources in Sourcing"),
            () => cfg.RevealUndiscoveredSources, v => cfg.RevealUndiscoveredSources = v);

        // Reserve Min Stock stepper
        var resRow = new HBoxContainer();
        resRow.AddThemeConstantOverride("separation", 8);
        _body.AddChild(resRow);
        var resLbl = new Label
        {
            Text = UiTextHelper.L($"每种材料至少保留库存：{cfg.ReserveMinStock} 件", $"Reserve Minimum Stock per Material: {cfg.ReserveMinStock}"),
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        UiType.Apply(resLbl, UiType.Tier.Body);
        resRow.AddChild(resLbl);

        var minus = new Button { Text = "−", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(44f, 36f) };
        var plus = new Button { Text = "+", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(44f, 36f) };
        InkSkin.VenueButton(minus);
        InkSkin.VenueButton(plus);
        minus.Pressed += () => { cfg.ReserveMinStock = Math.Max(0, cfg.ReserveMinStock - 1); cfg.Save(); Rebuild(host, world, content); };
        plus.Pressed += () => { cfg.ReserveMinStock = Math.Min(99, cfg.ReserveMinStock + 1); cfg.Save(); Rebuild(host, world, content); };
        resRow.AddChild(minus);
        resRow.AddChild(plus);

        // Material protection list
        if (world != null && content != null)
        {
            var matHdr = new Label
            {
                Text = UiTextHelper.L("背包材料单独保护开关（一键放入/重炼自动跳过）", "Per-Material Protection (Skipped by Auto-Fill & Refine)")
            };
            UiType.Apply(matHdr, UiType.Tier.Action);
            matHdr.AddThemeColorOverride("font_color", InkSkin.Rooms.Gold);
            _body.AddChild(matHdr);

            var mats = world.PlayerCharacter.Items
                .Where(s => s.Quantity > 0 && content.Items.Find(s.ItemId) is ItemDefinition d
                    && (content.CraftModel.ForgeModels.Any(f => ForgeRules.IsMaterial(d, f)) || ItemTaxonomy.IsWonderMaterial(d)))
                .GroupBy(s => s.ItemId, StringComparer.Ordinal)
                .Select(g => (Def: content.Items.Find(g.Key)!, Qty: g.Sum(x => x.Quantity)))
                .OrderByDescending(x => x.Def.Rarity == "wonder")
                .ThenByDescending(x => x.Def.Rarity == "rare")
                .ThenByDescending(x => x.Def.Tier)
                .ThenBy(x => x.Def.Id, StringComparer.Ordinal)
                .Take(40)
                .ToList();

            foreach (var (def, qty) in mats)
            {
                var r = new HBoxContainer();
                r.AddThemeConstantOverride("separation", 8);
                _body.AddChild(r);

                var lbl = new Label
                {
                    Text = $"{UiTextHelper.TierName(def.Tier)} {UiTextHelper.T(def.DisplayName)} ×{qty}",
                    SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
                };
                UiType.Apply(lbl, UiType.Tier.Caption);
                r.AddChild(lbl);

                bool isProt = cfg.IsProtected(def.Id);
                var btn = new Button
                {
                    Text = isProt ? UiTextHelper.L("已保护", "Protected") : UiTextHelper.L("未保护", "Allow"),
                    FocusMode = Control.FocusModeEnum.None,
                    CustomMinimumSize = new Vector2(100f, 32f)
                };
                UiType.Apply(btn, UiType.Tier.Caption);
                if (isProt) InkSkin.Golden(btn); else InkSkin.VenueButton(btn);
                btn.Pressed += () => { cfg.ToggleProtected(def.Id); Rebuild(host, world, content); };
                r.AddChild(btn);
            }
        }
    }

    private static void AddToggle(GameBootstrap host, WorldSnapshot? world, IContentCatalog? content, string label, Func<bool> get, Action<bool> set)
    {
        var row = new HBoxContainer();
        row.AddThemeConstantOverride("separation", 8);
        _body!.AddChild(row);

        var lbl = new Label { Text = label, SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        UiType.Apply(lbl, UiType.Tier.Body);
        row.AddChild(lbl);

        bool on = get();
        var btn = new Button
        {
            Text = on ? UiTextHelper.L("开启", "ON") : UiTextHelper.L("关闭", "OFF"),
            FocusMode = Control.FocusModeEnum.None,
            CustomMinimumSize = new Vector2(96f, 34f)
        };
        UiType.Apply(btn, UiType.Tier.Caption);
        if (on) InkSkin.Golden(btn); else InkSkin.VenueButton(btn);
        btn.Pressed += () =>
        {
            set(!get());
            ModConfig.Current.Save();
            Rebuild(host, world, content);
        };
        row.AddChild(btn);
    }
}
