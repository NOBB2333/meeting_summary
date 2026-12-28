using System.Collections.Concurrent;
using System.Text;
using OpenCap.Core.Recording;
using OpenCap.Media;
using SherpaOnnx;

namespace OpenCap.Speech;

public sealed record LiveTranscriptionUpdate(long Id, long Revision, long StartSample, long EndSample,
    string Text, bool Finalized, string State, RecordedLiveReview? Review = null);
public sealed record LiveTranscriptionResult(string ModelId, string ModelSha256, IReadOnlyList<LiveTranscriptionUpdate> Segments,
    IReadOnlyList<AudioGapRange> Gaps, long GapCount, long MissingFrames, long DroppedFrames,
    long EndSample, bool Cancelled, string? Error, RecordedLiveReviewRun? ReviewRun = null,
    string RequestedMode = "online", string EffectiveMode = "online", RecordedLiveSentenceRun? SentenceRun = null,
    RecordedLiveOnlineRun? OnlineRun = null);

public interface ILiveTranscriptionSession : IRecordedAudioObserver, IDisposable
{
    Task<LiveTranscriptionResult> Completion { get; }
    RecordedLiveReviewRun? ReviewStatus => null;
    RecordedLiveSentenceRun? SentenceStatus => null;
    RecordedLiveOnlineRun? OnlineStatus => null;
    string? RecoveryModelId => null;
    string? RecoveryModelSha256 => null;
    IReadOnlyList<LiveTranscriptionUpdate> RecoverySnapshot => [];
    void Cancel();
}

public interface ILiveTranscriptionFactory
{
    Task<ILiveTranscriptionSession> CreateAsync(InstalledOnlineModel model, IProgress<LiveTranscriptionUpdate>? progress = null,
        CancellationToken cancellationToken = default);
    Task<ILiveTranscriptionSession> CreateConfiguredAsync(InstalledOnlineModel model, LiveTranscriptionOptions options,
        IProgress<LiveTranscriptionUpdate>? progress = null, CancellationToken cancellationToken = default)
        => options.Review is null && !options.PunctuationRequested && string.IsNullOrEmpty(options.Hotwords)
            ? CreateAsync(model, progress, cancellationToken)
            : Task.FromException<ILiveTranscriptionSession>(new NotSupportedException("实时识别服务不支持所选复核、标点或热词。"));
    Task<ILiveTranscriptionSession> CreateSentenceAsync(LiveSentenceOptions options,
        IProgress<LiveTranscriptionUpdate>? progress = null, CancellationToken cancellationToken = default)
        => Task.FromException<ILiveTranscriptionSession>(new NotSupportedException("实时识别服务不支持逐句模式。"));
}

public sealed class LiveTranscriptionFactory : ILiveTranscriptionFactory
{
    public async Task<ILiveTranscriptionSession> CreateAsync(InstalledOnlineModel model,
        IProgress<LiveTranscriptionUpdate>? progress = null, CancellationToken cancellationToken = default)
        => await LiveAudioTranscriber.CreateAsync(model, progress, cancellationToken).ConfigureAwait(false);
    public async Task<ILiveTranscriptionSession> CreateConfiguredAsync(InstalledOnlineModel model, LiveTranscriptionOptions options,
        IProgress<LiveTranscriptionUpdate>? progress = null, CancellationToken cancellationToken = default)
        => await LiveAudioTranscriber.CreateConfiguredAsync(model, options, progress, cancellationToken).ConfigureAwait(false);
    public async Task<ILiveTranscriptionSession> CreateSentenceAsync(LiveSentenceOptions options,
        IProgress<LiveTranscriptionUpdate>? progress = null, CancellationToken cancellationToken = default)
        => await LiveSentenceTranscriber.CreateAsync(options, progress, cancellationToken).ConfigureAwait(false);
}

/// <summary>
/// A bounded, independent Zipformer worker. Media recording never waits for recognition and
/// missing input is reported instead of being presented to the recognizer as captured silence.
/// Times are 48 kHz segment estimates, not word alignment.
/// </summary>
public sealed class LiveAudioTranscriber : ILiveTranscriptionSession
{
    private readonly OnlineModelIdentity _model;
    private readonly InstalledOnlineModel _installedModel;
    private readonly IProgress<LiveTranscriptionUpdate>? _progress;
    private readonly object _producerGate = new();
    private readonly BoundedPlanarAudioQueue _queue = new();
    private readonly float[] _left = new float[BoundedPlanarAudioQueue.MaximumFramesPerBlock];
    private readonly float[] _right = new float[BoundedPlanarAudioQueue.MaximumFramesPerBlock];
    private readonly TaskCompletionSource<LiveTranscriptionResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<long, LiveTranscriptionUpdate> _recoverySegments = new();
    private readonly ManagedOnlineRecognizer _recognizer;
    private readonly HotwordSelection _hotwords;
    private readonly bool _punctuationRequested;
    private readonly VerifiedOfflinePunctuationSession? _standalonePunctuation;
    private readonly CancellationTokenSource _punctuationCancellation = new();
    private readonly LiveReviewOptions? _reviewOptions;
    private readonly LiveSentenceReviewWorker? _reviewWorker;
    private readonly string? _reviewStartupError;
    private long _endSample = -1;
    private Exception? _recordingError;
    private int _completed;
    private int _cancelled;
    private int _workerFinished;

    private LiveAudioTranscriber(InstalledOnlineModel installedModel, OnlineModelIdentity model, ManagedOnlineRecognizer recognizer, IProgress<LiveTranscriptionUpdate>? progress,
        LiveReviewOptions? reviewOptions, LiveSentenceReviewWorker? reviewWorker, string? reviewStartupError,
        bool punctuationRequested, VerifiedOfflinePunctuationSession? standalonePunctuation, HotwordSelection hotwords)
    {
        _model = model;
        _installedModel = installedModel;
        _recognizer = recognizer;
        _hotwords = hotwords;
        _progress = progress;
        _reviewOptions = reviewOptions;
        _reviewWorker = reviewWorker;
        _reviewStartupError = reviewStartupError;
        _punctuationRequested = punctuationRequested;
        _standalonePunctuation = standalonePunctuation;
        try { _ = Task.Factory.StartNew(Consume, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default); }
        catch { _queue.Dispose(); _punctuationCancellation.Dispose(); _recognizer.Dispose(); _reviewWorker?.Cancel(); throw; }
    }

    public Task<LiveTranscriptionResult> Completion => _completion.Task;
    public string RecoveryModelId => _model.ModelId;
    public string RecoveryModelSha256 => _model.EncoderSha256;
    public IReadOnlyList<LiveTranscriptionUpdate> RecoverySnapshot => _recoverySegments.Values.OrderBy(segment => segment.Id).ToArray();
    public RecordedLiveOnlineRun OnlineStatus => new(_punctuationRequested,
        _standalonePunctuation is not null || _reviewWorker?.StreamingPunctuationEffective == "ct_transformer" ? "ct_transformer"
            : _punctuationRequested ? "unavailable" : "disabled",
        _standalonePunctuation is not null || _reviewWorker?.PunctuationModelSha256 is not null ? OfflinePunctuation.ModelHash : null, false,
        _hotwords.Requested, _hotwords.Accepted.ToArray(), _hotwords.Skipped);
    public RecordedLiveReviewRun? ReviewStatus
    {
        get
        {
            if (_reviewOptions is null) return null;
            OfflineModelIdentity? identity = _reviewWorker?.Identity;
            return new RecordedLiveReviewRun("online_with_review", _reviewWorker is null ? "online_only" : "online_with_review",
                identity?.ModelId, identity?.Sha256, identity?.TokensSha256, _reviewOptions.PunctuationRequested,
                _reviewWorker?.PunctuationEffective ?? (_reviewOptions.PunctuationRequested ? "unavailable" : "disabled"),
                _reviewWorker?.PunctuationModelSha256, null, null, null, false, _reviewStartupError,
                PcmQuotaBytes: _reviewOptions.EvidenceQuotaBytes,
                StreamingPunctuationEffective: OnlineStatus.PunctuationEffective,
                RequestedModelId: _reviewOptions.Model.Kind is { } requested ? InstalledOfflineModelCatalog.Describe(requested).ModelId : null,
                RequestedLanguage: _reviewOptions.Language,
                RecoveryPrefix: _reviewWorker is null ? null : Path.GetFileName(_reviewWorker.EvidencePath));
        }
    }

    public static async Task<LiveAudioTranscriber> CreateAsync(InstalledOnlineModel model,
        IProgress<LiveTranscriptionUpdate>? progress = null, CancellationToken cancellationToken = default)
        => await CreateConfiguredAsync(model, new LiveTranscriptionOptions(), progress, cancellationToken).ConfigureAwait(false);

    public static async Task<LiveAudioTranscriber> CreateConfiguredAsync(InstalledOnlineModel model, LiveTranscriptionOptions options,
        IProgress<LiveTranscriptionUpdate>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        return await Task.Run(() =>
        {
            OnlineModelIdentity identity = InstalledOnlineModelCatalog.Verify(model, cancellationToken);
            HotwordSelection hotwords = HotwordVocabulary.Read(identity, options.Hotwords, cancellationToken);
            ManagedOnlineRecognizer? recognizer = null;
            LiveSentenceReviewWorker? review = null;
            VerifiedOfflinePunctuationSession? standalone = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                recognizer = new ManagedOnlineRecognizer(identity, hotwords, rule3MinUtteranceLength: 18.0f);
                if (InstalledOnlineModelCatalog.Verify(model, cancellationToken) != identity)
                    throw new IOException("实时模型在加载期间发生变化。");
                bool punctuationRequested = options.PunctuationRequested || options.Review?.PunctuationRequested == true;
                InstalledPunctuationModel? punctuationModel = options.PunctuationModel ?? options.Review?.PunctuationModel;
                LiveReviewOptions? requestedReview = options.Review is null ? null : options.Review with
                { PunctuationRequested = punctuationRequested, PunctuationModel = punctuationModel,
                    StreamingModelId = identity.ModelId, StreamingModelSha256 = identity.EncoderSha256 };
                string? reviewError = null;
                if (requestedReview is { } requested)
                {
                    try { review = LiveSentenceReviewWorker.CreateAsync(requested, cancellationToken).GetAwaiter().GetResult(); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception error) { reviewError = error.Message; }
                }
                if (review is null && punctuationRequested && punctuationModel is not null)
                {
                    try { standalone = new VerifiedOfflinePunctuationSession(punctuationModel.Directory, cancellationToken); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception) { standalone = null; }
                }
                cancellationToken.ThrowIfCancellationRequested();
                var result = new LiveAudioTranscriber(model, identity, recognizer, progress, requestedReview, review, reviewError,
                    punctuationRequested, standalone, hotwords);
                recognizer = null;
                review = null;
                standalone = null;
                return result;
            }
            finally { standalone?.Dispose(); recognizer?.Dispose(); if (review is not null) { review.Cancel(); review.Dispose(); } }
        }, cancellationToken).ConfigureAwait(false);
    }

    public void OnSamples(ReadOnlySpan<float> interleaved, long startSample)
    {
        lock (_producerGate)
        {
            if (Volatile.Read(ref _completed) != 0 || Volatile.Read(ref _cancelled) != 0) return;
            if (interleaved.Length % 2 != 0) throw new ArgumentException("实时识别输入必须是双声道。", nameof(interleaved));
            int total = interleaved.Length / 2;
            for (int offset = 0; offset < total; offset += _left.Length)
            {
                int count = Math.Min(_left.Length, total - offset);
                try
                {
                    for (int i = 0; i < count; i++)
                    {
                        _left[i] = interleaved[2 * (offset + i)];
                        _right[i] = interleaved[2 * (offset + i) + 1];
                    }
                    _queue.Submit(_left.AsSpan(0, count), _right.AsSpan(0, count), checked(startSample + offset));
                }
                finally { Array.Clear(_left); Array.Clear(_right); }
            }
        }
    }

    // The next timestamp (or the final end) identifies the missing range without enqueuing synthetic audio.
    public void OnGap(long startSample, int frames) { }

    public void OnCompleted(long endSample, Exception? error)
    {
        lock (_producerGate)
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0) return;
            Interlocked.Exchange(ref _endSample, endSample);
            Volatile.Write(ref _recordingError, error);
            _queue.Complete();
        }
    }

    public void Cancel()
    {
        lock (_producerGate)
        {
            if (_workerFinished != 0 || Interlocked.Exchange(ref _cancelled, 1) != 0) return;
            _punctuationCancellation.Cancel();
            _reviewWorker?.Cancel();
            _queue.Complete();
        }
    }

    public void Dispose() => Cancel();

    private void Consume()
    {
        var segments = new List<LiveTranscriptionUpdate>();
        var gaps = new List<AudioGapRange>();
        long gapCount = 0, missing = 0, expected = 0, segmentStart = 0, nextId = 1, revision = 0, lastReported = -9600;
        string lastText = "";
        string? error = null;
        bool onlineModelVerified = false;
        bool punctuationFailed = false;
        StreamingPcmResampler? converter = null;
        float[] input = new float[BoundedPlanarAudioQueue.MaximumFramesPerBlock * 2];
        float[] output = new float[BoundedPlanarAudioQueue.MaximumFramesPerBlock + 512];
        float[] utterance = _reviewWorker is null ? [] : new float[LiveSentenceReviewWorker.MaximumSentenceSamples];
        int utteranceLength = 0;
        bool utteranceTooLong = false;
        var positions = new Dictionary<long, int>();
        RecordedLiveReviewRun? reviewRun = null;

        void AddReviewSamples(ReadOnlySpan<float> samples)
        {
            if (_reviewWorker is null || utteranceTooLong) return;
            if (samples.Length > utterance.Length - utteranceLength) { utteranceTooLong = true; return; }
            samples.CopyTo(utterance.AsSpan(utteranceLength));
            utteranceLength += samples.Length;
        }

        // Zipformer's OnlineRecognizer keeps ~350-450 ms of lookahead frames inside OnlineStream across Reset().
        // Keep a matching 400 ms (6,400 samples @ 16 kHz) handoff window so Pass 2 neither steals the opening
        // syllable of sentence B onto sentence A's tail nor drops sentence B's opening syllable on ClearUtterance()!
        const int EndpointLookaheadSamples = 6_400; // 400 ms @ 16 kHz

        void ClearUtterance(bool preserveLookahead = false)
        {
            if (preserveLookahead && _reviewWorker is not null && !utteranceTooLong && utteranceLength > EndpointLookaheadSamples)
            {
                int keep = EndpointLookaheadSamples;
                Buffer.BlockCopy(utterance, (utteranceLength - keep) * sizeof(float), utterance, 0, keep * sizeof(float));
                Array.Clear(utterance, keep, utteranceLength - keep);
                utteranceLength = keep;
                utteranceTooLong = false;
                return;
            }
            Array.Clear(utterance, 0, utteranceLength);
            utteranceLength = 0;
            utteranceTooLong = false;
        }

        void PollReviews()
        {
            if (_reviewWorker is null) return;
            while (_reviewWorker.TryTake(out LiveReviewOutcome? outcome))
            {
                if (outcome is null || !positions.TryGetValue(outcome.Id, out int index)) continue;
                LiveTranscriptionUpdate previous = segments[index];
                // An out-of-date response cannot replace a newer sentence or a user revision.
                if (previous.Revision != outcome.SourceRevision || previous.Review is not { State: "pending" } review) continue;
                bool candidate = outcome.Text is not null && Volatile.Read(ref _cancelled) == 0;
                var updatedReview = review with
                {
                    State = candidate ? "pending_verification" : "failed", RevisedText = candidate ? outcome.Text : null,
                    Reason = candidate ? null : outcome.Error ?? "复核已取消", PcmOffsetBytes = outcome.OffsetBytes,
                    PcmSamples = outcome.Samples, PcmSha256 = outcome.PcmSha256,
                    QueueMilliseconds = outcome.QueueMilliseconds, ProcessingMilliseconds = outcome.ProcessingMilliseconds,
                    PcmFileName = outcome.PcmFileName
                };
                var next = previous with { Revision = checked(previous.Revision + 1), Review = updatedReview,
                    Text = candidate ? outcome.Text! : review.OriginalText,
                    State = candidate ? "二遍候选，待核验模型和录音" : "复核未完成，保留实时原稿" };
                segments[index] = next;
                _recoverySegments[next.Id] = next;
                _progress?.Report(next);
            }
        }

        void CompleteReviews()
        {
            if (_reviewOptions is null) return;
            LiveReviewFinalization? final = null;
            if (_reviewWorker is not null)
            {
                _reviewWorker.Complete();
                final = _reviewWorker.Completion.GetAwaiter().GetResult();
                PollReviews();
            }
            bool verified = final?.Verified == true && Volatile.Read(ref _cancelled) == 0;
            for (int i = 0; i < segments.Count; i++)
            {
                LiveTranscriptionUpdate previous = segments[i];
                if (previous.Review is not { } review || review.State is not ("pending" or "pending_verification")) continue;
                bool candidate = verified && review.State == "pending_verification" && !string.IsNullOrWhiteSpace(review.RevisedText);
                var next = previous with
                {
                    Revision = checked(previous.Revision + 1),
                    Text = candidate ? review.RevisedText! : review.OriginalText,
                    State = candidate ? "二遍候选，待核验录音来源" : "复核未完成，保留实时原稿",
                    Review = review with { State = candidate ? "pending_source" : "failed",
                        Reason = candidate ? null : final?.Error ?? _reviewStartupError ?? "复核未完成" }
                };
                segments[i] = next;
                _recoverySegments[next.Id] = next;
                _progress?.Report(next);
            }
            OfflineModelIdentity? identity = _reviewWorker?.Identity;
            reviewRun = new RecordedLiveReviewRun("online_with_review", _reviewWorker is null ? "online_only" : "online_with_review",
                identity?.ModelId, identity?.Sha256, identity?.TokensSha256, _reviewOptions.PunctuationRequested,
                _reviewWorker?.PunctuationEffective ?? (_reviewOptions.PunctuationRequested ? "unavailable" : "disabled"),
                _reviewWorker?.PunctuationModelSha256, final?.PcmFiles.FirstOrDefault()?.FileName,
                final?.PcmFiles.FirstOrDefault()?.Sha256, final?.PcmFiles.FirstOrDefault()?.SizeBytes, verified,
                final?.Error ?? _reviewStartupError, final?.PcmFiles, _reviewOptions.EvidenceQuotaBytes,
                punctuationFailed ? "partial_failed" : OnlineStatus.PunctuationEffective, final?.RecoveryJournal,
                RequestedModelId: _reviewOptions.Model.Kind is { } requested ? InstalledOfflineModelCatalog.Describe(requested).ModelId : null,
                RequestedLanguage: _reviewOptions.Language,
                RecoveryPrefix: _reviewWorker is null ? null : Path.GetFileName(_reviewWorker.EvidencePath));
            _reviewWorker?.Dispose();
        }

        void Report(bool finalized, string state, bool trimEndpointLookahead = false)
        {
            string text = _recognizer.Text.Trim();
            if (string.IsNullOrEmpty(text)) return;
            if (finalized && _punctuationRequested)
            {
                try
                {
                    if (_reviewWorker is not null) text = _reviewWorker.PunctuateOnline(text);
                    else if (_standalonePunctuation is not null)
                    {
                        string restored = _standalonePunctuation.Restore(text, _punctuationCancellation.Token);
                        _standalonePunctuation.VerifyUnchanged(_punctuationCancellation.Token);
                        text = restored;
                    }
                }
                catch (Exception) { punctuationFailed = true; }
            }
            if (!finalized && state != "输入中断" && text == lastText) return;
            lastText = text;
            long reportedEnd = Math.Max(segmentStart, trimEndpointLookahead
                ? Math.Max(segmentStart, expected - (long)EndpointLookaheadSamples * 3)
                : expected);
            var update = new LiveTranscriptionUpdate(nextId, ++revision, segmentStart, reportedEnd, text, finalized, state);
            if ((finalized || state == "输入中断") && _reviewOptions is not null)
            {
                OfflineModelIdentity? identity = _reviewWorker?.Identity;
                string? reason = !finalized ? "输入中断，句段未复核" : _reviewStartupError
                    ?? (utteranceTooLong ? "句段超过 30 秒" : utteranceLength == 0 ? "无可核验的 PCM" : null);
                var review = new RecordedLiveReview("deferred", text, null, identity?.ModelId ?? "",
                    identity?.Sha256 ?? "", identity?.TokensSha256 ?? "", reason, null, null, null, null, null);
                if (reason is null && _reviewWorker is not null)
                {
                    int submitLen = trimEndpointLookahead && utteranceLength > EndpointLookaheadSamples + 4_800
                        ? utteranceLength - EndpointLookaheadSamples
                        : utteranceLength;
                    float[] pcm = utterance.AsSpan(0, submitLen).ToArray();
                    if (_reviewWorker.TrySubmit(update, pcm))
                    {
                        review = review with { State = "pending" };
                        update = update with { State = "实时定稿，二遍复核中" };
                    }
                    else { Array.Clear(pcm); review = review with { Reason = "复核队列已满或已关闭" }; }
                }
                update = update with { Review = review };
            }
            if (finalized || state == "输入中断")
            {
                positions[update.Id] = segments.Count;
                segments.Add(update); nextId++; revision = 0; lastText = "";
            }
            _recoverySegments[update.Id] = update;
            _progress?.Report(update);
        }

        void DecodeAvailable()
        {
            _recognizer.DecodeReady();
            bool endpoint = _recognizer.IsEndpoint;
            if (endpoint || expected - lastReported >= 4_800)
            {
                Report(endpoint, endpoint ? "实时定稿，未经过会后复核" : "实时识别中", trimEndpointLookahead: endpoint);
                lastReported = expected;
            }
            if (endpoint)
            {
                _recognizer.Reset();
                long carry48k = Math.Min((long)EndpointLookaheadSamples * 3, Math.Max(0, expected - segmentStart));
                segmentStart = Math.Max(0, expected - carry48k);
                lastText = "";
                ClearUtterance(preserveLookahead: true);
            }
        }

        void FinishEpoch(bool complete)
        {
            if (converter is null) return;
            int count;
            while ((count = converter.Flush(output)) > 0) { AddReviewSamples(output.AsSpan(0, count)); _recognizer.Accept(output.AsSpan(0, count)); DecodeAvailable(); }
            _recognizer.FinishInput();
            _recognizer.DecodeReady();
            Report(complete, complete ? "实时定稿，未经过会后复核" : "输入中断");
            converter.Dispose();
            converter = null;
            _recognizer.NewStream();
            segmentStart = expected;
            lastText = "";
            ClearUtterance();
        }

        void AddGap(long start, long end)
        {
            if (end <= start) return;
            missing = checked(missing + end - start);
            gapCount++;
            if (gaps.Count < 64) gaps.Add(new AudioGapRange(start, end));
        }

        try
        {
            _queue.Consume((left, right, start) =>
            {
                if (Volatile.Read(ref _cancelled) != 0) throw new OperationCanceledException();
                if (start > expected)
                {
                    long gapFrames = start - expected;
                    // Absorb sub-second clock jitter / AEC framing drift with silence so streaming
                    // sentences and 2nd-pass flagship review stay continuous instead of aborting.
                    if (gapFrames <= 48_000)
                    {
                        converter ??= new StreamingPcmResampler(48_000, 2, 16_000, 1);
                        long remaining = gapFrames;
                        while (remaining > 0)
                        {
                            int chunk = (int)Math.Min(BoundedPlanarAudioQueue.MaximumFramesPerBlock, remaining);
                            Array.Clear(input, 0, chunk * 2);
                            int padProduced = converter.Convert(input.AsSpan(0, chunk * 2), output);
                            if (padProduced > 0)
                            {
                                AddReviewSamples(output.AsSpan(0, padProduced));
                                _recognizer.Accept(output.AsSpan(0, padProduced));
                                Array.Clear(output, 0, padProduced);
                            }
                            expected = checked(expected + chunk);
                            remaining -= chunk;
                        }
                        DecodeAvailable();
                    }
                    else
                    {
                        FinishEpoch(false);
                        AddGap(expected, start);
                        expected = start;
                        segmentStart = start;
                    }
                }
                int skip = (int)Math.Min(left.Length, Math.Max(0, expected - start));
                if (skip == left.Length) return;
                converter ??= new StreamingPcmResampler(48_000, 2, 16_000, 1);
                int frames = left.Length - skip;
                for (int i = 0; i < frames; i++)
                {
                    input[2 * i] = left.Span[i + skip];
                    input[2 * i + 1] = right.Span[i + skip];
                }
                int produced = converter.Convert(input.AsSpan(0, frames * 2), output);
                expected = checked(expected + frames);
                if (produced > 0) { AddReviewSamples(output.AsSpan(0, produced)); _recognizer.Accept(output.AsSpan(0, produced)); }
                DecodeAvailable();
                PollReviews();
                Array.Clear(input, 0, frames * 2);
                Array.Clear(output, 0, produced);
            }, onIdle: PollReviews);
            if (Volatile.Read(ref _cancelled) != 0) throw new OperationCanceledException();
            long end = Interlocked.Read(ref _endSample);
            Exception? recordingError = Volatile.Read(ref _recordingError);
            bool complete = recordingError is null && end >= expected;
            FinishEpoch(complete && end == expected);
            if (end > expected) { AddGap(expected, end); expected = end; }
            if (recordingError is not null) error = "实时识别输入未能完整核验：" + recordingError.Message;
            else if (end < 0 || end < expected) error = "实时识别的结束时间未确认。";
            // The recognizer loads four separate files. Recheck all of them after the
            // last inference, as the offline sentence and review workers do, so an
            // altered decoder/joiner/tokens file cannot leave a complete transcript.
            if (InstalledOnlineModelCatalog.Verify(_installedModel, _punctuationCancellation.Token) != _model)
                throw new IOException("实时识别模型在使用期间发生变化。");
            onlineModelVerified = true;
        }
        catch (OperationCanceledException) { error = "实时识别已取消；已录制的媒体不受影响。"; }
        catch (Exception failure) { error = "实时识别失败：" + failure.Message; }
        finally
        {
            if (!string.IsNullOrWhiteSpace(lastText))
            {
                var last = new LiveTranscriptionUpdate(nextId, ++revision, segmentStart, Math.Max(segmentStart, expected), lastText, false, "任务未完成");
                segments.Add(last); _recoverySegments[last.Id] = last;
            }
            // The recorder may have finished while recognition was cancelled or failed.
            // Keep the unprocessed tail visible as a gap instead of claiming it was observed.
            long completedEnd = Interlocked.Read(ref _endSample);
            if (completedEnd > expected)
            {
                AddGap(expected, completedEnd);
                expected = completedEnd;
            }
            try { CompleteReviews(); }
            catch (Exception failure)
            {
                error ??= "二遍复核收尾失败：" + failure.Message;
                _reviewWorker?.Cancel();
            }
            if (!onlineModelVerified)
            {
                for (int i = 0; i < segments.Count; i++)
                {
                    LiveTranscriptionUpdate old = segments[i];
                    var revised = old with { Revision = checked(old.Revision + 1), Finalized = false,
                        State = "模型或识别未完整核验" };
                    segments[i] = revised;
                    _recoverySegments[revised.Id] = revised;
                    try { _progress?.Report(revised); } catch (Exception) { }
                }
            }
            bool punctuationVerified = false;
            if (_standalonePunctuation is not null)
            {
                try { _standalonePunctuation.VerifyUnchanged(_punctuationCancellation.Token); punctuationVerified = true; }
                catch (Exception) { punctuationFailed = true; }
                try { _standalonePunctuation.Dispose(); } catch (Exception) { punctuationFailed = true; }
            }
            else if (_reviewWorker?.PunctuationModelSha256 is not null) punctuationVerified = reviewRun?.FilesVerifiedAfterUse == true;
            RecordedLiveOnlineRun initialOnline = OnlineStatus;
            var onlineRun = initialOnline with
            {
                PunctuationEffective = punctuationFailed ? "partial_failed" : initialOnline.PunctuationEffective,
                FilesVerifiedAfterUse = punctuationVerified
            };
            try { converter?.Dispose(); } catch (Exception) { }
            try { _recognizer.Dispose(); } catch (Exception) { }
            long dropped;
            lock (_producerGate)
            {
                Volatile.Write(ref _completed, 1);
                _workerFinished = 1;
                dropped = _queue.DroppedFrames;
                try { _queue.Dispose(); } catch (Exception) { }
                _punctuationCancellation.Dispose();
                Array.Clear(_left);
                Array.Clear(_right);
            }
            Array.Clear(input);
            Array.Clear(output);
            Array.Clear(utterance);
            _completion.TrySetResult(new LiveTranscriptionResult(_model.ModelId, _model.EncoderSha256, segments.ToArray(), gaps.ToArray(), gapCount,
                missing, dropped, expected, Volatile.Read(ref _cancelled) != 0, error, reviewRun, OnlineRun: onlineRun));
        }
    }
}

internal sealed class ManagedOnlineRecognizer : IDisposable
{
    private readonly OnlineRecognizer _recognizer;
    private OnlineStream? _stream;
    private readonly string? _hotwordsTempFile;
    private bool _disposed;

    public ManagedOnlineRecognizer(
        OnlineModelIdentity model,
        HotwordSelection hotwords,
        float rule3MinUtteranceLength = 18.0f,
        int numThreads = 2,
        bool createDefaultStream = true)
    {
        var config = new OnlineRecognizerConfig();
        config.FeatConfig.SampleRate = 16_000;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.Transducer.Encoder = model.Encoder;
        config.ModelConfig.Transducer.Decoder = model.Decoder;
        config.ModelConfig.Transducer.Joiner = model.Joiner;
        config.ModelConfig.Tokens = model.Tokens;
        config.ModelConfig.Provider = "cpu";
        config.ModelConfig.NumThreads = Math.Clamp(numThreads, 1, 4);
        config.DecodingMethod = "modified_beam_search";
        config.MaxActivePaths = 4;
        config.ModelConfig.ModelingUnit = "cjkchar";
        config.HotwordsScore = 3.0f;
        config.EnableEndpoint = 1;
        config.Rule1MinTrailingSilence = 2.4f;
        config.Rule2MinTrailingSilence = 0.8f;
        config.Rule3MinUtteranceLength = rule3MinUtteranceLength;

        if (hotwords.Accepted.Length > 0)
        {
            string lines = hotwords.FileLines;
            if (OperatingSystem.IsWindows() && TryWriteAsciiTempHotwordsFile(lines, out string? tempPath))
            {
                _hotwordsTempFile = tempPath;
                config.HotwordsFile = tempPath;
            }
            else
            {
                config.HotwordsBuf = lines;
                config.HotwordsBufSize = Encoding.UTF8.GetByteCount(lines);
            }
        }

        try
        {
            _recognizer = new OnlineRecognizer(config);
            if (createDefaultStream) NewStream();
        }
        catch
        {
            CleanupTempHotwordsFile();
            throw;
        }
    }

    public bool IsEndpoint
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _stream is not null && _recognizer.IsEndpoint(_stream);
        }
    }

    public string Text
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_stream is null) throw new InvalidOperationException("实时识别流尚未初始化。");
            OnlineRecognizerResult result = _recognizer.GetResult(_stream);
            string text = result.Text ?? "";
            if (text.Length > 100_000) throw new InvalidDataException("实时识别单句过长。");
            return text;
        }
    }

    public void Accept(ReadOnlySpan<float> samples)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_stream is null || samples.IsEmpty) return;
        NativeOnlineStream.AcceptWaveformSpan(_stream, samples, 16_000);
    }

    internal OnlineStream CreateDetachedStream()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        OnlineStream stream = _recognizer.CreateStream();
        if (stream.Handle == IntPtr.Zero)
        {
            stream.Dispose();
            throw new InvalidOperationException("无法创建实时识别流。");
        }
        return stream;
    }

    internal bool IsReady(OnlineStream stream)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _recognizer.IsReady(stream);
    }

    internal bool IsStreamEndpoint(OnlineStream stream)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _recognizer.IsEndpoint(stream);
    }

    internal string GetText(OnlineStream stream)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        OnlineRecognizerResult result = _recognizer.GetResult(stream);
        string text = result.Text ?? "";
        if (text.Length > 100_000) throw new InvalidDataException("实时识别单句过长。");
        return text;
    }

    internal void Accept(OnlineStream stream, ReadOnlySpan<float> samples)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (samples.IsEmpty) return;
        NativeOnlineStream.AcceptWaveformSpan(stream, samples, 16_000);
    }

    internal void Decode(OnlineStream stream)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _recognizer.Decode(stream);
    }

    internal void Reset(OnlineStream stream)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _recognizer.Reset(stream);
    }

    internal void FinishInput(OnlineStream stream)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        stream.InputFinished();
    }

    public void DecodeReady()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_stream is null) return;
        int count = 0;
        while (_recognizer.IsReady(_stream))
        {
            if (++count > 4096) throw new InvalidDataException("实时识别器未能排空输入。");
            _recognizer.Decode(_stream);
        }
    }

    public void Reset()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_stream is not null) _recognizer.Reset(_stream);
    }

    public void FinishInput()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _stream?.InputFinished();
    }

    public void NewStream()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _stream?.Dispose();
        _stream = _recognizer.CreateStream();
        if (_stream.Handle == IntPtr.Zero)
        {
            _stream.Dispose();
            _stream = null;
            throw new InvalidOperationException("无法创建实时识别流。");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stream?.Dispose();
        _stream = null;
        _recognizer.Dispose();
        CleanupTempHotwordsFile();
    }

    private void CleanupTempHotwordsFile()
    {
        if (string.IsNullOrEmpty(_hotwordsTempFile)) return;
        try { if (File.Exists(_hotwordsTempFile)) File.Delete(_hotwordsTempFile); }
        catch { }
    }

    private static bool TryWriteAsciiTempHotwordsFile(string content, out string? path)
    {
        path = null;
        try
        {
            string candidate = Path.Combine(Path.GetTempPath(), $"opencap_hw_{Guid.NewGuid():N}.txt");
            if (!candidate.All(char.IsAscii)) return false;
            File.WriteAllText(candidate, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            path = candidate;
            return true;
        }
        catch { return false; }
    }
}
