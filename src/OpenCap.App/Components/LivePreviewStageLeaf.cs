using AwA.Arc;
using AwAUI.UI;
using OpenCap.Core.Recording;
using OpenCap.Core.Simple;

namespace OpenCap.App.Shell.Components;

/// <summary>
/// Isolated live screen preview stage leaf.
/// Sole subscriber to <see cref="RecordingEngine.PreviewFrame"/> and <see cref="RecordingEngine.PreviewError"/>
/// so 15fps preview frames NEVER rebuild the parent <c>RecordPage</c>.
/// </summary>
public sealed partial class LivePreviewStageLeaf : Component
{
    public AppState State { get; set; } = null!;
    public bool Embedded { get; set; }
    public Action? OnOpenPermissionGuide { get; set; }
    public Action? OnSwitchAudioOnly { get; set; }

    protected override bool PropsEqual(Component other) => other is LivePreviewStageLeaf o
        && ReferenceEquals(State, o.State)
        && Embedded == o.Embedded
        && Equals(OnOpenPermissionGuide, o.OnOpenPermissionGuide)
        && Equals(OnSwitchAudioOnly, o.OnSwitchAudioOnly);

    protected override void AdoptProps(Component other)
    {
        var o = (LivePreviewStageLeaf)other;
        State = o.State;
        Embedded = o.Embedded;
        OnOpenPermissionGuide = o.OnOpenPermissionGuide;
        OnSwitchAudioOnly = o.OnSwitchAudioOnly;
    }

    private readonly State<bool> _collapsed = new(false);
    private readonly State<int> _prefRev = new(0);

    protected override Node Build()
    {
        _ = _prefRev.Value;
        RecordingEngine r = State.Recorder;
        AppSettings cfg = State.Settings;
        bool collapsed = _collapsed.Value;
        bool isRec = r.IsRecording.Value;
        bool isPaused = r.IsPaused.Value;
        ScreenRecordingTarget? target = r.SelectedTarget.Value;
        ImageSource? frame = collapsed ? null : r.PreviewFrame.Value;
        string error = collapsed ? "" : r.PreviewError.Value;

        string resNote = cfg.ResolutionPreset switch
        {
            "720p" => " · 限制 720p",
            "1080p" => " · 限制 1080p",
            "1440p" => " · 限制 2K",
            _ => ""
        };
        string targetLabel = target is null
            ? "未选择录制画面"
            : $"{target.Label}{resNote}";

        var header = new Div
        {
            Class = "oc-pane-head",
            Children =
            [
                new Div
                {
                    Class = "oc-row min-w-0 flex-1",
                    Children =
                    [
                        new Icon(ArcIcons.Monitor) { Size = "14px", Class = "shrink-0" },
                        new Text("画面预览") { Class = "oc-h2 oc-nowrap" },
                        new Text(targetLabel) { Class = "oc-caption oc-truncate" }
                    ]
                },
                new Div
                {
                    Class = "oc-row shrink-0",
                    Children =
                    [
                        new Switch
                        {
                            Label = "显示",
                            Checked = cfg.ShowPreview,
                            CheckedChanged = v =>
                            {
                                cfg.ShowPreview = v;
                                _ = cfg.SaveAsync();
                                r.SyncPreviewNow();
                                _prefRev.Value++;
                            }
                        },
                        new AwA.Arc.Button
                        {
                            Variant = ButtonVariant.Ghost,
                            Size = ControlSize.Small,
                            OnClick = _ => _collapsed.Value = !collapsed,
                            Children =
                            [
                                new Icon(collapsed ? ArcIcons.ChevronDown : ArcIcons.ChevronUp) { Size = "14px" },
                                new Text(collapsed ? "展开" : "收起")
                            ]
                        }
                    ]
                }
            ]
        };

        if (collapsed)
        {
            return new Div
            {
                Class = "oc-stage-card oc-stage-card-collapsed",
                Children = [header]
            };
        }

        Node canvas;
        if (cfg.ShowPreview && frame is not null)
        {
            Node badge = isRec
                ? new Div
                {
                    Class = "oc-stage-badge oc-stage-badge-rec oc-row-tight",
                    Children =
                    [
                        new Text(isPaused ? "❚❚ 已暂停 · " : "● 录制中 · "),
                        new RecordingTimerLeaf { Engine = r, CssClass = "oc-clock-leaf" }
                    ]
                }
                : new Div
                {
                    Class = "oc-stage-badge",
                    Children = [new Text("实时预览")]
                };

            canvas = new Div
            {
                Class = "oc-stage-canvas",
                Children =
                [
                    new Image { Source = frame, Class = "w-full h-full object-contain" },
                    badge
                ]
            };
        }
        else
        {
            bool hasPermission = !OperatingSystem.IsMacOS() || State.Capture.ScreenRecorder.HasPermission;
            bool needsPermission = !hasPermission
                || (!string.IsNullOrWhiteSpace(error) && (error.Contains("3801", StringComparison.Ordinal) || error.Contains("TCC", StringComparison.OrdinalIgnoreCase)))
                || (target is null && OperatingSystem.IsMacOS());

            string msg = !cfg.ShowPreview
                ? "已关闭实时预览（录制仍正常采集画面）"
                : needsPermission
                    ? "尚未开启 macOS「录屏与系统录音」权限，系统不会自动重复弹窗，点击下方按钮一键直达设置开启。"
                    : !string.IsNullOrWhiteSpace(error)
                        ? $"预览提示：{error}"
                        : target is null
                            ? "请在上方选择显示器或窗口"
                            : "正在等待画面首帧…";

            var emptyChildren = new List<Node>
            {
                new Icon(ArcIcons.Monitor) { Size = "26px" },
                new Text(msg) { Class = "oc-caption max-w-md" }
            };

            if (needsPermission && OnOpenPermissionGuide is not null)
            {
                var btnRow = new List<Node>
                {
                    new AwA.Arc.Button
                    {
                        Variant = ButtonVariant.Primary,
                        Size = ControlSize.Small,
                        OnClick = _ => OnOpenPermissionGuide(),
                        Children =
                        [
                            new Icon(ArcIcons.ShieldCheck) { Size = "14px" },
                            new Text("立即开启录屏权限（一键跳转设置）")
                        ]
                    }
                };
                if (OnSwitchAudioOnly is not null)
                {
                    btnRow.Add(new AwA.Arc.Button
                    {
                        Variant = ButtonVariant.Secondary,
                        Size = ControlSize.Small,
                        OnClick = _ => OnSwitchAudioOnly(),
                        Children =
                        [
                            new Icon(ArcIcons.Mic) { Size = "14px" },
                            new Text("先用「仅录音模式」（免录屏权限）")
                        ]
                    });
                }
                emptyChildren.Add(new Div { Class = "oc-row-wrap justify-center pt-1", Children = new NodeList(btnRow) });
            }

            canvas = new Div
            {
                Class = "oc-stage-canvas",
                Children =
                [
                    new Div
                    {
                        Class = "oc-empty",
                        Children = new NodeList(emptyChildren)
                    }
                ]
            };
        }

        if (Embedded)
        {
            return new Div
            {
                Class = "oc-stage-embedded",
                Children = [canvas]
            };
        }

        return new Div
        {
            Class = "oc-stage-card",
            Children = [header, canvas]
        };
    }
}
