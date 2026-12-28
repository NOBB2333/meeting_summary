using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using OpenCap.Core.Recording;
using OpenCap.Media;
using SherpaOnnx;

namespace OpenCap.Speech;

/// <summary>NativeAOT-safe thin C API binding avoiding per-packet float[] allocations in <see cref="OnlineStream"/>.</summary>
internal static unsafe partial class NativeOnlineStream
{
    [LibraryImport("sherpa-onnx-c-api", EntryPoint = "SherpaOnnxOnlineStreamAcceptWaveform")]
    private static partial void AcceptWaveformNative(IntPtr stream, int sampleRate, float* samples, int n);

    internal static void AcceptWaveformSpan(OnlineStream stream, ReadOnlySpan<float> samples, int sampleRate = 16_000)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (samples.IsEmpty) return;
        IntPtr handle = stream.Handle;
        if (handle == IntPtr.Zero)
            throw new ObjectDisposedException(nameof(OnlineStream));
        fixed (float* ptr = samples)
        {
            AcceptWaveformNative(handle, sampleRate, ptr, samples.Length);
        }
        GC.KeepAlive(stream);
    }
}

public sealed record SharedOnlineSchedulerOptions(
    InstalledOnlineModel Model,
    string Hotwords = "",
    float Rule3MinUtteranceLength = 18.0f,
    int NumThreads = 1,
    int MaxPendingBlocksPerTrack = 64);

public sealed record SharedOnlineSchedulerMetrics(
    string ModelId,
    int NumThreads,
    int ActiveTracks,
    long DecodeSteps,
    long SubmittedSamples16k,
    long DroppedFrames48k,
    long QueueWakeups);

public sealed record AggregateReviewMetrics(
    long Submitted,
    long Completed,
    long Failed,
    long Cancelled,
    long Dropped,
    long TotalQueueMs,
    long TotalProcessMs);

internal interface IOnlineStreamHandle : IDisposable
{
    bool IsReady { get; }
    bool IsEndpoint { get; }
    string Text { get; }
    void Accept(ReadOnlySpan<float> samples16k);
    void Decode();
    void Reset();
    void FinishInput();
}

internal interface ISharedOnlineEngine : IDisposable
{
    IOnlineStreamHandle CreateStream();
}

internal sealed class ManagedSharedOnlineEngine(ManagedOnlineRecognizer recognizer) : ISharedOnlineEngine
{
    private sealed class StreamHandle(ManagedOnlineRecognizer owner, OnlineStream inner) : IOnlineStreamHandle
    {
        private OnlineStream? _inner = inner;

        public bool IsReady => _inner is not null && owner.IsReady(_inner);
        public bool IsEndpoint => _inner is not null && owner.IsStreamEndpoint(_inner);
        public string Text => _inner is null ? "" : owner.GetText(_inner);

        public void Accept(ReadOnlySpan<float> samples16k)
        {
            if (_inner is null || samples16k.IsEmpty) return;
            owner.Accept(_inner, samples16k);
        }

        public void Decode()
        {
            if (_inner is not null) owner.Decode(_inner);
        }

        public void Reset()
        {
            if (_inner is not null) owner.Reset(_inner);
        }

        public void FinishInput()
        {
            if (_inner is not null) owner.FinishInput(_inner);
        }

        public void Dispose()
        {
            OnlineStream? old = Interlocked.Exchange(ref _inner, null);
            old?.Dispose();
        }
    }

    public IOnlineStreamHandle CreateStream() => new StreamHandle(recognizer, recognizer.CreateDetachedStream());
    public void Dispose() => recognizer.Dispose();
}

/// <summary>
/// Single shared <see cref="ManagedOnlineRecognizer"/> serving BOTH System and Microphone tracks
/// with independent <see cref="OnlineStream"/> states on ONE dedicated worker thread.
/// Invariants:
///   - ALL native operations (CreateStream, Accept, Decode, IsEndpoint, Reset, Dispose) run EXCLUSIVELY on the worker thread.
///   - Dispose() never destroys native handles cross-thread after a Wait timeout.
///   - Track decoding drains IsReady immediately after each accepted block (exact endpoint semantics) with fair round-robin turns.
///   - Pass-2 review completion and end-of-use model verification run asynchronously OFF the decode worker thread.
/// </summary>
public sealed class SharedOnlineInferenceScheduler : IDisposable
{
    private sealed class MonoPcmBlock(int capacity)
    {
        public float[] Data { get; } = new float[capacity];
        public int Count { get; set; }
        public long StartSample48k { get; set; }
        public bool IsMono16k { get; set; }
    }

    private sealed class PendingRegistration(
        string trackName,
        IProgress<LiveTranscriptionUpdate>? progress,
        LiveReviewOptions? reviewOptions,
        LiveSentenceReviewWorker? reviewWorker,
        string? reviewStartupError,
        bool punctuationRequested,
        VerifiedOfflinePunctuationSession? standalonePunctuation,
        TaskCompletionSource<ILiveTranscriptionSession> completion)
    {
        public string TrackName { get; } = trackName;
        public IProgress<LiveTranscriptionUpdate>? Progress { get; } = progress;
        public LiveReviewOptions? ReviewOptions { get; } = reviewOptions;
        public LiveSentenceReviewWorker? ReviewWorker { get; } = reviewWorker;
        public string? ReviewStartupError { get; } = reviewStartupError;
        public bool PunctuationRequested { get; } = punctuationRequested;
        public VerifiedOfflinePunctuationSession? StandalonePunctuation { get; } = standalonePunctuation;
        public TaskCompletionSource<ILiveTranscriptionSession> Completion { get; } = completion;
        public bool Claimed;
    }

    private sealed class TrackContext : ILiveTranscriptionSession, IMono16kAudioObserver
    {
        private const int EndpointLookaheadSamples = 6_400; // 400 ms @ 16 kHz
        private const int MaxBlockFrames48k = BoundedPlanarAudioQueue.MaximumFramesPerBlock;

        private readonly SharedOnlineInferenceScheduler _scheduler;
        private readonly string _trackName;
        private readonly IProgress<LiveTranscriptionUpdate>? _progress;
        private readonly bool _punctuationRequested;
        private readonly VerifiedOfflinePunctuationSession? _standalonePunctuation;
        private readonly CancellationTokenSource _punctuationCancellation = new();
        private readonly LiveReviewOptions? _reviewOptions;
        private readonly LiveSentenceReviewWorker? _reviewWorker;
        private readonly string? _reviewStartupError;
        private readonly object _producerGate = new();
        private readonly Queue<MonoPcmBlock> _freeBlocks = new();
        private readonly Queue<MonoPcmBlock> _pendingBlocks = new();
        private readonly int _maxPendingBlocks;
        private readonly float[] _interleavedScratch = new float[MaxBlockFrames48k * 2];
        private readonly float[] _resampleScratch = new float[MaxBlockFrames48k + 512];
        private readonly float[] _utterance;
        private readonly List<LiveTranscriptionUpdate> _segments = [];
        private readonly List<AudioGapRange> _gaps = [];
        private readonly Dictionary<long, int> _positions = new();
        private readonly ConcurrentDictionary<long, LiveTranscriptionUpdate> _recoverySegments = new();
        private readonly TaskCompletionSource<LiveTranscriptionResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Owned strictly by the scheduler worker thread until Detached = 1.
        private IOnlineStreamHandle? _stream;
        private StreamingPcmResampler? _converter;
        private long _gapCount, _missing, _expected, _segmentStart, _nextId = 1, _revision, _lastReported = -9600;
        private long _droppedFrames48k, _submittedSamples16k, _decodeSteps;
        private long _endSample = -1;
        private string _lastText = "";
        private string? _error;
        private bool _punctuationFailed;
        private bool _detached;
        private int _utteranceLength;
        private bool _utteranceTooLong;
        private Exception? _recordingError;
        private int _completed;
        private int _cancelled;
        private int _finalizerStarted;

        public TrackContext(
            SharedOnlineInferenceScheduler scheduler,
            string trackName,
            IOnlineStreamHandle stream,
            IProgress<LiveTranscriptionUpdate>? progress,
            LiveReviewOptions? reviewOptions,
            LiveSentenceReviewWorker? reviewWorker,
            string? reviewStartupError,
            bool punctuationRequested,
            VerifiedOfflinePunctuationSession? standalonePunctuation,
            int maxPendingBlocks)
        {
            _scheduler = scheduler;
            _trackName = trackName;
            _stream = stream;
            _progress = progress;
            _reviewOptions = reviewOptions;
            _reviewWorker = reviewWorker;
            _reviewStartupError = reviewStartupError;
            _punctuationRequested = punctuationRequested;
            _standalonePunctuation = standalonePunctuation;
            _maxPendingBlocks = Math.Clamp(maxPendingBlocks, 8, 128);
            _utterance = reviewWorker is null ? [] : new float[LiveSentenceReviewWorker.MaximumSentenceSamples];
            for (int i = 0; i < Math.Min(8, _maxPendingBlocks); i++)
                _freeBlocks.Enqueue(new MonoPcmBlock(MaxBlockFrames48k * 2));
        }

        public bool IsDetached => Volatile.Read(ref _detached);
        public long DroppedFrames48k => Interlocked.Read(ref _droppedFrames48k);
        public long SubmittedSamples16k => Interlocked.Read(ref _submittedSamples16k);
        public long DecodeSteps => Interlocked.Read(ref _decodeSteps);
        public LiveSentenceReviewWorker? ReviewWorker => _reviewWorker;
        public Task<LiveTranscriptionResult> Completion => _completion.Task;
        public string RecoveryModelId => _scheduler.Identity.ModelId;
        public string RecoveryModelSha256 => _scheduler.Identity.EncoderSha256;
        public IReadOnlyList<LiveTranscriptionUpdate> RecoverySnapshot => _recoverySegments.Values.OrderBy(s => s.Id).ToArray();

        public RecordedLiveOnlineRun OnlineStatus => new(
            _punctuationRequested,
            _standalonePunctuation is not null || _reviewWorker?.StreamingPunctuationEffective == "ct_transformer"
                ? "ct_transformer"
                : _punctuationRequested ? "unavailable" : "disabled",
            _standalonePunctuation is not null || _reviewWorker?.PunctuationModelSha256 is not null
                ? OfflinePunctuation.ModelHash : null,
            false,
            _scheduler._hotwords.Requested,
            _scheduler._hotwords.Accepted.ToArray(),
            _scheduler._hotwords.Skipped);

        public RecordedLiveReviewRun? ReviewStatus
        {
            get
            {
                if (_reviewOptions is null) return null;
                OfflineModelIdentity? identity = _reviewWorker?.Identity;
                return new RecordedLiveReviewRun(
                    "online_with_review",
                    _reviewWorker is null ? "online_only" : "online_with_review",
                    identity?.ModelId, identity?.Sha256, identity?.TokensSha256,
                    _reviewOptions.PunctuationRequested,
                    _reviewWorker?.PunctuationEffective ?? (_reviewOptions.PunctuationRequested ? "unavailable" : "disabled"),
                    _reviewWorker?.PunctuationModelSha256,
                    null, null, null, false, _reviewStartupError,
                    PcmQuotaBytes: _reviewOptions.EvidenceQuotaBytes,
                    StreamingPunctuationEffective: OnlineStatus.PunctuationEffective,
                    RequestedModelId: _reviewOptions.Model.Kind is { } requested
                        ? InstalledOfflineModelCatalog.Describe(requested).ModelId : null,
                    RequestedLanguage: _reviewOptions.Language,
                    RecoveryPrefix: _reviewWorker is null ? null : Path.GetFileName(_reviewWorker.EvidencePath));
            }
        }

        public void OnSamples(ReadOnlySpan<float> interleaved, long startSample)
        {
            if (interleaved.IsEmpty) return;
            if ((interleaved.Length & 1) != 0)
                throw new ArgumentException($"轨道 {_trackName} 实时识别输入必须是双声道。", nameof(interleaved));

            int totalFrames = interleaved.Length / 2;
            bool woke = false;
            lock (_producerGate)
            {
                if (_completed != 0 || _cancelled != 0 || IsDetached) return;
                for (int offset = 0; offset < totalFrames; offset += MaxBlockFrames48k)
                {
                    int frames = Math.Min(MaxBlockFrames48k, totalFrames - offset);
                    if (_pendingBlocks.Count >= _maxPendingBlocks)
                    {
                        Interlocked.Add(ref _droppedFrames48k, frames);
                        continue;
                    }
                    MonoPcmBlock block = _freeBlocks.Count > 0
                        ? _freeBlocks.Dequeue()
                        : new MonoPcmBlock(MaxBlockFrames48k * 2);
                    int floatCount = frames * 2;
                    interleaved.Slice(offset * 2, floatCount).CopyTo(block.Data.AsSpan(0, floatCount));
                    block.Count = floatCount;
                    block.StartSample48k = checked(startSample + offset);
                    block.IsMono16k = false;
                    _pendingBlocks.Enqueue(block);
                    woke = true;
                }
            }
            if (woke) _scheduler.SignalWork();
        }

        public void OnMono16kSamples(ReadOnlySpan<float> mono16k, long startSample16k)
        {
            if (mono16k.IsEmpty) return;

            int totalSamples = mono16k.Length;
            bool woke = false;
            lock (_producerGate)
            {
                if (_completed != 0 || _cancelled != 0 || IsDetached) return;
                for (int offset = 0; offset < totalSamples; offset += MaxBlockFrames48k)
                {
                    int count = Math.Min(MaxBlockFrames48k, totalSamples - offset);
                    if (_pendingBlocks.Count >= _maxPendingBlocks)
                    {
                        Interlocked.Add(ref _droppedFrames48k, (long)count * 3);
                        continue;
                    }
                    MonoPcmBlock block = _freeBlocks.Count > 0
                        ? _freeBlocks.Dequeue()
                        : new MonoPcmBlock(MaxBlockFrames48k * 2);
                    mono16k.Slice(offset, count).CopyTo(block.Data.AsSpan(0, count));
                    block.Count = count;
                    block.StartSample48k = checked((startSample16k + offset) * 3);
                    block.IsMono16k = true;
                    _pendingBlocks.Enqueue(block);
                    woke = true;
                }
            }
            if (woke) _scheduler.SignalWork();
        }

        public void OnGap(long startSample, int frames) { }

        public void OnCompleted(long endSample, Exception? error)
        {
            lock (_producerGate)
            {
                if (Interlocked.Exchange(ref _completed, 1) != 0) return;
                Interlocked.Exchange(ref _endSample, endSample);
                Volatile.Write(ref _recordingError, error);
            }
            _scheduler.SignalWork();
        }

        public void Cancel()
        {
            lock (_producerGate)
            {
                if (Interlocked.Exchange(ref _cancelled, 1) != 0) return;
                try { _punctuationCancellation.Cancel(); } catch (ObjectDisposedException) { }
                _reviewWorker?.Cancel();
            }
            _scheduler.SignalWork();
        }

        public void Dispose() => Cancel();

        /// <summary>
        /// Runs exclusively on the scheduler worker thread. Processes at most one pending block
        /// (draining all ready decode steps immediately for exact endpoint semantics), and hands off
        /// review finalization + model integrity verification asynchronously when done.
        /// </summary>
        public bool StepOnWorker()
        {
            if (_detached) return false;

            if (Volatile.Read(ref _cancelled) != 0)
            {
                _error = "实时识别已取消；已录制的媒体不受影响。";
                DetachAndFinalizeAsync(cancelled: true);
                return false;
            }

            PollReviews();

            MonoPcmBlock? block = null;
            bool isCompleted;
            lock (_producerGate)
            {
                if (_pendingBlocks.Count > 0)
                    block = _pendingBlocks.Dequeue();
                isCompleted = _completed != 0;
            }

            bool didWork = false;
            try
            {
                if (block is not null)
                {
                    didWork = true;
                    try { IngestBlock(block); }
                    finally
                    {
                        Array.Clear(block.Data, 0, block.Count);
                        block.Count = 0;
                        block.IsMono16k = false;
                        lock (_producerGate)
                        {
                            // Keep free pool up to queue capacity so steady high-water bursts avoid reallocation.
                            if (_freeBlocks.Count < _maxPendingBlocks) _freeBlocks.Enqueue(block);
                        }
                    }
                }
                else if (_stream is not null && _stream.IsReady)
                {
                    didWork = true;
                    DrainReady();
                }

                if (block is null && (_stream is null || !_stream.IsReady) && isCompleted)
                {
                    bool hasMore;
                    lock (_producerGate) { hasMore = _pendingBlocks.Count > 0; }
                    if (!hasMore)
                    {
                        long end = Interlocked.Read(ref _endSample);
                        Exception? recordingError = Volatile.Read(ref _recordingError);
                        bool complete = recordingError is null && end >= _expected;
                        FinishEpoch(complete && end == _expected, restart: false);
                        if (end > _expected) { AddGap(_expected, end); _expected = end; }
                        if (recordingError is not null) _error = "实时识别输入未能完整核验：" + recordingError.Message;
                        else if (end < 0 || end < _expected) _error = "实时识别的结束时间未确认。";
                        DetachAndFinalizeAsync(cancelled: false);
                        return false;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                _error = "实时识别已取消；已录制的媒体不受影响。";
                DetachAndFinalizeAsync(cancelled: true);
                return false;
            }
            catch (Exception failure)
            {
                _error = "实时识别失败：" + failure.Message;
                DetachAndFinalizeAsync(cancelled: false);
                return false;
            }

            return didWork;
        }

        /// <summary>Called ONLY on the scheduler worker thread during worker shutdown finally.</summary>
        public void ShutdownOnWorker(string reason)
        {
            if (_detached) return;
            _error ??= reason;
            DetachAndFinalizeAsync(cancelled: Volatile.Read(ref _cancelled) != 0 || _error == reason);
        }

        private void DrainReady()
        {
            int count = 0;
            while (_stream is not null && _stream.IsReady)
            {
                if (++count > 4096) throw new InvalidDataException("实时识别器未能排空输入。");
                _stream.Decode();
                Interlocked.Increment(ref _decodeSteps);
                Interlocked.Increment(ref _scheduler._totalDecodeSteps);
                CheckEndpointAndReport();
            }
        }

        private void IngestBlock(MonoPcmBlock block)
        {
            if (block.IsMono16k)
            {
                IngestMono16kBlock(block);
                return;
            }
            int frames = block.Count / 2;
            long start = block.StartSample48k;
            if (start > _expected)
            {
                long gapFrames = start - _expected;
                if (gapFrames <= 48_000)
                {
                    _converter ??= new StreamingPcmResampler(48_000, 2, 16_000, 1);
                    long remaining = gapFrames;
                    while (remaining > 0)
                    {
                        int chunk = (int)Math.Min(MaxBlockFrames48k, remaining);
                        Array.Clear(_interleavedScratch, 0, chunk * 2);
                        int padProduced = _converter.Convert(_interleavedScratch.AsSpan(0, chunk * 2), _resampleScratch);
                        // Advance _expected BEFORE DrainReady() so any triggered endpoint reports the exact post-padding clock.
                        _expected = checked(_expected + chunk);
                        if (padProduced > 0)
                        {
                            ReadOnlySpan<float> padSpan = _resampleScratch.AsSpan(0, padProduced);
                            AddReviewSamples(padSpan);
                            _stream!.Accept(padSpan);
                            Interlocked.Add(ref _submittedSamples16k, padProduced);
                            DrainReady();
                            Array.Clear(_resampleScratch, 0, padProduced);
                        }
                        remaining -= chunk;
                    }
                }
                else
                {
                    FinishEpoch(complete: false, restart: true);
                    AddGap(_expected, start);
                    _expected = start;
                    _segmentStart = start;
                }
            }

            int skip = (int)Math.Min(frames, Math.Max(0, _expected - start));
            if (skip >= frames) return;

            _converter ??= new StreamingPcmResampler(48_000, 2, 16_000, 1);
            int validFrames = frames - skip;
            int produced = _converter.Convert(block.Data.AsSpan(skip * 2, validFrames * 2), _resampleScratch);
            _expected = checked(_expected + validFrames);
            if (produced > 0)
            {
                ReadOnlySpan<float> pcm16 = _resampleScratch.AsSpan(0, produced);
                AddReviewSamples(pcm16);
                _stream!.Accept(pcm16);
                Interlocked.Add(ref _submittedSamples16k, produced);
                DrainReady();
                Array.Clear(_resampleScratch, 0, produced);
            }
        }

        private void IngestMono16kBlock(MonoPcmBlock block)
        {
            // Flush any prior 48k resampler if the producer ever switches from stereo-48k to mono-16k mid-track.
            if (_converter is not null)
            {
                int flushed;
                while ((flushed = _converter.Flush(_resampleScratch)) > 0)
                {
                    ReadOnlySpan<float> tail = _resampleScratch.AsSpan(0, flushed);
                    AddReviewSamples(tail);
                    _stream!.Accept(tail);
                    Interlocked.Add(ref _submittedSamples16k, flushed);
                    DrainReady();
                    Array.Clear(_resampleScratch, 0, flushed);
                }
                _converter.Dispose();
                _converter = null;
            }

            int samples16 = block.Count;
            long start48 = block.StartSample48k;
            if (start48 > _expected)
            {
                long gapFrames48 = start48 - _expected;
                if (gapFrames48 <= 48_000)
                {
                    long remaining16 = gapFrames48 / 3;
                    while (remaining16 > 0)
                    {
                        int chunk16 = (int)Math.Min(MaxBlockFrames48k, remaining16);
                        Array.Clear(_resampleScratch, 0, chunk16);
                        _expected = checked(_expected + (long)chunk16 * 3);
                        ReadOnlySpan<float> padSpan = _resampleScratch.AsSpan(0, chunk16);
                        AddReviewSamples(padSpan);
                        _stream!.Accept(padSpan);
                        Interlocked.Add(ref _submittedSamples16k, chunk16);
                        DrainReady();
                        remaining16 -= chunk16;
                    }
                    // Preserve any sub-sample (<3 frame @ 48k) alignment remainder without distorting timestamps.
                    if (_expected < start48) _expected = start48;
                }
                else
                {
                    FinishEpoch(complete: false, restart: true);
                    AddGap(_expected, start48);
                    _expected = start48;
                    _segmentStart = start48;
                }
            }

            int skip16 = (int)Math.Min(samples16, Math.Max(0, (_expected - start48) / 3));
            if (skip16 >= samples16) return;

            int valid16 = samples16 - skip16;
            ReadOnlySpan<float> pcm16 = block.Data.AsSpan(skip16, valid16);
            _expected = checked(_expected + (long)valid16 * 3);
            AddReviewSamples(pcm16);
            _stream!.Accept(pcm16);
            Interlocked.Add(ref _submittedSamples16k, valid16);
            DrainReady();
        }

        private void CheckEndpointAndReport()
        {
            if (_stream is null) return;
            bool endpoint = _stream.IsEndpoint;
            if (endpoint || _expected - _lastReported >= 4_800)
            {
                Report(endpoint, endpoint ? "实时定稿，未经过会后复核" : "实时识别中", trimEndpointLookahead: endpoint);
                _lastReported = _expected;
            }
            if (endpoint)
            {
                _stream.Reset();
                long carry48k = Math.Min((long)EndpointLookaheadSamples * 3, Math.Max(0, _expected - _segmentStart));
                _segmentStart = Math.Max(0, _expected - carry48k);
                _lastText = "";
                ClearUtterance(preserveLookahead: true);
            }
        }

        private void FinishEpoch(bool complete, bool restart)
        {
            if (_converter is not null)
            {
                int count;
                while ((count = _converter.Flush(_resampleScratch)) > 0)
                {
                    ReadOnlySpan<float> tail = _resampleScratch.AsSpan(0, count);
                    AddReviewSamples(tail);
                    _stream!.Accept(tail);
                    Interlocked.Add(ref _submittedSamples16k, count);
                    DrainReady();
                    Array.Clear(_resampleScratch, 0, count);
                }
                _converter.Dispose();
                _converter = null;
            }

            if (_stream is not null)
            {
                _stream.FinishInput();
                int finishSteps = 0;
                while (_stream.IsReady)
                {
                    if (++finishSteps > 4096) throw new InvalidDataException("实时识别器收尾阶段未能排空输入。");
                    _stream.Decode();
                    Interlocked.Increment(ref _decodeSteps);
                    Interlocked.Increment(ref _scheduler._totalDecodeSteps);
                }
                Report(complete, complete ? "实时定稿，未经过会后复核" : "输入中断");

                if (restart)
                {
                    IOnlineStreamHandle old = _stream;
                    _stream = _scheduler._engine.CreateStream();
                    old.Dispose();
                }
            }

            _segmentStart = _expected;
            _lastText = "";
            ClearUtterance();
        }

        private void AddReviewSamples(ReadOnlySpan<float> samples)
        {
            if (_reviewWorker is null || _utteranceTooLong) return;
            if (samples.Length > _utterance.Length - _utteranceLength) { _utteranceTooLong = true; return; }
            samples.CopyTo(_utterance.AsSpan(_utteranceLength));
            _utteranceLength += samples.Length;
        }

        private void ClearUtterance(bool preserveLookahead = false)
        {
            if (preserveLookahead && _reviewWorker is not null && !_utteranceTooLong && _utteranceLength > EndpointLookaheadSamples)
            {
                int keep = EndpointLookaheadSamples;
                Buffer.BlockCopy(_utterance, (_utteranceLength - keep) * sizeof(float), _utterance, 0, keep * sizeof(float));
                Array.Clear(_utterance, keep, _utteranceLength - keep);
                _utteranceLength = keep;
                _utteranceTooLong = false;
                return;
            }
            if (_utteranceLength > 0) Array.Clear(_utterance, 0, _utteranceLength);
            _utteranceLength = 0;
            _utteranceTooLong = false;
        }

        private void Report(bool finalized, string state, bool trimEndpointLookahead = false)
        {
            if (_stream is null) return;
            string text = _stream.Text.Trim();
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
                catch { _punctuationFailed = true; }
            }
            if (!finalized && state != "输入中断" && text == _lastText) return;
            _lastText = text;
            long reportedEnd = Math.Max(_segmentStart, trimEndpointLookahead
                ? Math.Max(_segmentStart, _expected - (long)EndpointLookaheadSamples * 3)
                : _expected);
            var update = new LiveTranscriptionUpdate(_nextId, ++_revision, _segmentStart, reportedEnd, text, finalized, state);
            if ((finalized || state == "输入中断") && _reviewOptions is not null)
            {
                OfflineModelIdentity? identity = _reviewWorker?.Identity;
                string? reason = !finalized ? "输入中断，句段未复核" : _reviewStartupError
                    ?? (_utteranceTooLong ? "句段超过 30 秒" : _utteranceLength == 0 ? "无可核验的 PCM" : null);
                var review = new RecordedLiveReview("deferred", text, null, identity?.ModelId ?? "",
                    identity?.Sha256 ?? "", identity?.TokensSha256 ?? "", reason, null, null, null, null, null);
                if (reason is null && _reviewWorker is not null)
                {
                    int submitLen = trimEndpointLookahead && _utteranceLength > EndpointLookaheadSamples + 4_800
                        ? _utteranceLength - EndpointLookaheadSamples
                        : _utteranceLength;
                    float[] pcm = new float[submitLen];
                    _utterance.AsSpan(0, submitLen).CopyTo(pcm);
                    if (_reviewWorker.TrySubmit(update, pcm))
                    {
                        review = review with { State = "pending" };
                        update = update with { State = "实时定稿，二遍复核中" };
                    }
                    else
                    {
                        Array.Clear(pcm);
                        review = review with { Reason = "复核队列已满或已关闭" };
                    }
                }
                update = update with { Review = review };
            }
            if (finalized || state == "输入中断")
            {
                _positions[update.Id] = _segments.Count;
                _segments.Add(update);
                _nextId++;
                _revision = 0;
                _lastText = "";
            }
            _recoverySegments[update.Id] = update;
            _progress?.Report(update);
        }

        private void PollReviews()
        {
            if (_reviewWorker is null) return;
            while (_reviewWorker.TryTake(out LiveReviewOutcome? outcome))
            {
                if (outcome is null || !_positions.TryGetValue(outcome.Id, out int index)) continue;
                LiveTranscriptionUpdate previous = _segments[index];
                if (previous.Revision != outcome.SourceRevision || previous.Review is not { State: "pending" } review) continue;
                bool candidate = outcome.Text is not null && Volatile.Read(ref _cancelled) == 0;
                var updatedReview = review with
                {
                    State = candidate ? "pending_verification" : "failed",
                    RevisedText = candidate ? outcome.Text : null,
                    Reason = candidate ? null : outcome.Error ?? "复核已取消",
                    PcmOffsetBytes = outcome.OffsetBytes,
                    PcmSamples = outcome.Samples,
                    PcmSha256 = outcome.PcmSha256,
                    QueueMilliseconds = outcome.QueueMilliseconds,
                    ProcessingMilliseconds = outcome.ProcessingMilliseconds,
                    PcmFileName = outcome.PcmFileName
                };
                var next = previous with
                {
                    Revision = checked(previous.Revision + 1),
                    Review = updatedReview,
                    Text = candidate ? outcome.Text! : review.OriginalText,
                    State = candidate ? "二遍候选，待核验模型和录音" : "复核未完成，保留实时原稿"
                };
                _segments[index] = next;
                _recoverySegments[next.Id] = next;
                _progress?.Report(next);
            }
        }

        private RecordedLiveReviewRun? CompleteReviews()
        {
            if (_reviewOptions is null) return null;
            LiveReviewFinalization? final = null;
            if (_reviewWorker is not null)
            {
                _reviewWorker.Complete();
                final = _reviewWorker.Completion.GetAwaiter().GetResult();
                PollReviews();
            }
            bool verified = final?.Verified == true && Volatile.Read(ref _cancelled) == 0;
            for (int i = 0; i < _segments.Count; i++)
            {
                LiveTranscriptionUpdate previous = _segments[i];
                if (previous.Review is not { } review || review.State is not ("pending" or "pending_verification")) continue;
                bool candidate = verified && review.State == "pending_verification" && !string.IsNullOrWhiteSpace(review.RevisedText);
                var next = previous with
                {
                    Revision = checked(previous.Revision + 1),
                    Text = candidate ? review.RevisedText! : review.OriginalText,
                    State = candidate ? "二遍候选，待核验录音来源" : "复核未完成，保留实时原稿",
                    Review = review with
                    {
                        State = candidate ? "pending_source" : "failed",
                        Reason = candidate ? null : final?.Error ?? _reviewStartupError ?? "复核未完成"
                    }
                };
                _segments[i] = next;
                _recoverySegments[next.Id] = next;
                _progress?.Report(next);
            }
            OfflineModelIdentity? identity = _reviewWorker?.Identity;
            var run = new RecordedLiveReviewRun(
                "online_with_review",
                _reviewWorker is null ? "online_only" : "online_with_review",
                identity?.ModelId, identity?.Sha256, identity?.TokensSha256,
                _reviewOptions.PunctuationRequested,
                _reviewWorker?.PunctuationEffective ?? (_reviewOptions.PunctuationRequested ? "unavailable" : "disabled"),
                _reviewWorker?.PunctuationModelSha256,
                final?.PcmFiles.FirstOrDefault()?.FileName,
                final?.PcmFiles.FirstOrDefault()?.Sha256,
                final?.PcmFiles.FirstOrDefault()?.SizeBytes,
                verified,
                final?.Error ?? _reviewStartupError,
                final?.PcmFiles,
                _reviewOptions.EvidenceQuotaBytes,
                _punctuationFailed ? "partial_failed" : OnlineStatus.PunctuationEffective,
                final?.RecoveryJournal,
                RequestedModelId: _reviewOptions.Model.Kind is { } requested
                    ? InstalledOfflineModelCatalog.Describe(requested).ModelId : null,
                RequestedLanguage: _reviewOptions.Language,
                RecoveryPrefix: _reviewWorker is null ? null : Path.GetFileName(_reviewWorker.EvidencePath));
            _reviewWorker?.Dispose();
            return run;
        }

        private void AddGap(long start, long end)
        {
            if (end <= start) return;
            _missing = checked(_missing + end - start);
            _gapCount++;
            if (_gaps.Count < 64) _gaps.Add(new AudioGapRange(start, end));
        }

        /// <summary>
        /// Immediately frees native stream + resampler on the owning worker thread, marks track detached,
        /// and moves slow review drain + file hashing onto a background task so sibling tracks keep decoding!
        /// </summary>
        private void DetachAndFinalizeAsync(bool cancelled)
        {
            if (Interlocked.Exchange(ref _finalizerStarted, 1) != 0) return;

            Volatile.Write(ref _detached, true);
            try { _converter?.Dispose(); } catch { }
            _converter = null;
            IOnlineStreamHandle? stream = _stream;
            _stream = null;
            try { stream?.Dispose(); } catch { }

            lock (_producerGate)
            {
                Volatile.Write(ref _completed, 1);
                while (_pendingBlocks.TryDequeue(out MonoPcmBlock? rem))
                    Array.Clear(rem.Data, 0, rem.Count);
                _freeBlocks.Clear();
            }
            Array.Clear(_interleavedScratch);
            Array.Clear(_resampleScratch);
            if (_utterance.Length > 0) Array.Clear(_utterance);

            _scheduler.RebuildTrackSnapshot();

            _ = Task.Run(() =>
            {
                RecordedLiveReviewRun? reviewRun = null;
                try
                {
                    if (!string.IsNullOrWhiteSpace(_lastText))
                    {
                        var last = new LiveTranscriptionUpdate(_nextId, ++_revision, _segmentStart, Math.Max(_segmentStart, _expected), _lastText, false, "任务未完成");
                        _segments.Add(last);
                        _recoverySegments[last.Id] = last;
                    }
                    long completedEnd = Interlocked.Read(ref _endSample);
                    if (completedEnd > _expected) { AddGap(_expected, completedEnd); _expected = completedEnd; }

                    try { reviewRun = CompleteReviews(); }
                    catch (Exception failure)
                    {
                        _error ??= "二遍复核收尾失败：" + failure.Message;
                        _reviewWorker?.Cancel();
                    }

                    // Fresh integrity verification per completed track (never reusing a stale result from an earlier track!).
                    bool modelVerified = !cancelled && _scheduler.VerifyInstalledModelFresh();
                    if (!modelVerified && !cancelled && _error is null)
                        _error = "实时识别模型在使用期间发生变化。";

                    if (!modelVerified)
                    {
                        for (int i = 0; i < _segments.Count; i++)
                        {
                            LiveTranscriptionUpdate old = _segments[i];
                            var revised = old with { Revision = checked(old.Revision + 1), Finalized = false, State = "模型或识别未完整核验" };
                            _segments[i] = revised;
                            _recoverySegments[revised.Id] = revised;
                            try { _progress?.Report(revised); } catch { }
                        }
                    }

                    bool punctuationVerified = false;
                    if (_standalonePunctuation is not null)
                    {
                        try { _standalonePunctuation.VerifyUnchanged(_punctuationCancellation.Token); punctuationVerified = true; }
                        catch { _punctuationFailed = true; }
                        try { _standalonePunctuation.Dispose(); } catch { _punctuationFailed = true; }
                    }
                    else if (_reviewWorker?.PunctuationModelSha256 is not null)
                    {
                        punctuationVerified = reviewRun?.FilesVerifiedAfterUse == true;
                    }

                    RecordedLiveOnlineRun initialOnline = OnlineStatus;
                    var onlineRun = initialOnline with
                    {
                        PunctuationEffective = _punctuationFailed ? "partial_failed" : initialOnline.PunctuationEffective,
                        FilesVerifiedAfterUse = punctuationVerified
                    };

                    _completion.TrySetResult(new LiveTranscriptionResult(
                        _scheduler.Identity.ModelId,
                        _scheduler.Identity.EncoderSha256,
                        _segments.ToArray(),
                        _gaps.ToArray(),
                        _gapCount,
                        _missing,
                        DroppedFrames48k,
                        _expected,
                        cancelled || Volatile.Read(ref _cancelled) != 0,
                        _error,
                        reviewRun,
                        OnlineRun: onlineRun));
                }
                catch (Exception ex)
                {
                    _completion.TrySetResult(new LiveTranscriptionResult(
                        _scheduler.Identity.ModelId,
                        _scheduler.Identity.EncoderSha256,
                        _segments.ToArray(),
                        _gaps.ToArray(),
                        _gapCount,
                        _missing,
                        DroppedFrames48k,
                        _expected,
                        cancelled,
                        _error ?? ex.Message,
                        reviewRun));
                }
                finally
                {
                    _punctuationCancellation.Dispose();
                }
            });
        }
    }

    private readonly InstalledOnlineModel? _installedModel;
    private readonly ISharedOnlineEngine _engine;
    private readonly HotwordSelection _hotwords;
    private readonly int _numThreads;
    private readonly int _maxPendingBlocksPerTrack;
    private readonly object _tracksGate = new();
    private readonly List<TrackContext> _tracks = [];
    private TrackContext[] _trackSnapshot = [];
    private readonly ConcurrentQueue<PendingRegistration> _registrations = new();
    private readonly AutoResetEvent _signal = new(false);
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _workerTask;
    private int _nextRoundRobinIndex;
    private long _totalDecodeSteps;
    private long _wakeups;
    private int _disposed;
    private bool _workerStopped;

    public OnlineModelIdentity Identity { get; }
    public int NumThreads => _numThreads;

    internal SharedOnlineInferenceScheduler(
        OnlineModelIdentity identity,
        ISharedOnlineEngine engine,
        HotwordSelection hotwords,
        int numThreads,
        int maxPendingBlocksPerTrack = 64,
        InstalledOnlineModel? installedModel = null)
    {
        Identity = identity;
        _engine = engine;
        _hotwords = hotwords;
        _numThreads = Math.Clamp(numThreads, 1, 4);
        _maxPendingBlocksPerTrack = Math.Clamp(maxPendingBlocksPerTrack, 8, 128);
        _installedModel = installedModel;
        _workerTask = Task.Factory.StartNew(
            RunWorker,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    public static Task<SharedOnlineInferenceScheduler> CreateAsync(
        SharedOnlineSchedulerOptions options,
        CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            ArgumentNullException.ThrowIfNull(options);
            OnlineModelIdentity identity = InstalledOnlineModelCatalog.Verify(options.Model, cancellationToken);
            HotwordSelection hotwords = HotwordVocabulary.Read(identity, options.Hotwords, cancellationToken);
            ManagedOnlineRecognizer? recognizer = null;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                recognizer = new ManagedOnlineRecognizer(
                    identity,
                    hotwords,
                    rule3MinUtteranceLength: options.Rule3MinUtteranceLength,
                    numThreads: Math.Clamp(options.NumThreads, 1, 4),
                    createDefaultStream: false);
                if (InstalledOnlineModelCatalog.Verify(options.Model, cancellationToken) != identity)
                    throw new IOException("实时模型在加载期间发生变化。");
                var scheduler = new SharedOnlineInferenceScheduler(
                    identity,
                    new ManagedSharedOnlineEngine(recognizer),
                    hotwords,
                    Math.Clamp(options.NumThreads, 1, 4),
                    options.MaxPendingBlocksPerTrack,
                    options.Model);
                recognizer = null;
                return scheduler;
            }
            finally { recognizer?.Dispose(); }
        }, cancellationToken);

    public async Task<ILiveTranscriptionSession> CreateTrackSessionAsync(
        string trackName,
        LiveTranscriptionOptions options,
        IProgress<LiveTranscriptionUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        bool punctuationRequested = options.PunctuationRequested || options.Review?.PunctuationRequested == true;
        InstalledPunctuationModel? punctuationModel = options.PunctuationModel ?? options.Review?.PunctuationModel;
        LiveReviewOptions? requestedReview = options.Review is null ? null : options.Review with
        {
            PunctuationRequested = punctuationRequested,
            PunctuationModel = punctuationModel,
            StreamingModelId = Identity.ModelId,
            StreamingModelSha256 = Identity.EncoderSha256
        };

        string? reviewError = null;
        LiveSentenceReviewWorker? review = null;
        VerifiedOfflinePunctuationSession? standalone = null;
        try
        {
            if (requestedReview is { } requested)
            {
                try { review = await LiveSentenceReviewWorker.CreateAsync(requested, cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex) { reviewError = ex.Message; }
            }
            if (review is null && punctuationRequested && punctuationModel is not null)
            {
                try { standalone = await Task.Run(() => new VerifiedOfflinePunctuationSession(punctuationModel.Directory, cancellationToken), cancellationToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch { standalone = null; }
            }

            var tcs = new TaskCompletionSource<ILiveTranscriptionSession>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reg = new PendingRegistration(
                trackName, progress, requestedReview, review, reviewError,
                punctuationRequested, standalone, tcs);

            // Atomic handoff under _tracksGate so enqueue can never happen after worker finally drains registrations.
            lock (_tracksGate)
            {
                if (Volatile.Read(ref _disposed) != 0 || _workerStopped)
                    throw new ObjectDisposedException(nameof(SharedOnlineInferenceScheduler));
                review = null;
                standalone = null;
                _registrations.Enqueue(reg);
            }
            SignalWork();
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            standalone?.Dispose();
            if (review is not null) { review.Cancel(); review.Dispose(); }
        }
    }

    public SharedOnlineSchedulerMetrics GetMetrics()
    {
        TrackContext[] snapshot = Volatile.Read(ref _trackSnapshot);
        long submitted = 0;
        long dropped = 0;
        int active = 0;
        foreach (TrackContext t in snapshot)
        {
            submitted += t.SubmittedSamples16k;
            dropped += t.DroppedFrames48k;
            if (!t.IsDetached) active++;
        }
        return new SharedOnlineSchedulerMetrics(
            Identity.ModelId,
            _numThreads,
            active,
            Interlocked.Read(ref _totalDecodeSteps),
            submitted,
            dropped,
            Interlocked.Read(ref _wakeups));
    }

    public AggregateReviewMetrics GetAggregateReviewMetrics()
    {
        TrackContext[] snapshot = Volatile.Read(ref _trackSnapshot);
        long sub = 0, comp = 0, fail = 0, canc = 0, drop = 0, qMs = 0, pMs = 0;
        foreach (TrackContext t in snapshot)
        {
            if (t.ReviewWorker is { } rw)
            {
                sub += rw.SubmittedCount;
                comp += rw.CompletedCount;
                fail += rw.FailedCount;
                canc += rw.CancelledCount;
                drop += rw.DroppedCount;
                qMs += rw.TotalQueueMilliseconds;
                pMs += rw.TotalProcessingMilliseconds;
            }
        }
        return new AggregateReviewMetrics(sub, comp, fail, canc, drop, qMs, pMs);
    }

    private void RebuildTrackSnapshot()
    {
        lock (_tracksGate)
        {
            Volatile.Write(ref _trackSnapshot, _tracks.Count == 0 ? [] : _tracks.ToArray());
        }
    }

    private void ProcessPendingRegistrations()
    {
        while (_registrations.TryDequeue(out PendingRegistration? reg))
        {
            if (_shutdown.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
            {
                reg.StandalonePunctuation?.Dispose();
                if (reg.ReviewWorker is not null) { reg.ReviewWorker.Cancel(); reg.ReviewWorker.Dispose(); }
                reg.Completion.TrySetException(new ObjectDisposedException(nameof(SharedOnlineInferenceScheduler)));
                continue;
            }

            IOnlineStreamHandle? stream = null;
            try
            {
                stream = _engine.CreateStream();
                var track = new TrackContext(
                    this, reg.TrackName, stream, reg.Progress,
                    reg.ReviewOptions, reg.ReviewWorker, reg.ReviewStartupError,
                    reg.PunctuationRequested, reg.StandalonePunctuation,
                    _maxPendingBlocksPerTrack);
                stream = null;
                reg.Claimed = true;
                lock (_tracksGate)
                {
                    _tracks.Add(track);
                    Volatile.Write(ref _trackSnapshot, _tracks.ToArray());
                }
                reg.Completion.TrySetResult(track);
            }
            catch (Exception ex)
            {
                stream?.Dispose();
                if (!reg.Claimed)
                {
                    reg.StandalonePunctuation?.Dispose();
                    if (reg.ReviewWorker is not null) { reg.ReviewWorker.Cancel(); reg.ReviewWorker.Dispose(); }
                }
                reg.Completion.TrySetException(ex);
            }
        }
    }

    private void SignalWork()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        try { _signal.Set(); } catch (ObjectDisposedException) { }
    }

    private bool VerifyInstalledModelFresh()
    {
        if (_installedModel is null) return true;
        try { return InstalledOnlineModelCatalog.Verify(_installedModel, CancellationToken.None) == Identity; }
        catch { return false; }
    }

    private void RunWorker()
    {
        try
        {
            while (!_shutdown.IsCancellationRequested)
            {
                ProcessPendingRegistrations();

                TrackContext[] snapshot = Volatile.Read(ref _trackSnapshot);
                if (snapshot.Length == 0)
                {
                    _signal.WaitOne(100);
                    Interlocked.Increment(ref _wakeups);
                    continue;
                }

                bool anyHasPendingReview = false;
                int activeCount = 0;
                int count = snapshot.Length;
                int startIdx = (_nextRoundRobinIndex % count + count) % count;
                _nextRoundRobinIndex = (startIdx + 1) % count;

                bool didWork = false;
                for (int offset = 0; offset < count; offset++)
                {
                    TrackContext track = snapshot[(startIdx + offset) % count];
                    if (track.IsDetached) continue;
                    activeCount++;
                    if (track.ReviewWorker is not null) anyHasPendingReview = true;
                    if (track.StepOnWorker())
                        didWork = true;
                }

                if (!didWork)
                {
                    int waitMs = anyHasPendingReview ? 50 : 250;
                    if (activeCount == 0) waitMs = 250;
                    _signal.WaitOne(waitMs);
                    Interlocked.Increment(ref _wakeups);
                }
            }
        }
        finally
        {
            // Mark stopped under _tracksGate so no registration can slip in after the final drain below.
            lock (_tracksGate) { _workerStopped = true; }

            // Drain any unstarted registrations safely without touching native handles after exit.
            while (_registrations.TryDequeue(out PendingRegistration? reg))
            {
                reg.StandalonePunctuation?.Dispose();
                if (reg.ReviewWorker is not null) { reg.ReviewWorker.Cancel(); reg.ReviewWorker.Dispose(); }
                reg.Completion.TrySetException(new ObjectDisposedException(nameof(SharedOnlineInferenceScheduler)));
            }

            // CRITICAL: All OnlineStreams AND the shared recognizer are destroyed EXCLUSIVELY by this worker thread.
            TrackContext[] remaining = Volatile.Read(ref _trackSnapshot);
            foreach (TrackContext track in remaining)
            {
                try { track.ShutdownOnWorker("共享识别调度器已关闭。"); } catch { }
            }
            try { _engine.Dispose(); } catch { }
            lock (_tracksGate)
            {
                _signal.Dispose();
                _shutdown.Dispose();
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_tracksGate)
        {
            if (!_workerStopped)
            {
                try { _shutdown.Cancel(); } catch (ObjectDisposedException) { }
                try { _signal.Set(); } catch (ObjectDisposedException) { }
            }
        }
        // NEVER forcibly destroy native handles here if Wait times out — the worker's finally block owns teardown.
        try { _workerTask.Wait(TimeSpan.FromSeconds(10)); } catch { }
    }
}
