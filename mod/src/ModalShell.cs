using System;
using System.Linq;
using Godot;
using Xgame.GodotPresentation.Ui;

namespace CraftingOptimizer;

internal sealed class ModalShell
{
    public CanvasLayer Layer { get; }
    public ColorRect Backdrop { get; }
    public PanelContainer Panel { get; }
    public VBoxContainer Body { get; }
    public Label TitleLabel { get; }
    public Button CloseButton { get; }

    private readonly Action? _onClose;

    private const int BaseLayer = 143;
    private static readonly WindowStack<ModalShell> Windows = new();

    private ModalShell(
        CanvasLayer layer,
        ColorRect backdrop,
        PanelContainer panel,
        VBoxContainer body,
        Label titleLabel,
        Button closeButton,
        Action? onClose)
    {
        Layer = layer;
        Backdrop = backdrop;
        Panel = panel;
        Body = body;
        TitleLabel = titleLabel;
        CloseButton = closeButton;
        _onClose = onClose;
    }

    public bool IsOpen => GodotObject.IsInstanceValid(Layer) && Layer.Visible;

    public void Show()
    {
        if (GodotObject.IsInstanceValid(Layer)) Layer.Visible = true;
        if (GodotObject.IsInstanceValid(Panel)) Panel.Visible = true;
        foreach (ModalShell closed in Windows.Open.Where(w => !w.IsOpen).ToList()) Windows.Remove(closed);
        Windows.Raise(this);
        for (int i = 0; i < Windows.Open.Count; i++) Windows.Open[i].Layer.Layer = BaseLayer + i;
    }

    public static bool AnyOpen => Windows.Open.Any(w => w.IsOpen);

    public static void HideTopmost() => Windows.Open.LastOrDefault(w => w.IsOpen)?.Hide();

    public void Hide()
    {
        if (GodotObject.IsInstanceValid(Layer)) Layer.Visible = false;
        if (GodotObject.IsInstanceValid(Panel)) Panel.Visible = false;
        Windows.Remove(this);
        _onClose?.Invoke();
    }

    public static ModalShell Build(
        Node mountParent,
        string layerName,
        string titleText,
        float anchorLeft,
        float anchorRight,
        float anchorTop,
        float anchorBottom,
        Action? onClose = null)
    {
        var layer = new CanvasLayer
        {
            Name = layerName,
            Layer = BaseLayer,
            Visible = false
        };
        mountParent.AddChild(layer);

        var backdrop = new ColorRect
        {
            Color = new Color(0f, 0f, 0f, 0.55f),
            MouseFilter = Control.MouseFilterEnum.Stop
        };
        backdrop.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
        layer.AddChild(backdrop);

        var theme = new Theme { DefaultFontSize = UiType.Size(UiType.Tier.Body) };
        if (UiFonts.Body != null) theme.DefaultFont = UiFonts.Body;

        var panel = new PanelContainer
        {
            Visible = true,
            Theme = theme,
            MouseFilter = Control.MouseFilterEnum.Stop,
            ClipContents = true,
            AnchorLeft = anchorLeft,
            AnchorRight = anchorRight,
            AnchorTop = anchorTop,
            AnchorBottom = anchorBottom,
            OffsetLeft = 0f,
            OffsetRight = 0f,
            OffsetTop = 0f,
            OffsetBottom = 0f
        };
        panel.AddThemeStyleboxOverride("panel", InkSkin.SharedPanel());
        backdrop.AddChild(panel);

        var padding = new MarginContainer();
        padding.AddThemeConstantOverride("margin_left", 32);
        padding.AddThemeConstantOverride("margin_top", 24);
        padding.AddThemeConstantOverride("margin_right", 32);
        padding.AddThemeConstantOverride("margin_bottom", 24);
        panel.AddChild(padding);

        var outer = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        outer.AddThemeConstantOverride("separation", 12);
        padding.AddChild(outer);

        var header = new HBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        header.AddThemeConstantOverride("separation", 12);
        outer.AddChild(header);

        var title = new Label
        {
            Text = titleText,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        UiType.Apply(title, UiType.Tier.Title);
        title.AddThemeColorOverride("font_color", InkSkin.Rooms.Gold);
        header.AddChild(title);

        var close = new Button
        {
            Text = "×",
            FocusMode = Control.FocusModeEnum.None,
            CustomMinimumSize = new Vector2(64f, 64f),
            TooltipText = UiTextHelper.L("关闭 (Esc / 点击空白处)", "Close (Esc / Click outside)")
        };
        UiType.Apply(close, UiType.Tier.Title);
        InkSkin.VenueButton(close);
        header.AddChild(close);

        outer.AddChild(new HSeparator());

        var scroll = new ScrollContainer
        {
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Auto,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto
        };
        outer.AddChild(scroll);

        var body = new VBoxContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        body.AddThemeConstantOverride("separation", 10);
        scroll.AddChild(body);

        var shell = new ModalShell(layer, backdrop, panel, body, title, close, onClose);
        close.Pressed += shell.Hide;
        backdrop.GuiInput += ev =>
        {
            if (ev is InputEventMouseButton mb && mb.Pressed
                && (mb.ButtonIndex == MouseButton.Left || mb.ButtonIndex == MouseButton.Right))
            {
                shell.Hide();
                backdrop.GetViewport()?.SetInputAsHandled();
            }
        };

        return shell;
    }

    /// <summary>The tray was left as it was; says why at the top of the window.</summary>
    public void ShowRefusal(string reason)
    {
        if (Body.GetNodeOrNull<Label>("CraftOptRefusal") is { } old)
        {
            Body.RemoveChild(old);
            old.QueueFree();
        }
        Label note = MakeWrapLabel("⚠ " + UiTextHelper.L("未放料，原料盘不变：", "Nothing placed, your tray is unchanged: ") + reason, UiType.Tier.Body, InkSkin.Rooms.Warning);
        note.Name = "CraftOptRefusal";
        Body.AddChild(note);
        Body.MoveChild(note, 0);
    }

    public static HFlowContainer MakeFlow(int hSep = 8, int vSep = 8)
    {
        var flow = new HFlowContainer { SizeFlagsHorizontal = Control.SizeFlags.ExpandFill };
        flow.AddThemeConstantOverride("h_separation", hSep);
        flow.AddThemeConstantOverride("v_separation", vSep);
        return flow;
    }

    public static Label MakeWrapLabel(string text, UiType.Tier tier, Color? color = null)
    {
        var lbl = new Label
        {
            Text = text,
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        UiType.Apply(lbl, tier);
        if (color.HasValue) lbl.AddThemeColorOverride("font_color", color.Value);
        return lbl;
    }
}
