using System.Globalization;
using AwAUI.UI;

namespace OpenCap.App.Shell.Components;

/// <summary>
/// Isolated zero-rebuild recording clock leaf backed by <see cref="Text.BindFormatted{T}"/>
/// and CSS <c>contain: layout size</c>. Timer updates never trigger parent <c>Build()</c> rebuilds.
/// </summary>
public sealed partial class RecordingTimerLeaf : Component
{
    public RecordingEngine Engine { get; set; } = null!;
    public string CssClass { get; set; } = "oc-dock-timer oc-clock-leaf";

    protected override bool PropsEqual(Component other) => other is RecordingTimerLeaf o
        && ReferenceEquals(Engine, o.Engine)
        && string.Equals(CssClass, o.CssClass, StringComparison.Ordinal);

    protected override void AdoptProps(Component other)
    {
        var o = (RecordingTimerLeaf)other;
        Engine = o.Engine;
        CssClass = o.CssClass;
    }

    protected override Node Build()
    {
        Text clock = Text.BindFormatted(() => Engine.Elapsed.Value, @"hh\:mm\:ss", CultureInfo.InvariantCulture);
        clock.Class = CssClass;
        return clock;
    }
}
