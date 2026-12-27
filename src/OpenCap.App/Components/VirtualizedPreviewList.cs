using AwAUI.Controls;
using AwAUI.UI;
using OpenCap.Core.Simple;

namespace OpenCap.App.Shell.Components;

/// <summary>Virtualized live preview list for <c>TranscribePage</c> backed by <see cref="ItemsRepeater"/>.</summary>
public sealed partial class VirtualizedPreviewList : Component
{
    public IReadOnlyList<SimpleSegment> Segments { get; set; } = [];

    protected override bool PropsEqual(Component other) => other is VirtualizedPreviewList o
        && ReferenceEquals(Segments, o.Segments);

    protected override void AdoptProps(Component other)
    {
        Segments = ((VirtualizedPreviewList)other).Segments;
    }

    private readonly Func<object?, object> _itemKey;
    private readonly Func<object?, double> _estimateSize;
    private readonly Func<object?, Node> _itemTemplate;

    public VirtualizedPreviewList()
    {
        _itemKey = static item => ((SimpleSegment)item!).Id;
        _estimateSize = static item =>
        {
            SimpleSegment s = (SimpleSegment)item!;
            int lines = Math.Max(1, (s.Text.Length + 44) / 46);
            return 24 + lines * 22;
        };
        _itemTemplate = RenderRow;
    }

    private static Node RenderRow(object? item)
    {
        SimpleSegment s = (SimpleSegment)item!;
        var children = new List<Node>
        {
            new Text(s.TimeLabel) { Class = "oc-tx-time" }
        };
        if (!string.IsNullOrWhiteSpace(s.Speaker))
            children.Add(new Div { Class = SpeakerPalette.PillClass(s.Speaker), Children = [new Text(s.Speaker)] });
        children.Add(new Text(s.Text) { Class = "oc-tx-text oc-grow" });
        return new Div { Class = "oc-tx-row", Children = new NodeList(children) };
    }

    protected override Node Build()
    {
        var list = Segments as System.Collections.IList ?? Segments.ToList();
        return new ItemsRepeater
        {
            Plain = true,
            Class = "flex-1 min-h-0 px-3 py-2",
            ItemsSource = list,
            ItemKey = _itemKey,
            ItemHeight = null,
            EstimateItemSize = _estimateSize,
            EstimatedItemHeight = 56,
            RowGap = 4,
            Overscan = 8,
            ItemTemplate = _itemTemplate
        };
    }
}
