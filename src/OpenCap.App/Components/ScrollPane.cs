using AwAUI.UI;

namespace OpenCap.App.Shell.Components;

/// <summary>Thin scrollable Div wrapper exposing <see cref="ScrollController"/> cleanly to .awaui pages.</summary>
public sealed partial class ScrollPane : Component
{
    public ScrollController? Controller { get; set; }
    public string? Class { get; set; }
    public NodeList? Children { get; set; }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (ScrollPane)other;
        Controller = o.Controller;
        Class = o.Class;
        Children = o.Children;
    }

    protected override Node Build() => new Div
    {
        Class = Class,
        ScrollController = Controller,
        Children = Children ?? []
    };
}
