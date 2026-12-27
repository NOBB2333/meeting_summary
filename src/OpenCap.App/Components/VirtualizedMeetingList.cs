using AwA.Arc;
using AwAUI.Controls;
using AwAUI.UI;
using OpenCap.Core.Simple;

namespace OpenCap.App.Shell.Components;

/// <summary>Row model for <see cref="VirtualizedMeetingList"/> supporting both flat lists and collapsible month groups.</summary>
public sealed record MeetingListEntry(
    string Key,
    bool IsHeader,
    string HeaderLabel,
    bool IsCollapsed,
    MeetingMeta? Meeting,
    string? SearchSnippet,
    bool IsSelected,
    bool MediaMissing);

/// <summary>
/// Virtualized master meeting list backed by <see cref="ItemsRepeater"/>.
/// Uses cached delegates and static CSS classes for O(1) StyleSharing across hundreds of meetings.
/// </summary>
public sealed partial class VirtualizedMeetingList : Component
{
    public IReadOnlyList<MeetingListEntry> Entries { get; set; } = [];
    public Action<MeetingMeta>? OnSelectMeeting { get; set; }
    public Action<string>? OnToggleGroup { get; set; }

    protected override bool PropsEqual(Component other) => other is VirtualizedMeetingList o
        && ReferenceEquals(Entries, o.Entries);

    protected override void AdoptProps(Component other)
    {
        var o = (VirtualizedMeetingList)other;
        Entries = o.Entries;
        OnSelectMeeting = o.OnSelectMeeting;
        OnToggleGroup = o.OnToggleGroup;
    }

    private readonly Func<object?, object> _itemKey;
    private readonly Func<object?, double> _estimateSize;
    private readonly Func<object?, Node> _itemTemplate;

    public VirtualizedMeetingList()
    {
        _itemKey = static item =>
        {
            MeetingListEntry e = (MeetingListEntry)item!;
            return e.IsHeader ? $"{e.Key}:{e.IsCollapsed}" : $"{e.Key}:{e.IsSelected}";
        };
        _estimateSize = static item => ((MeetingListEntry)item!).IsHeader ? 32 : 66;
        _itemTemplate = RenderEntry;
    }

    private Node RenderEntry(object? item)
    {
        MeetingListEntry entry = (MeetingListEntry)item!;
        if (entry.IsHeader)
        {
            return new Div
            {
                Class = "oc-group-hdr",
                Role = Role.Button,
                OnClick = _ => OnToggleGroup?.Invoke(entry.HeaderLabel),
                Children =
                [
                    new Icon(entry.IsCollapsed ? ArcIcons.ChevronRight : ArcIcons.ChevronDown) { Size = "13px" },
                    new Text(entry.HeaderLabel)
                ]
            };
        }

        MeetingMeta m = entry.Meeting!;
        string rowCls = entry.IsSelected
            ? "oc-m-row oc-m-row-active"
            : entry.MediaMissing
                ? "oc-m-row oc-m-row-missing"
                : "oc-m-row";

        var children = new List<Node>
        {
            new Text(m.Title) { Class = "oc-h2 oc-truncate" },
            new Text($"{m.CreatedAt:MM-dd HH:mm} · {m.DurationLabel} · {m.SizeLabel}") { Class = "oc-caption oc-tabular oc-truncate" }
        };
        if (!string.IsNullOrWhiteSpace(entry.SearchSnippet))
            children.Add(new Text(entry.SearchSnippet) { Class = "oc-caption oc-accent oc-truncate" });

        return new Div
        {
            Class = rowCls,
            Role = Role.Button,
            OnClick = _ => OnSelectMeeting?.Invoke(m),
            Children = new NodeList(children)
        };
    }

    protected override Node Build()
    {
        if (Entries.Count == 0)
        {
            return new Div
            {
                Class = "oc-empty",
                Children =
                [
                    new Div { Class = "oc-icon-box", Children = [new Icon(ArcIcons.Folder) { Size = "20px" }] },
                    new Text("暂无匹配会议") { Class = "oc-h2" },
                    new Text("录制新会议或导入音视频文件后，会出现在这里。") { Class = "oc-caption" }
                ]
            };
        }

        var list = Entries as System.Collections.IList ?? Entries.ToList();
        return new ItemsRepeater
        {
            Plain = true,
            Class = "flex-1 min-h-0 px-2 py-1",
            ItemsSource = list,
            ItemKey = _itemKey,
            ItemHeight = null,
            EstimateItemSize = _estimateSize,
            EstimatedItemHeight = 68,
            RowGap = 4,
            Overscan = 8,
            ItemTemplate = _itemTemplate
        };
    }
}
