using System.Diagnostics;
using AwA.Arc;
using AwAUI.UI;
using OpenCap.Core.Simple;
using OpenCap.Media;
using OpenCap.Speech;
using OpenCap.Speech.Channels;

namespace OpenCap.App.Shell;

/// <summary>
/// Application-scoped coordinator for batch audio/video file transcription jobs.
/// Survives page navigation (never cancelled by <c>TranscribePage.OnUnmount()</c>) so queue state,
/// progress, elapsed time, cancellation, and preview segments remain intact across the entire app.
/// </summary>
public sealed class BatchTranscribeCoordinator : IDisposable
{
    private readonly AppSettings _settings;
    private readonly MeetingStore _store;
    private readonly AsrChannelRegistry _asrChannels;
    private readonly SecretVault _secrets;
    private readonly VoiceprintLibrary _voiceprints;
    private readonly Func<AsrChannelProfile, string, string, AsrTranscriptionRequest> _buildAsrRequest;
    private readonly Action _onLibraryChanged;

    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _timerCts;
    private bool _disposed;

    public State<List<string>> Queue { get; } = new([]);
    public State<IReadOnlyList<DroppedFileInfo>> DropFiles { get; } = new([]);
    public State<string> ChannelMode { get; } = new("local");
    public State<string> SelectedModelDir { get; } = new("");
    public State<string> SelectedCloudId { get; } = new("");
    public State<string> DenoiseMode { get; } = new("Auto");
    public State<bool> UseAutoEq { get; } = new(true);
    public State<bool> UseLoudnorm { get; } = new(true);
    public State<bool> RunSpeakers { get; } = new(true);
    public State<string> SpeakerEngine { get; } = new("auto"); // auto | nemotron | sherpa
    public State<bool> UsePunctAndGlossary { get; } = new(true);
    public State<bool> SaveToLibrary { get; } = new(true);

    public State<bool> IsRunning { get; } = new(false);
    public State<bool> CorrectingAi { get; } = new(false);
    public State<bool> HasError { get; } = new(false);
    public State<int> StepIndex { get; } = new(0);
    public State<double> Progress { get; } = new(0);
    public State<string> ElapsedText { get; } = new("00:00");
    public State<string> Status { get; } = new("添加一个或多个音视频文件；切到其他页面不会中断转写，支持「仅转写不入库」与完成后「整篇 AI 校对」。");
    public State<List<SimpleSegment>> Preview { get; } = new([]);
    public State<MeetingMeta?> LastCreated { get; } = new((MeetingMeta?)null);
    public State<string> LastSourcePath { get; } = new("");
    public double LastDurationSec { get; private set; }

    public BatchTranscribeCoordinator(
        AppSettings settings,
        MeetingStore store,
        AsrChannelRegistry asrChannels,
        SecretVault secrets,
        VoiceprintLibrary voiceprints,
        Func<AsrChannelProfile, string, string, AsrTranscriptionRequest> buildAsrRequest,
        Action onLibraryChanged)
    {
        _settings = settings;
        _store = store;
        _asrChannels = asrChannels;
        _secrets = secrets;
        _voiceprints = voiceprints;
        _buildAsrRequest = buildAsrRequest;
        _onLibraryChanged = onLibraryChanged;

        DspOptions dsp = settings.Dsp;
        DenoiseMode.Value = dsp.FileDenoiseMode.ToString();
        UseAutoEq.Value = dsp.EnableAutoClarityEq;
        UseLoudnorm.Value = dsp.EnableLoudnorm;
    }

    public void AddPaths(IEnumerable<string> paths)
    {
        var next = Queue.Peek().ToList();
        foreach (string p in paths)
        {
            if (!string.IsNullOrWhiteSpace(p) && !next.Contains(p, StringComparer.OrdinalIgnoreCase))
                next.Add(p);
        }
        UpdateQueue(next);
    }

    public void RemoveQueuedFile(int index)
    {
        var next = Queue.Peek().ToList();
        if (index >= 0 && index < next.Count) next.RemoveAt(index);
        UpdateQueue(next);
    }

    public void ClearQueue() => UpdateQueue([]);

    private void UpdateQueue(List<string> next)
    {
        var dropped = next.Select(p =>
        {
            long len = 0;
            try { if (File.Exists(p)) len = new FileInfo(p).Length; } catch { }
            return new DroppedFileInfo(Path.GetFileName(p), len, "audio/video");
        }).ToArray();

        UiDispatcher.Post(() =>
        {
            if (_disposed) return;
            Reactive.Batch(() =>
            {
                Queue.Value = next;
                DropFiles.Value = dropped;
            });
        });
    }

    public string ResolveSelectedModelDir(IReadOnlyList<InstalledOfflineModel> models)
    {
        string current = SelectedModelDir.Value;
        if (!string.IsNullOrWhiteSpace(current)
            && models.Any(m => string.Equals(m.Directory, current, StringComparison.OrdinalIgnoreCase)))
            return current;
        if (!string.IsNullOrWhiteSpace(_settings.OfflineModelDir)
            && models.Any(m => string.Equals(m.Directory, _settings.OfflineModelDir, StringComparison.OrdinalIgnoreCase)))
            return _settings.OfflineModelDir;
        return models.FirstOrDefault()?.Directory ?? "";
    }

    public string ResolveSelectedCloudId(IReadOnlyList<AsrChannelProfile> channels)
    {
        string current = SelectedCloudId.Value;
        if (!string.IsNullOrWhiteSpace(current) && channels.Any(c => c.Id == current))
            return current;
        return channels.FirstOrDefault()?.Id ?? "";
    }

    public bool TryStartBatch(
        IReadOnlyList<InstalledOfflineModel> offlineModels,
        IReadOnlyList<AsrChannelProfile> cloudChannels,
        IReadOnlyList<InstalledSpeakerModels> speakerModels,
        NemotronDiarizationInstall? nemoInstall,
        IReadOnlyList<InstalledPunctuationModel> punctuationModels,
        Action<MeetingMeta>? onSingleMeetingCreated = null)
    {
        if (_disposed || IsRunning.Peek()) return false;

        List<string> files = Queue.Peek().Where(File.Exists).ToList();
        if (files.Count == 0) return false;

        bool useCloud = ChannelMode.Peek() == "cloud";
        if (useCloud && !_settings.CloudAsrConsentGranted)
        {
            AppHost.Toast("需要隐私授权", "请先在「设置 → 云端 ASR 与 AI」开启云端音频上传授权。", ToastTone.Warning);
            return false;
        }

        string modelDir = ResolveSelectedModelDir(offlineModels);
        InstalledOfflineModel? localModel = offlineModels.FirstOrDefault(m => string.Equals(m.Directory, modelDir, StringComparison.OrdinalIgnoreCase))
            ?? offlineModels.FirstOrDefault();
        if (!useCloud && localModel is null)
        {
            AppHost.Toast("未安装离线模型", "请前往「设置 → 模型中心」下载至少一个离线识别模型。", ToastTone.Warning);
            return false;
        }

        AsrChannelProfile? cloudProfile = useCloud
            ? cloudChannels.FirstOrDefault(c => c.Id == ResolveSelectedCloudId(cloudChannels)) ?? cloudChannels.FirstOrDefault()
            : null;
        if (useCloud && cloudProfile is null)
        {
            AppHost.Toast("未配置云端通道", "请先在「设置 → 云端 ASR 与 AI」配置云端 ASR 通道。", ToastTone.Warning);
            return false;
        }

        // Snapshot mutable options up front so mid-run UI changes never corrupt an active job.
        OpenCap.Core.Simple.DenoiseMode denoise = Enum.TryParse(DenoiseMode.Peek(), out OpenCap.Core.Simple.DenoiseMode dm)
            ? dm : OpenCap.Core.Simple.DenoiseMode.Auto;
        bool useAutoEq = UseAutoEq.Peek();
        bool useLoudnorm = UseLoudnorm.Peek();
        bool runSpeakers = RunSpeakers.Peek();
        string speakerEngineChoice = SpeakerEngine.Peek();
        bool usePunctAndGlossary = UsePunctAndGlossary.Peek();
        bool saveToLibrary = SaveToLibrary.Peek();
        bool useNemotron = runSpeakers && nemoInstall is not null && speakerEngineChoice is "auto" or "nemotron";
        InstalledSpeakerModels? spkModel = runSpeakers && !useNemotron ? speakerModels.FirstOrDefault() : null;
        InstalledPunctuationModel? punct = usePunctAndGlossary ? punctuationModels.FirstOrDefault() : null;
        IReadOnlyList<(string Wrong, string Correct)> glossaryPairs = usePunctAndGlossary ? _settings.GetGlossaryPairs() : [];
        var glossary = new GlossaryPostProcessor(glossaryPairs);
        string hotwords = _settings.GetEffectiveHotwords();
        var vadProfile = _settings.Dsp.VadProfile;
        bool preferTenVad = _settings.Dsp.PreferTenVad;
        float neuralLimitDb = _settings.Dsp.NeuralAttenuationLimitDb;
        string modelDirRoot = _settings.ModelDir;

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
                Preview.Value = [];
                LastCreated.Value = null;
                StepIndex.Value = 0;
                Progress.Value = 2;
                ElapsedText.Value = "00:00";
                Status.Value = $"准备批量转写（共 {files.Count} 个文件）…";
            });
        });

        var sw = Stopwatch.StartNew();
        _ = RunElapsedTimerAsync(sw, timerCts.Token);

        _ = Task.Run(async () =>
        {
            MeetingMeta? lastMeta = null;
            string? diarizationWarning = null;
            try
            {
                for (int fIdx = 0; fIdx < files.Count; fIdx++)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    string path = files[fIdx];
                    string prefix = files.Count > 1 ? $"[{fIdx + 1}/{files.Count}] {Path.GetFileName(path)} · " : "";

                    PostState(step: 0, progress: 5, status: $"{prefix}正在校验媒体文件…");
                    double durationSec = 0;
                    try { durationSec = (await FfmpegCli.ProbeAsync(path, cts.Token).ConfigureAwait(false)).DurationSeconds; } catch { }

                    PostState(step: 1, progress: 16, status: null);
                    string? tempConditionedWav = null;
                    string inputForAsr = path;
                    try
                    {
                        if (denoise != OpenCap.Core.Simple.DenoiseMode.Off || useAutoEq || useLoudnorm)
                        {
                            PostState(status: $"{prefix}正在执行进程内音频增强预处理（不改动原文件）…");
                            tempConditionedWav = await PreprocessAudioInProcessAsync(
                                path, denoise, useAutoEq, useLoudnorm, modelDirRoot, neuralLimitDb, cts.Token).ConfigureAwait(false);
                            if (tempConditionedWav is not null) inputForAsr = tempConditionedWav;
                        }

                        PostState(step: 2, progress: 26, status: null);
                        List<SimpleSegment> finalSegs;

                        if (useCloud && cloudProfile is not null)
                        {
                            PostState(status: $"{prefix}正在使用云端通道 {cloudProfile.DisplayName.Split('(')[0].Trim()} 转写…");
                            IAsrChannelProvider provider = _asrChannels.Get(cloudProfile.Kind);
                            string apiKey = await _secrets.GetAsrKeyAsync(cloudProfile, cts.Token).ConfigureAwait(false);
                            AsrTranscriptionRequest req = _buildAsrRequest(cloudProfile, apiKey, "file");
                            var prog = new Progress<AsrBatchProgress>(bp =>
                            {
                                PostState(
                                    progress: 26 + bp.Percent * 0.58,
                                    status: $"{prefix}{(string.IsNullOrWhiteSpace(bp.Message) ? bp.Stage : bp.Message)}");
                            });
                            IReadOnlyList<AsrTranscriptSegment> cloudSegs = await provider
                                .TranscribeFileAsync(inputForAsr, req, prog, cts.Token).ConfigureAwait(false);
                            finalSegs = cloudSegs.Select(s =>
                            {
                                SimpleSegment simple = s.ToSimpleSegment();
                                if (usePunctAndGlossary) simple.Text = glossary.Process(simple.Text);
                                return simple;
                            }).ToList();
                            PostPreview(finalSegs);
                        }
                        else
                        {
                            PostState(status: $"{prefix}正在使用本地模型 {localModel!.DisplayName.Split('·')[0].Trim()} 识别…");
                            var opts = new OfflineTranscriptionOptions(
                                Language: _settings.GetEffectiveAsrLanguage(),
                                PunctuationRequested: usePunctAndGlossary && punct is not null,
                                PunctuationModelDirectory: punct?.Directory,
                                Hotwords: hotwords,
                                VadProfile: vadProfile,
                                PreferTenVad: preferTenVad,
                                Glossary: usePunctAndGlossary ? glossaryPairs : null);

                            var collected = new List<SimpleSegment>();
                            var segProg = new Progress<FileSpeechSegment>(seg =>
                            {
                                collected.Add(new SimpleSegment
                                {
                                    StartMs = Math.Max(0, seg.StartSample * 1000 / 16_000),
                                    EndMs = Math.Max(0, seg.EndSample * 1000 / 16_000),
                                    Text = seg.Text
                                });
                                double pct = durationSec > 0
                                    ? Math.Clamp(26 + seg.EndSample / (durationSec * 16_000.0) * 58.0, 26, 84)
                                    : 52;
                                List<SimpleSegment> snap = collected.ToList();
                                UiDispatcher.Post(() =>
                                {
                                    if (_disposed || !ReferenceEquals(_cts, cts)) return;
                                    Reactive.Batch(() =>
                                    {
                                        Preview.Value = snap;
                                        Progress.Value = pct;
                                        Status.Value = $"{prefix}已识别 {snap.Count} 句…";
                                    });
                                });
                            });
                            var workProg = new Progress<FileTranscriptionProgress>(wp =>
                            {
                                if (wp.Stage == FileTranscriptionStage.LoadModel)
                                    PostState(status: $"{prefix}正在校验并加载本地旗舰模型…");
                            });

                            var svc = new FileTranscriptionPreviewService();
                            FileTranscriptionPreview res = await svc.TranscribeConfiguredAsync(
                                inputForAsr, localModel.Directory, null, opts, segProg, workProg, cts.Token).ConfigureAwait(false);

                            finalSegs = res.Segments.Select(s => new SimpleSegment
                            {
                                StartMs = Math.Max(0, s.StartSample * 1000 / 16_000),
                                EndMs = Math.Max(0, s.EndSample * 1000 / 16_000),
                                Text = s.Text
                            }).ToList();
                        }

                        PostState(step: 3, progress: 88, status: null);
                        if (finalSegs.Count > 0 && finalSegs.All(s => string.IsNullOrWhiteSpace(s.Speaker)))
                        {
                            if (useNemotron && nemoInstall is not null)
                            {
                                PostState(status: $"{prefix}正在使用 NVIDIA Nemotron-3-Diarization 分离说话人（重叠增强）…");
                                try
                                {
                                    NemotronDiarizationReport rep = await NemotronDiarizationRunner.RunFileAsync(
                                        path,
                                        nemoInstall,
                                        maxSeconds: 0,
                                        progress: new Progress<string>(msg => PostState(status: $"{prefix}{msg}")),
                                        cancellationToken: cts.Token).ConfigureAwait(false);
                                    var turns = rep.Intervals
                                        .Select(i => new SimpleSpeakerRunner.SpeakerSegmentTurn((long)i.StartMs, (long)i.EndMs, i.Slot))
                                        .ToList();
                                    SimpleSpeakerRunner.ApplyToSegments(finalSegs, turns);
                                }
                                catch (OperationCanceledException) { throw; }
                                catch (Exception ex)
                                {
                                    diarizationWarning = $"NVIDIA Nemotron-3-Diarization 说话人分离失败（已保留原文）：{ex.Message}";
                                    PostState(status: $"{prefix}{diarizationWarning}");
                                    AppHost.Toast("说话人分离失败（已保留转写文本）", ex.Message, ToastTone.Warning);
                                }
                            }
                            else if (spkModel is not null)
                            {
                                IReadOnlyList<VoiceprintProfile> knownVoices = _voiceprints.GetSnapshot();
                                PostState(status: knownVoices.Count > 0
                                    ? $"{prefix}正在进行声纹聚类并匹配音色库（{knownVoices.Count} 人）…"
                                    : $"{prefix}正在进行本地声纹说话人聚类…");
                                try
                                {
                                    List<SimpleSpeakerRunner.SpeakerSegmentTurn> turns = await SimpleSpeakerRunner.RunAsync(
                                        path, spkModel, speakerCount: 0, threshold: 0.55f,
                                        progress: new Progress<string>(msg => PostState(status: $"{prefix}{msg}")),
                                        cancellationToken: cts.Token,
                                        knownProfiles: knownVoices).ConfigureAwait(false);
                                    SimpleSpeakerRunner.ApplyToSegments(finalSegs, turns);
                                }
                                catch (OperationCanceledException) { throw; }
                                catch (Exception ex)
                                {
                                    diarizationWarning = $"CAM++ / ERes2Net 说话人分离失败（已保留原文）：{ex.Message}";
                                    PostState(status: $"{prefix}{diarizationWarning}");
                                    AppHost.Toast("说话人分离失败（已保留转写文本）", ex.Message, ToastTone.Warning);
                                }
                            }
                        }

                        LastDurationSec = durationSec;
                        MeetingMeta? created = null;
                        if (saveToLibrary)
                        {
                            string title = Path.GetFileNameWithoutExtension(path);
                            created = await _store.CreateMeetingAsync(title, path, copyMedia: true, durationSeconds: durationSec, sourceKind: "imported").ConfigureAwait(false);
                            await _store.SaveTranscriptAsync(created, finalSegs).ConfigureAwait(false);
                            lastMeta = created;
                        }

                        MeetingMeta? capturedCreated = created;
                        UiDispatcher.Post(() =>
                        {
                            if (_disposed || !ReferenceEquals(_cts, cts)) return;
                            Reactive.Batch(() =>
                            {
                                LastSourcePath.Value = path;
                                Preview.Value = finalSegs;
                                LastCreated.Value = capturedCreated;
                                Progress.Value = 100;
                            });
                        });
                    }
                    finally
                    {
                        if (tempConditionedWav is not null)
                        {
                            try { File.Delete(tempConditionedWav); } catch { }
                        }
                    }
                }

                sw.Stop();
                string elapsed = FormatSec(sw.Elapsed.TotalSeconds);
                if (saveToLibrary)
                {
                    _onLibraryChanged();
                    string msg = diarizationWarning is null
                        ? $"批量转写全部完成并归档（耗时 {elapsed}）！共处理 {files.Count} 个文件。"
                        : $"批量转写已归档（耗时 {elapsed}），但出现警告：{diarizationWarning}";
                    PostState(hasError: diarizationWarning is not null, status: msg);
                    if (lastMeta is not null)
                    {
                        AppHost.Toast("转写归档完成", $"{lastMeta.Title} 已保存至会议库 · 耗时 {elapsed}", diarizationWarning is null ? ToastTone.Success : ToastTone.Warning);
                        if (files.Count == 1 && onSingleMeetingCreated is not null)
                        {
                            MeetingMeta openTarget = lastMeta;
                            UiDispatcher.Post(() => onSingleMeetingCreated(openTarget));
                        }
                    }
                }
                else
                {
                    string msg = diarizationWarning is null
                        ? $"转写完成（未入库，耗时 {elapsed}，共 {Preview.Peek().Count} 句）。可直接复制、导出 TXT，或点「整篇 AI 校对」。"
                        : $"转写完成（未入库，耗时 {elapsed}），但出现警告：{diarizationWarning}";
                    PostState(hasError: diarizationWarning is not null, status: msg);
                    AppHost.Toast("转写完成（未入库）", $"耗时 {elapsed} · 可直接复制、导出或执行整篇 AI 校对。", diarizationWarning is null ? ToastTone.Success : ToastTone.Warning);
                }
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                string elapsed = FormatSec(sw.Elapsed.TotalSeconds);
                PostState(hasError: false, status: $"已取消批量转写（已耗时 {elapsed}）。");
                AppHost.Toast("已取消批量转写", $"已运行 {elapsed}", ToastTone.Info);
            }
            catch (Exception ex)
            {
                sw.Stop();
                PostState(hasError: true, status: "转写失败：" + ex.Message);
                AppHost.Toast("转写失败", ex.Message, ToastTone.Danger);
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

    public async Task CorrectPreviewWithAiAsync()
    {
        List<SimpleSegment> segs = Preview.Peek();
        if (segs.Count == 0 || CorrectingAi.Peek()) return;
        UiDispatcher.Post(() =>
        {
            CorrectingAi.Value = true;
            HasError.Value = false;
            Status.Value = "正在整篇合并发送 AI 上下文校对（40句一批，含场景上下文提示词）…";
        });
        try
        {
            MeetingMeta? saved = LastCreated.Peek();
            int changed = await AiTranscriptCorrector.CorrectAsync(
                _settings, _secrets, saved is not null ? _store : null, saved, segs).ConfigureAwait(false);
            if (saved is not null)
                await _store.SaveTranscriptAsync(saved, segs).ConfigureAwait(false);
            List<SimpleSegment> snap = segs.ToList();
            UiDispatcher.Post(() =>
            {
                Preview.Value = snap;
                Status.Value = changed > 0
                    ? $"整篇 AI 校对完成！共上下文修正 {changed} 处同音/专业词偏差。"
                    : "整篇 AI 校对完成，当前语义已通顺无需修改。";
            });
            AppHost.Toast("整篇 AI 校对完成", $"共修订 {changed} 处", ToastTone.Success);
        }
        catch (Exception ex)
        {
            UiDispatcher.Post(() =>
            {
                HasError.Value = true;
                Status.Value = "AI 校对失败：" + ex.Message;
            });
            AppHost.Toast("AI 校对失败", ex.Message, ToastTone.Warning);
        }
        finally
        {
            UiDispatcher.Post(() => CorrectingAi.Value = false);
        }
    }

    public async Task ArchivePreviewManuallyAsync()
    {
        if (LastCreated.Peek() is not null) return;
        string src = LastSourcePath.Peek();
        if (string.IsNullOrWhiteSpace(src) || !File.Exists(src)) return;
        string title = Path.GetFileNameWithoutExtension(src);
        try
        {
            MeetingMeta meta = await _store.CreateMeetingAsync(title, src, copyMedia: true, durationSeconds: LastDurationSec, sourceKind: "imported").ConfigureAwait(false);
            await _store.SaveTranscriptAsync(meta, Preview.Peek()).ConfigureAwait(false);
            _onLibraryChanged();
            UiDispatcher.Post(() => LastCreated.Value = meta);
            AppHost.Toast("已手动存入会议库", meta.Title, ToastTone.Success);
        }
        catch (Exception ex)
        {
            AppHost.Toast("存入会议库失败", ex.Message, ToastTone.Danger);
        }
    }

    public void Cancel()
    {
        try { _cts?.Cancel(); } catch { }
    }

    private void PostPreview(List<SimpleSegment> segs)
        => UiDispatcher.Post(() => { if (!_disposed) Preview.Value = segs; });

    private void PostState(int? step = null, double? progress = null, bool? hasError = null, string? status = null)
        => UiDispatcher.Post(() =>
        {
            if (_disposed) return;
            Reactive.Batch(() =>
            {
                if (step.HasValue) StepIndex.Value = step.Value;
                if (progress.HasValue) Progress.Value = progress.Value;
                if (hasError.HasValue) HasError.Value = hasError.Value;
                if (status is not null) Status.Value = status;
            });
        });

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

    private static Task<string?> PreprocessAudioInProcessAsync(
        string sourcePath,
        OpenCap.Core.Simple.DenoiseMode denoise,
        bool useAutoEq,
        bool useLoudnorm,
        string modelDir,
        float neuralAttenuationLimitDb,
        CancellationToken ct)
        => Task.Run<string?>(() =>
        {
            using var fs = File.OpenRead(sourcePath);
            var pcm = new List<float>(16_000 * 60);
            FfmpegAudioDecoder.Decode(fs, null, block =>
            {
                ct.ThrowIfCancellationRequested();
                for (int i = 0; i < block.Samples.Length; i++)
                    pcm.Add(block.Samples[i]);
            }, ct);
            if (pcm.Count == 0) return null;

            float[] samples = pcm.ToArray();
            bool didNeural = false;

            if (denoise is OpenCap.Core.Simple.DenoiseMode.NeuralDpdfnet or OpenCap.Core.Simple.DenoiseMode.NeuralGtcrn or OpenCap.Core.Simple.DenoiseMode.Auto)
            {
                using OfflineNeuralSpeechDenoiser? neural = OfflineNeuralSpeechDenoiser.TryCreate(
                    denoise, modelDir, neuralAttenuationLimitDb);
                if (neural is not null)
                {
                    samples = neural.Denoise(samples, 16_000);
                    didNeural = true;
                }
            }

            bool runAnlmdn = !didNeural && (denoise is OpenCap.Core.Simple.DenoiseMode.Anlmdn or OpenCap.Core.Simple.DenoiseMode.Auto);
            if (runAnlmdn || useAutoEq || useLoudnorm)
            {
                var filterOpts = new AudioFilterOptions(
                    EnableAnlmdn: runAnlmdn,
                    EnableClarityEq: false,
                    EnableLoudnorm: useLoudnorm,
                    EnableAutoClarityEq: useAutoEq);
                samples = FfmpegAudioFilterGraph.ProcessMono16k(samples, filterOpts, out _);
            }

            string wavPath = Path.Combine(Path.GetTempPath(), $"opencap_dsp_{Guid.NewGuid():N}.wav");
            WriteMono16kWav(wavPath, samples);
            return wavPath;
        }, ct);

    private static void WriteMono16kWav(string path, float[] samples)
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        int dataBytes = samples.Length * 2;
        bw.Write("RIFF"u8);
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // Mono
        bw.Write(16_000);
        bw.Write(32_000);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write("data"u8);
        bw.Write(dataBytes);
        for (int i = 0; i < samples.Length; i++)
        {
            float s = Math.Clamp(float.IsFinite(samples[i]) ? samples[i] : 0f, -1f, 1f);
            bw.Write((short)Math.Round(s * 32767f));
        }
    }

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
