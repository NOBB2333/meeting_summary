using System.Collections.Concurrent;
using OpenCap.Core.Recording;
using OpenCap.Core.Simple;
using OpenCap.Media;
using SherpaOnnx;

namespace OpenCap.Speech;

public sealed record LiveSentenceOptions(
    InstalledOfflineModel Model,
    string Language = "auto",
    bool PunctuationRequested = false,
    InstalledPunctuationModel? PunctuationModel = null,
    string Hotwords = "",
    VadProfile VadProfile = VadProfile.MeetingRobust,
    bool PreferTenVad = true,
    IReadOnlyList<(string Wrong, string Correct)>? Glossary = null);

/// <summary>
/// A bounded live 16 kHz VAD plus offline recognizer. It emits only actual VAD segments,
/// and never calls a completed sentence a second-pass review.
/// </summary>
public sealed class LiveSentenceTranscriber : ILiveTranscriptionSession
{
    private readonly object _producer = new();
    private readonly BoundedPlanarAudioQueue _queue = new();
    private readonly float[] _left = new float[BoundedPlanarAudioQueue.MaximumFramesPerBlock];
    private readonly float[] _right = new float[BoundedPlanarAudioQueue.MaximumFramesPerBlock];
    private readonly TaskCompletionSource<LiveTranscriptionResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<long, LiveTranscriptionUpdate> _recoverySegments = new();
    private readonly CancellationTokenSource _cancellation = new();
    private readonly string _modelDirectory;
    private readonly OfflineModelKind _kind;
    private readonly OfflineModelIdentity _identity;
    private readonly LiveSentenceOptions _options;
    private readonly OfflineRecognizer _recognizer;
    private readonly VadSelection _vadSelection;
    private readonly VoiceActivityDetector _vad;
    private readonly VerifiedOfflinePunctuationSession? _punctuation;
    private readonly GlossaryPostProcessor _glossary;
    private readonly IProgress<LiveTranscriptionUpdate>? _progress;
    private long _end = -1;
    private Exception? _recordingError;
    private int _completed, _cancelled, _workerFinished;

    private LiveSentenceTranscriber(string directory, OfflineModelKind kind, OfflineModelIdentity identity,
        LiveSentenceOptions options, OfflineRecognizer recognizer, VadSelection vadSelection, VoiceActivityDetector vad,
        VerifiedOfflinePunctuationSession? punctuation, IProgress<LiveTranscriptionUpdate>? progress)
    {
        (_modelDirectory, _kind, _identity, _options, _recognizer, _vadSelection, _vad, _punctuation, _progress)
            = (directory, kind, identity, options, recognizer, vadSelection, vad, punctuation, progress);
        _glossary = new GlossaryPostProcessor(options.Glossary);
        try { _ = Task.Factory.StartNew(Consume, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default); }
        catch { _queue.Dispose(); _cancellation.Dispose(); throw; }
    }

    public Task<LiveTranscriptionResult> Completion => _completion.Task;
    public string RecoveryModelId => _identity.ModelId;
    public string RecoveryModelSha256 => _identity.Sha256;
    public IReadOnlyList<LiveTranscriptionUpdate> RecoverySnapshot => _recoverySegments.Values.OrderBy(segment => segment.Id).ToArray();
    public RecordedLiveSentenceRun SentenceStatus => new(_options.Language,
        OfflineModelRuntime.SupportsLanguageHint(_kind) ? _options.Language : "model_default", _options.PunctuationRequested,
        OfflineModelRuntime.HasNativePunctuation(_kind) ? "model_native" : _punctuation is not null ? "ct_transformer"
            : _options.PunctuationRequested ? "unavailable" : "disabled",
        _punctuation is null ? null : OfflinePunctuation.ModelHash, _identity.TokensSha256,
        _vadSelection.VadSha256, false);

    public static Task<LiveSentenceTranscriber> CreateAsync(LiveSentenceOptions options,
        IProgress<LiveTranscriptionUpdate>? progress = null, CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            ArgumentNullException.ThrowIfNull(options);
            if (options.Language is not ("auto" or "zh" or "en")) throw new ArgumentException("逐句识别语言无效。", nameof(options));
            string directory = Path.GetFullPath(options.Model.Directory);
            OfflineModelKind kind = OfflineModelValidation.Verify(directory, includeVad: true, cancellationToken);
            if (options.Model.Kind is { } requested && requested != kind) throw new InvalidDataException("所选逐句模型与实际文件不一致。");
            OfflineModelIdentity identity = OfflineModelValidation.Inspect(directory, kind, cancellationToken);
            OfflineRecognizer? recognizer = null;
            VoiceActivityDetector? vad = null;
            VerifiedOfflinePunctuationSession? punctuation = null;
            try
            {
                OfflineRecognizerConfig config = OfflineModelRuntime.CreateConfig(directory, kind, options.Language,
                    OfflineModelRuntime.ResolveThreads(kind, null, strictSingleThread: false), options.Hotwords);
                VadSelection vadSelection = VadModelFactory.Create(directory, options.VadProfile, options.PreferTenVad, cancellationToken: cancellationToken);
                recognizer = new OfflineRecognizer(config);
                vad = VadModelFactory.CreateDetector(vadSelection, 30);
                if (!OfflineModelRuntime.HasNativePunctuation(kind) && options.PunctuationRequested && options.PunctuationModel is not null)
                {
                    try { punctuation = new VerifiedOfflinePunctuationSession(options.PunctuationModel.Directory, cancellationToken); }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception) { punctuation = null; }
                }
                if (OfflineModelValidation.Verify(directory, includeVad: true, cancellationToken) != kind)
                    throw new IOException("逐句模型在加载期间发生变化。");
                cancellationToken.ThrowIfCancellationRequested();
                var session = new LiveSentenceTranscriber(directory, kind, identity, options, recognizer, vadSelection, vad, punctuation, progress);
                recognizer = null; vad = null; punctuation = null;
                return session;
            }
            finally { punctuation?.Dispose(); vad?.Dispose(); recognizer?.Dispose(); }
        }, cancellationToken);

    public void OnSamples(ReadOnlySpan<float> interleaved, long startSample)
    {
        lock (_producer)
        {
            if (_completed != 0 || _cancelled != 0) return;
            if (interleaved.Length % 2 != 0) throw new ArgumentException("逐句识别输入必须是双声道。", nameof(interleaved));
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
        bool filesVerified = false;
        string? error = null;
        string punctuationEffective = OfflineModelRuntime.HasNativePunctuation(_kind) ? "model_native"
            : _punctuation is not null ? "ct_transformer" : _options.PunctuationRequested ? "unavailable" : "disabled";

        void Drain(bool confirmed)
        {
            while (!_vad.IsEmpty())
            {
                if (Volatile.Read(ref _cancelled) != 0) throw new OperationCanceledException();
                SpeechSegment speech = _vad.Front();
                if (speech.Start < 0 || speech.Samples.Length == 0 || speech.Samples.Length > 30 * 16_000)
                    throw new InvalidDataException("逐句语音活动检测返回了无效音频范围。");
                int real = (int)Math.Min(speech.Samples.Length, Math.Max(0, fed - speech.Start));
                if (real > 0)
                {
                    float[] samples = history.ExtractPaddedSegment(
                        speech.Start,
                        speech.Samples.AsSpan(0, real),
                        out long paddedStart,
                        out long paddedEnd);
                    if (samples.Length > 0)
                    {
                        try
                        {
                            using var stream = _recognizer.CreateStream();
                            stream.AcceptWaveform(16_000, samples);
                            _recognizer.Decode(stream);
                            if (Volatile.Read(ref _cancelled) != 0) throw new OperationCanceledException();
                            string text = stream.Result.Text.Trim();
                            if (text.Length > 20_000) throw new InvalidDataException("逐句识别结果过长。");
                            if (text.Length > 0)
                            {
                                if (_punctuation is not null) text = _punctuation.Restore(text, _cancellation.Token);
                                text = _glossary.Process(text);
                                long start = Math.Min(expected, checked(origin + paddedStart * 3));
                                long end = Math.Min(expected, checked(origin + paddedEnd * 3));
                                if (end <= start) end = Math.Min(expected, start + 1);
                                if (end <= start) throw new InvalidDataException("逐句识别的时间范围无法确认。");
                                var update = new LiveTranscriptionUpdate(nextId++, 1, start, end, text, confirmed,
                                    confirmed ? "逐句识别定稿，模型待最终核验" : "输入中断，句段未完整确认");
                                segments.Add(update);
                                _recoverySegments[update.Id] = update;
                                _progress?.Report(update);
                            }
                        }
                        finally { Array.Clear(samples); }
                    }
                }
                _vad.Pop();
            }
        }

        void Feed(ReadOnlySpan<float> samples, bool confirmed)
        {
            int offset = 0;
            while (offset < samples.Length)
            {
                int count = Math.Min(vadWindow - pending, samples.Length - offset);
                ReadOnlySpan<float> slice = samples.Slice(offset, count);
                history.Push(slice);
                slice.CopyTo(window.AsSpan(pending));
                pending += count; offset += count; fed = checked(fed + count);
                if (pending == vadWindow)
                {
                    _vad.AcceptWaveform(window);
                    pending = 0;
                    Drain(confirmed);
                }
            }
        }

        void EndEpoch(bool complete)
        {
            if (converter is null) return;
            int count;
            while ((count = converter.Flush(converted)) > 0) Feed(converted.AsSpan(0, count), complete);
            if (pending > 0)
            {
                Array.Clear(window, pending, vadWindow - pending);
                _vad.AcceptWaveform(window); pending = 0;
                Drain(complete);
            }
            _vad.Flush(); Drain(complete); _vad.Reset();
            history.Reset();
            converter.Dispose(); converter = null; fed = 0;
            Array.Clear(window);
        }

        void AddGap(long start, long end)
        {
            if (end <= start) return;
            missing = checked(missing + end - start); gapCount++;
            if (gaps.Count < 64) gaps.Add(new AudioGapRange(start, end));
        }

        try
        {
            _queue.Consume((left, right, start) =>
            {
                if (Volatile.Read(ref _cancelled) != 0) throw new OperationCanceledException();
                if (start > expected)
                {
                    EndEpoch(false); AddGap(expected, start); expected = start;
                }
                int skip = (int)Math.Min(left.Length, Math.Max(0, expected - start));
                if (skip == left.Length) return;
                if (converter is null) { converter = new StreamingPcmResampler(48_000, 2, 16_000, 1); origin = expected; fed = 0; }
                int frames = left.Length - skip;
                for (int i = 0; i < frames; i++)
                {
                    input[2 * i] = left.Span[skip + i]; input[2 * i + 1] = right.Span[skip + i];
                }
                int produced = converter.Convert(input.AsSpan(0, frames * 2), converted);
                expected = checked(expected + frames);
                if (produced > 0) Feed(converted.AsSpan(0, produced), true);
                Array.Clear(input, 0, frames * 2); Array.Clear(converted, 0, produced);
            });
            if (Volatile.Read(ref _cancelled) != 0) throw new OperationCanceledException();
            long end = Interlocked.Read(ref _end);
            Exception? recordingError = Volatile.Read(ref _recordingError);
            EndEpoch(recordingError is null && end == expected);
            if (end > expected) { AddGap(expected, end); expected = end; }
            if (recordingError is not null) error = "逐句识别输入未能完整核验：" + recordingError.Message;
            else if (end < 0 || end < expected) error = "逐句识别的结束时间未确认。";
            if (OfflineModelValidation.Verify(_modelDirectory, includeVad: true, _cancellation.Token) != _kind)
                throw new IOException("逐句识别模型在使用期间发生变化。");
            _punctuation?.VerifyUnchanged(_cancellation.Token);
            _cancellation.Token.ThrowIfCancellationRequested();
            filesVerified = true;
        }
        catch (OperationCanceledException) { error = "逐句识别已取消；已录制的媒体不受影响。"; }
        catch (Exception failure) { error = "逐句识别未完成：" + failure.Message; }
        finally
        {
            if (!filesVerified || Volatile.Read(ref _cancelled) != 0)
            {
                for (int i = 0; i < segments.Count; i++)
                {
                    LiveTranscriptionUpdate old = segments[i];
                    var revised = old with { Revision = checked(old.Revision + 1), Finalized = false, State = "模型或识别未完整核验" };
                    segments[i] = revised; _progress?.Report(revised);
                    _recoverySegments[revised.Id] = revised;
                }
            }
            long end = Interlocked.Read(ref _end);
            if (end > expected) { AddGap(expected, end); expected = end; }
            try { converter?.Dispose(); } catch (Exception) { }
            try { _punctuation?.Dispose(); } catch (Exception) { }
            try { _vad.Dispose(); } catch (Exception) { }
            try { _recognizer.Dispose(); } catch (Exception) { }
            long dropped;
            lock (_producer)
            {
                Volatile.Write(ref _completed, 1); _workerFinished = 1; dropped = _queue.DroppedFrames;
                try { _queue.Dispose(); } catch (Exception) { }
                _cancellation.Dispose();
                Array.Clear(_left); Array.Clear(_right);
            }
            history.Clear();
            Array.Clear(input); Array.Clear(converted); Array.Clear(window);
            var run = new RecordedLiveSentenceRun(_options.Language, OfflineModelRuntime.SupportsLanguageHint(_kind) ? _options.Language : "model_default",
                _options.PunctuationRequested, punctuationEffective, _punctuation is null ? null : OfflinePunctuation.ModelHash,
                _identity.TokensSha256, _vadSelection.VadSha256, filesVerified);
            _completion.TrySetResult(new LiveTranscriptionResult(_identity.ModelId, _identity.Sha256, segments.ToArray(), gaps.ToArray(),
                gapCount, missing, dropped, expected, Volatile.Read(ref _cancelled) != 0, error,
                RequestedMode: "sentence", EffectiveMode: "sentence", SentenceRun: run));
        }
    }
}
