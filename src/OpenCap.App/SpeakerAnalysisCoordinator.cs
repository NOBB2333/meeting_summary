using System.Diagnostics;
using AwA.Arc;
using AwAUI.UI;
using OpenCap.Core.Simple;
using OpenCap.Speech;

namespace OpenCap.App.Shell;

/// <summary>
/// Application-scoped coordinator for long-running offline speaker diarization jobs.
/// Survives page navigation (never cancelled by <c>LibraryPage.OnUnmount()</c>) so live progress,
/// elapsed time, cancellation, and final transcript persistence stay intact across the entire app.
/// </summary>
public sealed class SpeakerAnalysisCoordinator : IDisposable
{
    private readonly MeetingStore _store;
    private readonly Action _onLibraryChanged;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _timerCts;
    private bool _disposed;

    public State<bool> IsRunning { get; } = new(false);
    public State<string> MeetingFolder { get; } = new("");
    public State<string> MeetingTitle { get; } = new("");
    public State<string> EngineLabel { get; } = new("");
    public State<string> Status { get; } = new("");
    public State<string> ElapsedText { get; } = new("00:00");
    public State<bool> HasError { get; } = new(false);
    public State<string> LastCompletedFolder { get; } = new("");
    public State<int> CompletedVersion { get; } = new(0);

    public SpeakerAnalysisCoordinator(MeetingStore store, Action onLibraryChanged)
    {
        _store = store;
        _onLibraryChanged = onLibraryChanged;
    }

    public bool TryStart(
        MeetingDetail detail,
        InstalledSpeakerModels? sherpaModel,
        NemotronDiarizationInstall? nemoInstall,
        string localUserName,
        bool includeAllTracks,
        int requestedSpeakerCount,
        IReadOnlyList<VoiceprintProfile> knownVoices)
    {
        if (_disposed || IsRunning.Peek() || (nemoInstall is null && sherpaModel is null))
            return false;

        MeetingMeta metaSnapshot = detail.Meta;
        // Clone segment instances so background writes never race with UI rendering on page switches.
        List<SimpleSegment> workingSegs = detail.Segments.Select(CloneSegment).ToList();

        var cts = new CancellationTokenSource();
        var timerCts = new CancellationTokenSource();
        _cts = cts;
        _timerCts = timerCts;

        bool useNemo = nemoInstall is not null;
        string engineName = useNemo ? "NVIDIA Nemotron-3-Diarization" : "CAM++ / ERes2Net";
        string startMsg = useNemo
            ? "正在启动本地 NVIDIA Nemotron-3-Diarization（重叠说话增强）…"
            : "正在启动本地声纹说话人分析…";

        UiDispatcher.Post(() =>
        {
            Reactive.Batch(() =>
            {
                IsRunning.Value = true;
                HasError.Value = false;
                MeetingFolder.Value = metaSnapshot.FolderPath;
                MeetingTitle.Value = metaSnapshot.Title;
                EngineLabel.Value = engineName;
                ElapsedText.Value = "00:00";
                Status.Value = startMsg;
            });
        });

        var sw = Stopwatch.StartNew();
        _ = RunElapsedTimerAsync(sw, timerCts.Token);
        var progress = new Progress<string>(msg =>
        {
            if (!_disposed && ReferenceEquals(_cts, cts))
                UiDispatcher.Post(() => { if (!_disposed && ReferenceEquals(_cts, cts)) Status.Value = msg; });
        });

        _ = Task.Run(async () =>
        {
            try
            {
                if (useNemo)
                {
                    SimpleSpeakerRunner.NemotronMeetingResult res = await SimpleSpeakerRunner.RunNemotronOnMeetingAsync(
                        metaSnapshot.FolderPath,
                        nemoInstall!,
                        workingSegs,
                        localUserName: localUserName,
                        includeAllTracks: includeAllTracks,
                        progress: progress,
                        cancellationToken: cts.Token).ConfigureAwait(false);

                    sw.Stop();
                    _store.SaveTranscript(metaSnapshot, workingSegs);
                    int distinct = workingSegs.Select(s => s.Speaker).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().Count();
                    string elapsed = FormatSec(sw.Elapsed.TotalSeconds);
                    string doneMsg = $"NVIDIA Nemotron-3-Diarization 分析完成（耗时 {elapsed}）！共识别 {distinct} 位发言人 · 检测到 {res.OverlapPairs} 处重叠说话（{res.TotalOverlapMs / 1000.0:F1}s）· RTF {res.RealTimeFactor:F2}x。";
                    PublishFinished(metaSnapshot.FolderPath, doneMsg, hasError: false, "NVIDIA Nemotron-3-Diarization 分析完成", $"识别 {distinct} 人 · 重叠 {res.OverlapPairs} 处 · 耗时 {elapsed}", ToastTone.Success);
                }
                else
                {
                    await SimpleSpeakerRunner.RunOnSystemTrackAsync(
                        metaSnapshot.FolderPath,
                        sherpaModel!,
                        workingSegs,
                        localUserName: localUserName,
                        speakerCount: requestedSpeakerCount,
                        threshold: 0.55f,
                        progress: progress,
                        cancellationToken: cts.Token,
                        knownProfiles: knownVoices,
                        includeAllTracks: includeAllTracks).ConfigureAwait(false);

                    sw.Stop();
                    _store.SaveTranscript(metaSnapshot, workingSegs);
                    int distinct = workingSegs.Select(s => s.Speaker).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().Count();
                    string elapsed = FormatSec(sw.Elapsed.TotalSeconds);
                    string doneMsg = $"说话人分析完成（耗时 {elapsed}）！共识别 {distinct} 位发言人（已对照音色库 {knownVoices.Count} 人）。";
                    PublishFinished(metaSnapshot.FolderPath, doneMsg, hasError: false, "说话人分析完成", $"识别出 {distinct} 位发言人 · 耗时 {elapsed}", ToastTone.Success);
                }
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                string elapsed = FormatSec(sw.Elapsed.TotalSeconds);
                PublishFinished(null, $"已取消说话人分析（已耗时 {elapsed}）。", hasError: false, "已取消说话人分析", $"已运行 {elapsed}", ToastTone.Info);
            }
            catch (Exception ex)
            {
                sw.Stop();
                PublishFinished(null, "说话人分析失败：" + ex.Message, hasError: true, "说话人分析失败", ex.Message, ToastTone.Danger);
            }
            finally
            {
                sw.Stop();
                timerCts.Cancel();
                if (ReferenceEquals(_timerCts, timerCts)) _timerCts = null;
                timerCts.Dispose();
                if (ReferenceEquals(_cts, cts)) _cts = null;
                cts.Dispose();
                UiDispatcher.Post(() =>
                {
                    if (!_disposed) IsRunning.Value = false;
                });
            }
        });

        return true;
    }

    /// <summary>
    /// Runs opt-in VoxLock overlap-only speech separation as a persistent app-scoped task.
    /// Saves a reversible correction snapshot BEFORE mutating any overlapping segments so users can undo in 1 click.
    /// Clean non-overlapping segments and physical dual-track accuracy are NEVER modified.
    /// </summary>
    public bool TryStartOverlapSeparation(
        MeetingDetail detail,
        NemotronDiarizationInstall nemoInstall,
        VoxLockInstall voxLockInstall,
        InstalledOfflineModel asrModel,
        bool multiPersonMic)
    {
        if (_disposed || IsRunning.Peek())
            return false;

        MeetingMeta metaSnapshot = detail.Meta;
        List<SimpleSegment> originalBackup = detail.Segments.Select(CloneSegment).ToList();
        List<SimpleSegment> workingSegs = detail.Segments.Select(CloneSegment).ToList();

        var cts = new CancellationTokenSource();
        var timerCts = new CancellationTokenSource();
        _cts = cts;
        _timerCts = timerCts;

        UiDispatcher.Post(() =>
        {
            Reactive.Batch(() =>
            {
                IsRunning.Value = true;
                HasError.Value = false;
                MeetingFolder.Value = metaSnapshot.FolderPath;
                MeetingTitle.Value = metaSnapshot.Title;
                EngineLabel.Value = "VoxLock 重叠剥离";
                ElapsedText.Value = "00:00";
                Status.Value = "正在启动重叠人声精准剥离（NVIDIA Nemotron-3-Diarization + VoxLock）…";
            });
        });

        var sw = Stopwatch.StartNew();
        _ = RunElapsedTimerAsync(sw, timerCts.Token);
        var progress = new Progress<string>(msg =>
        {
            if (!_disposed && ReferenceEquals(_cts, cts))
                UiDispatcher.Post(() => { if (!_disposed && ReferenceEquals(_cts, cts)) Status.Value = msg; });
        });

        _ = Task.Run(async () =>
        {
            try
            {
                (OverlapSeparationReport rep, string trackLabel, long offsetMs) = await VoxLockOverlapSeparator
                    .SeparateMeetingTrackAsync(
                        metaSnapshot.FolderPath,
                        nemoInstall,
                        voxLockInstall,
                        asrModel,
                        multiPersonMic,
                        progress,
                        cts.Token)
                    .ConfigureAwait(false);

                sw.Stop();
                string elapsed = FormatSec(sw.Elapsed.TotalSeconds);
                if (rep.Lines.Count == 0)
                {
                    string noneMsg = rep.OverlapWindowsFound == 0
                        ? $"未检测到需要拆分的重叠发言（耗时 {elapsed}），原逐字稿未改动。"
                        : $"检测到 {rep.OverlapWindowsFound} 处重叠，但缺少足够干净的单人参考语音（≥1s），原逐字稿未改动。";
                    PublishFinished(null, noneMsg, hasError: false, "重叠分离完成", noneMsg, ToastTone.Info);
                    return;
                }

                // Save reversible backup before inserting separated overlap lines!
                _store.SaveCorrectionSnapshot(metaSnapshot, new TranscriptCorrectionSnapshot
                {
                    Model = "NVIDIA Nemotron-3-Diarization + VoxLock",
                    ChangedCount = rep.Lines.Count,
                    OriginalSegments = originalBackup
                });

                // Replace ONLY overlapping segments belonging to target track; keep ALL clean segments untouched!
                var newLines = rep.Lines.Select((ln, i) => new SimpleSegment
                {
                    Id = $"ov_{ln.StartMs}_{ln.Slot}_{i}",
                    StartMs = Math.Max(0, offsetMs + ln.StartMs),
                    EndMs = Math.Max(offsetMs + ln.StartMs, offsetMs + ln.EndMs),
                    Speaker = $"说话人 {ln.Slot}（重叠剥离）",
                    TrackLabel = trackLabel,
                    Text = ln.Text
                }).ToList();

                workingSegs.AddRange(newLines);
                workingSegs.Sort(static (a, b) => a.StartMs.CompareTo(b.StartMs));
                _store.SaveTranscript(metaSnapshot, workingSegs);

                string doneMsg = $"重叠剥离完成（耗时 {elapsed}）！已拆分 {rep.OverlapWindowsProcessed}/{rep.OverlapWindowsFound} 处重叠（{rep.TotalOverlapSeconds:F1}s），新增 {rep.Lines.Count} 条独立说话人字幕（干净单人段与双轨原文零改动，可在「逐字稿 → 撤销校对」一键还原）。";
                PublishFinished(metaSnapshot.FolderPath, doneMsg, hasError: false, "VoxLock 重叠剥离完成", $"新增 {rep.Lines.Count} 条独立字幕 · 耗时 {elapsed}", ToastTone.Success);
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                string elapsed = FormatSec(sw.Elapsed.TotalSeconds);
                PublishFinished(null, $"已取消重叠分离（已耗时 {elapsed}）。", hasError: false, "已取消重叠分离", $"已运行 {elapsed}", ToastTone.Info);
            }
            catch (Exception ex)
            {
                sw.Stop();
                PublishFinished(null, "重叠分离失败：" + ex.Message, hasError: true, "重叠分离失败", ex.Message, ToastTone.Danger);
            }
            finally
            {
                sw.Stop();
                timerCts.Cancel();
                if (ReferenceEquals(_timerCts, timerCts)) _timerCts = null;
                timerCts.Dispose();
                if (ReferenceEquals(_cts, cts)) _cts = null;
                cts.Dispose();
                UiDispatcher.Post(() =>
                {
                    if (!_disposed) IsRunning.Value = false;
                });
            }
        });

        return true;
    }

    public void Cancel()
    {
        try { _cts?.Cancel(); } catch { }
    }

    private void PublishFinished(string? completedFolder, string status, bool hasError, string toastTitle, string toastDesc, ToastTone tone)
    {
        if (completedFolder is not null)
            _onLibraryChanged();

        UiDispatcher.Post(() =>
        {
            if (_disposed) return;
            Reactive.Batch(() =>
            {
                Status.Value = status;
                HasError.Value = hasError;
                if (completedFolder is not null)
                {
                    LastCompletedFolder.Value = completedFolder;
                    CompletedVersion.Value++;
                }
            });
            AppHost.Toast(toastTitle, toastDesc, tone);
        });
    }

    private async Task RunElapsedTimerAsync(Stopwatch sw, CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                string fmt = FormatSec(sw.Elapsed.TotalSeconds);
                UiDispatcher.Post(() =>
                {
                    if (!_disposed && !ct.IsCancellationRequested)
                        ElapsedText.Value = fmt;
                });
            }
        }
        catch (OperationCanceledException) { }
    }

    private static SimpleSegment CloneSegment(SimpleSegment s) => new()
    {
        Id = s.Id,
        StartMs = s.StartMs,
        EndMs = s.EndMs,
        Speaker = s.Speaker,
        TrackLabel = s.TrackLabel,
        DraftText = s.DraftText,
        Text = s.Text,
        Deleted = s.Deleted
    };

    private static string FormatSec(double sec)
        => SimpleSegment.FormatTime((long)(Math.Max(0, sec) * 1000));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        try { _timerCts?.Cancel(); } catch { }
    }
}
