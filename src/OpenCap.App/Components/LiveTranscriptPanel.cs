using AwA.Arc;
using AwAUI.Controls;
using AwAUI.UI;
using OpenCap.Core.Simple;

namespace OpenCap.App.Shell.Components;

/// <summary>
/// Isolated virtualized live transcript panel using <see cref="ItemsRepeater"/> + Smart Auto-Scroll.
///   - Supports standalone Listen-Only live caption testing (no recording / zero media files written).
///   - Transparently shows Track (<c>麦克风</c>/<c>系统声</c>), Pass stage (<c>① 实时草稿</c> → <c>② 二遍精校 ✓</c>),
///     and optional inline comparison with first-pass raw draft (<c>① 一遍初稿</c>) when Pass 2 revises text.
///   - One-click full-text copy &amp; single-row copy available anytime (listening, recording, or stopped).
/// </summary>
public sealed partial class LiveTranscriptPanel : Component
{
    public AppState State { get; set; } = null!;

    protected override bool PropsEqual(Component other) => other is LiveTranscriptPanel o
        && ReferenceEquals(State, o.State);

    protected override void AdoptProps(Component other)
    {
        State = ((LiveTranscriptPanel)other).State;
    }

    private readonly ScrollController _scroll = new();
    private readonly State<bool> _pinned = new(true);
    private readonly State<bool> _showDraftDiff = new(true);
    private readonly State<int> _unread = new(0);
    private readonly Func<object?, object> _itemKey;
    private readonly Func<object?, double> _estimateSize;
    private readonly Func<object?, Node> _itemTemplate;

    private Dictionary<string, string> _badges = [];
    private bool _draftDiffVisible = true;
    private int _lastCount;
    private string _lastTail = "";
    private bool _programmaticScroll;

    public LiveTranscriptPanel()
    {
        _itemKey = static item => ((SimpleSegment)item!).Id;
        _estimateSize = item =>
        {
            SimpleSegment s = (SimpleSegment)item!;
            int lines = Math.Max(1, (s.Text.Length + 34) / 36);
            bool hasDiff = _draftDiffVisible && !string.IsNullOrWhiteSpace(s.DraftText) && !string.Equals(s.DraftText, s.Text, StringComparison.Ordinal);
            return 34 + lines * 22 + (hasDiff ? 24 : 0);
        };
        _itemTemplate = RenderRow;
    }

    protected override void OnMount()
    {
        _scroll.Scrolled += OnScrolled;
    }

    protected override void OnUnmount()
    {
        _scroll.Scrolled -= OnScrolled;
    }

    private void OnScrolled(ScrollEvent e)
    {
        if (_programmaticScroll) return;
        double distFromBottom = _scroll.MaxOffset.Y - _scroll.OffsetY;
        if (distFromBottom > 48)
        {
            if (_pinned.Peek()) _pinned.Value = false;
        }
        else if (distFromBottom <= 24)
        {
            if (!_pinned.Peek()) _pinned.Value = true;
            if (_unread.Peek() != 0) _unread.Value = 0;
        }
    }

    private void JumpToLatest()
    {
        _pinned.Value = true;
        _unread.Value = 0;
        ScrollToBottomNow();
    }

    private void ScrollToBottomNow()
    {
        UiDispatcher.Post(() =>
        {
            _programmaticScroll = true;
            try
            {
                double targetY = Math.Max(0, _scroll.MaxOffset.Y + 600);
                _scroll.JumpTo(0, targetY);
            }
            finally
            {
                _programmaticScroll = false;
            }
        });
    }

    private static async Task ConfirmClearLiveTranscriptAsync(RecordingEngine r, int count)
    {
        if (AppHost.Platform?.Dialogs is { IsSupported: true } dialogs)
        {
            bool ok = await dialogs.ConfirmAsync("清空实时字幕", $"确定要清空当前 {count} 条实时字幕与增量话题吗？（已保存的会议不受影响）", "清空", "取消", destructive: true);
            if (!ok) return;
        }
        r.ClearLiveTranscript();
    }

    private async Task CopyFullTranscriptAsync(List<SimpleSegment> segs)
    {
        if (segs.Count == 0) return;
        string text = string.Join("\n", segs.Select(s =>
        {
            string who = string.IsNullOrWhiteSpace(s.Speaker) ? "" : s.Speaker + "：";
            return $"[{s.TimeLabel}] {who}{s.Text}";
        }));
        await AppHost.CopyTextAsync(text);
        AppHost.Toast("已复制全文字幕", $"共复制 {segs.Count} 句实时字幕到剪贴板。", ToastTone.Success);
    }

    private Node RenderRow(object? item)
    {
        SimpleSegment s = (SimpleSegment)item!;
        string stateLabel = _badges.TryGetValue(s.Id, out string? b) ? b : "";
        bool isInterim = stateLabel.Contains("草稿", StringComparison.Ordinal) && !stateLabel.Contains("✓", StringComparison.Ordinal);
        bool hasDraftDiff = _draftDiffVisible
            && !string.IsNullOrWhiteSpace(s.DraftText)
            && !string.Equals(s.DraftText, s.Text, StringComparison.Ordinal);

        var metaChildren = new List<Node>();
        if (!string.IsNullOrWhiteSpace(s.Speaker))
            metaChildren.Add(new Div { Class = SpeakerPalette.PillClass(s.Speaker), Children = [new Text(s.Speaker)] });
        if (!string.IsNullOrWhiteSpace(s.TrackLabel))
            metaChildren.Add(new Text(s.TrackLabel) { Class = "oc-track-tag" });
        if (!string.IsNullOrEmpty(stateLabel))
        {
            string badgeClass = stateLabel.Contains("✓", StringComparison.Ordinal)
                ? "oc-pass-badge oc-pass-badge-ok"
                : stateLabel.Contains("精校中", StringComparison.Ordinal)
                    ? "oc-pass-badge oc-pass-badge-pending"
                    : "oc-pass-badge";
            metaChildren.Add(new Text(stateLabel) { Class = badgeClass });
        }

        var contentChildren = new List<Node>();
        if (metaChildren.Count > 0)
            contentChildren.Add(new Div { Class = "oc-row-wrap gap-1.5", Children = new NodeList(metaChildren) });
        contentChildren.Add(new Text(s.Text) { Class = isInterim ? "oc-tx-text-interim" : "oc-tx-text" });

        if (hasDraftDiff)
        {
            contentChildren.Add(new Text($"① 一遍初稿：{s.DraftText}") { Class = "oc-tx-draft-diff" });
        }

        string lineToCopy = s.Text;
        return new Div
        {
            Class = "oc-tx-row",
            Children =
            [
                new Text(s.TimeLabel) { Class = "oc-tx-time" },
                new Div { Class = "oc-col-tight oc-grow min-w-0", Children = new NodeList(contentChildren) },
                new AwA.Arc.Button
                {
                    Variant = ButtonVariant.Ghost,
                    Size = ControlSize.Small,
                    OnClick = e =>
                    {
                        _ = AppHost.CopyTextAsync(lineToCopy);
                        AppHost.Toast("已复制该句", lineToCopy.Length > 28 ? lineToCopy[..28] + "…" : lineToCopy, ToastTone.Info);
                    },
                    Children = [new Icon(ArcIcons.Copy) { Size = "12px" }]
                }
            ]
        };
    }

    protected override Node Build()
    {
        RecordingEngine r = State.Recorder;
        List<SimpleSegment> segs = r.LiveSegments.Value;
        _badges = r.LiveBadges.Value;
        bool isRec = r.IsRecording.Value;
        bool isListening = r.IsListeningOnly.Value;
        bool isBusy = r.IsBusy.Value;
        string channelLabel = r.ActiveChannelLabel.Value;
        bool pinned = _pinned.Value;
        _draftDiffVisible = _showDraftDiff.Value;
        int unread = _unread.Value;

        string curTail = segs.Count > 0 ? segs[^1].Text : "";
        int added = Math.Max(0, segs.Count - _lastCount);
        bool changed = segs.Count != _lastCount || curTail != _lastTail;
        _lastCount = segs.Count;
        _lastTail = curTail;

        if (changed)
        {
            if (pinned)
            {
                ScrollToBottomNow();
            }
            else if (added > 0)
            {
                int nextUnread = unread + added;
                UiDispatcher.Post(() => _unread.Value = nextUnread);
            }
        }

        var primaryControls = new List<Node>();
        if (!isRec)
        {
            primaryControls.Add(new AwA.Arc.Button
            {
                Variant = isListening ? ButtonVariant.Danger : ButtonVariant.Primary,
                Size = ControlSize.Small,
                Disabled = isBusy,
                OnClick = e => { _ = r.ToggleLiveCaptionOnlyAsync(); },
                Children =
                [
                    new Icon(isListening ? ArcIcons.Square : ArcIcons.Mic) { Size = "13px" },
                    new Text(isListening ? "停止实时字幕" : "开启实时字幕（免录屏）")
                ]
            });
        }

        bool isCorrecting = r.IsCorrectingLive.Value;

        if (!isRec && segs.Count > 0)
        {
            primaryControls.Add(new AwA.Arc.Button
            {
                Variant = ButtonVariant.Secondary,
                Size = ControlSize.Small,
                Disabled = isBusy || isCorrecting,
                IsLoading = isCorrecting,
                OnClick = e => { _ = r.CorrectLiveTranscriptWithAiAsync(); },
                Children =
                [
                    new Icon(ArcIcons.Sparkles) { Size = "13px" },
                    new Text("整篇 AI 校对")
                ]
            });
        }

        primaryControls.Add(new AwA.Arc.Button
        {
            Variant = ButtonVariant.Secondary,
            Size = ControlSize.Small,
            Disabled = segs.Count == 0,
            OnClick = e => { _ = CopyFullTranscriptAsync(segs); },
            Children =
            [
                new Icon(ArcIcons.Copy) { Size = "13px" },
                new Text("复制全文")
            ]
        });

        if (!isRec && segs.Count > 0)
        {
            primaryControls.Add(new AwA.Arc.Button
            {
                Variant = ButtonVariant.Ghost,
                Size = ControlSize.Small,
                OnClick = e => { _ = ConfirmClearLiveTranscriptAsync(r, segs.Count); },
                Children = [new Text("清空")]
            });
        }

        var header = new Div
        {
            Class = "oc-pane-head",
            Children =
            [
                new Div
                {
                    Class = "oc-row-tight min-w-0",
                    Children =
                    [
                        new Icon(ArcIcons.ScanText) { Size = "14px", Class = "shrink-0" },
                        new Text($"实时字幕（{segs.Count}）") { Class = "oc-h2 oc-nowrap" },
                        new Badge { Variant = BadgeVariant.Outline, Children = [new Text(channelLabel)] }
                    ]
                },
                new Div
                {
                    Class = "oc-row-wrap shrink-0",
                    Children = new NodeList(primaryControls)
                }
            ]
        };

        ModelCatalogSnapshot cat = State.ModelCatalog.Value;
        bool missingLocalModels = State.Settings.AsrMode is not ("off" or "offline" or "cloud")
            && cat.RefreshedAt != default
            && cat.OnlineCount == 0
            && cat.OfflineCount == 0;

        string subStatus = missingLocalModels
            ? "未安装本地模型"
            : isRec
                ? "录制中 · 实时字幕"
                : isListening
                    ? "● 实时字幕中（不存文件）"
                    : "未开启实时字幕";

        var subbar = new Div
        {
            Class = "oc-pane-subbar",
            Children =
            [
                new Div
                {
                    Class = "oc-row-wrap",
                    Children =
                    [
                        new Switch
                        {
                            Label = "对比初稿",
                            Checked = _draftDiffVisible,
                            CheckedChanged = v => _showDraftDiff.Value = v
                        },
                        new Switch
                        {
                            Label = "自动滚动",
                            Checked = pinned,
                            CheckedChanged = v =>
                            {
                                _pinned.Value = v;
                                if (v)
                                {
                                    _unread.Value = 0;
                                    ScrollToBottomNow();
                                }
                            }
                        }
                    ]
                },
                new Text(subStatus) { Class = isListening ? "oc-caption oc-accent oc-nowrap" : "oc-caption oc-nowrap" }
            ]
        };

        var viewportChildren = new List<Node>();
        if (segs.Count == 0)
        {
            bool active = isRec || isListening;
            bool hasAudio = r.HasAudioActivity.Value;
            AppSettings cfg = State.Settings;
            string title = active ? "正在监听语音…" : "免录制随时试听实时字幕";
            string desc;
            bool showQuickMicBtn = false;
            bool showModelCenterBtn = false;

            if (cfg.AsrMode == "off")
            {
                title = "已关闭实时转写";
                desc = "当前已关闭实时转写，可在上方切换「边说边出 + 二遍精校」或「本地旗舰双轨」。";
            }
            else if (cfg.AsrMode == "offline")
            {
                title = "已选仅录后精转";
                desc = "停止录制后将自动运行旗舰离线模型生成高精度逐字稿。";
            }
            else if (missingLocalModels)
            {
                title = active && hasAudio ? "● 已收到声音，但未安装本地语音模型" : "未检测到本地语音识别模型";
                desc = "音量电平可正常检测，但没有本地语音模型无法转写文字。请前往「设置与模型」下载流式或离线模型（或确认模型目录）。";
                showModelCenterBtn = true;
            }
            else if (active && !cfg.IncludeSystemAudio && !cfg.IncludeMicrophone)
            {
                title = "未开启任何声音输入";
                desc = "系统声音与麦克风均处于关闭状态，请打开任意音源开关即可实时出字。";
                showQuickMicBtn = true;
            }
            else if (active && !cfg.IncludeMicrophone && !hasAudio)
            {
                title = "正在监听「系统声音」（当前暂无播放音）";
                desc = "麦克风当前未开启：如果你正在对着麦克风说话，点击下方按钮立即开启麦克风。";
                showQuickMicBtn = true;
            }
            else if (active && hasAudio)
            {
                title = isListening ? "● 试听听写中（不存文件）· 已收到声音…" : "● 已检测到声音输入，正在语音识别中…";
                desc = $"当前方案：{channelLabel} · 选用「边说边出 + 二遍精校」可同时看到 ① 一遍实时草稿 与 ② 二遍旗舰修订对比。";
            }
            else if (active)
            {
                title = isListening ? "独立实时听写已就绪（不录文件）" : "正在监听声音输入…";
                desc = $"当前方案：{channelLabel} · 请说话或播放音频，系统将自动区分声道并实时出字。";
            }
            else
            {
                desc = "不录屏也能提前打开实时字幕：点击「开启实时字幕（免录屏）」直接试听说话效果，支持随时复制全文、对比 ① 一遍初稿 vs ② 二遍精校。";
            }

            var emptyItems = new List<Node>
            {
                new Div { Class = "oc-icon-box", Children = [new Icon(ArcIcons.ScanText) { Size = "20px" }] },
                new Text(title) { Class = "oc-h2" },
                new Text(desc) { Class = "oc-caption max-w-lg" }
            };
            if (showModelCenterBtn)
            {
                emptyItems.Add(new AwA.Arc.Button
                {
                    Variant = ButtonVariant.Primary,
                    Size = ControlSize.Small,
                    OnClick = _ =>
                    {
                        State.PendingSettingsTab = "models";
                        State.ActivePage.Value = StudioPage.Settings;
                    },
                    Children =
                    [
                        new Icon(ArcIcons.Download) { Size = "13px" },
                        new Text("前往设置与模型")
                    ]
                });
            }
            else if (showQuickMicBtn)
            {
                emptyItems.Add(new AwA.Arc.Button
                {
                    Variant = ButtonVariant.Primary,
                    Size = ControlSize.Small,
                    OnClick = _ =>
                    {
                        cfg.IncludeMicrophone = true;
                        Task _save = cfg.SaveAsync();
                        r.SyncAudioMonitors();
                    },
                    Children =
                    [
                        new Icon(ArcIcons.Mic) { Size = "13px" },
                        new Text("立即开启麦克风")
                    ]
                });
            }
            else if (!active && cfg.AsrMode is not ("off" or "offline"))
            {
                emptyItems.Add(new AwA.Arc.Button
                {
                    Variant = ButtonVariant.Primary,
                    Size = ControlSize.Small,
                    Disabled = isBusy,
                    OnClick = e => { _ = r.StartLiveCaptionOnlyAsync(); },
                    Children =
                    [
                        new Icon(ArcIcons.Mic) { Size = "13px" },
                        new Text("不录屏 · 提前打开实时字幕")
                    ]
                });
            }

            viewportChildren.Add(new Div
            {
                Class = "oc-empty",
                Children = new NodeList(emptyItems)
            });
        }
        else
        {
            viewportChildren.Add(new ItemsRepeater
            {
                Plain = true,
                Class = "flex-1 min-h-0 px-2 py-2",
                ItemsSource = segs,
                ItemKey = _itemKey,
                ItemHeight = null,
                EstimateItemSize = _estimateSize,
                EstimatedItemHeight = 88,
                RowGap = 6,
                Overscan = 8,
                ScrollController = _scroll,
                ItemTemplate = _itemTemplate
            });

            if (!pinned)
            {
                string pillText = unread > 0 ? $"↓ 回到最新字幕 ({unread})" : "↓ 回到最新字幕";
                viewportChildren.Add(new Div
                {
                    Class = "oc-jump-latest",
                    Role = Role.Button,
                    OnClick = _ => JumpToLatest(),
                    Children = [new Text(pillText)]
                });
            }
        }

        return new Div
        {
            Class = "oc-pane-card",
            Children =
            [
                header,
                subbar,
                new Div { Class = "oc-tx-viewport", Children = new NodeList(viewportChildren) }
            ]
        };
    }
}
