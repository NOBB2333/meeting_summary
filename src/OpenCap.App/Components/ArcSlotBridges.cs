using AwA.Arc;
using AwAUI.Svg;
using AwAUI.UI;

namespace OpenCap.App.Shell.Components;

/// <summary>
/// Declarative children-based adapter over <see cref="ResizablePanels"/> for clean <c>.awaui</c> markup:
/// maps the first child to <see cref="ResizablePanels.First"/> and second child to <see cref="ResizablePanels.Second"/>,
/// with optional controlled <see cref="Ratio"/> / <see cref="RatioChanged"/> so stacked split screens stay aligned.
/// </summary>
public sealed partial class SplitPanels : Component
{
    public bool Vertical { get; set; }
    public double InitialRatio { get; set; } = 0.5;
    public double MinRatio { get; set; } = 0.15;
    public double MaxRatio { get; set; } = 0.85;
    public double? Ratio { get; set; }
    public Action<double>? RatioChanged { get; set; }
    public string? Class { get; set; }
    public NodeList Children { get; set; } = [];

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (SplitPanels)other;
        Vertical = o.Vertical;
        InitialRatio = o.InitialRatio;
        MinRatio = o.MinRatio;
        MaxRatio = o.MaxRatio;
        Ratio = o.Ratio;
        RatioChanged = o.RatioChanged;
        Class = o.Class;
        Children = o.Children;
    }

    protected override Node Build()
    {
        Node first = Children.Count > 0 ? Children[0] : new Div();
        Node second = Children.Count > 1 ? Children[1] : new Div();
        return new ResizablePanels
        {
            Vertical = Vertical,
            InitialRatio = InitialRatio,
            MinRatio = MinRatio,
            MaxRatio = MaxRatio,
            Ratio = Ratio,
            RatioChanged = RatioChanged,
            Class = Class,
            First = first,
            Second = second
        };
    }
}

/// <summary>
/// Conditional vertical split container for <c>LibraryPage</c>: renders a draggable
/// <see cref="ResizablePanels"/> when video is visible, and collapses cleanly to stacked
/// natural height for audio-only or hidden-video playback without duplicating child markup.
/// </summary>
public sealed partial class LibraryPlayerSplit : Component
{
    public bool SplitEnabled { get; set; }
    public double Ratio { get; set; } = 0.50;
    public double MinRatio { get; set; } = 0.22;
    public double MaxRatio { get; set; } = 0.78;
    public Action<double>? RatioChanged { get; set; }
    public string? Class { get; set; }
    public NodeList Children { get; set; } = [];

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (LibraryPlayerSplit)other;
        SplitEnabled = o.SplitEnabled;
        Ratio = o.Ratio;
        MinRatio = o.MinRatio;
        MaxRatio = o.MaxRatio;
        RatioChanged = o.RatioChanged;
        Class = o.Class;
        Children = o.Children;
    }

    protected override Node Build()
    {
        Node top = Children.Count > 0 ? Children[0] : new Div();
        Node bottom = Children.Count > 1 ? Children[1] : new Div();
        if (!SplitEnabled)
        {
            return new Div
            {
                Class = string.IsNullOrWhiteSpace(Class)
                    ? "flex flex-col flex-1 min-h-0 overflow-hidden"
                    : $"flex flex-col overflow-hidden {Class}",
                Children = Children.Count > 1 ? [top, bottom] : [top]
            };
        }

        return new ResizablePanels
        {
            Vertical = true,
            InitialRatio = Ratio,
            Ratio = Ratio,
            MinRatio = MinRatio,
            MaxRatio = MaxRatio,
            RatioChanged = RatioChanged,
            Class = Class,
            First = top,
            Second = bottom
        };
    }
}

/// <summary>
/// Declarative trigger adapter over <see cref="DropdownMenu"/> for <c>.awaui</c> markup.
/// </summary>
public sealed partial class MenuDropdownButton : Component
{
    public string Label { get; set; } = "导出";
    public SvgDocument? Icon { get; set; }
    public ButtonVariant Variant { get; set; } = ButtonVariant.Secondary;
    public ControlSize Size { get; set; } = ControlSize.Small;
    public bool Disabled { get; set; }
    public IReadOnlyList<ArcMenuItem> Items { get; set; } = [];
    public Action<bool>? OpenChanged { get; set; }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (MenuDropdownButton)other;
        Label = o.Label;
        Icon = o.Icon;
        Variant = o.Variant;
        Size = o.Size;
        Disabled = o.Disabled;
        Items = o.Items;
        OpenChanged = o.OpenChanged;
    }

    protected override Node Build()
    {
        var btnChildren = new List<Node>();
        if (Icon is not null) btnChildren.Add(new Icon(Icon) { Size = "13px" });
        btnChildren.Add(new Text(Label));
        btnChildren.Add(new Icon(ArcIcons.ChevronDown) { Size = "12px" });

        return new DropdownMenu
        {
            Items = Items,
            OpenChanged = OpenChanged,
            Trigger = new AwA.Arc.Button
            {
                Variant = Variant,
                Size = Size,
                Disabled = Disabled,
                Children = new NodeList(btnChildren)
            }
        };
    }
}
