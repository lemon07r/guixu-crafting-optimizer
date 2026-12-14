using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using Xgame.Application.Contracts;
using Xgame.Domain.World;
using Xgame.GodotPresentation.Ui;

namespace CraftingOptimizer;

internal static class SourcingModal
{
    private static CanvasLayer? _layer;
    private static PanelContainer? _panel;
    private static VBoxContainer? _body;

    public static void Show(Control host, WorldSnapshot world, IContentCatalog content, SourcingSummary summary, Action? onProtectionChanged = null)
    {
        EnsureBuilt(host);
        if (_panel == null || _body == null) return;

        Rebuild(host, world, content, summary, onProtectionChanged);
        _panel.Visible = true;
    }

    private static void EnsureBuilt(Control host)
    {
        if (_layer != null && GodotObject.IsInstanceValid(_layer)) return;

        Node root = host.GetTree().Root;
        var layer = new CanvasLayer { Name = "CraftingOptSourcingLayer", Layer = 143 };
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
            Text = UiTextHelper.L("寻材与缺料清单", "Material Sourcing & Shopping Summary"),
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

    private static void Rebuild(Control host, WorldSnapshot world, IContentCatalog content, SourcingSummary summary, Action? onProtectionChanged)
    {
        if (_body == null) return;
        foreach (Node child in _body.GetChildren()) child.QueueFree();

        if (summary.ShoppingList.Count > 0)
        {
            var shopHdr = new Label
            {
                Text = UiTextHelper.L(
                    $"推荐采购清单（预计约 {summary.EstimatedTotalStones} 灵石）",
                    $"Shopping Summary (Est. {summary.EstimatedTotalStones} Spirit Stones)")
            };
            UiType.Apply(shopHdr, UiType.Tier.Action);
            shopHdr.AddThemeColorOverride("font_color", InkSkin.Rooms.Gold);
            _body.AddChild(shopHdr);

            foreach (var row in summary.ShoppingList)
            {
                var line = new Label
                {
                    Text = UiTextHelper.L(
                        $"  · {row.CountyName} · {row.ShopName}：购 {row.ItemName} ×{row.Qty}（{row.TotalStones} 灵石，路程 {row.TravelDays} 日）",
                        $"  · {row.CountyName} · {row.ShopName}: Buy {row.ItemName} ×{row.Qty} ({row.TotalStones} stones, {row.TravelDays}d travel)")
                };
                UiType.Apply(line, UiType.Tier.Body);
                _body.AddChild(line);
            }
        }

        if (summary.Items.Count == 0)
        {
            var empty = new Label
            {
                Text = UiTextHelper.L("当前材料已齐备，或暂无可查询的目标材料。", "No missing materials to source for the current setup.")
            };
            UiType.Apply(empty, UiType.Tier.Body);
            empty.AddThemeColorOverride("font_color", InkSkin.Rooms.Muted);
            _body.AddChild(empty);
            return;
        }

        foreach (ItemSourcingReport item in summary.Items)
        {
            var rowBox = new HBoxContainer();
            rowBox.AddThemeConstantOverride("separation", 8);
            _body.AddChild(rowBox);

            var nameLbl = new Label
            {
                Text = $"{UiTextHelper.TierName(item.Tier)} {item.ItemName} ({UiTextHelper.L($"有 {item.Owned}", $"Own {item.Owned}")})",
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
            };
            UiType.Apply(nameLbl, UiType.Tier.Action);
            nameLbl.AddThemeColorOverride("font_color", InkSkin.Rooms.Gold);
            rowBox.AddChild(nameLbl);

            bool isProt = ModConfig.Current.IsProtected(item.ItemId);
            var protBtn = new Button
            {
                Text = isProt ? UiTextHelper.L("已保护", "Protected") : UiTextHelper.L("保护", "Protect"),
                FocusMode = Control.FocusModeEnum.None,
                CustomMinimumSize = new Vector2(100f, 34f)
            };
            UiType.Apply(protBtn, UiType.Tier.Caption);
            if (isProt) InkSkin.Golden(protBtn); else InkSkin.VenueButton(protBtn);
            protBtn.Pressed += () =>
            {
                ModConfig.Current.ToggleProtected(item.ItemId);
                onProtectionChanged?.Invoke();
                Rebuild(host, world, content, summary, onProtectionChanged);
            };
            rowBox.AddChild(protBtn);

            var codexBtn = new Button
            {
                Text = UiTextHelper.L("万物谱", "Codex"),
                FocusMode = Control.FocusModeEnum.None,
                CustomMinimumSize = new Vector2(96f, 34f)
            };
            UiType.Apply(codexBtn, UiType.Tier.Caption);
            InkSkin.VenueButton(codexBtn);
            codexBtn.Pressed += () =>
            {
                if (_panel != null) _panel.Visible = false;
                ItemCodexWindow.Open(host, item.ItemId);
            };
            rowBox.AddChild(codexBtn);

            foreach (ShopOffer s in item.Shops)
            {
                var sl = new Label
                {
                    Text = UiTextHelper.L(
                        $"    [坊市] {s.CountyName}·{s.SlotName} | 存{s.Stock} | {s.UnitPrice}灵石/件 | {s.TravelDays}日",
                        $"    [Shop] {s.CountyName}·{s.SlotName} | Stock {s.Stock} | {s.UnitPrice} st | {s.TravelDays}d")
                };
                UiType.Apply(sl, UiType.Tier.Caption);
                _body.AddChild(sl);
            }

            foreach (GatherSiteOffer g in item.Gathers)
            {
                var gl = new Label
                {
                    Text = UiTextHelper.L(
                        $"    [采集] {g.CountyName}·{g.SlotName} | 存{g.Stock} | 约{g.DailyRate:0.##}/日 | {g.AccessNote} | {g.TravelDays}日",
                        $"    [Gather] {g.CountyName}·{g.SlotName} | Stock {g.Stock} | ~{g.DailyRate:0.##}/d | {g.AccessNote} | {g.TravelDays}d")
                };
                UiType.Apply(gl, UiType.Tier.Caption);
                _body.AddChild(gl);
            }

            if (item.Shops.Count == 0 && item.Gathers.Count == 0)
            {
                string msg = item.HasUndiscoveredHidden
                    ? UiTextHelper.L("    暂无已见闻的坊市/采集点（可在 F6 开启「透视未发现来源」）",
                        "    No discovered shop/gather sites yet (enable Reveal Undiscovered in F6).")
                    : UiTextHelper.L("    当前无在售坊市或可采集点（可点击右侧「万物谱」查看其他出处）",
                        "    No active shop/gather sites (click Codex for other routes).");
                var ml = new Label { Text = msg };
                UiType.Apply(ml, UiType.Tier.Caption);
                ml.AddThemeColorOverride("font_color", InkSkin.Rooms.Muted);
                _body.AddChild(ml);
            }
        }
    }
}
