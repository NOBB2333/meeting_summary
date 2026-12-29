using System.Collections.Concurrent;
using System.Threading.Channels;
using OpenCap.Core.Recording;
using OpenCap.Core.Simple;
using OpenCap.Media;
using SherpaOnnx;

namespace OpenCap.Speech;

/// <summary>
/// Single shared <see cref="OfflineRecognizer"/> + <see cref="VerifiedOfflinePunctuationSession"/>
/// serving BOTH System and Microphone VAD track workers via a bounded <see cref="Channel{T}"/>.
/// Eliminates the silent Microphone downgrade to Zipformer 14M while using half the RAM.
/// </summary>
public sealed class SharedOfflineInferenceScheduler : IDisposable
{
    private sealed record InferenceJob(
        float[] Samples,
        TaskCompletionSource<string> Completion,
        CancellationToken CancellationToken,
        bool ClearBufferOnComplete);

    private readonly string _modelDirectory;
    private readonly OfflineModelKind _kind;
    private readonly OfflineModelIdentity _identity;
    private readonly LiveSentenceOptions _options;
    private readonly OfflineRecognizer _recognizer;
    private readonly VerifiedOfflinePunctuationSession? _punctuation;
    private readonly object _punctuationGate = new();
    private readonly GlossaryPostProcessor _glossary;
    private readonly Channel<InferenceJob> _channel;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _workerTask;
    private readonly bool _requireVad;
    private int _disposed;
    private int _workerExited;

    private SharedOfflineInferenceScheduler(
        string modelDirectory,
        OfflineModelKind kind,
        OfflineModelIdentity identity,
        LiveSentenceOptions options,
        OfflineRecognizer recognizer,
        VerifiedOfflinePunctuationSession? punctuation,
        int queueCapacity,
        bool requireVad)
    {
        _modelDirectory = modelDirectory;
        _kind = kind;
        _identity = identity;
        _options = options;
        _recognizer = recognizer;
        _punctuation = punctuation;
        _requireVad = requireVad;
        _glossary = new GlossaryPostProcessor(options.Glossary);
        _channel = Channel.CreateBounded<InferenceJob>(new BoundedChannelOptions(Math.Clamp(queueCapacity, 4, 128))
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

        PunctuationEffective = OfflineModelRuntime.HasNativePunctuation(kind)
            ? "model_native"
            : punctuation is not null ? "ct_transformer"
            : options.PunctuationRequested ? "unavailable" : "disabled";

        _workerTask = Task.Factory.StartNew(
            RunWorker,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    public OfflineModelIdentity Identity => _identity;
    public OfflineModelKind ModelKind => _kind;
    public string ModelDirectory => _modelDirectory;
    public string PunctuationEffective { get; }
    public string StreamingPunctuationEffective => _punctuation is not null ? "ct_transformer"
        : _options.PunctuationRequested ? "unavailable" : "disabled";
    public string? PunctuationModelSha256 => _punctuation is null ? null : OfflinePunctuation.ModelHash;

    public string PunctuateText(string text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text) || _punctuation is null) return text;
        lock (_punctuationGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return text;
            return _punctuation.Restore(text, cancellationToken);
        }
    }

    public static Task<SharedOfflineInferenceScheduler> CreateAsync(
        LiveSentenceOptions options,
        int queueCapacity = 32,
        CancellationToken cancellationToken = default,
        bool requireVad = true)
        => Task.Run(() =>
        {
            ArgumentNullException.ThrowIfNull(options);
            if (options.Language is not ("auto" or "zh" or "en"))
                throw new ArgumentException("共享识别器语言参数无效。", nameof(options));

            string directory = Path.GetFullPath(options.Model.Directory);
            OfflineModelKind kind = OfflineModelValidation.Verify(directory, includeVad: requireVad, cancellationToken);
            if (options.Model.Kind is { } requested && requested != kind)
                throw new InvalidDataException("所选模型与实际文件不一致。");
            OfflineModelIdentity identity = OfflineModelValidation.Inspect(directory, kind, cancellationToken);

            OfflineRecognizer? recognizer = null;
            VerifiedOfflinePunctuationSession? punctuation = null;
            try
            {
                int threads = OfflineModelRuntime.ResolveThreads(kind, null, strictSingleThread: false);
                OfflineRecognizerConfig config = OfflineModelRuntime.CreateConfig(
                    directory, kind, options.Language, threads, options.Hotwords);
                recognizer = new OfflineRecognizer(config);

                if (!OfflineModelRuntime.HasNativePunctuation(kind)
                    && options.PunctuationRequested
                    && options.PunctuationModel is not null)
                {
                    try { punctuation = new VerifiedOfflinePunctuationSession(options.PunctuationModel.Directory, cancellationToken); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception) { punctuation = null; }
                }

                cancellationToken.ThrowIfCancellationRequested();
                var scheduler = new SharedOfflineInferenceScheduler(
                    directory, kind, identity, options, recognizer, punctuation, queueCapacity, requireVad);
                recognizer = null;
                punctuation = null;
                return scheduler;
            }
            finally
            {
                punctuation?.Dispose();
                recognizer?.Dispose();
            }
        }, cancellationToken);

    /// <summary>
    /// Enqueues a 16 kHz mono utterance for inference on the single shared <see cref="OfflineRecognizer"/>.
    /// Ownership of <paramref name="mono16kSamples"/> transfers upon enqueue and the worker clears it when done.
    /// </summary>
    public async Task<string> RecognizeAsync(float[] mono16kSamples, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mono16kSamples);
        if (mono16kSamples.Length == 0) return "";
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = new InferenceJob(mono16kSamples, tcs, cancellationToken, ClearBufferOnComplete: true);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        try
        {
            await _channel.Writer.WriteAsync(job, linked.Token).ConfigureAwait(false);
        }
        catch
        {
            Array.Clear(mono16kSamples);
            throw;
        }

        // Wait on tcs.Task directly (not WaitAsync) so cancellation never returns while the worker still reads the array.
        return await tcs.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// Borrows <paramref name="mono16kSamples"/> for inference without clearing it. The caller remains owner
    /// and must NOT mutate or clear the buffer until the returned task completes (even on cancellation).
    /// </summary>
    public async Task<string> RecognizeBorrowedAsync(float[] mono16kSamples, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(mono16kSamples);
        if (mono16kSamples.Length == 0) return "";
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var job = new InferenceJob(mono16kSamples, tcs, cancellationToken, ClearBufferOnComplete: false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        await _channel.Writer.WriteAsync(job, linked.Token).ConfigureAwait(false);

        // Critically: do NOT wrap tcs.Task in WaitAsync(token). Cancellation flows via job.CancellationToken
        // and tcs.Task completes strictly AFTER the worker stops touching mono16kSamples.
        return await tcs.Task.ConfigureAwait(false);
    }

    public bool VerifyFilesAfterUse(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _workerExited) != 0)
            return false;
        if (OfflineModelValidation.Verify(_modelDirectory, includeVad: _requireVad, cancellationToken) != _kind)
            return false;
        lock (_punctuationGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return false;
            _punctuation?.VerifyUnchanged(cancellationToken);
        }
        return true;
    }

    /// <summary>
    /// Creates an independent lightweight VAD + <see cref="SpeechHistoryRing"/> track session
    /// (for System or Microphone) that shares this scheduler's single heavyweight recognizer instance.
    /// </summary>
    public ILiveTranscriptionSession CreateTrackSession(
        string trackName,
        IProgress<LiveTranscriptionUpdate>? progress = null,
        DualTrackEchoGuard? echoGuard = null,
        bool isSystemTrack = false,
        bool isMicTrack = false,
        DenoiseMode liveDenoiseMode = DenoiseMode.Off,
        float neuralAttenuationLimitDb = 12f,
        string? auxiliaryModelRoot = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        VadSelection vadSelection = VadModelFactory.Create(
            _modelDirectory, _options.VadProfile, _options.PreferTenVad, auxiliaryModelRoot, cancellationToken);
        VoiceActivityDetector vad = VadModelFactory.CreateDetector(vadSelection, 30f);
        OnlineNeuralSpeechDenoiser? denoiser = OnlineNeuralSpeechDenoiser.TryCreate(
            liveDenoiseMode, auxiliaryModelRoot ?? _modelDirectory, neuralAttenuationLimitDb, numThreads: 1);

        try
        {
            return new SharedTrackVadSession(
                this, trackName, vadSelection, vad, denoiser, progress, echoGuard, isSystemTrack, isMicTrack);
        }
        catch
        {
            denoiser?.Dispose();
            vad.Dispose();
            throw;
        }
    }

    private void RunWorker()
    {
        try
        {
            while (_channel.Reader.WaitToReadAsync(_shutdown.Token).AsTask().GetAwaiter().GetResult())
            {
                while (_channel.Reader.TryRead(out InferenceJob? job))
                {
                    try
                    {
                        if (job.CancellationToken.IsCancellationRequested || _shutdown.IsCancellationRequested)
                        {
                            job.Completion.TrySetCanceled(job.CancellationToken.IsCancellationRequested
                                ? job.CancellationToken
                                : _shutdown.Token);
                            continue;
                        }

                        if (IsDigitalSilence(job.Samples))
                        {
                            job.Completion.TrySetResult("");
                            continue;
                        }

                        using OfflineStream stream = _recognizer.CreateStream();
                        if (_kind == OfflineModelKind.FireRedAsr2Ctc)
                        {
                            // FireRedASR2 CTC needs ~200 ms leading/trailing silence padding so its first/last
                            // character isn't swallowed by initial CTC blank alignment!
                            const int pad = 3_200; // 200 ms @ 16 kHz
                            float[] padded = new float[job.Samples.Length + pad * 2];
                            job.Samples.CopyTo(padded, pad);
                            stream.AcceptWaveform(16_000, padded);
                            Array.Clear(padded);
                        }
                        else
                        {
                            stream.AcceptWaveform(16_000, job.Samples);
                        }
                        _recognizer.Decode(stream);

                        if (job.CancellationToken.IsCancellationRequested || _shutdown.IsCancellationRequested)
                        {
                            job.Completion.TrySetCanceled();
                            continue;
                        }

                        string text = StripControlTokens((stream.Result.Text ?? "").Trim());
                        if (text.Length > 20_000)
                            throw new InvalidDataException("共享识别结果单句过长。");

                        if (text.Length > 0)
                        {
                            if (_punctuation is not null)
                                lock (_punctuationGate) text = _punctuation.Restore(text, job.CancellationToken);
                            text = StripControlTokens(_glossary.Process(text));
                        }

                        job.Completion.TrySetResult(text);
                    }
                    catch (OperationCanceledException ex)
                    {
                        job.Completion.TrySetCanceled(ex.CancellationToken);
                    }
                    catch (Exception ex)
                    {
                        job.Completion.TrySetException(ex);
                    }
                    finally
                    {
                        if (job.ClearBufferOnComplete) Array.Clear(job.Samples);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            while (_channel.Reader.TryRead(out InferenceJob? remaining))
            {
                if (remaining.ClearBufferOnComplete) Array.Clear(remaining.Samples);
                remaining.Completion.TrySetCanceled();
            }
            // Native objects are destroyed EXCLUSIVELY by the owning worker thread on exit —
            // never cross-thread by Dispose() after a Wait timeout.
            lock (_punctuationGate)
            {
                try { _punctuation?.Dispose(); } catch { }
            }
            try { _recognizer.Dispose(); } catch { }
            Volatile.Write(ref _workerExited, 1);
            _shutdown.Dispose();
        }
    }

    /// <summary>
    /// Returns true only for pure digital silence (&lt; -60 dBFS RMS and &lt; -46 dBFS peak),
    /// preventing models like SenseVoice from hallucinating "Okay." / "Yeah." on dead silence
    /// while never dropping quiet far-field speech.
    /// </summary>
    public static bool IsDigitalSilence(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return true;
        double sumSq = 0;
        float peak = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            float s = samples[i];
            if (!float.IsFinite(s)) continue;
            float abs = MathF.Abs(s);
            if (abs > peak) peak = abs;
            sumSq += s * (double)s;
        }
        return peak < 0.005f && Math.Sqrt(sumSq / samples.Length) < 0.001f;
    }

    internal static string StripControlTokens(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !raw.Contains('<'))
            return raw.Trim();
        var sb = new System.Text.StringBuilder(raw.Length);
        bool inTag = false;
        foreach (char c in raw)
        {
            if (c == '<') { inTag = true; continue; }
            if (c == '>') { inTag = false; continue; }
            if (!inTag) sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _channel.Writer.TryComplete();
        try { _shutdown.Cancel(); } catch (ObjectDisposedException) { }
        // Do NOT destroy native _recognizer/_punctuation here if the worker is still inside Decode().
        // The worker thread's finally block is the sole owner responsible for releasing them safely.
        try { _workerTask.Wait(TimeSpan.FromSeconds(10)); } catch { }
    }

    private sealed class SharedTrackVadSession : ILiveTranscriptionSession
    {
        private readonly SharedOfflineInferenceScheduler _scheduler;
        private readonly string _trackName;
        private readonly VadSelection _vadSelection;
        private readonly VoiceActivityDetector _vad;
        private readonly OnlineNeuralSpeechDenoiser? _denoiser;
        private readonly IProgress<LiveTranscriptionUpdate>? _progress;
        private readonly DualTrackEchoGuard? _echoGuard;
        private readonly bool _isSystemTrack;
        private readonly bool _isMicTrack;
        private readonly object _producer = new();
        private readonly BoundedPlanarAudioQueue _queue = new();
        private readonly float[] _left = new float[BoundedPlanarAudioQueue.MaximumFramesPerBlock];
        private readonly float[] _right = new float[BoundedPlanarAudioQueue.MaximumFramesPerBlock];
        private readonly TaskCompletionSource<LiveTranscriptionResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ConcurrentDictionary<long, LiveTranscriptionUpdate> _recoverySegments = new();
        private readonly CancellationTokenSource _cancellation = new();
        private long _end = -1;
        private Exception? _recordingError;
        private int _completed, _cancelled, _workerFinished;

        public SharedTrackVadSession(
            SharedOfflineInferenceScheduler scheduler,
            string trackName,
            VadSelection vadSelection,
            VoiceActivityDetector vad,
            OnlineNeuralSpeechDenoiser? denoiser,
            IProgress<LiveTranscriptionUpdate>? progress,
            DualTrackEchoGuard? echoGuard,
            bool isSystemTrack,
            bool isMicTrack)
        {
            _scheduler = scheduler;
            _trackName = trackName;
            _vadSelection = vadSelection;
            _vad = vad;
            _denoiser = denoiser;
            _progress = progress;
            _echoGuard = echoGuard;
            _isSystemTrack = isSystemTrack;
            _isMicTrack = isMicTrack;

            try
            {
                _ = Task.Factory.StartNew(Consume, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            catch
            {
                _queue.Dispose();
                _cancellation.Dispose();
                throw;
            }
        }

        public Task<LiveTranscriptionResult> Completion => _completion.Task;
        public string RecoveryModelId => _scheduler.Identity.ModelId;
        public string RecoveryModelSha256 => _scheduler.Identity.Sha256;
        public IReadOnlyList<LiveTranscriptionUpdate> RecoverySnapshot => _recoverySegments.Values.OrderBy(s => s.Id).ToArray();
        public RecordedLiveSentenceRun SentenceStatus => new(
            _scheduler._options.Language,
            OfflineModelRuntime.SupportsLanguageHint(_scheduler.ModelKind) ? _scheduler._options.Language : "model_default",
            _scheduler._options.PunctuationRequested,
            _scheduler.PunctuationEffective,
            _scheduler.PunctuationModelSha256,
            _scheduler.Identity.TokensSha256,
            _vadSelection.VadSha256,
            false);

        public void OnSamples(ReadOnlySpan<float> interleaved, long startSample)
        {
            lock (_producer)
            {
                if (_completed != 0 || _cancelled != 0) return;
                if (interleaved.Length % 2 != 0) throw new ArgumentException("共享轨道识别输入必须是双声道。", nameof(interleaved));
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

        public void OnGap(long startSample, int frames) { }

        public void OnCompleted(long endSample, Exception? error)
        {
            lock (_producer)
            {
                if (Interlocked.Exchange(ref _completed, 1) != 0) return;
                Interlocked.Exchange(ref _end, endSample);
                Volatile.Write(ref _recordingError, error);
                _queue.Complete();
            }
        }

        public void Cancel()
        {
            lock (_producer)
            {
                if (_workerFinished != 0 || Interlocked.Exchange(ref _cancelled, 1) != 0) return;
                _cancellation.Cancel();
                _queue.Complete();
            }
        }

        private static string StripControlTokens(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !raw.Contains('<'))
            return raw.Trim();
        var sb = new System.Text.StringBuilder(raw.Length);
        bool inTag = false;
        foreach (char c in raw)
        {
            if (c == '<') { inTag = true; continue; }
            if (c == '>') { inTag = false; continue; }
            if (!inTag) sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    public void Dispose() => Cancel();

        private void Consume()
        {
            var segments = new List<LiveTranscriptionUpdate>();
            var gaps = new List<AudioGapRange>();
            int vadWindow = _vadSelection.WindowSize;
            float[] input = new float[BoundedPlanarAudioQueue.MaximumFramesPerBlock * 2];
            float[] converted = new float[BoundedPlanarAudioQueue.MaximumFramesPerBlock + 512];
            float[] window = new float[vadWindow];
            var history = new SpeechHistoryRing();
            StreamingPcmResampler? converter = null;
            long expected = 0, origin = 0, fed = 0, missing = 0, gapCount = 0, nextId = 1;
            int pending = 0;
            bool verified = false;
            string? error = null;

            void Drain(bool confirmed)
            {
                while (!_vad.IsEmpty())
                {
                    if (Volatile.Read(ref _cancelled) != 0) throw new OperationCanceledException();
                    SpeechSegment speech = _vad.Front();
                    if (speech.Start < 0 || speech.Samples.Length == 0 || speech.Samples.Length > 30 * 16_000)
                        throw new InvalidDataException($"轨道 {_trackName} 的语音活动检测返回了无效范围。");
                    int real = (int)Math.Min(speech.Samples.Length, Math.Max(0, fed - speech.Start));
                    if (real > 0)
                    {
                        float[] padded = history.ExtractPaddedSegment(
                            speech.Start, speech.Samples.AsSpan(0, real), out long paddedStart, out long paddedEnd);
                        if (padded.Length > 0)
                        {
                            string text = _scheduler.RecognizeAsync(padded, _cancellation.Token).GetAwaiter().GetResult();
                            if (text.Length > 0)
                            {
                                long start48k = Math.Min(expected, checked(origin + paddedStart * 3));
                                long end48k = Math.Min(expected, checked(origin + paddedEnd * 3));
                                if (end48k <= start48k) end48k = Math.Min(expected, start48k + 1);
                                long startMs = start48k * 1000 / 48_000;
                                long endMs = end48k * 1000 / 48_000;

                                if (_echoGuard is not null)
                                {
                                    if (_isSystemTrack)
                                        _echoGuard.RecordSystemUtterance(startMs, endMs, text);
                                    else if (_isMicTrack && _echoGuard.IsEchoFromSystem(startMs, endMs, text))
                                    {
                                        _vad.Pop();
                                        continue;
                                    }
                                }

                                var update = new LiveTranscriptionUpdate(
                                    nextId++, 1, start48k, end48k, text, confirmed,
                                    confirmed ? "逐句识别定稿" : "输入中断，句段未完整确认");
                                segments.Add(update);
                                _recoverySegments[update.Id] = update;
                                _progress?.Report(update);
                            }
                        }
                    }
                    _vad.Pop();
                }
            }

            void Feed16k(ReadOnlySpan<float> samples, bool confirmed)
            {
                int offset = 0;
                while (offset < samples.Length)
                {
                    int count = Math.Min(vadWindow - pending, samples.Length - offset);
                    ReadOnlySpan<float> slice = samples.Slice(offset, count);
                    history.Push(slice);
                    slice.CopyTo(window.AsSpan(pending));
                    pending += count;
                    offset += count;
                    fed = checked(fed + count);
                    if (pending == vadWindow)
                    {
                        _vad.AcceptWaveform(window);
                        pending = 0;
                        Drain(confirmed);
                    }
                }
            }

            void ProcessAudio(ReadOnlySpan<float> mono16k, bool confirmed)
            {
                if (_denoiser is not null)
                {
                    float[] enhanced = _denoiser.Process(mono16k, 16_000);
                    if (enhanced.Length > 0)
                    {
                        try { Feed16k(enhanced, confirmed); }
                        finally { Array.Clear(enhanced); }
                    }
                    return;
                }
                Feed16k(mono16k, confirmed);
            }

            void EndEpoch(bool complete)
            {
                if (converter is null) return;
                int count;
                while ((count = converter.Flush(converted)) > 0)
                    ProcessAudio(converted.AsSpan(0, count), complete);
                if (_denoiser is not null)
                {
                    float[] tail = _denoiser.Flush();
                    if (tail.Length > 0)
                    {
                        try { Feed16k(tail, complete); }
                        finally { Array.Clear(tail); }
                    }
                    _denoiser.Reset();
                }
                if (pending > 0)
                {
                    Array.Clear(window, pending, vadWindow - pending);
                    _vad.AcceptWaveform(window);
                    pending = 0;
                    Drain(complete);
                }
                _vad.Flush();
                Drain(complete);
                _vad.Reset();
                history.Reset();
                converter.Dispose();
                converter = null;
                fed = 0;
                Array.Clear(window);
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
                        // Absorb sub-second clock jitter / AEC framing drift with silence so VAD stays continuous
                        // instead of flushing & chopping every sentence into 1-char "识别中…" fragments!
                        if (gapFrames <= 48_000 && converter is not null)
                        {
                            long silence16k = gapFrames / 3;
                            if (silence16k > 0)
                            {
                                Span<float> zeroBuf = stackalloc float[256];
                                while (silence16k > 0)
                                {
                                    int take = (int)Math.Min(zeroBuf.Length, silence16k);
                                    ProcessAudio(zeroBuf[..take], true);
                                    silence16k -= take;
                                }
                            }
                            AddGap(expected, start);
                            expected = start;
                        }
                        else
                        {
                            EndEpoch(false);
                            AddGap(expected, start);
                            expected = start;
                        }
                    }
                    int skip = (int)Math.Min(left.Length, Math.Max(0, expected - start));
                    if (skip == left.Length) return;
                    if (converter is null)
                    {
                        converter = new StreamingPcmResampler(48_000, 2, 16_000, 1);
                        origin = expected;
                        fed = 0;
                    }
                    int frames = left.Length - skip;
                    for (int i = 0; i < frames; i++)
                    {
                        input[2 * i] = left.Span[skip + i];
                        input[2 * i + 1] = right.Span[skip + i];
                    }
                    int produced = converter.Convert(input.AsSpan(0, frames * 2), converted);
                    expected = checked(expected + frames);
                    if (produced > 0) ProcessAudio(converted.AsSpan(0, produced), true);
                    Array.Clear(input, 0, frames * 2);
                    Array.Clear(converted, 0, produced);
                });

                if (Volatile.Read(ref _cancelled) != 0) throw new OperationCanceledException();
                long end = Interlocked.Read(ref _end);
                Exception? recordingError = Volatile.Read(ref _recordingError);
                EndEpoch(recordingError is null && end == expected);
                if (end > expected) { AddGap(expected, end); expected = end; }
                if (recordingError is not null) error = "逐句识别输入未能完整核验：" + recordingError.Message;
                else if (end < 0 || end < expected) error = "逐句识别的结束时间未确认。";
                verified = error is null;
            }
            catch (OperationCanceledException) { error = "逐句识别已取消；已录制的媒体不受影响。"; }
            catch (Exception failure) { error = "逐句识别未完成：" + failure.Message; }
            finally
            {
                long end = Interlocked.Read(ref _end);
                if (end > expected) { AddGap(expected, end); expected = end; }
                try { converter?.Dispose(); } catch { }
                try { _denoiser?.Dispose(); } catch { }
                try { _vad.Dispose(); } catch { }
                long dropped;
                lock (_producer)
                {
                    Volatile.Write(ref _completed, 1);
                    _workerFinished = 1;
                    dropped = _queue.DroppedFrames;
                    try { _queue.Dispose(); } catch { }
                    _cancellation.Dispose();
                    Array.Clear(_left);
                    Array.Clear(_right);
                }
                history.Clear();
                Array.Clear(input);
                Array.Clear(converted);
                Array.Clear(window);
                var run = new RecordedLiveSentenceRun(
                    _scheduler._options.Language,
                    OfflineModelRuntime.SupportsLanguageHint(_scheduler.ModelKind) ? _scheduler._options.Language : "model_default",
                    _scheduler._options.PunctuationRequested,
                    _scheduler.PunctuationEffective,
                    _scheduler.PunctuationModelSha256,
                    _scheduler.Identity.TokensSha256,
                    _vadSelection.VadSha256,
                    verified);
                _completion.TrySetResult(new LiveTranscriptionResult(
                    _scheduler.Identity.ModelId,
                    _scheduler.Identity.Sha256,
                    segments.ToArray(),
                    gaps.ToArray(),
                    gapCount,
                    missing,
                    dropped,
                    expected,
                    Volatile.Read(ref _cancelled) != 0,
                    error,
                    RequestedMode: "sentence",
                    EffectiveMode: "sentence",
                    SentenceRun: run));
            }
        }
    }
}
