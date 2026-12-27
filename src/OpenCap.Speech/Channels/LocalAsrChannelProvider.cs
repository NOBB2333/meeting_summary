using OpenCap.Core.Simple;

namespace OpenCap.Speech.Channels;

/// <summary>
/// Unified <see cref="IAsrChannelProvider"/> adapter for local flagship offline models
/// (FireRedASR2, Qwen3-ASR, SenseVoice, Paraformer, FunASR-Nano, Whisper-Turbo) with VAD + SpeechHistoryRing.
/// </summary>
public sealed class LocalFlagshipAsrChannelProvider : IAsrChannelProvider
{
    public AsrChannelKind Kind => AsrChannelKind.LocalFlagshipOffline;
    public string DisplayName => "本地旗舰离线模型 (FireRedASR2 / Qwen3 / SenseVoice)";
    public AsrCapabilities Capabilities =>
        AsrCapabilities.LiveSentenceVad
        | AsrCapabilities.BatchFile
        | AsrCapabilities.NativePunctuation
        | AsrCapabilities.NativeHotwords;

    public Task<AsrChannelHealth> CheckHealthAsync(AsrTranscriptionRequest request, CancellationToken cancellationToken = default)
    {
        InstalledOfflineModel? model = ResolveOfflineModel(request);
        if (model is null)
            return Task.FromResult(new AsrChannelHealth(false, "未安装本地离线模型，请前往模型管理下载"));
        return Task.FromResult(new AsrChannelHealth(true, $"本地模型就绪：{model.DisplayName.Split('·')[0].Trim()}"));
    }

    public async Task<ILiveAsrChannelSession> StartLiveAsync(
        AsrTranscriptionRequest request,
        IProgress<AsrTranscriptSegment>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        InstalledOfflineModel model = ResolveOfflineModel(request)
            ?? throw new InvalidOperationException("未找到已安装的本地离线模型。");
        InstalledPunctuationModel? punct = ResolvePunctuationModel(request);
        string language = NormalizeLanguage(request);

        var options = new LiveSentenceOptions(
            model,
            Language: language,
            PunctuationRequested: punct is not null,
            PunctuationModel: punct,
            Hotwords: request.Hotwords,
            VadProfile: request.VadProfile,
            PreferTenVad: request.PreferTenVad,
            Glossary: request.Glossary);

        SharedOfflineInferenceScheduler scheduler = await SharedOfflineInferenceScheduler.CreateAsync(options, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return new LocalSharedSentenceLiveSession(Kind, scheduler, request, progress);
    }

    public async Task<IReadOnlyList<AsrTranscriptSegment>> TranscribeFileAsync(
        string mediaPath,
        AsrTranscriptionRequest request,
        IProgress<AsrBatchProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        ArgumentNullException.ThrowIfNull(request);
        InstalledOfflineModel model = ResolveOfflineModel(request)
            ?? throw new InvalidOperationException("未找到已安装的本地离线模型。");
        InstalledPunctuationModel? punct = ResolvePunctuationModel(request);

        var options = new OfflineTranscriptionOptions(
            Language: NormalizeLanguage(request),
            PunctuationRequested: punct is not null,
            PunctuationModelDirectory: punct?.Directory,
            Hotwords: request.Hotwords,
            VadProfile: request.VadProfile,
            PreferTenVad: request.PreferTenVad,
            Glossary: request.Glossary);

        var results = new List<AsrTranscriptSegment>();
        int seq = 0;
        var segProgress = new Progress<FileSpeechSegment>(seg =>
        {
            long startMs = Math.Max(0, seg.StartSample * 1000 / 16_000);
            long endMs = Math.Max(startMs + 1, seg.EndSample * 1000 / 16_000);
            results.Add(new AsrTranscriptSegment($"local-{++seq}", startMs, endMs, seg.Text, IsFinal: true, Track: request.TrackName));
        });
        var workProgress = new Progress<FileTranscriptionProgress>(p =>
        {
            double pct = p.Stage switch
            {
                FileTranscriptionStage.VerifyBefore => 5,
                FileTranscriptionStage.LoadModel => 10,
                FileTranscriptionStage.Transcribing => p.Total is > 0 ? 12 + 83.0 * p.Current / p.Total.Value : 50,
                _ => 96
            };
            progress?.Report(new AsrBatchProgress(p.Stage.ToString(), pct, results.Count));
        });

        var svc = new FileTranscriptionPreviewService();
        FileTranscriptionPreview preview = await svc.TranscribeConfiguredAsync(
            mediaPath, model.Directory, null, options, segProgress, workProgress, cancellationToken).ConfigureAwait(false);

        List<AsrTranscriptSegment> finalList = preview.Segments.Select((s, idx) => new AsrTranscriptSegment(
            $"local-{idx + 1}",
            Math.Max(0, s.StartSample * 1000 / 16_000),
            Math.Max(1, s.EndSample * 1000 / 16_000),
            s.Text,
            IsFinal: true,
            Track: request.TrackName)).ToList();

        progress?.Report(new AsrBatchProgress("done", 100, finalList.Count, $"本地识别完成，共 {finalList.Count} 句。"));
        return finalList;
    }

    internal static InstalledOfflineModel? ResolveOfflineModel(AsrTranscriptionRequest request)
    {
        IReadOnlyList<InstalledOfflineModel> found = InstalledOfflineModelCatalog.FindKnownLocations();
        if (found.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(request.LocalModelDirectory))
        {
            InstalledOfflineModel? direct = found.FirstOrDefault(m =>
                string.Equals(m.Directory, request.LocalModelDirectory, StringComparison.OrdinalIgnoreCase));
            if (direct is not null) return direct;
        }
        if (!string.IsNullOrWhiteSpace(request.Profile.ModelId) && !request.Profile.ModelId.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            InstalledOfflineModel? byId = found.FirstOrDefault(m =>
                m.Directory.Contains(request.Profile.ModelId, StringComparison.OrdinalIgnoreCase)
                || m.DisplayName.Contains(request.Profile.ModelId, StringComparison.OrdinalIgnoreCase));
            if (byId is not null) return byId;
        }
        return found[0];
    }

    internal static InstalledPunctuationModel? ResolvePunctuationModel(AsrTranscriptionRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.PunctuationModelDirectory) && Directory.Exists(request.PunctuationModelDirectory))
            return new InstalledPunctuationModel("本地标点", request.PunctuationModelDirectory);
        return OfflinePunctuation.FindKnownLocations().FirstOrDefault();
    }

    internal static string NormalizeLanguage(AsrTranscriptionRequest request)
    {
        string raw = !string.IsNullOrWhiteSpace(request.Language) && request.Language != "auto"
            ? request.Language
            : request.Profile.Language;
        return raw is "zh" or "en" ? raw : "auto";
    }

    private sealed class LocalSharedSentenceLiveSession : ILiveAsrChannelSession
    {
        private readonly SharedOfflineInferenceScheduler _scheduler;
        private readonly ILiveTranscriptionSession _inner;
        private readonly Task<IReadOnlyList<AsrTranscriptSegment>> _completion;
        private readonly float[] _stereo48kScratch = new float[48_000 * 2];
        private long _lastEndSample48k;
        private int _disposed;

        public LocalSharedSentenceLiveSession(
            AsrChannelKind kind,
            SharedOfflineInferenceScheduler scheduler,
            AsrTranscriptionRequest request,
            IProgress<AsrTranscriptSegment>? progress)
        {
            Kind = kind;
            _scheduler = scheduler;
            var adapterProgress = new Progress<LiveTranscriptionUpdate>(u =>
            {
                var seg = new AsrTranscriptSegment(
                    $"local-{u.Id}",
                    Math.Max(0, u.StartSample * 1000 / 48_000),
                    Math.Max(1, u.EndSample * 1000 / 48_000),
                    u.Text,
                    u.Finalized,
                    Track: request.TrackName);
                progress?.Report(seg);
            });
            _inner = scheduler.CreateTrackSession(request.TrackName, adapterProgress);
            _completion = _inner.Completion.ContinueWith<IReadOnlyList<AsrTranscriptSegment>>(t =>
            {
                LiveTranscriptionResult r = t.GetAwaiter().GetResult();
                return r.Segments.Select(u => new AsrTranscriptSegment(
                    $"local-{u.Id}",
                    Math.Max(0, u.StartSample * 1000 / 48_000),
                    Math.Max(1, u.EndSample * 1000 / 48_000),
                    u.Text,
                    u.Finalized,
                    Track: request.TrackName)).ToArray();
            }, TaskScheduler.Default);
        }

        public AsrChannelKind Kind { get; }
        public Task<IReadOnlyList<AsrTranscriptSegment>> Completion => _completion;

        public ValueTask PushPcm16kAsync(ReadOnlyMemory<float> mono16kSamples, long startSample16k, CancellationToken cancellationToken = default)
        {
            if (mono16kSamples.IsEmpty) return ValueTask.CompletedTask;
            // Upsample 16k mono -> 48k stereo (3x linear interpolation) for the shared 48k IRecordedAudioObserver contract
            ReadOnlySpan<float> src = mono16kSamples.Span;
            int offset = 0;
            const int maxSrcChunk = 16_000;
            while (offset < src.Length)
            {
                int chunk = Math.Min(maxSrcChunk, src.Length - offset);
                int outFrames = chunk * 3;
                for (int i = 0; i < chunk; i++)
                {
                    float s0 = src[offset + i];
                    float s1 = (offset + i + 1 < src.Length) ? src[offset + i + 1] : s0;
                    for (int k = 0; k < 3; k++)
                    {
                        float v = s0 + (s1 - s0) * (k / 3f);
                        int dst = (i * 3 + k) * 2;
                        _stereo48kScratch[dst] = v;
                        _stereo48kScratch[dst + 1] = v;
                    }
                }
                long start48 = checked((startSample16k + offset) * 3);
                _inner.OnSamples(_stereo48kScratch.AsSpan(0, outFrames * 2), start48);
                _lastEndSample48k = checked(start48 + outFrames);
                offset += chunk;
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask CompleteInputAsync(CancellationToken cancellationToken = default)
        {
            _inner.OnCompleted(_lastEndSample48k, null);
            return ValueTask.CompletedTask;
        }

        public void Cancel() => _inner.Cancel();

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _inner.Cancel();
            try { await _completion.ConfigureAwait(false); } catch { }
            _inner.Dispose();
            _scheduler.Dispose();
        }
    }
}

/// <summary>
/// Unified <see cref="IAsrChannelProvider"/> adapter for local Zipformer streaming + optional 2nd-pass offline review.
/// </summary>
public sealed class LocalStreamingAsrChannelProvider : IAsrChannelProvider
{
    public AsrChannelKind Kind => AsrChannelKind.LocalStreamingWithReview;
    public string DisplayName => "本地流式 + 二遍精校 (Zipformer + 离线复核)";
    public AsrCapabilities Capabilities =>
        AsrCapabilities.LiveStreaming
        | AsrCapabilities.BatchFile
        | AsrCapabilities.NativeHotwords;

    public Task<AsrChannelHealth> CheckHealthAsync(AsrTranscriptionRequest request, CancellationToken cancellationToken = default)
    {
        InstalledOnlineModel? online = InstalledOnlineModelCatalog.FindKnownLocations().FirstOrDefault();
        if (online is null)
            return Task.FromResult(new AsrChannelHealth(false, "未安装本地实时流式模型 (Zipformer)"));
        return Task.FromResult(new AsrChannelHealth(true, $"本地流式模型就绪：{online.DisplayName.Split('·')[0].Trim()}"));
    }

    public async Task<ILiveAsrChannelSession> StartLiveAsync(
        AsrTranscriptionRequest request,
        IProgress<AsrTranscriptSegment>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        InstalledOnlineModel online = InstalledOnlineModelCatalog.FindKnownLocations().FirstOrDefault()
            ?? throw new InvalidOperationException("未找到已安装的本地流式模型。");
        InstalledPunctuationModel? punct = LocalFlagshipAsrChannelProvider.ResolvePunctuationModel(request);

        var glossary = new GlossaryPostProcessor(request.Glossary);
        var opts = new LiveTranscriptionOptions(
            Review: null,
            PunctuationRequested: punct is not null,
            PunctuationModel: punct,
            Hotwords: request.Hotwords);

        var adapterProgress = new Progress<LiveTranscriptionUpdate>(u =>
        {
            string txt = glossary.Process(u.Text);
            progress?.Report(new AsrTranscriptSegment(
                $"zip-{u.Id}",
                Math.Max(0, u.StartSample * 1000 / 48_000),
                Math.Max(1, u.EndSample * 1000 / 48_000),
                txt,
                u.Finalized,
                Track: request.TrackName));
        });

        LiveAudioTranscriber inner = await LiveAudioTranscriber.CreateConfiguredAsync(online, opts, adapterProgress, cancellationToken)
            .ConfigureAwait(false);
        return new ZipformerLiveChannelAdapter(inner, glossary, request.TrackName);
    }

    public async Task<IReadOnlyList<AsrTranscriptSegment>> TranscribeFileAsync(
        string mediaPath,
        AsrTranscriptionRequest request,
        IProgress<AsrBatchProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mediaPath);
        ArgumentNullException.ThrowIfNull(request);
        InstalledOnlineModel online = InstalledOnlineModelCatalog.FindKnownLocations().FirstOrDefault()
            ?? throw new InvalidOperationException("未找到已安装的本地流式模型。");
        InstalledPunctuationModel? punct = LocalFlagshipAsrChannelProvider.ResolvePunctuationModel(request);
        var glossary = new GlossaryPostProcessor(request.Glossary);

        var options = new OnlineFileTranscriptionOptions(
            Hotwords: request.Hotwords,
            PunctuationRequested: punct is not null,
            PunctuationModelDirectory: punct?.Directory);

        int count = 0;
        var segProgress = new Progress<FileSpeechSegment>(_ => Interlocked.Increment(ref count));
        var workProgress = new Progress<FileTranscriptionProgress>(p =>
        {
            double pct = p.Stage == FileTranscriptionStage.Transcribing && p.Total is > 0
                ? 10 + 85.0 * p.Current / p.Total.Value
                : 20;
            progress?.Report(new AsrBatchProgress(p.Stage.ToString(), pct, Volatile.Read(ref count)));
        });

        var svc = new FileTranscriptionPreviewService();
        FileTranscriptionPreview preview = await svc.TranscribeOnlineAsync(
            mediaPath, online, null, options, segProgress, workProgress, cancellationToken).ConfigureAwait(false);

        List<AsrTranscriptSegment> finalList = preview.Segments.Select((s, idx) => new AsrTranscriptSegment(
            $"zip-{idx + 1}",
            Math.Max(0, s.StartSample * 1000 / 16_000),
            Math.Max(1, s.EndSample * 1000 / 16_000),
            glossary.Process(s.Text),
            IsFinal: true,
            Track: request.TrackName)).ToList();

        progress?.Report(new AsrBatchProgress("done", 100, finalList.Count, $"流式文件识别完成，共 {finalList.Count} 句。"));
        return finalList;
    }

    private sealed class ZipformerLiveChannelAdapter : ILiveAsrChannelSession
    {
        private readonly LiveAudioTranscriber _inner;
        private readonly Task<IReadOnlyList<AsrTranscriptSegment>> _completion;
        private readonly float[] _stereo48kScratch = new float[48_000 * 2];
        private long _lastEndSample48k;
        private int _disposed;

        public ZipformerLiveChannelAdapter(LiveAudioTranscriber inner, GlossaryPostProcessor glossary, string trackName)
        {
            _inner = inner;
            _completion = inner.Completion.ContinueWith<IReadOnlyList<AsrTranscriptSegment>>(t =>
            {
                LiveTranscriptionResult r = t.GetAwaiter().GetResult();
                return r.Segments.Select(u => new AsrTranscriptSegment(
                    $"zip-{u.Id}",
                    Math.Max(0, u.StartSample * 1000 / 48_000),
                    Math.Max(1, u.EndSample * 1000 / 48_000),
                    glossary.Process(u.Text),
                    u.Finalized,
                    Track: trackName)).ToArray();
            }, TaskScheduler.Default);
        }

        public AsrChannelKind Kind => AsrChannelKind.LocalStreamingWithReview;
        public Task<IReadOnlyList<AsrTranscriptSegment>> Completion => _completion;

        public ValueTask PushPcm16kAsync(ReadOnlyMemory<float> mono16kSamples, long startSample16k, CancellationToken cancellationToken = default)
        {
            if (mono16kSamples.IsEmpty) return ValueTask.CompletedTask;
            ReadOnlySpan<float> src = mono16kSamples.Span;
            int offset = 0;
            const int maxSrcChunk = 16_000;
            while (offset < src.Length)
            {
                int chunk = Math.Min(maxSrcChunk, src.Length - offset);
                int outFrames = chunk * 3;
                for (int i = 0; i < chunk; i++)
                {
                    float s0 = src[offset + i];
                    float s1 = (offset + i + 1 < src.Length) ? src[offset + i + 1] : s0;
                    for (int k = 0; k < 3; k++)
                    {
                        float v = s0 + (s1 - s0) * (k / 3f);
                        int dst = (i * 3 + k) * 2;
                        _stereo48kScratch[dst] = v;
                        _stereo48kScratch[dst + 1] = v;
                    }
                }
                long start48 = checked((startSample16k + offset) * 3);
                _inner.OnSamples(_stereo48kScratch.AsSpan(0, outFrames * 2), start48);
                _lastEndSample48k = checked(start48 + outFrames);
                offset += chunk;
            }
            return ValueTask.CompletedTask;
        }

        public ValueTask CompleteInputAsync(CancellationToken cancellationToken = default)
        {
            _inner.OnCompleted(_lastEndSample48k, null);
            return ValueTask.CompletedTask;
        }

        public void Cancel() => _inner.Cancel();

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _inner.Cancel();
            try { await _completion.ConfigureAwait(false); } catch { }
            _inner.Dispose();
        }
    }
}
