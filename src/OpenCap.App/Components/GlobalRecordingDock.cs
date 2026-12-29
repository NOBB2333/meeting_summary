using AwA.Arc;
using AwAUI.UI;
using OpenCap.Core.Simple;

namespace OpenCap.App.Shell.Components;

/// <summary>
/// Persistent 48px Global Recording Dock mounted at the bottom of <c>StudioShell</c> across ALL pages
/// whenever <see cref="RecordingEngine.IsRecording"/> is active.
/// Hosts zero-rebuild <see cref="RecordingTimerLeaf"/> and <see cref="DualAudioMeterLeaf"/>.
/// </summary>
public sealed partial class GlobalRecordingDock : Component
{
    public AppState State { get; set; } = null!;

    protected override bool PropsEqual(Component other) => other is GlobalRecordingDock o
        && ReferenceEquals(State, o.State);

    protected override void AdoptProps(Component other)
    {
        State = ((GlobalRecordingDock)other).State;
    }

    protected override Node Build()
    {
        RecordingEngine r = State.Recorder;
        bool isRec = r.IsRecording.Value;
        if (!isRec) return new Div();

        bool isPaused = r.IsPaused.Value;
        bool isBusy = r.IsBusy.Value;
        StudioPage page = State.ActivePage.Value;
        string channel = r.ActiveChannelLabel.Value;
        string aec = r.ActiveAecBackend.Value;
        string sizeText = r.RecordedSizeText.Value;
        bool isSwitching = r.IsSwitchingPipeline.Value;
        string modeLabel = r.Mode.Value switch
        {
            0 => "全屏录制",
            1 => "窗口录制",
            2 => "区域录制",
            _ => "纯音频录音"
        };

        var rightChildren = new List<Node>();
        if (page != StudioPage.Record)
        {
            rightChildren.Add(new AwA.Arc.Button
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = _ => State.ActivePage.Value = StudioPage.Record,
                Children =
                [
                    new Icon(ArcIcons.Monitor) { Size = "13px" },
                    new Text("回到工作台")
                ]
            });
        }

        rightChildren.Add(new AwA.Arc.Button
        {
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Small,
            Disabled = isBusy,
            OnClick = _ => r.TogglePause(),
            Children =
            [
                new Icon(isPaused ? ArcIcons.Play : ArcIcons.Pause) { Size = "13px" },
                new Text(isPaused ? "继续" : "暂停")
            ]
        });

        rightChildren.Add(new AwA.Arc.Button
        {
            Variant = ButtonVariant.Danger,
            Size = ControlSize.Small,
            Disabled = isBusy,
            IsLoading = isBusy,
            OnClick = e => _ = StopAndNotifyAsync(),
            Children =
            [
                new Icon(ArcIcons.Square) { Size = "13px" },
                new Text("停止并保存")
            ]
        });

        return new Div
        {
            Class = "oc-rec-dock",
            Children =
            [
                new Div
                {
                    Class = "oc-dock-group",
                    Children =
                    [
                        new StatusDot
                        {
                            Tone = isPaused ? StatusDotTone.Warning : StatusDotTone.Danger,
                            Pulse = !isPaused,
                            Size = StatusDotSize.Md
                        },
                        new Text(isPaused ? "已暂停" : "REC") { Class = "oc-h2 oc-nowrap" },
                        new RecordingTimerLeaf { Engine = r, CssClass = "oc-dock-timer oc-clock-leaf" },
                        new Badge { Variant = BadgeVariant.Outline, Children = [new Text($"已落盘 {sizeText}")] },
                        new Badge { Variant = BadgeVariant.Outline, Children = [new Text(modeLabel)] },
                        new Badge { Variant = BadgeVariant.Secondary, Children = [new Text(isSwitching ? "热切中…" : channel)] },
                        new Badge { Variant = BadgeVariant.Outline, Children = [new Text(aec)] }
                    ]
                },
                new Div
                {
                    Class = "oc-dock-group",
                    Children = [new DualAudioMeterLeaf { Engine = r, Compact = true }]
                },
                new Div
                {
                    Class = "oc-dock-group",
                    Children = new NodeList(rightChildren)
                }
            ]
        };
    }

    private async Task StopAndNotifyAsync()
    {
        MeetingMeta? saved = await State.Recorder.StopAsync();
        if (saved is not null)
            AppHost.Toast("录制已保存", $"{saved.Title} · {saved.DurationLabel}", ToastTone.Success);
    }
}
