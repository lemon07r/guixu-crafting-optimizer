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

    private static int _tabIndex; // 0 = Current, 1 = Shopping Basket
    private static string _copiedNote = string.Empty;
    private static bool _subtractOwnedInBasket = true;

    public static void Show(
        Node host,
        WorldSnapshot world,
        IContentCatalog content,
        SourcingSummary summary,
        Action? onProtectionChanged = null,
        Func<string, SourcingSummary>? onRefreshSummary = null)
    {
        EnsureBuilt(host);
        if (_panel == null || _body == null) return;

        ShoppingBasket.EnsureWorld(world);
        _copiedNote = string.Empty;
        _tabIndex = 0;
        Rebuild(host, world, content, summary, onProtectionChanged, onRefreshSummary);
        _panel.Visible = true;
    }

    public static void ShowBasket(Node host, WorldSnapshot world, IContentCatalog content, Action? onProtectionChanged = null)
    {
        EnsureBuilt(host);
        if (_panel == null || _body == null) return;

        ShoppingBasket.EnsureWorld(world);
        _copiedNote = string.Empty;
        _tabIndex = 1;
        var emptyCurrent = new SourcingSummary(
            Array.Empty<ItemSourcingReport>(),
            Array.Empty<(string, string, string, int, int, int)>(),
            Array.Empty<CountyShoppingGroup>(),
            0, 0, ModConfig.Current.SourcingSortMode);
        Rebuild(host, world, content, emptyCurrent, onProtectionChanged, null);
        _panel.Visible = true;
    }

    private static void EnsureBuilt(Node host)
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
            Text = UiTextHelper.L("寻材与采购助手", "Material Sourcing & Shopping Assistant"),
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
        Node host,
        WorldSnapshot world,
        IContentCatalog content,
        SourcingSummary currentSummary,
        Action? onProtectionChanged,
        Func<string, SourcingSummary>? onRefreshSummary)
    {
        if (_body == null) return;
        foreach (Node child in _body.GetChildren()) child.QueueFree();

        SourcingSummary activeSummary = _tabIndex == 1
            ? ShoppingBasket.BuildSummary(world, content, ModConfig.Current.SourcingSortMode, _subtractOwnedInBasket)
            : currentSummary;

        // Top toolbar: Tabs + Sort + Discovery toggle
        var bar = new HBoxContainer();
        bar.AddThemeConstantOverride("separation", 6);
        _body.AddChild(bar);

        var tabCur = MakeBtn(UiTextHelper.L("当前寻材", "Current"), _tabIndex == 0);
        tabCur.Pressed += () =>
        {
            _tabIndex = 0;
            Rebuild(host, world, content, currentSummary, onProtectionChanged, onRefreshSummary);
        };
        bar.AddChild(tabCur);

        var tabBasket = MakeBtn(UiTextHelper.L($"采购清单 ({ShoppingBasket.Count})", $"Shopping List ({ShoppingBasket.Count})"), _tabIndex == 1);
        tabBasket.Pressed += () =>
        {
            _tabIndex = 1;
            Rebuild(host, world, content, currentSummary, onProtectionChanged, onRefreshSummary);
        };
        bar.AddChild(tabBasket);

        bar.AddChild(new Control { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill });

        foreach (string sm in new[] { "cheapest", "most_stock", "closest", "fastest", "easiest" })
        {
            bool activeSort = ModConfig.Current.SourcingSortMode == sm;
            var sBtn = MakeBtn(UiTextHelper.SortModeName(sm), activeSort);
            sBtn.Pressed += () =>
            {
                ModConfig.Current.SourcingSortMode = sm;
                ModConfig.Current.Save();
                var next = onRefreshSummary != null ? onRefreshSummary(sm) : activeSummary;
                Rebuild(host, world, content, _tabIndex == 0 ? next : currentSummary, onProtectionChanged, onRefreshSummary);
            };
            bar.AddChild(sBtn);
        }

        bool reveal = ModConfig.Current.RevealUndiscoveredSources;
        var fogBtn = MakeBtn(reveal ? UiTextHelper.L("已透视", "All") : UiTextHelper.L("仅见闻", "Known"), reveal);
        fogBtn.Pressed += () =>
        {
            ModConfig.Current.RevealUndiscoveredSources = !ModConfig.Current.RevealUndiscoveredSources;
            ModConfig.Current.Save();
            var next = onRefreshSummary != null ? onRefreshSummary(ModConfig.Current.SourcingSortMode) : activeSummary;
            Rebuild(host, world, content, _tabIndex == 0 ? next : currentSummary, onProtectionChanged, onRefreshSummary);
        };
        bar.AddChild(fogBtn);

        // Action row for Shopping Basket or Copy Checklist
        var actRow = new HBoxContainer();
        actRow.AddThemeConstantOverride("separation", 8);
        _body.AddChild(actRow);

        var copyBtn = MakeBtn(UiTextHelper.L("复制采购清单", "Copy Checklist"), false);
        copyBtn.Pressed += () =>
        {
            string text = MaterialSourcingService.ExportChecklist(activeSummary);
            DisplayServer.ClipboardSet(text);
            _copiedNote = UiTextHelper.L("已复制到剪贴板", "Copied to clipboard");
            Rebuild(host, world, content, currentSummary, onProtectionChanged, onRefreshSummary);
        };
        actRow.AddChild(copyBtn);

        if (_tabIndex == 1)
        {
            var subBtn = MakeBtn(
                _subtractOwnedInBasket
                    ? UiTextHelper.L("已扣除现有库存", "Subtracting Owned")
                    : UiTextHelper.L("按清单全量采购", "Full List Qty"),
                _subtractOwnedInBasket);
            subBtn.Pressed += () =>
            {
                _subtractOwnedInBasket = !_subtractOwnedInBasket;
                Rebuild(host, world, content, currentSummary, onProtectionChanged, onRefreshSummary);
            };
            actRow.AddChild(subBtn);

            if (ShoppingBasket.Count > 0)
            {
                var clearBtn = MakeBtn(UiTextHelper.L("清空清单", "Clear List"), false);
                clearBtn.Pressed += () =>
                {
                    ShoppingBasket.Clear();
                    Rebuild(host, world, content, currentSummary, onProtectionChanged, onRefreshSummary);
                };
                actRow.AddChild(clearBtn);
            }
        }

        if (!string.IsNullOrEmpty(_copiedNote))
        {
            var noteLbl = new Label { Text = _copiedNote };
            UiType.Apply(noteLbl, UiType.Tier.Caption);
            noteLbl.AddThemeColorOverride("font_color", InkSkin.Rooms.Positive);
            actRow.AddChild(noteLbl);
        }

        if (!string.IsNullOrEmpty(activeSummary.OverallRecommendation))
        {
            var recLbl = new Label { Text = activeSummary.OverallRecommendation };
            UiType.Apply(recLbl, UiType.Tier.Caption);
            recLbl.AddThemeColorOverride("font_color", InkSkin.Rooms.Positive);
            _body.AddChild(recLbl);
        }

        // Grouped Shopping Route by County -> Location -> Vendor
        if (activeSummary.GroupedShopping.Count > 0)
        {
            var shopHdr = new Label
            {
                Text = UiTextHelper.L(
                    $"分郡采购路线（材料约 {activeSummary.EstimatedTotalStones} 灵石" + (activeSummary.EstimatedTeleportStones > 0 ? $" + 传送约 {activeSummary.EstimatedTeleportStones} 灵石" : "") + "）",
                    $"Grouped Shopping Route (Est. {activeSummary.EstimatedTotalStones} stones" + (activeSummary.EstimatedTeleportStones > 0 ? $" + {activeSummary.EstimatedTeleportStones} TP" : "") + ")")
            };
            UiType.Apply(shopHdr, UiType.Tier.Action);
            shopHdr.AddThemeColorOverride("font_color", InkSkin.Rooms.Gold);
            _body.AddChild(shopHdr);

            foreach (CountyShoppingGroup cg in activeSummary.GroupedShopping)
            {
                string tpTag = cg.TeleportAvailable
                    ? UiTextHelper.L($"可传送 ({cg.TeleportCostStones}灵石)", $"Teleport ({cg.TeleportCostStones}s)")
                    : UiTextHelper.L($"陆行 {cg.TravelDays}日", $"Overland {cg.TravelDays}d");
                var cgLbl = new Label
                {
                    Text = $"  [{cg.CountyName}]  {tpTag}  ·  {UiTextHelper.L("小计", "Sub")} {cg.SubtotalStones} {UiTextHelper.L("灵石", "stones")}"
                };
                UiType.Apply(cgLbl, UiType.Tier.Body);
                cgLbl.AddThemeColorOverride("font_color", InkSkin.Rooms.Gold);
                _body.AddChild(cgLbl);

                foreach (ShoppingStop stop in cg.Stops)
                {
                    var stopLbl = new Label
                    {
                        Text = $"      • {stop.LocationName} · {stop.SlotName} ({stop.SubtotalStones} {UiTextHelper.L("灵石", "st")})"
                    };
                    UiType.Apply(stopLbl, UiType.Tier.Caption);
                    stopLbl.AddThemeColorOverride("font_color", InkSkin.Rooms.Text);
                    _body.AddChild(stopLbl);

                    foreach (ShoppingLine ln in stop.Lines)
                    {
                        string notePart = string.IsNullOrEmpty(ln.Note) ? "" : $" [{ln.Note}]";
                        var lineLbl = new Label
                        {
                            Text = $"          - {ln.ItemName} ×{ln.Qty} @ {ln.UnitPrice} = {ln.TotalStones}{notePart}"
                        };
                        UiType.Apply(lineLbl, UiType.Tier.Caption);
                        lineLbl.AddThemeColorOverride("font_color", InkSkin.Rooms.Muted);
                        _body.AddChild(lineLbl);
                    }
                }
            }
        }

        if (activeSummary.Items.Count == 0)
        {
            var empty = new Label
            {
                Text = _tabIndex == 1
                    ? UiTextHelper.L("采购清单为空。可在配方筹算或寻材卡片中点击「+清单」加入。", "Shopping list is empty. Add missing items from Planner or Sourcing.")
                    : UiTextHelper.L("当前材料已齐备，或暂无可查询的目标材料。", "No missing materials to source for the current setup.")
            };
            UiType.Apply(empty, UiType.Tier.Body);
            empty.AddThemeColorOverride("font_color", InkSkin.Rooms.Muted);
            _body.AddChild(empty);
            return;
        }

        bool isSingleLookup = _tabIndex == 0 && activeSummary.Items.Count == 1;

        foreach (ItemSourcingReport item in activeSummary.Items)
        {
            var rowBox = new HBoxContainer();
            rowBox.AddThemeConstantOverride("separation", 6);
            _body.AddChild(rowBox);

            string needTxt = item.Needed > 0
                ? (item.ShortfallQty > 0
                    ? UiTextHelper.L($" | 需{item.Needed}(缺{item.ShortfallQty})", $" | Need {item.Needed} (Short {item.ShortfallQty})")
                    : UiTextHelper.L($" | 需{item.Needed}", $" | Need {item.Needed}"))
                : string.Empty;
            string stockTotTxt = UiTextHelper.L($" | 总存:{item.TotalShopStock}采:{item.TotalGatherStock}", $" | Shop:{item.TotalShopStock} Gather:{item.TotalGatherStock}");
            var nameLbl = new Label
            {
                Text = $"{UiTextHelper.TierName(item.Tier)} {item.ItemName} ({UiTextHelper.L($"有 {item.Owned}", $"Own {item.Owned}")}{needTxt}{stockTotTxt})",
                SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
            };
            UiType.Apply(nameLbl, UiType.Tier.Action);
            nameLbl.AddThemeColorOverride("font_color", InkSkin.Rooms.Gold);
            rowBox.AddChild(nameLbl);

            // Bulk target quantity stepper for single-item lookup
            if (isSingleLookup)
            {
                foreach (int delta in new[] { -5, -1, 1, 5, 10 })
                {
                    string lbl = delta > 0 ? $"+{delta}" : delta.ToString();
                    var qBtn = MakeBtn(lbl, false);
                    qBtn.CustomMinimumSize = new Vector2(32f, 30f);
                    qBtn.Pressed += () =>
                    {
                        int nextQty = Math.Max(0, item.Needed + delta);
                        var next = MaterialSourcingService.BuildSingleItemSummary(world, content, item.ItemId, nextQty, ModConfig.Current.SourcingSortMode);
                        Rebuild(host, world, content, next, onProtectionChanged,
                            s => MaterialSourcingService.BuildSingleItemSummary(world, content, item.ItemId, nextQty, s));
                    };
                    rowBox.AddChild(qBtn);
                }
            }

            // Per-item reserve stepper
            int curRes = ModConfig.Current.GetReserveFor(item.ItemId);
            var resMinus = MakeBtn("-", false);
            resMinus.CustomMinimumSize = new Vector2(28f, 30f);
            resMinus.Pressed += () =>
            {
                ModConfig.Current.SetReserveFor(item.ItemId, Math.Max(0, curRes - 1));
                onProtectionChanged?.Invoke();
                var next = onRefreshSummary != null ? onRefreshSummary(ModConfig.Current.SourcingSortMode) : currentSummary;
                Rebuild(host, world, content, next, onProtectionChanged, onRefreshSummary);
            };
            rowBox.AddChild(resMinus);

            var resLbl = new Label { Text = UiTextHelper.L($"留{curRes}", $"Res:{curRes}") };
            UiType.Apply(resLbl, UiType.Tier.Caption);
            rowBox.AddChild(resLbl);

            var resPlus = MakeBtn("+", false);
            resPlus.CustomMinimumSize = new Vector2(28f, 30f);
            resPlus.Pressed += () =>
            {
                ModConfig.Current.SetReserveFor(item.ItemId, curRes + 1);
                onProtectionChanged?.Invoke();
                var next = onRefreshSummary != null ? onRefreshSummary(ModConfig.Current.SourcingSortMode) : currentSummary;
                Rebuild(host, world, content, next, onProtectionChanged, onRefreshSummary);
            };
            rowBox.AddChild(resPlus);

            bool isProt = ModConfig.Current.IsProtected(item.ItemId);
            var protBtn = MakeBtn(isProt ? UiTextHelper.L("已保护", "Prot") : UiTextHelper.L("保护", "Protect"), isProt);
            protBtn.Pressed += () =>
            {
                ModConfig.Current.ToggleProtected(item.ItemId);
                onProtectionChanged?.Invoke();
                var next = onRefreshSummary != null ? onRefreshSummary(ModConfig.Current.SourcingSortMode) : currentSummary;
                Rebuild(host, world, content, next, onProtectionChanged, onRefreshSummary);
            };
            rowBox.AddChild(protBtn);

            if (_tabIndex == 1)
            {
                var remBtn = MakeBtn(UiTextHelper.L("移出", "Remove"), false);
                remBtn.Pressed += () =>
                {
                    ShoppingBasket.Remove(item.ItemId);
                    Rebuild(host, world, content, currentSummary, onProtectionChanged, onRefreshSummary);
                };
                rowBox.AddChild(remBtn);
            }
            else
            {
                int addQty = item.Needed > 0 ? item.Needed : 1;
                var addBasketBtn = MakeBtn(UiTextHelper.L("+清单", "+List"), false);
                addBasketBtn.Pressed += () =>
                {
                    ShoppingBasket.Add(item.ItemId, addQty, item.ItemName, world);
                    Rebuild(host, world, content, currentSummary, onProtectionChanged, onRefreshSummary);
                };
                rowBox.AddChild(addBasketBtn);
            }

            var codexBtn = MakeBtn(UiTextHelper.L("万物谱", "Codex"), false);
            codexBtn.Pressed += () =>
            {
                if (_panel != null) _panel.Visible = false;
                var openHost = (host as Control) ?? _panel;
                if (openHost != null) ItemCodexWindow.Open(openHost, item.ItemId);
            };
            rowBox.AddChild(codexBtn);

            if (!string.IsNullOrEmpty(item.Recommendation))
            {
                var irec = new Label { Text = "    " + item.Recommendation };
                UiType.Apply(irec, UiType.Tier.Caption);
                irec.AddThemeColorOverride("font_color", InkSkin.Rooms.Positive);
                _body.AddChild(irec);
            }

            // Shops
            foreach (ShopOffer s in item.Shops)
            {
                string travelTxt = s.TeleportAvailable
                    ? UiTextHelper.L(
                        s.ViaHubTeleport ? $"枢纽传送{s.TeleportCostStones}s({s.BestTotalDays}日)" : $"传送{s.TeleportCostStones}s",
                        s.ViaHubTeleport ? $"Hub TP {s.TeleportCostStones}s ({s.BestTotalDays}d)" : $"TP {s.TeleportCostStones}s")
                    : UiTextHelper.L($"{s.BestTotalDays}日", $"{s.BestTotalDays}d");
                string usedTag = s.IsAcquired ? UiTextHelper.L(" [寄售]", " [Used]") : "";
                string poolTag = s.SharedPoolSiteCount > 1
                    ? UiTextHelper.L($" [共池{s.SharedPoolSiteCount}处]", $" [Shared×{s.SharedPoolSiteCount}]")
                    : "";
                string bulkTag = item.Needed > 1 && s.MarginalTotalForNeed > 0
                    ? UiTextHelper.L($" | {Math.Min(item.Needed, s.Stock)}件实付{s.MarginalTotalForNeed}s", $" | {Math.Min(item.Needed, s.Stock)}@{s.MarginalTotalForNeed}s")
                    : "";
                var sl = new Label
                {
                    Text = UiTextHelper.L(
                        $"    [坊市] {s.CountyName}·{s.LocationName}·{s.SlotName} | 存{s.Stock} | 首件{s.UnitPrice}灵石{bulkTag} | {travelTxt}{usedTag}{poolTag}",
                        $"    [Shop] {s.CountyName}·{s.LocationName}·{s.SlotName} | Stock {s.Stock} | {s.UnitPrice}s{bulkTag} | {travelTxt}{usedTag}{poolTag}")
                };
                UiType.Apply(sl, UiType.Tier.Caption);
                _body.AddChild(sl);
            }

            // Out-of-stock shops with accurate restock info
            foreach (ShopOffer oos in item.OutOfStockShops)
            {
                string restockTxt = oos.Restock switch
                {
                    RestockKind.Monthly => UiTextHelper.L($"每月初补 +{oos.EffectiveRestockUnits}", $"+{oos.EffectiveRestockUnits}/mo restock"),
                    RestockKind.AnnualSeldom => UiTextHelper.L("岁首稀货概率补货(1~2件)", "Annual Month-1 rare arrival (1-2)"),
                    RestockKind.AnnualBook => UiTextHelper.L("岁首补书", "Annual Month-1 book restock"),
                    RestockKind.Halted => UiTextHelper.L("商路受阻暂停补货", "Restock halted (disruption)"),
                    RestockKind.DepletedFunds => UiTextHelper.L("掌柜资金耗尽暂不补货", "Shop funds depleted"),
                    _ => UiTextHelper.L("无自动补货", "No auto-restock")
                };
                var ol = new Label
                {
                    Text = UiTextHelper.L(
                        $"    [售罄] {oos.CountyName}·{oos.LocationName}·{oos.SlotName} | 暂无存货 ({restockTxt})",
                        $"    [Out] {oos.CountyName}·{oos.LocationName}·{oos.SlotName} | Out of stock ({restockTxt})")
                };
                UiType.Apply(ol, UiType.Tier.Caption);
                ol.AddThemeColorOverride("font_color", InkSkin.Rooms.Muted);
                _body.AddChild(ol);
            }

            // Gathers
            foreach (GatherSiteOffer g in item.Gathers)
            {
                string travelTxt = g.TeleportAvailable
                    ? UiTextHelper.L($"传送{g.TeleportCostStones}s", $"TP {g.TeleportCostStones}s")
                    : UiTextHelper.L($"{g.BestTotalDays}日", $"{g.BestTotalDays}d");
                string capTxt = g.StockCapacity > 0 ? $"/{g.StockCapacity}" : "";
                string regenTxt = g.DailyRegen > 0 ? UiTextHelper.L($" | 再生{g.DailyRegen:0.##}/日", $" | +{g.DailyRegen:0.##}/d") : "";
                var gl = new Label
                {
                    Text = UiTextHelper.L(
                        $"    [采集] {g.CountyName}·{g.LocationName}·{g.SlotName} | 存{g.Stock}{capTxt} | 约{g.DailyRate:0.##}/日{regenTxt} | {g.AccessNote} | {travelTxt}",
                        $"    [Gather] {g.CountyName}·{g.LocationName}·{g.SlotName} | Stock {g.Stock}{capTxt} | ~{g.DailyRate:0.##}/d{regenTxt} | {g.AccessNote} | {travelTxt}")
                };
                UiType.Apply(gl, UiType.Tier.Caption);
                _body.AddChild(gl);
            }

            // Other sources (Beast, Garden, Ruins, Sect, Craftable, etc.)
            foreach (OtherSourceEntry os in item.OtherSources)
            {
                var osl = new Label { Text = $"    [{os.Label}] {os.Detail}" };
                UiType.Apply(osl, UiType.Tier.Caption);
                osl.AddThemeColorOverride("font_color", InkSkin.Rooms.Muted);
                _body.AddChild(osl);
            }

            // Alternatives (clearly separated, clickable to inspect)
            if (item.AlternativeItemIds.Count > 0)
            {
                var altRow = new HBoxContainer();
                altRow.AddThemeConstantOverride("separation", 6);
                _body.AddChild(altRow);

                var altLbl = new Label { Text = UiTextHelper.L("    [替代料]", "    [Alternatives]") };
                UiType.Apply(altLbl, UiType.Tier.Caption);
                altLbl.AddThemeColorOverride("font_color", InkSkin.Rooms.Muted);
                altRow.AddChild(altLbl);

                foreach (string altId in item.AlternativeItemIds.Take(4))
                {
                    var altBtn = MakeBtn(UiTextHelper.ItemName(content, altId), false);
                    altBtn.Pressed += () =>
                    {
                        var single = MaterialSourcingService.BuildSingleItemSummary(world, content, altId, item.Needed, ModConfig.Current.SourcingSortMode);
                        Rebuild(host, world, content, single, onProtectionChanged,
                            sort => MaterialSourcingService.BuildSingleItemSummary(world, content, altId, item.Needed, sort));
                    };
                    altRow.AddChild(altBtn);
                }
            }

            // Uses summary
            if (ModConfig.Current.ShowMaterialUses)
            {
                MaterialUseSummary uses = MaterialValuer.UsesOf(content, item.ItemId);
                if (uses.TotalUses > 0)
                {
                    var parts = new List<string>();
                    if (uses.RecipeNames.Count > 0) parts.Add(UiTextHelper.L($"配方: {string.Join("、", uses.RecipeNames.Take(3))}", $"Recipes: {string.Join(", ", uses.RecipeNames.Take(3))}"));
                    if (uses.CaveUpgrades.Count > 0) parts.Add(UiTextHelper.L($"洞府升级: {string.Join("、", uses.CaveUpgrades.Take(2))}", $"Upgrades: {string.Join(", ", uses.CaveUpgrades.Take(2))}"));
                    if (uses.EngravingTiers.Count > 0) parts.Add(UiTextHelper.L($"刻纹: {string.Join("/", uses.EngravingTiers)}品", $"Engrave: T{string.Join("/T", uses.EngravingTiers)}"));
                    if (parts.Count > 0)
                    {
                        var ul = new Label { Text = "    " + UiTextHelper.L("用途：", "Used in: ") + string.Join(" | ", parts) };
                        UiType.Apply(ul, UiType.Tier.Caption);
                        ul.AddThemeColorOverride("font_color", InkSkin.Rooms.Muted);
                        _body.AddChild(ul);
                    }
                }
            }

            if (item.Shops.Count == 0 && item.Gathers.Count == 0 && item.OtherSources.Count == 0)
            {
                string msg = item.HasUndiscoveredHidden
                    ? UiTextHelper.L("    暂无已见闻的来源（点击右上「仅见闻」切换为「已透视」查看全部）",
                        "    No discovered sources yet (toggle 'Known' -> 'All' above to reveal).")
                    : UiTextHelper.L("    暂无在售或可采集点（可点「万物谱」查看详情）",
                        "    No active shop/gather sites (click Codex for details).");
                var ml = new Label { Text = msg };
                UiType.Apply(ml, UiType.Tier.Caption);
                ml.AddThemeColorOverride("font_color", InkSkin.Rooms.Muted);
                _body.AddChild(ml);
            }
        }
    }

    private static Button MakeBtn(string text, bool active)
    {
        var btn = new Button
        {
            Text = text,
            FocusMode = Control.FocusModeEnum.None,
            CustomMinimumSize = new Vector2(0f, 30f)
        };
        UiType.Apply(btn, UiType.Tier.Caption);
        InkSkin.VenueButton(btn);
        if (active)
        {
            btn.AddThemeColorOverride("font_color", InkSkin.Rooms.Gold);
        }
        return btn;
    }
}
