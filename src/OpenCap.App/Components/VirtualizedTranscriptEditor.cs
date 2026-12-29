using AwA.Arc;
using AwAUI.Controls;
using AwAUI.UI;
using OpenCap.Core.Simple;

namespace OpenCap.App.Shell.Components;

/// <summary>
/// Virtualized Capwise-style text-cut transcript editor for <c>LibraryPage</c>.
/// Handles 2,000+ segments smoothly via <see cref="ItemsRepeater"/> with zero per-row inline styles:
///   - Checkbox keeps/cuts segment for FFmpeg export
///   - Clickable monospace timestamp seeks <c>MediaController</c>
///   - Deterministic 6-speaker OKLCH pill
///   - Inline text edit + active playback highlight + follow-playback auto-scroll
/// </summary>
public sealed partial class VirtualizedTranscriptEditor : Component
{
    public IReadOnlyList<SimpleSegment> Segments { get; set; } = [];
    public string ActiveSegmentId { get; set; } = "";
    public string EditingSegmentId { get; set; } = "";
    public string EditDraft { get; set; } = "";
    public bool FollowPlayback { get; set; } = true;
    public int SeekVersion { get; set; }
    public int Revision { get; set; }

    public Action<SimpleSegment, bool>? OnToggleKeep { get; set; }
    public Action<SimpleSegment>? OnSeekToSegment { get; set; }
    public Action<SimpleSegment>? OnBeginEdit { get; set; }
    public Action<SimpleSegment>? OnCopySegment { get; set; }
    public Action<string>? OnEditDraftChanged { get; set; }
    public Action<SimpleSegment>? OnCommitEdit { get; set; }
    public Action? OnCancelEdit { get; set; }

    protected override bool PropsEqual(Component other) => other is VirtualizedTranscriptEditor o
        && ReferenceEquals(Segments, o.Segments)
        && string.Equals(ActiveSegmentId, o.ActiveSegmentId, StringComparison.Ordinal)
        && string.Equals(EditingSegmentId, o.EditingSegmentId, StringComparison.Ordinal)
        && string.Equals(EditDraft, o.EditDraft, StringComparison.Ordinal)
        && FollowPlayback == o.FollowPlayback
        && SeekVersion == o.SeekVersion
        && Revision == o.Revision;

    protected override void AdoptProps(Component other)
    {
        var o = (VirtualizedTranscriptEditor)other;
        Segments = o.Segments;
        ActiveSegmentId = o.ActiveSegmentId;
        EditingSegmentId = o.EditingSegmentId;
        EditDraft = o.EditDraft;
        FollowPlayback = o.FollowPlayback;
        SeekVersion = o.SeekVersion;
        Revision = o.Revision;
        OnToggleKeep = o.OnToggleKeep;
        OnSeekToSegment = o.OnSeekToSegment;
        OnBeginEdit = o.OnBeginEdit;
        OnCopySegment = o.OnCopySegment;
        OnEditDraftChanged = o.OnEditDraftChanged;
        OnCommitEdit = o.OnCommitEdit;
        OnCancelEdit = o.OnCancelEdit;
    }

    private readonly ScrollController _scroll = new();
    private readonly Ref<Element> _repeaterRef = new();
    private readonly Func<object?, object> _itemKey;
    private readonly Func<object?, double> _estimateSize;
    private readonly Func<object?, Node> _itemTemplate;
    private string _lastScrolledActiveId = "";
    private int _lastSeekVersion = -1;

    public VirtualizedTranscriptEditor()
    {
        _itemKey = item =>
        {
            SimpleSegment s = (SimpleSegment)item!;
            int playing = !string.IsNullOrEmpty(ActiveSegmentId) && ActiveSegmentId == s.Id ? 1 : 0;
            int editing = !string.IsNullOrEmpty(EditingSegmentId) && EditingSegmentId == s.Id ? 1 : 0;
            return $"{s.Id}|{playing}|{editing}|{(s.Deleted ? 1 : 0)}";
        };
        _estimateSize = static item =>
        {
            SimpleSegment s = (SimpleSegment)item!;
            // Estimate weighted display columns (CJK counts ~2x ASCII width) + speaker pill row height when present.
            int cols = 0;
            int explicitLines = 1;
            foreach (char ch in s.Text)
            {
                if (ch == '\n') { explicitLines++; cols = 0; continue; }
                cols += ch > 127 ? 2 : 1;
            }
            int wrapped = Math.Max(explicitLines, (int)Math.Ceiling(Math.Max(1, cols) / 56.0));
            double pillRow = (!string.IsNullOrWhiteSpace(s.Speaker) || !string.IsNullOrWhiteSpace(s.TrackLabel)) ? 22.0 : 0.0;
            return 18.0 + pillRow + wrapped * 21.0;
        };
        _itemTemplate = RenderRow;
    }

    protected override void OnMount()
    {
        _lastScrolledActiveId = "";
        _lastSeekVersion = -1;
    }

    private void ScrollActiveIntoView(int idx, int remainingRetries = 2)
    {
        if (idx < 0 || idx >= Segments.Count) return;
        ItemsRepeater? rep = _scroll.Element?.Owner as ItemsRepeater
            ?? _repeaterRef.Current?.Owner as ItemsRepeater;
        if (rep is not null)
        {
            rep.JumpToIndex(idx, ScrollAlignment.Center);
            if (remainingRetries > 0 && Root is not null)
            {
                // Variable-height rows may shift slightly once realized and measured around idx.
                Root.RequestAfterLayout(() =>
                {
                    if (!IsMounted || !FollowPlayback) return;
                    ItemsRepeater? liveRep = _scroll.Element?.Owner as ItemsRepeater
                        ?? _repeaterRef.Current?.Owner as ItemsRepeater;
                    if (liveRep is null) return;
                    double target = Math.Clamp(
                        liveRep.GetOffsetForIndex(idx, ScrollAlignment.Center),
                        0,
                        Math.Max(0, _scroll.MaxOffset.Y));
                    if (Math.Abs(target - _scroll.OffsetY) > 12.0)
                        ScrollActiveIntoView(idx, remainingRetries - 1);
                });
            }
            return;
        }

        // Fallback if repeater ref is not yet realized: defer one frame and retry once.
        if (remainingRetries > 0)
            UiDispatcher.Post(() =>
            {
                if (IsMounted && FollowPlayback)
                    ScrollActiveIntoView(idx, remainingRetries - 1);
            });
    }

    private Node RenderRow(object? item)
    {
        SimpleSegment seg = (SimpleSegment)item!;
        bool isPlaying = !string.IsNullOrEmpty(ActiveSegmentId) && ActiveSegmentId == seg.Id;
        bool isEditing = !string.IsNullOrEmpty(EditingSegmentId) && EditingSegmentId == seg.Id;

        string rowCls = seg.Deleted
            ? "oc-tx-row oc-tx-row-cut"
            : isPlaying
                ? "oc-tx-row oc-tx-row-playing"
                : "oc-tx-row";

        var metaChildren = new List<Node>();
        if (!string.IsNullOrWhiteSpace(seg.Speaker))
        {
            metaChildren.Add(new Div
            {
                Class = SpeakerPalette.PillClass(seg.Speaker),
                Children = [new Text(seg.Speaker)]
            });
        }
        if (!string.IsNullOrWhiteSpace(seg.TrackLabel))
        {
            metaChildren.Add(new Text(seg.TrackLabel) { Class = "oc-track-tag" });
        }

        var centerChildren = new List<Node>();
        if (metaChildren.Count > 0)
        {
            centerChildren.Add(new Div { Class = "oc-row-wrap gap-1.5", Children = new NodeList(metaChildren) });
        }

        if (isEditing)
        {
            centerChildren.Add(new Div
            {
                Class = "oc-row w-full",
                Children =
                [
                    new Div
                    {
                        Class = "oc-grow",
                        Children =
                        [
                            new AwA.Arc.Input
                            {
                                Value = EditDraft,
                                Size = ControlSize.Small,
                                Placeholder = "修改逐字稿内容…",
                                ValueChanged = v => OnEditDraftChanged?.Invoke(v),
                                OnSubmit = _ => OnCommitEdit?.Invoke(seg)
                            }
                        ]
                    },
                    new AwA.Arc.Button
                    {
                        Variant = ButtonVariant.Primary,
                        Size = ControlSize.Small,
                        OnClick = _ => OnCommitEdit?.Invoke(seg),
                        Children = [new Text("保存")]
                    },
                    new AwA.Arc.Button
                    {
                        Variant = ButtonVariant.Ghost,
                        Size = ControlSize.Small,
                        OnClick = _ => OnCancelEdit?.Invoke(),
                        Children = [new Text("取消")]
                    }
                ]
            });
        }
        else
        {
            centerChildren.Add(new Text(seg.Text)
            {
                Class = "oc-tx-text oc-tx-text-seek",
                Role = Role.Button,
                OnClick = _ => OnSeekToSegment?.Invoke(seg)
            });
        }

        var rowChildren = new List<Node>
        {
            new Checkbox
            {
                Checked = !seg.Deleted,
                CheckedChanged = keep => OnToggleKeep?.Invoke(seg, keep)
            },
            new Text(seg.TimeLabel)
            {
                Class = "oc-tx-time",
                Role = Role.Button,
                OnClick = _ => OnSeekToSegment?.Invoke(seg)
            },
            new Div
            {
                Class = "oc-col-tight oc-grow",
                Children = new NodeList(centerChildren)
            }
        };

        if (!isEditing)
        {
            rowChildren.Add(new AwA.Arc.Button
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnCopySegment?.Invoke(seg),
                Children = [new Icon(ArcIcons.Copy) { Size = "13px" }]
            });
            rowChildren.Add(new AwA.Arc.Button
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => OnBeginEdit?.Invoke(seg),
                Children = [new Icon(ArcIcons.Pencil) { Size = "13px" }]
            });
        }

        return new Div
        {
            Class = rowCls,
            Children = new NodeList(rowChildren)
        };
    }

    protected override Node Build()
    {
        _ = Revision;
        if (FollowPlayback
            && !string.IsNullOrEmpty(ActiveSegmentId)
            && (ActiveSegmentId != _lastScrolledActiveId || SeekVersion != _lastSeekVersion))
        {
            _lastScrolledActiveId = ActiveSegmentId;
            _lastSeekVersion = SeekVersion;
            int idx = -1;
            for (int i = 0; i < Segments.Count; i++)
            {
                if (Segments[i].Id == ActiveSegmentId) { idx = i; break; }
            }
            if (idx >= 0)
                UiDispatcher.Post(() => ScrollActiveIntoView(idx));
        }

        var list = Segments as System.Collections.IList ?? Segments.ToList();
        return new ItemsRepeater
        {
            Ref = _repeaterRef,
            Plain = true,
            Class = "flex-1 min-h-0 px-3 py-2",
            ItemsSource = list,
            ItemKey = _itemKey,
            ItemHeight = null,
            EstimateItemSize = _estimateSize,
            EstimatedItemHeight = 76,
            RowGap = 6,
            Overscan = 10,
            ScrollController = _scroll,
            ItemTemplate = _itemTemplate
        };
    }
}
