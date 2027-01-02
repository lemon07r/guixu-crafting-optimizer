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
    private static ModalShell? _shell;

    public static bool IsOpen => _shell?.IsOpen == true;

    public static void Hide() => _shell?.Hide();

    public static void Toggle(GameBootstrap host, WorldSnapshot? world, IContentCatalog? content)
    {
        EnsureBuilt(host);
        if (_shell == null) return;
        if (_shell.IsOpen)
        {
            _shell.Hide();
            return;
        }
        Rebuild(host, world, content);
        _shell.Show();
    }

    private static void EnsureBuilt(GameBootstrap host)
    {
        if (_shell != null && GodotObject.IsInstanceValid(_shell.Layer)) return;

        _shell = ModalShell.Build(
            host,
            "CraftingOptimizerLayer",
            UiTextHelper.L($"炼制筹算 — 设置与珍材保护 ({CraftingOptimizerMod.MainHotkeyLabel})", $"Crafting Optimizer — Settings & Preservation ({CraftingOptimizerMod.MainHotkeyLabel})"),
            anchorLeft: 0.14f,
            anchorRight: 0.86f,
            anchorTop: 0.08f,
            anchorBottom: 0.92f);
    }

    private static void Rebuild(GameBootstrap host, WorldSnapshot? world, IContentCatalog? content)
    {
        if (_shell == null) return;
        VBoxContainer body = _shell.Body;
        foreach (Node child in body.GetChildren())
        {
            body.RemoveChild(child);
            child.QueueFree();
        }

        ModConfig cfg = ModConfig.Current;

        // Mode bar
        body.AddChild(ModalShell.MakeWrapLabel(UiTextHelper.L("默认配料策略：", "Default Mode:"), UiType.Tier.Body));
        var modeRow = ModalShell.MakeFlow(8, 8);
        body.AddChild(modeRow);

        foreach (OptimizeMode m in new[] { OptimizeMode.Economy, OptimizeMode.Balanced, OptimizeMode.Quality, OptimizeMode.Profit, OptimizeMode.Vanilla })
        {
            var mb = new Button
            {
                Text = UiTextHelper.ModeName(m),
                FocusMode = Control.FocusModeEnum.None,
                CustomMinimumSize = new Vector2(104f, 44f)
            };
            UiType.Apply(mb, UiType.Tier.Caption);
            if (cfg.Mode == m) GameCompat.Golden(mb); else InkSkin.VenueButton(mb);
            mb.Pressed += () => { cfg.Mode = m; Save(); Rebuild(host, world, content); };
            modeRow.AddChild(mb);
        }

        // Quality Target Row
        body.AddChild(ModalShell.MakeWrapLabel(UiTextHelper.L("目标成色下限：", "Min Quality Target:"), UiType.Tier.Body));
        var qtRow = ModalShell.MakeFlow(8, 8);
        body.AddChild(qtRow);

        for (int q = 0; q <= 4; q++)
        {
            int qVal = q;
            string qTxt = q == 0 ? UiTextHelper.L("不限", "Any")
                : content != null ? UiTextHelper.QualityName(content, q) : $"Q{q}";
            var qb = new Button
            {
                Text = qTxt,
                FocusMode = Control.FocusModeEnum.None,
                CustomMinimumSize = new Vector2(80f, 44f)
            };
            UiType.Apply(qb, UiType.Tier.Caption);
            if (cfg.MinQualityTarget == qVal) GameCompat.Golden(qb); else InkSkin.VenueButton(qb);
            qb.Pressed += () => { cfg.MinQualityTarget = qVal; Save(); Rebuild(host, world, content); };
            qtRow.AddChild(qb);
        }

        if (cfg.MinQualityTarget > 0)
        {
            body.AddChild(ModalShell.MakeWrapLabel(UiTextHelper.L("目标成色概率要求：", "Target Quality Min Probability:"), UiType.Tier.Body));
            var qpRow = ModalShell.MakeFlow(8, 8);
            body.AddChild(qpRow);

            foreach (int pct in new[] { 50, 75, 90, 100 })
            {
                var pb = new Button
                {
                    Text = $"{pct}%",
                    FocusMode = Control.FocusModeEnum.None,
                    CustomMinimumSize = new Vector2(80f, 44f)
                };
                UiType.Apply(pb, UiType.Tier.Caption);
                if (cfg.MinQualityChancePct == pct) GameCompat.Golden(pb); else InkSkin.VenueButton(pb);
                pb.Pressed += () => { cfg.MinQualityChancePct = pct; Save(); Rebuild(host, world, content); };
                qpRow.AddChild(pb);
            }
        }

        AddToggle(host, world, content, UiTextHelper.L("启用炼制筹算", "Enable Crafting Optimizer"),
            () => cfg.Enabled, v => cfg.Enabled = v);
        AddToggle(host, world, content, UiTextHelper.L("接管原生「一键放入」", "Replace Vanilla Fill Recipe"),
            () => cfg.ReplaceVanillaFill, v => cfg.ReplaceVanillaFill = v);
        AddToggle(host, world, content, UiTextHelper.L("一键放入时重配整盘（不保留半成品已放料）", "Full-Tray Re-optimize on Fill (Ignore Partial Placed)"),
            () => cfg.FullTrayReoptimize, v => cfg.FullTrayReoptimize = v);
        AddToggle(host, world, content, UiTextHelper.L("严格目标约束（达不到目标词缀/成色时不自动凑数）", "Strict Targets (Do Not Fallback When Unreachable)"),
            () => cfg.StrictTargets, v => cfg.StrictTargets = v);
        AddToggle(host, world, content, UiTextHelper.L("自动保护天材地宝（非必需不消耗）", "Protect Wonders (Unless Gate Requires)"),
            () => cfg.ProtectWonders, v => cfg.ProtectWonders = v);
        AddToggle(host, world, content, UiTextHelper.L("省料模式下保护稀有材料", "Protect Rare Materials in Economy Mode"),
            () => cfg.ProtectRareInEconomy, v => cfg.ProtectRareInEconomy = v);
        AddToggle(host, world, content, UiTextHelper.L("极品模式下允许可选奇物冲顶", "Allow Optional Wonders in Quality Mode"),
            () => cfg.AllowOptionalWondersInQuality, v => cfg.AllowOptionalWondersInQuality = v);
        AddToggle(host, world, content, UiTextHelper.L("显示成色/词条/收益预测", "Show Crafting Outcome Previews"),
            () => cfg.ShowPreviews, v => cfg.ShowPreviews = v);
        AddToggle(host, world, content, UiTextHelper.L("悬停预览中优先显示已放材料卡片", "Show Placed Tray Card in Hover Preview"),
            () => cfg.ShowPlacedPreviewCard, v => cfg.ShowPlacedPreviewCard = v);
        AddToggle(host, world, content, UiTextHelper.L("预览中显示期望售价与净收益", "Show Expected Sale & Profit Estimates"),
            () => cfg.ShowProfitEstimate, v => cfg.ShowProfitEstimate = v);
        AddToggle(host, world, content, UiTextHelper.L("寻材卡片显示材料用途（配方/升级/刻纹）", "Show Material Uses in Sourcing"),
            () => cfg.ShowMaterialUses, v => cfg.ShowMaterialUses = v);
        AddToggle(host, world, content, UiTextHelper.L($"悬停物品按 {CraftingOptimizerMod.SourceHotkeyLabel} 快速寻材", $"Press {CraftingOptimizerMod.SourceHotkeyLabel} on Hovered Item to Source"),
            () => cfg.EnableHoveredItemSourceHotkey, v => cfg.EnableHoveredItemSourceHotkey = v);
        AddToggle(host, world, content, UiTextHelper.L("寻材显示未发现的坊市与采集点", "Reveal Undiscovered Sources in Sourcing"),
            () => cfg.RevealUndiscoveredSources, v => cfg.RevealUndiscoveredSources = v);

        // Global Reserve Min Stock stepper
        var resRow = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        resRow.AddThemeConstantOverride("separation", 8);
        body.AddChild(resRow);
        resRow.AddChild(ModalShell.MakeWrapLabel(
            UiTextHelper.L($"全局默认保留库存：{cfg.ReserveMinStock} 件", $"Global Reserve Min Stock: {cfg.ReserveMinStock}"),
            UiType.Tier.Body));

        var minus = new Button { Text = "−", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(48f, 44f) };
        var plus = new Button { Text = "+", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(48f, 44f) };
        InkSkin.VenueButton(minus);
        InkSkin.VenueButton(plus);
        minus.Pressed += () => { cfg.ReserveMinStock = Math.Max(0, cfg.ReserveMinStock - 1); Save(); Rebuild(host, world, content); };
        plus.Pressed += () => { cfg.ReserveMinStock = Math.Min(99, cfg.ReserveMinStock + 1); Save(); Rebuild(host, world, content); };
        resRow.AddChild(minus);
        resRow.AddChild(plus);

        // Material protection & per-item reserve list
        if (world != null && content != null)
        {
            body.AddChild(ModalShell.MakeWrapLabel(
                UiTextHelper.L("背包材料单独保护与保留量（一键放入/重炼自动跳过）", "Per-Material Protection & Reserve (Skipped by Auto-Fill & Refine)"),
                UiType.Tier.Action, InkSkin.Rooms.Gold));

            var mats = world.PlayerCharacter.Items
                .Where(s => s.Quantity > 0 && content.Items.Find(s.ItemId) is ItemDefinition d
                    && (content.CraftModel.ForgeModels.Any(f => ForgeRules.IsMaterial(d, f)) || ItemTaxonomy.IsWonderMaterial(d)))
                .GroupBy(s => s.ItemId, StringComparer.Ordinal)
                .Select(g => (Def: content.Items.Find(g.Key)!, Qty: g.Sum(x => x.Quantity), Known: GameCompat.Knows(world, content, g.Key)))
                .OrderByDescending(x => x.Known)
                .ThenByDescending(x => x.Def.Rarity == "wonder")
                .ThenByDescending(x => x.Def.Rarity == "rare")
                .ThenByDescending(x => x.Def.Tier)
                .ThenBy(x => x.Def.Id, StringComparer.Ordinal)
                .Take(40)
                .ToList();

            foreach (var (def, qty, known) in mats)
            {
                var r = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
                r.AddThemeConstantOverride("separation", 6);
                body.AddChild(r);

                r.AddChild(ModalShell.MakeWrapLabel(
                    known
                        ? $"{UiTextHelper.TierName(def.Tier)} {UiTextHelper.T(def.DisplayName)} ×{qty}"
                        : $"{UiTextHelper.OwnedItemName(world, content, def)} ×{qty}",
                    UiType.Tier.Caption));

                int itemRes = cfg.GetReserveFor(def.Id);
                var rMinus = new Button { Text = "-", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(44f, 44f) };
                InkSkin.VenueButton(rMinus);
                rMinus.Pressed += () => { cfg.SetReserveFor(def.Id, Math.Max(0, itemRes - 1)); CraftingUiPatches.SettingsChanged(); Rebuild(host, world, content); };
                r.AddChild(rMinus);

                var rLbl = new Label { Text = UiTextHelper.L($"留{itemRes}", $"Res:{itemRes}"), VerticalAlignment = VerticalAlignment.Center };
                UiType.Apply(rLbl, UiType.Tier.Caption);
                r.AddChild(rLbl);

                var rPlus = new Button { Text = "+", FocusMode = Control.FocusModeEnum.None, CustomMinimumSize = new Vector2(44f, 44f) };
                InkSkin.VenueButton(rPlus);
                rPlus.Pressed += () => { cfg.SetReserveFor(def.Id, itemRes + 1); CraftingUiPatches.SettingsChanged(); Rebuild(host, world, content); };
                r.AddChild(rPlus);

                bool isProt = cfg.IsProtected(def.Id);
                var btn = new Button
                {
                    Text = isProt ? UiTextHelper.L("已保护", "Protected") : UiTextHelper.L("未保护", "Allow"),
                    FocusMode = Control.FocusModeEnum.None,
                    CustomMinimumSize = new Vector2(110f, 44f)
                };
                UiType.Apply(btn, UiType.Tier.Caption);
                if (isProt) GameCompat.Golden(btn); else InkSkin.VenueButton(btn);
                btn.Pressed += () => { cfg.ToggleProtected(def.Id); CraftingUiPatches.SettingsChanged(); Rebuild(host, world, content); };
                r.AddChild(btn);
            }
        }
    }

    private static void Save()
    {
        ModConfig.Current.Save();
        CraftingUiPatches.SettingsChanged();
    }

    private static void AddToggle(GameBootstrap host, WorldSnapshot? world, IContentCatalog? content, string label, Func<bool> get, Action<bool> set)
    {
        if (_shell == null) return;
        var row = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        row.AddThemeConstantOverride("separation", 8);
        _shell.Body.AddChild(row);

        row.AddChild(ModalShell.MakeWrapLabel(label, UiType.Tier.Body));

        bool on = get();
        var btn = new Button
        {
            Text = on ? UiTextHelper.L("开启", "ON") : UiTextHelper.L("关闭", "OFF"),
            FocusMode = Control.FocusModeEnum.None,
            CustomMinimumSize = new Vector2(100f, 44f)
        };
        UiType.Apply(btn, UiType.Tier.Caption);
        if (on) GameCompat.Golden(btn); else InkSkin.VenueButton(btn);
        btn.Pressed += () =>
        {
            set(!get());
            Save();
            Rebuild(host, world, content);
        };
        row.AddChild(btn);
    }
}
