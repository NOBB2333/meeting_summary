using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AwA.Arc;
using AwAUI.Graphics;
using AwAUI.UI;
using OpenCap.AI;
using OpenCap.Core.Recording;
using OpenCap.Core.Simple;
using OpenCap.Media;
using OpenCap.Platform;
using OpenCap.Speech;
using OpenCap.Speech.Channels;

namespace OpenCap.App.Shell;

/// <summary>
/// Commercial OpenCap Dual-Track Recording &amp; Multi-Channel Live ASR Coordinator:
///   - Cross-platform capture via <see cref="ICapturePlatformServices"/> (macOS ScreenCaptureKit/CoreAudio &amp; Windows WGC/WASAPI).
///   - Single <see cref="SharedRecordingClock"/> started in parallel across Screen, System Audio, and Microphone.
///   - Zero-drop video hot-switch: switching Display / Window / Region / Audio-Only only cycles the screen session
///     on the same clock while System Audio, Microphone, and live ASR keep running uninterrupted.
///   - Real WebRTC AEC3 (<see cref="DualTrackAecCoordinator"/>) cleaning near-end Mic ASR while preserving raw stems.
///   - Zero-downgrade local flagship ASR via <see cref="SharedOfflineInferenceScheduler"/> (ONE model serving BOTH tracks)
///     plus Multi-Channel Cloud ASR (<see cref="AsrChannelRegistry"/>) with automatic local fallback.
///   - Post-ASR residual echo guard (<see cref="DualTrackEchoGuard"/>), deterministic glossary post-processing,
///     multi-chunk separate track persistence (<c>tracks/system.m4a</c>, <c>tracks/microphone.m4a</c>, <c>tracks/tracks.json</c>),
///     and zero-rebuild audio level telemetry events.
/// </summary>
public sealed class RecordingEngine : IDisposable
{
    private const int PreviewMaxBytes = 640 * 360 * 4;

    private sealed record VideoChunk(string? Path, long DurationMs);

    private sealed class SystemTrackObserver : IRecordedAudioObserver
    {
        private readonly IRecordedAudioObserver _inner;
        private readonly LiveVoiceprintSpeakerTagger? _tagger;
        private readonly DualTrackAecCoordinator? _aec;
        private readonly Func<long>? _nowUs;
        private readonly LiveNemotronSession? _nemotron;

        public SystemTrackObserver(
            IRecordedAudioObserver inner,
            LiveVoiceprintSpeakerTagger? tagger,
            DualTrackAecCoordinator? aec,
            Func<long>? nowUs,
            LiveNemotronSession? nemotron = null)
        {
            _inner = inner;
            _tagger = tagger;
            _aec = aec;
            _nowUs = nowUs;
            _nemotron = nemotron;
        }

        public void OnSamples(ReadOnlySpan<float> interleaved, long startSample)
        {
            if (_aec is not null)
            {
                try { _aec.FeedSystemReferenceStereo48k(interleaved, _nowUs?.Invoke() ?? 0); }
                catch { }
            }
            _nemotron?.PushStereo48k(interleaved, startSample);
            _tagger?.PushStereo48k(interleaved, startSample);
            _inner.OnSamples(interleaved, startSample);
        }

        public void OnGap(long startSample, int frames) => _inner.OnGap(startSample, frames);
        public void OnCompleted(long endSample, Exception? error) => _inner.OnCompleted(endSample, error);
    }

    private sealed class MicTrackObserver : IRecordedAudioObserver, IDisposable
    {
        private readonly IRecordedAudioObserver _inner;
        private readonly IMono16kAudioObserver? _monoInner;
        private readonly LiveVoiceprintSpeakerTagger? _tagger;
        private readonly DualTrackAecCoordinator? _aec;
        private readonly Func<long>? _nowUs;
        private readonly LiveNemotronSession? _nemotron;
        private readonly object _gate = new();
        private StreamingPcmResampler? _down48To16;
        private bool _resamplerFailed;
        private float[] _mono16Scratch = new float[4096];
        private float[] _clean16Scratch = new float[4096];
        private float[] _up48StereoScratch = [];
        private long _outputSampleCursor = -1;
        private long _lastSubmittedEnd48k = -1;
        private long _lastInputEnd = -1;
        private bool _wasAecActive;
        private Exception? _stickyError;
        private bool _completed;
        private bool _disposed;

        public MicTrackObserver(
            IRecordedAudioObserver inner,
            LiveVoiceprintSpeakerTagger? tagger,
            DualTrackAecCoordinator? aec,
            Func<long>? nowUs,
            LiveNemotronSession? nemotron = null)
        {
            _inner = inner;
            _monoInner = inner as IMono16kAudioObserver;
            _tagger = tagger;
            _aec = aec;
            _nowUs = nowUs;
            _nemotron = nemotron;
        }

        public void OnSamples(ReadOnlySpan<float> interleaved, long startSample)
        {
            int stereoFrames = interleaved.Length / 2;
            if (stereoFrames <= 0) return;

            lock (_gate)
            {
                if (_disposed || _completed) return;

                bool useAec = _aec is { Enabled: true };
                // Drain SWR -> AEC -> Emit under the previous processing mode before toggling AEC off,
                // so old buffered samples are never emitted out-of-order into the new mode.
                if (_wasAecActive && !useAec && FlushPipelineLocked(_nowUs?.Invoke() ?? 0, useAec: true, resetAecMicState: true) is { } aecToggleErr)
                    _stickyError ??= aecToggleErr;
                _wasAecActive = useAec;

                if (!useAec && _monoInner is null)
                {
                    _lastInputEnd = checked(startSample + stereoFrames);
                    _outputSampleCursor = _lastInputEnd;
                    _lastSubmittedEnd48k = _lastInputEnd;
                    _nemotron?.PushStereo48k(interleaved, startSample);
                    _tagger?.PushStereo48k(interleaved, startSample);
                    _inner.OnSamples(interleaved, startSample);
                    return;
                }

                // Treat ANY forward timeline jump (even <500ms) as a real boundary: flush pre-gap tail,
                // reset SWR/AEC microphone state, and re-anchor so short gaps never shift the mic clock early.
                if (_lastInputEnd >= 0 && startSample > _lastInputEnd)
                {
                    if (FlushPipelineLocked(_nowUs?.Invoke() ?? 0, useAec: _wasAecActive, resetAecMicState: true) is { } gapFlushErr)
                        _stickyError ??= gapFlushErr;
                    _outputSampleCursor = startSample;
                }
                else if (_outputSampleCursor < 0)
                {
                    _outputSampleCursor = startSample;
                }
                _lastInputEnd = checked(startSample + stereoFrames);

                int monoCount = Resample48kStereoTo16kMonoLocked(interleaved, stereoFrames);
                if (monoCount <= 0) return;

                if (useAec)
                {
                    if (_clean16Scratch.Length < monoCount)
                        _clean16Scratch = new float[Math.Max(monoCount, _clean16Scratch.Length * 2)];
                    int cleaned = _aec!.ProcessMicrophoneMono16k(
                        _mono16Scratch.AsSpan(0, monoCount),
                        _clean16Scratch.AsSpan(0, monoCount),
                        _nowUs?.Invoke() ?? 0,
                        forceProcessBufferedInput: true);
                    if (cleaned > 0)
                        EmitOutput16Locked(_clean16Scratch.AsSpan(0, cleaned));
                }
                else
                {
                    EmitOutput16Locked(_mono16Scratch.AsSpan(0, monoCount));
                }
            }
        }

        public void OnGap(long startSample, int frames)
        {
            lock (_gate)
            {
                if (_disposed || _completed) return;
                if (FlushPipelineLocked(_nowUs?.Invoke() ?? 0, useAec: _wasAecActive, resetAecMicState: true) is { } gapErr)
                    _stickyError ??= gapErr;
                long gapEnd = checked(startSample + Math.Max(0, frames));
                _outputSampleCursor = gapEnd;
                _lastInputEnd = gapEnd;
                _inner.OnGap(startSample, frames);
            }
        }

        public void OnCompleted(long endSample, Exception? error)
        {
            long completedEnd;
            Exception? flushError;
            lock (_gate)
            {
                if (_disposed || _completed) return;
                _completed = true;
                flushError = FlushPipelineLocked(_nowUs?.Invoke() ?? 0, useAec: _wasAecActive, resetAecMicState: false);
                // Absorb only known 48k<->16k sub-sample quantization (<3 frames = 0.06ms) against the ACTUAL
                // timestamp submitted downstream; never mask real missing frames or dropouts.
                completedEnd = (_lastSubmittedEnd48k >= 0 && Math.Abs(endSample - _lastSubmittedEnd48k) < 3)
                    ? _lastSubmittedEnd48k
                    : endSample;
            }
            _inner.OnCompleted(completedEnd, error ?? flushError ?? _stickyError);
        }

        private Exception? FlushPipelineLocked(long nowUs, bool useAec, bool resetAecMicState)
        {
            Exception? firstError = null;
            if (_down48To16 is not null)
            {
                try
                {
                    while (true)
                    {
                        int cap = Math.Max(256, _down48To16.GetOutputCapacity(0));
                        if (_mono16Scratch.Length < cap)
                            _mono16Scratch = new float[Math.Max(cap, _mono16Scratch.Length * 2)];
                        int flushed = _down48To16.Flush(_mono16Scratch.AsSpan(0, cap));
                        if (flushed <= 0) break;
                        if (useAec)
                        {
                            if (_clean16Scratch.Length < flushed)
                                _clean16Scratch = new float[Math.Max(flushed, _clean16Scratch.Length * 2)];
                            int cleaned = _aec!.ProcessMicrophoneMono16k(
                                _mono16Scratch.AsSpan(0, flushed),
                                _clean16Scratch.AsSpan(0, flushed),
                                nowUs,
                                forceProcessBufferedInput: true);
                            if (cleaned > 0)
                                EmitOutput16Locked(_clean16Scratch.AsSpan(0, cleaned));
                        }
                        else
                        {
                            EmitOutput16Locked(_mono16Scratch.AsSpan(0, flushed));
                        }
                    }
                }
                catch (Exception ex) { firstError ??= ex; }
                finally
                {
                    _down48To16.Dispose();
                    _down48To16 = null;
                }
            }

            if (FlushAecTailLocked(resetAecMicState) is { } aecErr)
                firstError ??= aecErr;
            return firstError;
        }

        private Exception? FlushAecTailLocked(bool resetAecMicState)
        {
            if (_aec is null) return null;
            Exception? error = null;
            try
            {
                if (_clean16Scratch.Length < 1024) _clean16Scratch = new float[1024];
                while (true)
                {
                    int aecTail = _aec.FlushMicrophoneMono16k(_clean16Scratch);
                    if (aecTail <= 0) break;
                    EmitOutput16Locked(_clean16Scratch.AsSpan(0, aecTail));
                }
            }
            catch (Exception ex) { error = ex; }
            if (resetAecMicState) _aec.ResetMicrophoneState();
            return error;
        }

        private void EmitOutput16Locked(ReadOnlySpan<float> out16)
        {
            if (out16.IsEmpty) return;
            long emitStart48k = _outputSampleCursor >= 0 ? _outputSampleCursor : 0;
            _outputSampleCursor = checked(emitStart48k + (long)out16.Length * 3);

            // Fast zero-roundtrip path: single 48k -> 16k resample shared by AEC3, voiceprint, and online ASR.
            if (_monoInner is not null)
            {
                long start16k = emitStart48k / 3;
                _lastSubmittedEnd48k = checked((start16k + out16.Length) * 3);
                _nemotron?.PushMono16k(out16);
                _tagger?.PushMono16k(out16, start16k);
                _monoInner.OnMono16kSamples(out16, start16k);
                return;
            }

            _lastSubmittedEnd48k = _outputSampleCursor;
            _nemotron?.PushMono16k(out16);

            int outFrames = out16.Length * 3;
            int outFloats = outFrames * 2;
            if (_up48StereoScratch.Length < outFloats)
                _up48StereoScratch = new float[Math.Max(outFloats, _up48StereoScratch.Length * 2)];

            for (int i = 0; i < out16.Length; i++)
            {
                float s0 = out16[i];
                float s1 = i + 1 < out16.Length ? out16[i + 1] : s0;
                for (int k = 0; k < 3; k++)
                {
                    float v = s0 + (s1 - s0) * (k / 3f);
                    int dst = (i * 3 + k) * 2;
                    _up48StereoScratch[dst] = v;
                    _up48StereoScratch[dst + 1] = v;
                }
            }

            ReadOnlySpan<float> cleanedStereo = _up48StereoScratch.AsSpan(0, outFloats);
            _tagger?.PushStereo48k(cleanedStereo, emitStart48k);
            _inner.OnSamples(cleanedStereo, emitStart48k);
        }

        private int Resample48kStereoTo16kMonoLocked(ReadOnlySpan<float> interleaved, int stereoFrames)
        {
            if (_down48To16 is null && !_resamplerFailed)
            {
                try { _down48To16 = new StreamingPcmResampler(48_000, 2, 16_000, 1); }
                catch { _resamplerFailed = true; }
            }

            if (_down48To16 is not null)
            {
                int cap = _down48To16.GetOutputCapacity(stereoFrames);
                if (_mono16Scratch.Length < cap)
                    _mono16Scratch = new float[Math.Max(cap, _mono16Scratch.Length * 2)];
                return _down48To16.Convert(interleaved, _mono16Scratch.AsSpan(0, cap));
            }

            int outCount = stereoFrames / 3;
            if (_mono16Scratch.Length < outCount)
                _mono16Scratch = new float[Math.Max(outCount, _mono16Scratch.Length * 2)];
            for (int i = 0; i < outCount; i++)
            {
                int b = i * 6;
                _mono16Scratch[i] = (interleaved[b] + interleaved[b + 1] + interleaved[b + 2]
                    + interleaved[b + 3] + interleaved[b + 4] + interleaved[b + 5]) * (1f / 6f);
            }
            return outCount;
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _down48To16?.Dispose();
                _down48To16 = null;
            }
        }
    }

    private sealed class CloudLiveObserverAdapter : ILiveTranscriptionSession
    {
        private readonly ILiveAsrChannelSession _session;
        private readonly DualTrackAecCoordinator? _aec;
        private readonly bool _isSystemTrack;
        private readonly Func<long>? _nowUs;
        private readonly Task<LiveTranscriptionResult> _completion;
        private readonly object _gate = new();
        private StreamingPcmResampler? _resampler;
        private bool _resamplerFailed;
        private float[] _mono16 = new float[4096];
        private float[] _clean16 = new float[4096];
        private long _totalSamples16k;
        private int _completed;

        public CloudLiveObserverAdapter(
            ILiveAsrChannelSession session,
            DualTrackAecCoordinator? aec,
            bool isSystemTrack,
            Func<long>? nowUs)
        {
            _session = session;
            _aec = aec;
            _isSystemTrack = isSystemTrack;
            _nowUs = nowUs;
            _completion = session.Completion.ContinueWith(t =>
            {
                IReadOnlyList<AsrTranscriptSegment> segs = t.IsCompletedSuccessfully ? t.Result : [];
                return new LiveTranscriptionResult(
                    session.Kind.ToString(),
                    "",
                    segs.Select((s, i) => new LiveTranscriptionUpdate(
                        i + 1, 1, s.StartMs * 48, s.EndMs * 48, s.Text, s.IsFinal, "云端识别")).ToArray(),
                    [], 0, 0, 0, _totalSamples16k * 3, false, t.IsFaulted ? t.Exception?.GetBaseException().Message : null,
                    RequestedMode: "cloud", EffectiveMode: "cloud");
            }, TaskScheduler.Default);
        }

        public Task<LiveTranscriptionResult> Completion => _completion;

        public void OnSamples(ReadOnlySpan<float> interleaved, long startSample)
        {
            if (Volatile.Read(ref _completed) != 0) return;
            int stereoFrames = interleaved.Length / 2;
            if (stereoFrames <= 0) return;

            float[] chunk;
            long start16;
            lock (_gate)
            {
                if (Volatile.Read(ref _completed) != 0) return;
                if (_isSystemTrack && _aec is not null)
                {
                    try { _aec.FeedSystemReferenceStereo48k(interleaved, _nowUs?.Invoke() ?? 0); } catch { }
                }

                int count = Convert48kTo16kLocked(interleaved, stereoFrames);
                if (count <= 0) return;

                if (!_isSystemTrack && _aec is { Enabled: true })
                {
                    if (_clean16.Length < count) _clean16 = new float[Math.Max(count, _clean16.Length * 2)];
                    int cleaned = _aec.ProcessMicrophoneMono16k(_mono16.AsSpan(0, count), _clean16.AsSpan(0, count), _nowUs?.Invoke() ?? 0);
                    if (cleaned <= 0) return;
                    chunk = new float[cleaned];
                    _clean16.AsSpan(0, cleaned).CopyTo(chunk);
                }
                else
                {
                    chunk = new float[count];
                    _mono16.AsSpan(0, count).CopyTo(chunk);
                }

                start16 = startSample / 3;
                _totalSamples16k += chunk.Length;
            }

            _ = _session.PushPcm16kAsync(chunk, start16).AsTask();
        }

        public void OnGap(long startSample, int frames) { }

        public void OnCompleted(long endSample, Exception? error)
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0) return;
            _ = _session.CompleteInputAsync().AsTask();
        }

        public void Cancel()
        {
            Interlocked.Exchange(ref _completed, 1);
            _session.Cancel();
        }

        public void Dispose()
        {
            Cancel();
            lock (_gate)
            {
                _resampler?.Dispose();
                _resampler = null;
            }
            _ = _session.DisposeAsync().AsTask();
        }

        private int Convert48kTo16kLocked(ReadOnlySpan<float> interleaved, int stereoFrames)
        {
            if (_resampler is null && !_resamplerFailed)
            {
                try { _resampler = new StreamingPcmResampler(48_000, 2, 16_000, 1); }
                catch { _resamplerFailed = true; }
            }
            if (_resampler is not null)
            {
                int cap = _resampler.GetOutputCapacity(stereoFrames);
                if (_mono16.Length < cap) _mono16 = new float[Math.Max(cap, _mono16.Length * 2)];
                return _resampler.Convert(interleaved, _mono16.AsSpan(0, cap));
            }
            int outCount = stereoFrames / 3;
            if (_mono16.Length < outCount) _mono16 = new float[Math.Max(outCount, _mono16.Length * 2)];
            for (int i = 0; i < outCount; i++)
            {
                int b = i * 6;
                _mono16[i] = (interleaved[b] + interleaved[b + 1] + interleaved[b + 2]
                    + interleaved[b + 3] + interleaved[b + 4] + interleaved[b + 5]) * (1f / 6f);
            }
            return outCount;
        }
    }

    private readonly AppSettings _settings;
    private readonly MeetingStore _store;
    private readonly ICapturePlatformServices _capture;
    private readonly AsrChannelRegistry _asrChannels;
    private readonly SecretVault _secrets;
    private readonly VoiceprintLibrary _voiceprints;
    private readonly Action _onMeetingSaved;
    private readonly Action<bool, bool, string>? _onRecordingVisualState;

    private readonly byte[] _bgraBuffer = new byte[PreviewMaxBytes];
    private readonly byte[] _rgbaBuffer = new byte[PreviewMaxBytes];
    private readonly UiTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private readonly Stopwatch _elapsed = new();
    private readonly ConcurrentDictionary<string, SimpleSegment> _liveMap = new();
    private readonly ConcurrentDictionary<string, string> _liveStateMap = new();
    private readonly List<VideoChunk> _videoChunks = [];
    private readonly List<string> _sysChunks = [];
    private readonly List<string> _micChunks = [];
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private readonly SemaphoreSlim _warmGate = new(1, 1);
    private readonly LiveTopicSummaryEngine _topicEngine = new();

    private SharedRecordingClock? _clock;
    private IScreenPreviewSession? _previewSession;
    private IAudioLevelMonitorSession? _sysMonitor;
    private IAudioLevelMonitorSession? _micMonitor;
    private IAudioLevelMonitorSession? _listenSysTap;
    private IAudioLevelMonitorSession? _listenMicTap;
    private IScreenRecordingSession? _screenSession;
    private IAudioRecordingSession? _sysSession;
    private IAudioRecordingSession? _micSession;

    private sealed record SpeakerJob(int Generation, string LiveKey, string DedupKey, LiveVoiceprintSpeakerTagger Tagger, long StartSample, long EndSample);

    private sealed class AudioSessionContext(int generation, LiveVoiceprintSpeakerTagger? sysTagger, LiveVoiceprintSpeakerTagger? micTagger)
    {
        public int Generation { get; } = generation;
        public LiveVoiceprintSpeakerTagger? SysTagger { get; } = sysTagger;
        public LiveVoiceprintSpeakerTagger? MicTagger { get; } = micTagger;
    }

    private SharedOfflineInferenceScheduler? _sharedScheduler;
    private SharedOnlineInferenceScheduler? _sharedOnlineScheduler;
    private ManagedSpeakerEmbeddingExtractor? _sharedSpeakerExtractor;
    private System.Threading.Channels.Channel<SpeakerJob>? _speakerChannel;
    private Task? _speakerWorkerTask;
    private string _warmSchedulerKey = "";
    private string? _listenTempDir;
    private DualTrackAecCoordinator? _aec;
    private DualTrackEchoGuard? _echoGuard;
    private GlossaryPostProcessor _glossary = new((IReadOnlyList<(string, string)>?)null);
    private ILiveTranscriptionSession? _sysAsr;
    private ILiveTranscriptionSession? _micAsr;
    private MicTrackObserver? _micObserver;
    private LiveVoiceprintSpeakerTagger? _sysSpeakerTagger;
    private LiveVoiceprintSpeakerTagger? _micSpeakerTagger;
    private LiveNemotronSession? _liveNemotron;
    private readonly ConcurrentDictionary<string, byte> _speakerAttemptedKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _speakerResolved = new(StringComparer.Ordinal);
    private readonly object _liveMapGate = new();
    private readonly List<string> _asrWarnings = [];
    private int _audioSessionGen;
    private long _speakerDedupSkipped;
    private long _speakerRequestsTotal;
    private long _speakerInferencesTotal;
    private long _speakerEvictedTotal;
    private long _speakerQueueDropped;
    private string _speakerTagStatus = "inactive";
    private string _sharedOnlineStatus = "inactive";
    private string _sharedOfflineStatus = "inactive";
    private string _lastVideoEncoderName = "";
    private bool? _lastVideoHardware;
    private bool _lastVideoFellBack;
    private long _lastVideoCapturedFrames;
    private long _lastVideoEncodedFrames;
    private long _lastVideoDroppedFrames;
    private long _lastVideoCopiedBytes;
    private long _lastVideoComparisons;
    private long _lastVideoIdenticalFrames;
    private long _lastVideoBypassedFrames;
    private long _onlineDecodeStepsTotal;
    private long _onlineSubmittedSamples16kTotal;
    private long _onlineDroppedFrames48kTotal;
    private long _onlineWakeupsTotal;
    private int _onlineNumThreadsLast;
    private string _onlineModelIdLast = "";
    private long _reviewSubmittedTotal;
    private long _reviewCompletedTotal;
    private long _reviewFailedTotal;
    private long _reviewCancelledTotal;
    private long _reviewDroppedTotal;
    private long _reviewQueueMsTotal;
    private long _reviewProcessMsTotal;

    private string? _stagingDir;
    private MeetingMeta? _activeMeeting;
    private ActiveRecordingState? _activeRecState;
    private readonly Dictionary<string, (string Text, string Speaker, long EndMs)> _flushedJsonlSnapshot = new(StringComparer.Ordinal);
    private readonly object _journalGate = new();
    private int _journalFlushing;
    private long _lastJournalFlushTick;
    private long _firstSysChunkOffsetMs = -1;
    private long _firstMicChunkOffsetMs = -1;
    private long _activeSysChunkStartMs;
    private long _activeMicChunkStartMs;
    private bool _videoTrackFailed;
    private bool _sysTrackFailed;
    private bool _micTrackFailed;
    private string? _curVideoPath;
    private string? _curSysPath;
    private string? _curMicPath;
    private int _videoChunkIdx;
    private int _audioChunkIdx;
    private long _videoSpanStartMs;
    private long _audioChunkOffsetMs;
    private DateTime _startedAt;
    private long _anchorUnixMs;
    private int _liveDirty;
    private readonly object _switchQueueGate = new();
    private string? _pendingVideoSwitchReason;
    private string? _pendingAudioSwitchReason;
    private bool _visible;
    private bool _switching;
    private bool _disposed;
    private float _lastSysPeak;
    private float _lastMicPeak;
    private float _sessionMaxSysPeak;
    private float _sessionMaxMicPeak;
    private string _lastTrayClock = "";

    public State<int> Mode { get; } = new(0); // 0=Display, 1=Window, 2=Region, 3=AudioOnly
    public State<IReadOnlyList<ScreenRecordingTarget>> Targets { get; } = new([]);
    public State<ScreenRecordingTarget?> SelectedTarget { get; } = new((ScreenRecordingTarget?)null);
    public State<ImageSource?> PreviewFrame { get; } = new((ImageSource?)null);
    public State<string> PreviewError { get; } = new("");
    public State<string> Status { get; } = new("");
    public State<bool> IsRecording { get; } = new(false);
    public State<bool> IsListeningOnly { get; } = new(false);
    public State<bool> IsPaused { get; } = new(false);
    public State<bool> IsBusy { get; } = new(false);
    public State<bool> IsSwitchingPipeline { get; } = new(false);
    public State<long> RecordedDiskBytes { get; } = new(0);
    public State<string> RecordedSizeText { get; } = new("0 KB");
    public State<bool> AsrWarmReady { get; } = new(false);
    public State<TimeSpan> Elapsed { get; } = new(TimeSpan.Zero);
    public State<string> DurationText { get; } = new("00:00");
    public State<List<SimpleSegment>> LiveSegments { get; } = new([]);
    public State<Dictionary<string, string>> LiveBadges { get; } = new([]);
    public State<IReadOnlyList<LiveTopicBlock>> LiveTopics { get; } = new([]);
    public State<string> LiveTopicStatus { get; } = new("等待足够讨论内容后按话题增量提炼");
    public State<bool> AutoTopicSummary { get; } = new(false);
    public State<bool> IsSummarizingTopic { get; } = new(false);
    public State<bool> IsCorrectingLive { get; } = new(false);
    public State<HashSet<string>> SelectedVoiceprintIds { get; } = new([]);
    public State<int> ExpectedSpeakerCount { get; } = new(0);
    public State<string> LiveSummary { get; } = new("");
    public State<string> LiveStatus { get; } = new("已就绪");
    public State<string> ActiveAecBackend { get; } = new("WebRTC AEC3");
    public State<string> ActiveChannelLabel { get; } = new("本地旗舰");
    public State<string> ActiveVideoEncoderLabel { get; } = new("待录制");
    public State<string> PipelineDetail { get; } = new("");
    public State<string> ActiveModelSummary { get; } = new("");
    public State<bool> HasAudioActivity { get; } = new(false);
    public State<MeetingMeta?> LastSavedMeeting { get; } = new((MeetingMeta?)null);
    public State<int> SwitchCount { get; } = new(0);

    /// <summary>Zero-rebuild audio telemetry event (sysNormalized 0..1, micNormalized 0..1) fired on UI thread.</summary>
    public event Action<float, float>? AudioLevelsSampled;

    public float CurrentSystemLevel => _lastSysPeak;
    public float CurrentMicLevel => _lastMicPeak;

    public string RegionX { get; set; } = "0";
    public string RegionY { get; set; } = "0";
    public string RegionWidth { get; set; } = "1280";
    public string RegionHeight { get; set; } = "720";
    public string MeetingNotes { get; set; } = "";

    public RecordingEngine(
        AppSettings settings,
        MeetingStore store,
        ICapturePlatformServices capture,
        AsrChannelRegistry asrChannels,
        SecretVault secrets,
        VoiceprintLibrary voiceprints,
        Action onMeetingSaved,
        Action<bool, bool, string>? onRecordingVisualState = null)
    {
        _settings = settings;
        _store = store;
        _capture = capture;
        _asrChannels = asrChannels;
        _secrets = secrets;
        _voiceprints = voiceprints;
        _onMeetingSaved = onMeetingSaved;
        _onRecordingVisualState = onRecordingVisualState;

        _timer.Tick += OnTick;
        ApplyHardwarePreferences();
        ProbeAecBackendLabel();
        UpdateLiveStatusText();
    }

    public async Task<IReadOnlyList<AudioDevice>> GetSystemDevicesAsync()
        => _capture.SystemAudioRecorder is IAudioDeviceSelector sel
            ? await sel.GetDevicesAsync().ConfigureAwait(false)
            : [];

    public async Task<IReadOnlyList<AudioDevice>> GetMicrophoneDevicesAsync()
        => _capture.MicrophoneRecorder is IAudioDeviceSelector sel
            ? await sel.GetDevicesAsync().ConfigureAwait(false)
            : [];

    public async Task<string?> GetDefaultSystemDeviceNameAsync()
        => _capture.SystemAudioRecorder is IDefaultAudioDeviceNameProvider prov
            ? await prov.GetDefaultDeviceNameAsync().ConfigureAwait(false)
            : null;

    public async Task<string?> GetDefaultMicrophoneDeviceNameAsync()
        => _capture.MicrophoneRecorder is IDefaultAudioDeviceNameProvider prov
            ? await prov.GetDefaultDeviceNameAsync().ConfigureAwait(false)
            : null;

    public void OnAsrModeChanged()
    {
        UpdateLiveStatusText();
        if (IsRecording.Value)
            _ = SwitchAudioOrAsrAsync("已无缝切换识别通道（画面与录制不中断）");
        else if (IsListeningOnly.Value)
            _ = RestartListenOnlyAsync();
    }

    private async Task RestartListenOnlyAsync()
    {
        await StopLiveCaptionOnlyAsync();
        await StartLiveCaptionOnlyAsync();
    }

    public void ApplyHardwarePreferences()
    {
        if (_capture.ScreenRecorder is ICursorCaptureControl cur)
            cur.IncludeCursor = _settings.IncludeCursor;
        if (_capture.ScreenRecorder is IApplicationCaptureExclusion exc)
            exc.ExcludeApplication = _settings.ExcludeAppFromCapture;
        if (_capture.ScreenRecorder is IVideoEncodingControl vidEnc)
        {
            (int? maxW, int? maxH) = _settings.GetMaxCaptureResolution();
            vidEnc.VideoEncoding = new VideoEncodingOptions(maxWidth: maxW, maxHeight: maxH);
        }
        if (_capture.MicrophoneRecorder is IMicrophoneDenoiseControl micDen)
            micDen.MicrophoneDenoiseEnabled = _settings.MicrophoneDenoise;
        if (_capture.SystemAudioRecorder is ISystemAudioGainControl gain)
            gain.SystemAudioGain = Math.Clamp(_settings.SystemAudioGain, 1.0f, 3.0f);
        if (_capture.SystemAudioRecorder is IAudioDeviceSelector sysSel)
            sysSel.RequestedDeviceId = NullIfEmpty(_settings.SystemAudioDeviceId);
        if (_capture.MicrophoneRecorder is IAudioDeviceSelector micSel)
            micSel.RequestedDeviceId = NullIfEmpty(_settings.MicrophoneDeviceId);

        _glossary = new GlossaryPostProcessor(_settings.GetGlossaryPairs());
        if (_aec is not null)
        {
            _aec.Enabled = _settings.Dsp.EnableAec;
            ActiveAecBackend.Value = _settings.Dsp.EnableAec ? _aec.ActiveBackendName : "已关闭";
        }
        else if (!_settings.Dsp.EnableAec)
        {
            ActiveAecBackend.Value = "已关闭";
        }

        UpdateLiveStatusText();
    }

    public void SetViewVisible(bool visible)
    {
        if (_disposed) return;
        _visible = visible;
        if (visible)
        {
            SyncPreviewNow();
            // Do NOT restart audio/ASR sessions when navigating back to the Record tab while active.
            if (!IsRecording.Value && !IsListeningOnly.Value)
                SyncAudioMonitors();
            _timer.Start();
        }
        else if (!IsRecording.Value && !IsListeningOnly.Value)
        {
            _timer.Stop();
            StopIdlePreview();
            StopAudioMonitors();
        }
    }

    private void ReleaseSharedScheduler()
    {
        SharedOfflineInferenceScheduler? old = Interlocked.Exchange(ref _sharedScheduler, null);
        _warmSchedulerKey = "";
        if (old is not null)
        {
            try { old.Dispose(); } catch { }
        }
        UiDispatcher.Post(() =>
        {
            if (!_disposed) AsrWarmReady.Value = false;
        });
    }

    private void InvalidateAudioSession()
    {
        lock (_liveMapGate)
            Interlocked.Increment(ref _audioSessionGen);
    }

    private void ResetLiveSessionBuffers()
    {
        lock (_liveMapGate)
        {
            Interlocked.Increment(ref _audioSessionGen);
            _liveMap.Clear();
            _liveStateMap.Clear();
            _speakerResolved.Clear();
            _speakerAttemptedKeys.Clear();
        }
    }

    private void StartSpeakerWorker()
    {
        StopSpeakerWorkerAsync(TimeSpan.FromSeconds(15), disposeResourcesOnTimeout: null).GetAwaiter().GetResult();
        // BoundedChannelFullMode.Wait makes non-blocking TryWrite() truthfully return false when full
        // (unlike DropWrite, which silently discards items while still returning true).
        var channel = System.Threading.Channels.Channel.CreateBounded<SpeakerJob>(
            new System.Threading.Channels.BoundedChannelOptions(64)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = System.Threading.Channels.BoundedChannelFullMode.Wait
            });
        _speakerChannel = channel;
        _speakerWorkerTask = Task.Factory.StartNew(
            async () =>
            {
                try
                {
                    await foreach (SpeakerJob job in channel.Reader.ReadAllAsync().ConfigureAwait(false))
                    {
                        if (job.Generation != Volatile.Read(ref _audioSessionGen)) continue;
                        try
                        {
                            string? spk = job.Tagger.IdentifyUtterance(job.StartSample, job.EndSample);
                            if (string.IsNullOrEmpty(spk)) continue;
                            lock (_liveMapGate)
                            {
                                // Re-verify Generation inside _liveMapGate so a timed-out worker can never write into a new session.
                                if (job.Generation != Volatile.Read(ref _audioSessionGen)) continue;
                                _speakerResolved[job.LiveKey] = spk;
                                if (_liveMap.TryGetValue(job.LiveKey, out SimpleSegment? cur))
                                    cur.Speaker = spk;
                            }
                            Volatile.Write(ref _liveDirty, 1);
                        }
                        catch { }
                    }
                }
                catch { }
            },
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    private (Action DisposeAction, Action CaptureMetrics) DetachSpeakerResources()
    {
        LiveVoiceprintSpeakerTagger? oldSysTagger = _sysSpeakerTagger; _sysSpeakerTagger = null;
        LiveVoiceprintSpeakerTagger? oldMicTagger = _micSpeakerTagger; _micSpeakerTagger = null;
        ManagedSpeakerEmbeddingExtractor? oldExtractor = Interlocked.Exchange(ref _sharedSpeakerExtractor, null);
        int captured = 0;
        void CaptureMetrics()
        {
            if (Interlocked.Exchange(ref captured, 1) != 0) return;
            if (oldSysTagger is not null) { _speakerRequestsTotal += oldSysTagger.RequestCount; _speakerInferencesTotal += oldSysTagger.InferenceCount; _speakerEvictedTotal += oldSysTagger.EvictedSkipCount; }
            if (oldMicTagger is not null) { _speakerRequestsTotal += oldMicTagger.RequestCount; _speakerInferencesTotal += oldMicTagger.InferenceCount; _speakerEvictedTotal += oldMicTagger.EvictedSkipCount; }
        }
        int disposed = 0;
        void DisposeOnce()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            try { oldSysTagger?.Dispose(); } catch { }
            try { oldMicTagger?.Dispose(); } catch { }
            try { oldExtractor?.Dispose(); } catch { }
        }
        return (DisposeOnce, CaptureMetrics);
    }

    private async Task<bool> StopSpeakerWorkerAsync(TimeSpan timeout, Action? disposeResourcesOnTimeout)
    {
        System.Threading.Channels.Channel<SpeakerJob>? ch = Interlocked.Exchange(ref _speakerChannel, null);
        Task? worker = Interlocked.Exchange(ref _speakerWorkerTask, null);
        if (ch is not null) ch.Writer.TryComplete();
        if (worker is null) return true;
        try
        {
            await worker.WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            InvalidateAudioSession();
            RecordAsrWarning($"speaker: 声纹队列排空超时 ({timeout.TotalSeconds:0}s)，已失效旧会话并延迟释放声纹资源。");
            ScheduleDeferredSpeakerDispose(worker, disposeResourcesOnTimeout);
            return false;
        }
        catch
        {
            InvalidateAudioSession();
            ScheduleDeferredSpeakerDispose(worker, disposeResourcesOnTimeout);
            return false;
        }
    }

    private static void ScheduleDeferredSpeakerDispose(Task worker, Action? disposeAction)
    {
        if (disposeAction is null) return;
        _ = worker.ContinueWith(
            _ => disposeAction(),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task TeardownSpeakerResourcesAsync(TimeSpan timeout)
    {
        (Action disposeOnce, Action captureMetrics) = DetachSpeakerResources();
        bool drained = await StopSpeakerWorkerAsync(timeout, disposeOnce).ConfigureAwait(false);
        captureMetrics();
        if (drained) disposeOnce();
    }

    private void TeardownSpeakerResourcesSync(TimeSpan timeout)
    {
        LiveNemotronSession? oldNemo = Interlocked.Exchange(ref _liveNemotron, null);
        if (oldNemo is not null)
        {
            try { oldNemo.Cancel(); oldNemo.Dispose(); } catch { }
        }
        System.Threading.Channels.Channel<SpeakerJob>? ch = Interlocked.Exchange(ref _speakerChannel, null);
        Task? worker = Interlocked.Exchange(ref _speakerWorkerTask, null);
        if (ch is not null) ch.Writer.TryComplete();
        (Action disposeOnce, Action captureMetrics) = DetachSpeakerResources();
        if (worker is null || worker.IsCompleted)
        {
            captureMetrics();
            disposeOnce();
            return;
        }
        bool drained = false;
        try { drained = worker.Wait(timeout); } catch { drained = false; }
        captureMetrics();
        if (drained)
        {
            disposeOnce();
        }
        else
        {
            InvalidateAudioSession();
            ScheduleDeferredSpeakerDispose(worker, disposeOnce);
        }
    }

    private void AccumulateOnlineAndReviewMetrics()
    {
        if (_sharedOnlineScheduler is { } sos)
        {
            try
            {
                SharedOnlineSchedulerMetrics om = sos.GetMetrics();
                _onlineModelIdLast = om.ModelId;
                _onlineNumThreadsLast = om.NumThreads;
                _onlineDecodeStepsTotal += om.DecodeSteps;
                _onlineSubmittedSamples16kTotal += om.SubmittedSamples16k;
                _onlineDroppedFrames48kTotal += om.DroppedFrames48k;
                _onlineWakeupsTotal += om.QueueWakeups;
            }
            catch { }
            try
            {
                AggregateReviewMetrics rm = sos.GetAggregateReviewMetrics();
                _reviewSubmittedTotal += rm.Submitted;
                _reviewCompletedTotal += rm.Completed;
                _reviewFailedTotal += rm.Failed;
                _reviewCancelledTotal += rm.Cancelled;
                _reviewDroppedTotal += rm.Dropped;
                _reviewQueueMsTotal += rm.TotalQueueMs;
                _reviewProcessMsTotal += rm.TotalProcessMs;
            }
            catch { }
        }
    }

    private void ResetSessionTelemetry()
    {
        _sessionMaxSysPeak = 0f;
        _sessionMaxMicPeak = 0f;
        _speakerDedupSkipped = 0;
        _speakerRequestsTotal = 0;
        _speakerInferencesTotal = 0;
        _speakerEvictedTotal = 0;
        _speakerQueueDropped = 0;
        _speakerTagStatus = "inactive";
        _sharedOnlineStatus = "inactive";
        _sharedOfflineStatus = "inactive";
        _lastVideoEncoderName = "";
        _lastVideoHardware = null;
        _lastVideoFellBack = false;
        _lastVideoCapturedFrames = 0;
        _lastVideoEncodedFrames = 0;
        _lastVideoDroppedFrames = 0;
        _lastVideoCopiedBytes = 0;
        _lastVideoComparisons = 0;
        _lastVideoIdenticalFrames = 0;
        _lastVideoBypassedFrames = 0;
        _onlineDecodeStepsTotal = 0;
        _onlineSubmittedSamples16kTotal = 0;
        _onlineDroppedFrames48kTotal = 0;
        _onlineWakeupsTotal = 0;
        _onlineNumThreadsLast = 0;
        _onlineModelIdLast = "";
        _reviewSubmittedTotal = 0;
        _reviewCompletedTotal = 0;
        _reviewFailedTotal = 0;
        _reviewCancelledTotal = 0;
        _reviewDroppedTotal = 0;
        _reviewQueueMsTotal = 0;
        _reviewProcessMsTotal = 0;
        lock (_liveMapGate)
        {
            _speakerResolved.Clear();
            _speakerAttemptedKeys.Clear();
        }
        lock (_asrWarnings) _asrWarnings.Clear();
    }

    private void RecordAsrWarning(string message)
    {
        lock (_asrWarnings)
        {
            if (_asrWarnings.Count < 16) _asrWarnings.Add(message);
        }
    }

    private async Task AwaitAndAuditSessionAsync(string trackLabel, ILiveTranscriptionSession? session)
    {
        if (session is null) return;
        try
        {
            LiveTranscriptionResult res = await session.Completion.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            if (res.Cancelled)
                RecordAsrWarning($"{trackLabel}: 识别已取消。");
            if (!string.IsNullOrWhiteSpace(res.Error))
                RecordAsrWarning($"{trackLabel}: {res.Error}");
            if (res.ReviewRun is { } rr && !string.IsNullOrWhiteSpace(rr.Error))
                RecordAsrWarning($"{trackLabel} (二遍复核): {rr.Error}");
            if (res.DroppedFrames > 0)
                RecordAsrWarning($"{trackLabel}: 丢帧 {res.DroppedFrames}");
            if (res.MissingFrames > 0)
                RecordAsrWarning($"{trackLabel}: 缺失采样 {res.MissingFrames}");
        }
        catch (TimeoutException)
        {
            RecordAsrWarning($"{trackLabel}: 停止收尾超时 (15s)，部分二遍复核可能未完成。");
        }
        catch (Exception ex)
        {
            RecordAsrWarning($"{trackLabel}: {ex.Message}");
        }
        finally
        {
            try { session.Dispose(); } catch { }
        }
    }

    private void ReleaseSharedOnlineScheduler()
    {
        SharedOnlineInferenceScheduler? old = Interlocked.Exchange(ref _sharedOnlineScheduler, null);
        if (old is not null)
        {
            try { old.Dispose(); } catch { }
        }
    }

    private void ReleaseSharedSpeakerExtractor()
    {
        ManagedSpeakerEmbeddingExtractor? old = Interlocked.Exchange(ref _sharedSpeakerExtractor, null);
        if (old is not null)
        {
            try { old.Dispose(); } catch { }
        }
    }

    private async Task<SharedOfflineInferenceScheduler> GetOrCreateSharedSchedulerAsync(LiveSentenceOptions opts, bool requireVad = true)
    {
        string glossaryFingerprint = opts.Glossary is { Count: > 0 }
            ? string.Join('\u001f', opts.Glossary.Select(g => $"{g.Wrong}\u001e{g.Correct}"))
            : "";
        string key = $"{opts.Model.Directory}|{opts.Language}|{opts.PunctuationRequested}|{opts.PunctuationModel?.Directory}|{opts.Hotwords}|{opts.VadProfile}|{opts.PreferTenVad}|{glossaryFingerprint}|{requireVad}";
        await _warmGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_sharedScheduler is not null && string.Equals(_warmSchedulerKey, key, StringComparison.Ordinal))
                return _sharedScheduler;

            _sharedScheduler?.Dispose();
            _sharedScheduler = null;
            _warmSchedulerKey = "";

            SharedOfflineInferenceScheduler created = await SharedOfflineInferenceScheduler.CreateAsync(opts, requireVad: requireVad).ConfigureAwait(false);
            _sharedScheduler = created;
            _warmSchedulerKey = key;
            UiDispatcher.Post(() => { if (!_disposed) AsrWarmReady.Value = true; });
            return created;
        }
        finally { _warmGate.Release(); }
    }

    /// <summary>
    /// Standalone Live Caption / Listen-Only test mode: streams Mic &amp;/or System Audio directly into the warm ASR
    /// pipeline with ZERO screen recording, ZERO media files written to disk, and ZERO meeting folders created!
    /// </summary>
    public async Task ToggleLiveCaptionOnlyAsync()
    {
        if (IsListeningOnly.Value) await StopLiveCaptionOnlyAsync();
        else await StartLiveCaptionOnlyAsync();
    }

    public async Task StartLiveCaptionOnlyAsync()
    {
        if (IsRecording.Value || IsListeningOnly.Value || IsBusy.Value) return;
        bool useSys = _settings.IncludeSystemAudio;
        bool useMic = _settings.IncludeMicrophone;
        if (!useSys && !useMic)
        {
            Status.Value = "请先开启系统声音或麦克风中的至少一项再试听字幕。";
            AppHost.Toast("未开启音源", "请打开麦克风或系统声音开关后再试听实时字幕。", ToastTone.Warning);
            return;
        }
        if (_settings.AsrMode is "off" or "offline")
        {
            _settings.AsrMode = "balanced";
            _ = _settings.SaveAsync();
        }

        IsBusy.Value = true;
        Status.Value = AsrWarmReady.Value ? "正在启动独立实时字幕（免录文件）…" : "正在按需加载识别模型并开启实时听写（不录文件）…";
        StopAudioMonitors();
        ApplyHardwarePreferences();

        _listenTempDir = Path.Combine(Path.GetTempPath(), "OpenCap_Listen_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
        Directory.CreateDirectory(_listenTempDir);
        _audioChunkIdx = 0;
        _audioChunkOffsetMs = 0;
        ResetLiveSessionBuffers();
        _topicEngine.Reset();
        LiveSegments.Value = [];
        LiveBadges.Value = [];
        LiveTopics.Value = [];
        LiveSummary.Value = "";
        LiveTopicStatus.Value = "等待足够讨论内容后按话题增量提炼";
        HasAudioActivity.Value = false;
        ResetSessionTelemetry();

        try
        {
            bool hadSysSession = _sysSession is not null;
            bool hadMicSession = _micSession is not null;
            await _sessionGate.WaitAsync();
            try
            {
                _echoGuard = new DualTrackEchoGuard();
                (IRecordedAudioObserver? sysObs, IRecordedAudioObserver? micObs) =
                    await PrepareAudioAsrPipelineAsync(_listenTempDir, useSys, useMic);

                if (useSys && _capture.SystemAudioRecorder is IAudioLevelMonitor sysMon)
                    _listenSysTap = sysMon.StartLevelMonitor(NullIfEmpty(_settings.SystemAudioDeviceId), sysObs);
                if (useMic && _capture.MicrophoneRecorder is IAudioLevelMonitor micMon)
                    _listenMicTap = micMon.StartLevelMonitor(NullIfEmpty(_settings.MicrophoneDeviceId), micObs);
            }
            finally { _sessionGate.Release(); }

            _elapsed.Restart();
            IsListeningOnly.Value = true;
            bool hasAsr = _sysAsr is not null || _micAsr is not null;
            if (hasAsr)
            {
                Status.Value = "独立实时听写中（不录屏、不存音视频文件，随时可复制全文或切入正式录制）";
                AppHost.Toast("实时字幕试听已开启", "当前不录制任何文件，说话后实时显示字幕，随时可复制。", ToastTone.Success);
            }
            else
            {
                Status.Value = "未检测到可用本地语音模型，仅能显示音量电平，请前往「设置与模型」下载或检查模型目录。";
                AppHost.Toast("未安装本地语音模型", "麦克风/系统声电平可正常检测，但需先安装本地语音模型才能转文字。", ToastTone.Warning);
            }
            _timer.Start();
        }
        catch (Exception ex)
        {
            Status.Value = "开启实时听写失败：" + ex.Message;
            AppHost.Toast("实时听写启动失败", ex.Message, ToastTone.Danger);
            await StopLiveCaptionOnlyAsync();
        }
        finally { IsBusy.Value = false; }
    }

    public async Task StopLiveCaptionOnlyAsync()
    {
        // Never tear down resources owned by an active full recording session.
        if (IsRecording.Value) return;
        // Always clean up partial startup resources even if neither level tap was created yet.
        bool hasAnyResource = IsListeningOnly.Value
            || _listenSysTap is not null || _listenMicTap is not null
            || _sysAsr is not null || _micAsr is not null
            || _sharedOnlineScheduler is not null || _sharedSpeakerExtractor is not null
            || _listenTempDir is not null;
        if (!hasAnyResource) return;

        await _sessionGate.WaitAsync();
        try
        {
            if (IsRecording.Value) return;
            double listenDurationSec = _elapsed.Elapsed.TotalSeconds;
            _listenSysTap?.Dispose(); _listenSysTap = null;
            _listenMicTap?.Dispose(); _listenMicTap = null;
            await AwaitAndAuditSessionAsync("system", _sysAsr); _sysAsr = null;
            await AwaitAndAuditSessionAsync("microphone", _micAsr); _micAsr = null;
            await TeardownSpeakerResourcesAsync(TimeSpan.FromSeconds(15));
            AccumulateOnlineAndReviewMetrics();
            ReleaseSharedOnlineScheduler();
            _micObserver?.Dispose(); _micObserver = null;
            _aec?.Dispose(); _aec = null;
            if (!IsRecording.Value) ReleaseSharedScheduler();
            if (_listenTempDir is not null) { TryDeleteDir(_listenTempDir); _listenTempDir = null; }
            WriteTelemetrySnapshot("listen_only", listenDurationSec, finalizationMs: 0);
            IsListeningOnly.Value = false;
            HasAudioActivity.Value = false;
            _elapsed.Stop();
            Status.Value = $"实时听写已停止（保留当前 {LiveSegments.Value.Count} 句字幕，可随时复制）";
            UpdateLiveStatusText();
        }
        finally
        {
            _sessionGate.Release();
            if (_visible && !IsRecording.Value) SyncAudioMonitors();
        }
    }

    public void ClearLiveTranscript()
    {
        lock (_liveMapGate)
        {
            _liveMap.Clear();
            _liveStateMap.Clear();
            _speakerResolved.Clear();
        }
        _topicEngine.Reset();
        LiveSegments.Value = [];
        LiveBadges.Value = [];
        LiveTopics.Value = [];
        LiveSummary.Value = "";
        LiveTopicStatus.Value = "已清空实时字幕与话题缓存";
    }

    public void SetMode(int mode)
    {
        int clamped = Math.Clamp(mode, 0, 3);
        if (Mode.Value == clamped) return;
        Mode.Value = clamped;
        PreviewFrame.Value = null;
        PreviewError.Value = "";
        _ = RefreshTargetsAsync(hotSwitchIfRecording: true);
    }

    public void SelectTarget(ScreenRecordingTarget target)
    {
        bool changed = SelectedTarget.Value?.Id != target.Id;
        SelectedTarget.Value = target;
        PreviewError.Value = "";
        if (IsRecording.Value && changed && Mode.Value != 3)
            _ = SwitchVideoSourceAsync($"已零中断切换画面至「{target.Label}」");
        else
            SyncPreviewNow();
    }

    public async Task RefreshTargetsAsync(bool hotSwitchIfRecording = false)
    {
        int mode = Mode.Value;
        if (mode == 3)
        {
            Targets.Value = [];
            SelectedTarget.Value = null;
            if (IsRecording.Value && hotSwitchIfRecording)
                await SwitchVideoSourceAsync("已切换为纯音频模式（系统声与麦克风保持连续）");
            else
                StopIdlePreview();
            return;
        }
        try
        {
            IReadOnlyList<ScreenRecordingTarget> list = mode == 1 && _capture.ScreenRecorder.SupportsWindows
                ? await _capture.ScreenRecorder.GetWindowsAsync()
                : await _capture.ScreenRecorder.GetDisplaysAsync();
            Targets.Value = list;
            ScreenRecordingTarget? cur = SelectedTarget.Value;
            SelectedTarget.Value = cur is not null && list.Any(t => t.Id == cur.Id)
                ? list.First(t => t.Id == cur.Id)
                : list.FirstOrDefault();

            if (IsRecording.Value && hotSwitchIfRecording)
                await SwitchVideoSourceAsync(mode == 1 ? "已切换为应用窗口录制" : "已切换为显示器录制");
            else
                SyncPreviewNow();
        }
        catch (Exception ex) { PreviewError.Value = ex.Message; }
    }

    public void SyncPreviewNow()
    {
        if (_disposed) return;
        if (IsRecording.Value)
        {
            StopIdlePreview();
            if (_screenSession is IScreenFrameTelemetry tel)
                tel.PreviewEnabled = _visible && _settings.ShowPreview && Mode.Value != 3;
            return;
        }
        if (!_visible || !_settings.ShowPreview || Mode.Value == 3 || SelectedTarget.Value is not { } target)
        {
            StopIdlePreview();
            return;
        }
        StopIdlePreview();
        if (_capture.ScreenPreviewRecorder is not { } previewRec)
        {
            PreviewError.Value = _capture.ScreenRecorder.CaptureNotice ?? "当前平台未提供画面预览";
            return;
        }
        try
        {
            ScreenRecordingRegion? region = Mode.Value == 2 ? ParseRegion(target) : null;
            _previewSession = previewRec.StartPreview(target.Id, region);
            PreviewError.Value = "";
        }
        catch (Exception ex) { PreviewError.Value = ex.Message; }
    }

    public void SyncAudioMonitors()
    {
        if (_disposed) return;
        ApplyHardwarePreferences();
        if (IsRecording.Value)
        {
            _ = SwitchAudioOrAsrAsync("已实时更新音源开关");
            return;
        }
        if (IsListeningOnly.Value)
        {
            _ = RestartListenOnlyAsync();
            return;
        }
        if (!_visible)
        {
            StopAudioMonitors();
            return;
        }

        if (_settings.IncludeSystemAudio)
        {
            if (_sysMonitor is { Error: not null }) { _sysMonitor.Dispose(); _sysMonitor = null; }
            if (_sysMonitor is null && _capture.SystemAudioRecorder is IAudioLevelMonitor mon)
            {
                try { _sysMonitor = mon.StartLevelMonitor(NullIfEmpty(_settings.SystemAudioDeviceId)); }
                catch { }
            }
        }
        else { _sysMonitor?.Dispose(); _sysMonitor = null; _lastSysPeak = 0f; }

        if (_settings.IncludeMicrophone)
        {
            if (_micMonitor is { Error: not null }) { _micMonitor.Dispose(); _micMonitor = null; }
            if (_micMonitor is null && _capture.MicrophoneRecorder is IAudioLevelMonitor mon)
            {
                try { _micMonitor = mon.StartLevelMonitor(NullIfEmpty(_settings.MicrophoneDeviceId)); }
                catch { }
            }
        }
        else { _micMonitor?.Dispose(); _micMonitor = null; _lastMicPeak = 0f; }
    }

    public async Task StartAsync()
    {
        if (IsRecording.Value || IsBusy.Value) return;
        if (IsListeningOnly.Value)
            await StopLiveCaptionOnlyAsync();
        if (!_capture.IsSupported)
        {
            Status.Value = _capture.ScreenRecorder.CaptureNotice ?? "当前平台暂不支持原生桌面录制。";
            AppHost.Toast("暂不支持当前平台录制", Status.Value, ToastTone.Warning);
            return;
        }

        int mode = Mode.Value;
        bool recordVideo = mode != 3;
        bool recordSys = _settings.IncludeSystemAudio;
        bool recordMic = _settings.IncludeMicrophone;

        if (!recordVideo && !recordSys && !recordMic)
        {
            Status.Value = "请至少开启画面、系统声音或麦克风中的一项。";
            return;
        }
        if (recordVideo && SelectedTarget.Value is null)
        {
            Status.Value = "请先选择录屏显示器或窗口。";
            return;
        }

        IsBusy.Value = true;
        Status.Value = "正在并行启动共享时钟录制与语音识别管线…";
        StopIdlePreview();
        StopAudioMonitors();
        ApplyHardwarePreferences();

        if (_settings.ExcludeAppFromCapture && recordVideo)
            _capture.SetCaptureExclusion(true);

        _startedAt = DateTime.Now;
        _anchorUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _firstSysChunkOffsetMs = -1;
        _firstMicChunkOffsetMs = -1;
        _activeSysChunkStartMs = 0;
        _activeMicChunkStartMs = 0;
        _videoTrackFailed = false;
        _sysTrackFailed = false;
        _micTrackFailed = false;
        _lastJournalFlushTick = Stopwatch.GetTimestamp();
        lock (_journalGate) _flushedJsonlSnapshot.Clear();

        try
        {
            string initialTitle = $"会议 {_startedAt:MM-dd HH:mm}";
            (MeetingMeta activeMeta, string stage) = _store.BeginActiveRecording(
                initialTitle,
                hasVideo: recordVideo,
                hasSystemAudio: recordSys,
                hasMicAudio: recordMic,
                micSpeakerMode: _settings.MicSpeakerMode,
                localUserSpeakerName: _settings.LocalUserSpeakerName,
                anchorUnixMs: _anchorUnixMs,
                ownerPid: Environment.ProcessId);
            _activeMeeting = activeMeta;
            _activeRecState = new ActiveRecordingState
            {
                MeetingId = activeMeta.Id,
                Title = activeMeta.Title,
                StartedAt = activeMeta.CreatedAt,
                AnchorUnixMs = _anchorUnixMs,
                OwnerPid = Environment.ProcessId,
                Status = "recording",
                HasVideo = recordVideo,
                HasSystemAudio = recordSys,
                HasMicAudio = recordMic,
                MicSpeakerMode = _settings.MicSpeakerMode,
                LocalUserSpeakerName = string.IsNullOrWhiteSpace(_settings.LocalUserSpeakerName) ? "我" : _settings.LocalUserSpeakerName.Trim(),
                FirstSystemOffsetMs = 0,
                FirstMicOffsetMs = 0
            };
            _stagingDir = stage;
            _videoChunks.Clear();
            _sysChunks.Clear();
            _micChunks.Clear();
            _videoChunkIdx = 0;
            _audioChunkIdx = 0;
            _videoSpanStartMs = 0;
            _audioChunkOffsetMs = 0;
            ResetLiveSessionBuffers();
            _topicEngine.Reset();
            LiveSegments.Value = [];
            LiveBadges.Value = [];
            LiveTopics.Value = [];
            LiveSummary.Value = "";
            LiveTopicStatus.Value = "等待足够讨论内容后按话题增量提炼";
            // Preserve MeetingNotes if the user pre-typed agenda/notes before clicking Start
            SwitchCount.Value = 0;
            ResetSessionTelemetry();

            await _sessionGate.WaitAsync();
            try
            {
                _clock = _capture.CreateSharedClock();
                _echoGuard = new DualTrackEchoGuard();

                // Prepare live ASR pipelines BEFORE starting capture so all 3 capture tracks start together on the shared clock!
                (IRecordedAudioObserver? sysObs, IRecordedAudioObserver? micObs) =
                    await PrepareAudioAsrPipelineAsync(stage, recordSys, recordMic);

                var startTasks = new List<Task>(3);
                if (recordVideo && SelectedTarget.Value is { } target)
                    startTasks.Add(StartVideoSessionAsync(stage, target));
                if (recordSys)
                    startTasks.Add(StartSystemAudioSessionAsync(stage, sysObs));
                if (recordMic)
                    startTasks.Add(StartMicAudioSessionAsync(stage, micObs));

                await Task.WhenAll(startTasks);
            }
            finally { _sessionGate.Release(); }

            _elapsed.Restart();
            Elapsed.Value = TimeSpan.Zero;
            DurationText.Value = "00:00";
            RecordedDiskBytes.Value = 0;
            RecordedSizeText.Value = "0 KB";
            IsPaused.Value = false;
            IsRecording.Value = true;
            _onRecordingVisualState?.Invoke(true, false, "00:00");
            Status.Value = recordVideo
                ? $"共享时钟录制中（{_capture.PlatformName} · 画面支持零中断热切）"
                : $"共享时钟纯音频录音中（{_capture.PlatformName}）";
            AppHost.Toast("已开始录制",
                _settings.ExcludeAppFromCapture && recordVideo
                    ? "已启用防套娃隐身保护 · 共享时钟同步采集"
                    : "共享时钟双轨同步采集中",
                ToastTone.Success);
            _timer.Start();
        }
        catch (Exception ex)
        {
            _capture.SetCaptureExclusion(false);
            Status.Value = "启动录制失败：" + ex.Message;
            AppHost.Toast("启动录制失败", ex.Message, ToastTone.Danger);
            await AbortSessionsAsync();
        }
        finally { IsBusy.Value = false; }
    }

    /// <summary>
    /// ZERO-DROP VIDEO HOT-SWITCH: Only cycles the screen capture session on the SAME <see cref="SharedRecordingClock"/>.
    /// Coalesces rapid clicks so the latest user selection is NEVER silently dropped.
    /// </summary>
    public async Task SwitchVideoSourceAsync(string reason)
    {
        if (!IsRecording.Value || _stagingDir is null) return;
        lock (_switchQueueGate)
        {
            _pendingVideoSwitchReason = reason;
            if (_switching) return;
            _switching = true;
        }
        await DrainPendingSwitchesAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Cycles only audio capture + ASR sessions on the same shared clock (leaves video recording untouched).
    /// Coalesces rapid toggles/device changes so turning Mic off->on or changing both devices ALWAYS converges
    /// to the exact latest settings instead of silently dropping the second change.
    /// </summary>
    public async Task SwitchAudioOrAsrAsync(string reason)
    {
        if (!IsRecording.Value || _stagingDir is null) return;
        lock (_switchQueueGate)
        {
            _pendingAudioSwitchReason = reason;
            if (_switching) return;
            _switching = true;
        }
        await DrainPendingSwitchesAsync().ConfigureAwait(false);
    }

    private async Task DrainPendingSwitchesAsync()
    {
        UiDispatcher.Post(() => { if (!_disposed) IsSwitchingPipeline.Value = true; });
        try
        {
            while (true)
            {
                string? videoReason;
                string? audioReason;
                lock (_switchQueueGate)
                {
                    videoReason = _pendingVideoSwitchReason;
                    audioReason = _pendingAudioSwitchReason;
                    _pendingVideoSwitchReason = null;
                    _pendingAudioSwitchReason = null;
                    if (videoReason is null && audioReason is null)
                    {
                        _switching = false;
                        return;
                    }
                }

                if (!IsRecording.Value || _stagingDir is not { } stage) continue;

                await _sessionGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (!IsRecording.Value) continue;
                    if (videoReason is not null)
                    {
                        bool recordVideo = Mode.Value != 3 && SelectedTarget.Value is not null;
                        if (!recordVideo && !_settings.IncludeSystemAudio && !_settings.IncludeMicrophone)
                        {
                            Status.Value = "录制中至少需保留画面、系统声或麦克风之一；未切换。";
                        }
                        else
                        {
                            Status.Value = "正在零中断切换画面源…";
                            long nowMs = (long)_elapsed.Elapsed.TotalMilliseconds;
                            await StopVideoSessionOnlyAsync(nowMs, stopSharedClock: false).ConfigureAwait(false);
                            _capture.SetCaptureExclusion(_settings.ExcludeAppFromCapture && recordVideo);
                            if (recordVideo && SelectedTarget.Value is { } target)
                                await StartVideoSessionAsync(stage, target).ConfigureAwait(false);
                            else
                            {
                                _videoSpanStartMs = nowMs;
                                PreviewFrame.Value = null;
                            }
                            SwitchCount.Value++;
                            Status.Value = $"{videoReason}（音轨与字幕零中断）";
                        }
                    }

                    if (audioReason is not null)
                    {
                        bool hasVideo = Mode.Value != 3 && _screenSession is not null;
                        bool recordSys = _settings.IncludeSystemAudio;
                        bool recordMic = _settings.IncludeMicrophone;
                        if (!hasVideo && !recordSys && !recordMic)
                        {
                            Status.Value = "录制中至少需保留画面、系统声或麦克风之一；未切换。";
                        }
                        else
                        {
                            Status.Value = "正在热切音频/识别管线…";
                            await StopAudioAndAsrOnlyAsync(stopSharedClock: false).ConfigureAwait(false);
                            _audioChunkOffsetMs = (long)_elapsed.Elapsed.TotalMilliseconds;

                            (IRecordedAudioObserver? sysObs, IRecordedAudioObserver? micObs) =
                                await PrepareAudioAsrPipelineAsync(stage, recordSys, recordMic).ConfigureAwait(false);

                            var trackErrors = new List<string>();
                            Task sysTask = recordSys
                                ? StartSystemAudioSessionAsync(stage, sysObs).ContinueWith(t =>
                                {
                                    if (t.IsFaulted) trackErrors.Add($"系统声音启动失败：{t.Exception?.GetBaseException().Message}");
                                }, TaskScheduler.Default)
                                : Task.CompletedTask;
                            Task micTask = recordMic
                                ? StartMicAudioSessionAsync(stage, micObs).ContinueWith(t =>
                                {
                                    if (t.IsFaulted) trackErrors.Add($"麦克风启动失败：{t.Exception?.GetBaseException().Message}");
                                }, TaskScheduler.Default)
                                : Task.CompletedTask;
                            await Task.WhenAll(sysTask, micTask).ConfigureAwait(false);

                            SwitchCount.Value++;
                            if (trackErrors.Count > 0)
                            {
                                string msg = string.Join("；", trackErrors);
                                Status.Value = $"音源热切部分失败：{msg}";
                                AppHost.Toast("音源热切失败", msg, ToastTone.Warning);
                            }
                            else
                            {
                                Status.Value = $"{audioReason}（画面录制持续不断）";
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    Status.Value = "切换失败：" + ex.Message;
                    AppHost.Toast("切换失败", ex.Message, ToastTone.Warning);
                }
                finally
                {
                    _sessionGate.Release();
                }
            }
        }
        finally
        {
            lock (_switchQueueGate) _switching = false;
            UiDispatcher.Post(() => { if (!_disposed) IsSwitchingPipeline.Value = false; });
        }
    }

    public void TogglePause()
    {
        if (!IsRecording.Value) return;
        bool next = !IsPaused.Value;
        try
        {
            if (_clock is not null)
            {
                if (next) _clock.Pause();
                else _clock.Resume();
            }
            else
            {
                if (next)
                {
                    if (_screenSession?.CanPause == true) _screenSession.Pause();
                    if (_sysSession?.CanPause == true) _sysSession.Pause();
                    if (_micSession?.CanPause == true) _micSession.Pause();
                }
                else
                {
                    if (_screenSession?.CanPause == true) _screenSession.Resume();
                    if (_sysSession?.CanPause == true) _sysSession.Resume();
                    if (_micSession?.CanPause == true) _micSession.Resume();
                }
            }

            if (next) _elapsed.Stop();
            else _elapsed.Start();

            IsPaused.Value = next;
            _onRecordingVisualState?.Invoke(true, next, DurationText.Value);
            Status.Value = next ? "共享时钟已暂停。" : "共享时钟已恢复录制。";
        }
        catch (Exception ex) { Status.Value = "暂停/继续失败：" + ex.Message; }
    }

    public async Task<MeetingMeta?> StopAsync()
    {
        if (!IsRecording.Value || IsBusy.Value) return null;
        IsBusy.Value = true;
        Status.Value = "正在停止共享时钟并封装多轨会议文件…";
        _elapsed.Stop();
        var finalizationSw = Stopwatch.StartNew();

        try
        {
            bool hadSysSession = _sysSession is not null;
            bool hadMicSession = _micSession is not null;
            await _sessionGate.WaitAsync();
            try
            {
                try { _clock?.Stop(); } catch { }
                long endMs = (long)_elapsed.Elapsed.TotalMilliseconds;
                await Task.WhenAll(
                    StopVideoSessionOnlyAsync(endMs, stopSharedClock: true),
                    StopAudioAndAsrOnlyAsync(stopSharedClock: true));
                _clock = null;
            }
            finally { _sessionGate.Release(); }

            IsRecording.Value = false;
            IsPaused.Value = false;
            _capture.SetCaptureExclusion(false);
            _onRecordingVisualState?.Invoke(false, false, "00:00");

            MeetingMeta? activeMeta = _activeMeeting;
            string? stage = _stagingDir;
            if (activeMeta is not null && _activeRecState is not null)
            {
                _activeRecState.Status = "finalizing";
                PersistActiveRecordingState();
            }
            FlushTranscriptJournal(force: true);
            if (string.IsNullOrWhiteSpace(stage) || !Directory.Exists(stage))
                throw new InvalidOperationException("录制分片目录丢失，已中止清理以防误删。");

            string? sysMaster = await ConcatAudioTrackAsync(_sysChunks, Path.Combine(stage, "master_sys.m4a"));
            string? micMaster = await ConcatAudioTrackAsync(_micChunks, Path.Combine(stage, "master_mic.m4a"));

            string? audioMaster = null;
            if (sysMaster is not null && micMaster is not null && FfmpegCli.IsAvailable)
            {
                Status.Value = "正在混音双路音轨（系统声 + 麦克风）…";
                audioMaster = Path.Combine(stage, "master_mix.m4a");
                await FfmpegCli.MixAudioAsync(sysMaster, micMaster, audioMaster);
            }
            else
            {
                audioMaster = sysMaster ?? micMaster;
            }

            List<string> validVideos = _videoChunks
                .Where(c => !string.IsNullOrWhiteSpace(c.Path) && File.Exists(c.Path) && new FileInfo(c.Path).Length > 0)
                .Select(c => c.Path!)
                .ToList();

            string? videoMaster = null;
            if (validVideos.Count == 1)
            {
                videoMaster = validVideos[0];
            }
            else if (validVideos.Count > 1 && FfmpegCli.IsAvailable)
            {
                Status.Value = $"正在拼接 {validVideos.Count} 段视频画面…";
                videoMaster = Path.Combine(stage, "master_video.mp4");
                await FfmpegCli.ConcatMediaAsync(validVideos, videoMaster);
            }

            string? finalMedia = null;
            if (videoMaster is not null && audioMaster is not null && FfmpegCli.IsAvailable)
            {
                Status.Value = "正在封装音视频成品…";
                finalMedia = Path.Combine(stage, "final.mp4");
                await FfmpegCli.MuxVideoAudioAsync(videoMaster, audioMaster, finalMedia);
            }
            else
            {
                finalMedia = videoMaster ?? audioMaster;
            }

            double durationSec = _elapsed.Elapsed.TotalSeconds;
            if (finalMedia is not null && FfmpegCli.IsAvailable)
            {
                try { durationSec = Math.Max(durationSec, (await FfmpegCli.ProbeAsync(finalMedia)).DurationSeconds); } catch { }
            }

            string title = activeMeta?.Title ?? $"会议 {_startedAt:MM-dd HH:mm}";
            MeetingMeta meta;
            if (activeMeta is not null)
            {
                meta = activeMeta;
                meta.DurationSeconds = durationSec;
                if (!string.IsNullOrWhiteSpace(finalMedia) && File.Exists(finalMedia))
                {
                    string ext = Path.GetExtension(finalMedia);
                    string mediaName = "recording" + (string.IsNullOrEmpty(ext) ? ".mp4" : ext);
                    string dest = Path.Combine(meta.FolderPath, mediaName);
                    string tmpDest = dest + ".tmp";
                    if (!string.Equals(Path.GetFullPath(finalMedia), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                    {
                        File.Move(finalMedia, tmpDest, overwrite: true);
                        File.Move(tmpDest, dest, overwrite: true);
                    }
                    meta.MediaFileName = mediaName;
                    meta.FileSizeBytes = new FileInfo(dest).Length;
                }
                _store.SaveMeta(meta);
            }
            else
            {
                meta = _store.CreateMeeting(title, finalMedia, copyMedia: false, durationSeconds: durationSec, sourceKind: "recording");
            }

            // Always retain dual-track stems when RetainAnalysisTracks OR SaveSeparateAudio is enabled
            // so speaker diarization and re-transcription keep full acoustic track isolation.
            bool keepDualTracks = _settings.RetainAnalysisTracks || _settings.SaveSeparateAudio;
            if (keepDualTracks && (sysMaster is not null || micMaster is not null))
            {
                string tracksDir = Path.Combine(meta.FolderPath, "tracks");
                Directory.CreateDirectory(tracksDir);
                bool hasSys = sysMaster is not null && (File.Exists(sysMaster) || (audioMaster == sysMaster && videoMaster is null && File.Exists(meta.MediaPath)));
                bool hasMic = micMaster is not null && (File.Exists(micMaster) || (audioMaster == micMaster && videoMaster is null && File.Exists(meta.MediaPath)));
                if (hasSys)
                {
                    string dst = Path.Combine(tracksDir, "system.m4a");
                    if (File.Exists(sysMaster!)) File.Move(sysMaster!, dst, overwrite: true);
                    else File.Copy(meta.MediaPath, dst, overwrite: true);
                }
                if (hasMic)
                {
                    string dst = Path.Combine(tracksDir, "microphone.m4a");
                    if (File.Exists(micMaster!)) File.Move(micMaster!, dst, overwrite: true);
                    else File.Copy(meta.MediaPath, dst, overwrite: true);
                }

                var manifest = new DualTrackManifest
                {
                    AnchorUnixMs = _anchorUnixMs,
                    SystemOffsetMs = _firstSysChunkOffsetMs >= 0 ? _firstSysChunkOffsetMs : 0,
                    MicOffsetMs = _firstMicChunkOffsetMs >= 0 ? _firstMicChunkOffsetMs : 0,
                    MicSpeakerMode = _settings.MicSpeakerMode,
                    HasSystemTrack = hasSys,
                    HasMicTrack = hasMic,
                    SystemTrackFile = "tracks/system.m4a",
                    MicTrackFile = "tracks/microphone.m4a",
                    AudioFilterApplied = ActiveAecBackend.Value
                };
                _store.SaveDualTrackManifest(meta, manifest);
            }

            List<SimpleSegment> segs;
            lock (_liveMapGate)
            {
                foreach ((string liveKey, string resolved) in _speakerResolved)
                {
                    if (_liveMap.TryGetValue(liveKey, out SimpleSegment? existing) && !string.IsNullOrEmpty(resolved))
                        existing.Speaker = resolved;
                }
                segs = _liveMap.Values.OrderBy(s => s.StartMs).ToList();
            }
            if (segs.Count > 0) _store.SaveTranscript(meta, segs);
            if (!string.IsNullOrWhiteSpace(MeetingNotes)) _store.SaveNotes(meta, MeetingNotes);
            if (!string.IsNullOrWhiteSpace(LiveSummary.Value)) _store.SaveSummary(meta, LiveSummary.Value);

            if (_settings.AutoAiCorrectionAfterStop && segs.Count > 0)
            {
                Status.Value = "正在进行录后全文上下文 AI 校对…";
                try
                {
                    await AiTranscriptCorrector.CorrectAsync(_settings, _secrets, _store, meta, segs);
                    _store.SaveTranscript(meta, segs);
                }
                catch { /* Keep verified local transcript intact on AI error */ }
            }

            // Delete fragments/ and recording.state.json ONLY when ALL expected tracks finalized cleanly,
            // no FFmpeg degradation occurred, stage is strictly <meetingDir>/fragments, final media is
            // verified non-empty, AND no leftover raw fragments remain.
            bool anyTrackFailed = _videoTrackFailed || _sysTrackFailed || _micTrackFailed;
            bool degradedOutput = !FfmpegCli.IsAvailable
                && (validVideos.Count > 1 || _sysChunks.Count > 1 || _micChunks.Count > 1
                    || (videoMaster is not null && audioMaster is not null)
                    || (sysMaster is not null && micMaster is not null));
            bool multiChunkAudioUnverified = _audioChunkIdx > 1
                || _sysChunks.Count > 1
                || _micChunks.Count > 1
                || _firstSysChunkOffsetMs > 0
                || _firstMicChunkOffsetMs > 0;
            bool expectedTracksOk = (_activeRecState?.HasVideo != true || videoMaster is not null)
                && (_activeRecState?.HasSystemAudio != true || sysMaster is not null)
                && (_activeRecState?.HasMicAudio != true || micMaster is not null);
            bool mediaVerified = !string.IsNullOrWhiteSpace(meta.MediaFileName) && File.Exists(meta.MediaPath) && new FileInfo(meta.MediaPath).Length > 0;
            bool isMeetingFragmentsDir = activeMeta is not null && IsDirectFragmentsChild(activeMeta.FolderPath, stage);
            bool hasLeftoverFragments = Directory.Exists(stage) && Directory.EnumerateFiles(stage, ".opencap-tmp-*").Any(f => new FileInfo(f).Length > 0);
            if (!anyTrackFailed && !degradedOutput && !multiChunkAudioUnverified && expectedTracksOk && mediaVerified && isMeetingFragmentsDir && !hasLeftoverFragments)
            {
                MeetingStore.DeleteRecordingState(meta.FolderPath);
                TryDeleteDir(stage);
            }
            else if (activeMeta is not null && _activeRecState is not null)
            {
                bool onlyMultiChunkHold = !anyTrackFailed && !degradedOutput && expectedTracksOk && mediaVerified && isMeetingFragmentsDir && !hasLeftoverFragments && multiChunkAudioUnverified;
                _activeRecState.Status = onlyMultiChunkHold ? "preserved" : "recovery_pending";
                PersistActiveRecordingState();
                string reason = onlyMultiChunkHold
                    ? "本次录制含多段音频热切，已保留原始 fragments/ 供时间轴复核。"
                    : degradedOutput
                        ? "未检测到 FFmpeg，成品可能未完整合并；已保留原始 fragments/ 分片。"
                        : "部分音视频轨未完全收尾，已保留原始 fragments/ 与 recording.state.json 以便下次启动恢复。";
                RecordAsrWarning(reason);
            }
            _stagingDir = null;
            _activeMeeting = null;
            _activeRecState = null;
            lock (_journalGate) _flushedJsonlSnapshot.Clear();
            _videoChunks.Clear();
            _sysChunks.Clear();
            _micChunks.Clear();
            LastSavedMeeting.Value = meta;
            bool sysAllSilent = hadSysSession && _sessionMaxSysPeak <= 0.0001f;
            bool micAllSilent = hadMicSession && _sessionMaxMicPeak <= 0.0001f;
            string silenceHint = sysAllSilent && micAllSilent
                ? "（警告：系统声与麦克风全程未检测到声音，请检查设备/音量/音效增强）"
                : sysAllSilent
                    ? "（提示：系统声全程未检测到声音，可检查播放设备/系统音量或在设置开启双轨独立备份）"
                    : "";
            string encoderSummary = !string.IsNullOrWhiteSpace(_lastVideoEncoderName)
                ? $" · 编码器：{_lastVideoEncoderName}{(_lastVideoHardware == true ? "(硬编)" : _lastVideoHardware == false ? "(软编)" : "")}"
                : "";
            string warnSummary;
            lock (_asrWarnings)
            {
                warnSummary = _asrWarnings.Count > 0 ? $" · 识别提示：{_asrWarnings.Count} 项" : "";
            }
            finalizationSw.Stop();
            WriteTelemetrySnapshot(finalMedia?.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) == true ? "video_audio" : "audio_only",
                durationSec, finalizationSw.ElapsedMilliseconds);
            Status.Value = $"已保存：{meta.Title}（{meta.DurationLabel}，{segs.Count} 句字幕{encoderSummary}{warnSummary}）{silenceHint}";
            if (sysAllSilent)
            {
                AppHost.Toast(
                    micAllSilent ? "未检测到录制声音" : "系统声音全程静音",
                    "请在「设置 → 音频与降噪 DSP」开启双轨独立备份，并检查默认播放设备、系统音量或音效增强。",
                    ToastTone.Warning);
            }
            Elapsed.Value = TimeSpan.Zero;
            DurationText.Value = "00:00";
            RecordedDiskBytes.Value = 0;
            RecordedSizeText.Value = "0 KB";
            UpdateLiveStatusText();
            _onMeetingSaved();
            return meta;
        }
        catch (Exception ex)
        {
            Status.Value = "保存录制失败：" + ex.Message;
            IsRecording.Value = false;
            IsPaused.Value = false;
            _capture.SetCaptureExclusion(false);
            _onRecordingVisualState?.Invoke(false, false, "00:00");
            return null;
        }
        finally
        {
            IsBusy.Value = false;
            if (_visible) { SyncPreviewNow(); SyncAudioMonitors(); }
        }
    }

    public Task GenerateLiveSummaryAsync() => RunIncrementalTopicSummaryAsync(force: true, finalizeAll: false);

    public async Task RunIncrementalTopicSummaryAsync(bool force, bool finalizeAll = false)
    {
        List<SimpleSegment> segs = LiveSegments.Value;
        if (segs.Count == 0 || IsSummarizingTopic.Peek()) return;
        IsSummarizingTopic.Value = true;
        LiveTopicStatus.Value = force ? "正在按话题增量提炼新增字幕（保留已归档话题）…" : "检测到话题边界，正在自动增量提炼…";
        try
        {
            Dictionary<string, string> badges = LiveBadges.Value;
            (bool updated, string msg) = await _topicEngine.ProcessIncrementalAsync(
                _settings, _secrets, segs, badges, force: force, finalizeAll: finalizeAll);
            if (updated)
            {
                LiveTopics.Value = _topicEngine.Topics;
                LiveSummary.Value = _topicEngine.RenderMarkdown();
            }
            if (!string.IsNullOrWhiteSpace(msg))
                LiveTopicStatus.Value = msg;
        }
        catch (Exception ex)
        {
            LiveTopicStatus.Value = "AI 话题提炼失败：" + ex.Message;
        }
        finally
        {
            IsSummarizingTopic.Value = false;
        }
    }

    private async Task StartVideoSessionAsync(string stage, ScreenRecordingTarget target)
    {
        ApplyHardwarePreferences();
        int idx = ++_videoChunkIdx;
        _curVideoPath = Path.Combine(stage, $"v_{idx:D3}.mp4");
        _videoSpanStartMs = (long)_elapsed.Elapsed.TotalMilliseconds;

        int fps = _settings.QualityPreset switch
        {
            "compact" => 10,
            "quality" => 30,
            _ => Math.Clamp(_settings.Fps, 10, 30)
        };
        VideoEncoderPreference encPref = _settings.VideoEncoderPreference switch
        {
            "hardware" => VideoEncoderPreference.HardwareOnly,
            "software" => VideoEncoderPreference.SoftwareOnly,
            _ => VideoEncoderPreference.Automatic
        };
        ScreenRecordingRegion? region = Mode.Value == 2 ? ParseRegion(target) : null;

        if (_clock is not null && _capture.ScreenRecorder is ISharedClockScreenRecorder sharedScreen)
        {
            _screenSession = await sharedScreen.StartWithSharedClockAsync(
                target.Id, _curVideoPath, fps, region, encPref, _clock);
        }
        else if (region is not null)
        {
            _screenSession = await _capture.ScreenRecorder.StartRegionAsync(target.Id, _curVideoPath, fps, region, encPref);
        }
        else
        {
            _screenSession = await _capture.ScreenRecorder.StartAsync(target.Id, _curVideoPath, fps, encPref);
        }

        if (_screenSession is IVideoEncodingSession encSess && encSess.EncodingEvidence is { } ev)
        {
            _lastVideoEncoderName = ev.EncoderName;
            _lastVideoHardware = ev.Hardware;
            _lastVideoFellBack = ev.FellBack;
            ActiveVideoEncoderLabel.Value = $"{ev.EncoderName}{(ev.Hardware ? " (GPU硬编)" : ev.FellBack ? " (回退软编)" : " (软编)")}";
        }
        if (_screenSession is IScreenFrameTelemetry tel)
            tel.PreviewEnabled = _visible && _settings.ShowPreview;
        RegisterActiveFragment("video", _screenSession?.PartialPath, _curVideoPath, _videoSpanStartMs);
    }

    private async Task StopVideoSessionOnlyAsync(long nowMs, bool stopSharedClock)
    {
        if (_screenSession is { } sc)
        {
            // Isolate telemetry collection completely so a metrics failure can NEVER skip StopAsync().
            try
            {
                if (sc is IScreenFrameTelemetry tel)
                {
                    ScreenFrameMetrics fm = tel.GetFrameMetrics();
                    _lastVideoCopiedBytes += fm.CopiedBytes;
                    _lastVideoComparisons += fm.ContentComparisons;
                    _lastVideoIdenticalFrames += fm.IdenticalFrames;
                    _lastVideoBypassedFrames += fm.ComparisonBypassedFrames;
                }
            }
            catch { }

            try
            {
                ScreenRecordingResult sr = stopSharedClock
                    ? await sc.StopAsync()
                    : await sc.StopSegmentAsync();
                if (!string.IsNullOrWhiteSpace(sr.EncoderName)) _lastVideoEncoderName = sr.EncoderName;
                if (sr.HardwareEncoding.HasValue) _lastVideoHardware = sr.HardwareEncoding;
                _lastVideoFellBack = sr.EncoderFellBack;
                _lastVideoCapturedFrames += sr.CapturedFrames;
                _lastVideoEncodedFrames += sr.EncodedFrames;
                _lastVideoDroppedFrames += sr.DroppedFrames;
                string? saved = sr.Saved ? (sr.Path ?? _curVideoPath) : null;
                if (!string.IsNullOrWhiteSpace(saved) && File.Exists(saved) && new FileInfo(saved).Length > 0)
                {
                    _videoChunks.Add(new VideoChunk(saved, Math.Max(0, nowMs - _videoSpanStartMs)));
                    RecordChunkInState(isVideo: true, isSystem: false, saved, offsetMs: _videoSpanStartMs);
                }
                else
                {
                    _videoTrackFailed = true;
                    RecordAsrWarning($"video: 分片未正常发布，已保留原始分片 ({sr.PartialPath})。");
                }
            }
            catch (Exception ex) { _videoTrackFailed = true; RecordAsrWarning("video: " + ex.Message); }
            _screenSession = null;
            _curVideoPath = null;
        }
    }

    private async Task StartSystemAudioSessionAsync(string stage, IRecordedAudioObserver? observer)
    {
        int idx = _audioChunkIdx;
        _curSysPath = Path.Combine(stage, $"sys_{idx:D3}.m4a");
        _activeSysChunkStartMs = _audioChunkOffsetMs;
        if (_firstSysChunkOffsetMs < 0) _firstSysChunkOffsetMs = _audioChunkOffsetMs;
        if (_clock is not null && _capture.SystemAudioRecorder is ISharedClockAudioRecorder sharedSys)
            _sysSession = await sharedSys.StartWithSharedClockAsync(_curSysPath, _clock, observer);
        else if (observer is not null && _capture.SystemAudioRecorder is IRealtimeAudioRecorder rtSys)
            _sysSession = await rtSys.StartAsync(_curSysPath, observer);
        else
            _sysSession = await _capture.SystemAudioRecorder.StartAsync(_curSysPath);
        RegisterActiveFragment("system", _sysSession?.FragmentPath, _curSysPath, _activeSysChunkStartMs);
    }

    private async Task StartMicAudioSessionAsync(string stage, IRecordedAudioObserver? observer)
    {
        int idx = _audioChunkIdx;
        _curMicPath = Path.Combine(stage, $"mic_{idx:D3}.m4a");
        _activeMicChunkStartMs = _audioChunkOffsetMs;
        if (_firstMicChunkOffsetMs < 0) _firstMicChunkOffsetMs = _audioChunkOffsetMs;
        if (_clock is not null && _capture.MicrophoneRecorder is ISharedClockAudioRecorder sharedMic)
            _micSession = await sharedMic.StartWithSharedClockAsync(_curMicPath, _clock, observer);
        else if (observer is not null && _capture.MicrophoneRecorder is IRealtimeAudioRecorder rtMic)
            _micSession = await rtMic.StartAsync(_curMicPath, observer);
        else
            _micSession = await _capture.MicrophoneRecorder.StartAsync(_curMicPath);
        RegisterActiveFragment("microphone", _micSession?.FragmentPath, _curMicPath, _activeMicChunkStartMs);
    }

    private async Task<(IRecordedAudioObserver? SysObs, IRecordedAudioObserver? MicObs)> PrepareAudioAsrPipelineAsync(
        string stage, bool recordSys, bool recordMic)
    {
        int idx = ++_audioChunkIdx;
        int sessionGen;
        lock (_liveMapGate)
        {
            sessionGen = Interlocked.Increment(ref _audioSessionGen);
            _speakerAttemptedKeys.Clear();
        }
        long offsetMs = _audioChunkOffsetMs;
        string mode = _settings.AsrMode;
        _sharedOnlineStatus = "inactive";
        _sharedOfflineStatus = "inactive";
        _speakerTagStatus = "inactive";

        // Initialize WebRTC AEC3 whenever both System + Mic are active and AEC is enabled
        _aec?.Dispose();
        _aec = null;
        if (recordSys && recordMic && _settings.Dsp.EnableAec)
        {
            _aec = new DualTrackAecCoordinator(preferWebRtc: true);
            ActiveAecBackend.Value = _aec.ActiveBackendName;
        }
        else
        {
            ActiveAecBackend.Value = _settings.Dsp.EnableAec ? "待双轨激活" : "已关闭";
        }

        if (mode is "off" or "offline")
        {
            UpdateLiveStatusText();
            return (null, null);
        }

        Func<long>? hostNowUs = _capture.SystemAudioRecorder is ISharedClockSource clkSrc
            ? clkSrc.SharedClockNowMicroseconds
            : null;

        InstalledSpeakerModels? speakerModel = _settings.EnableLiveSpeakerTag ? ResolveSpeakerModel() : null;
        IReadOnlyList<VoiceprintProfile> allVoices = _voiceprints.GetSnapshot();
        HashSet<string> selectedIds = SelectedVoiceprintIds.Peek();
        IReadOnlyList<VoiceprintProfile> knownVoices = selectedIds.Count > 0
            ? allVoices.Where(v => selectedIds.Contains(v.Id)).ToArray()
            : allVoices;
        string localUser = string.IsNullOrWhiteSpace(_settings.LocalUserSpeakerName) ? "我" : _settings.LocalUserSpeakerName.Trim();
        bool singleUserMic = _settings.MicSpeakerMode == MicSpeakerMode.SingleUserMe;
        int expectedTotal = Math.Clamp(ExpectedSpeakerCount.Peek(), 0, 20);
        int sysMaxSpeakers = expectedTotal > 0
            ? Math.Max(1, expectedTotal - (recordMic && singleUserMic ? 1 : 0))
            : 12;
        int micMaxSpeakers = expectedTotal > 0 ? expectedTotal : 12;
        float knownMatchThreshold = selectedIds.Count > 0 ? 0.56f : 0.60f;
        string effectiveHotwords = _settings.GetEffectiveHotwords();
        IReadOnlyList<(string Wrong, string Correct)> effectiveGlossary = _settings.GetGlossaryPairs();

        ReleaseSharedSpeakerExtractor();
        LiveNemotronSession? staleNemo = Interlocked.Exchange(ref _liveNemotron, null);
        if (staleNemo is not null) { staleNemo.Cancel(); staleNemo.Dispose(); }

        LiveNemotronSession? sysNemo = null;
        LiveNemotronSession? micNemo = null;
        // First principles: keep at most ONE live Nemotron stream to stay well below 1.0x CPU:
        //   - Multi-person room mic (recordMic && !singleUserMic): attach Nemotron to Microphone (where overlap happens).
        //   - Single-user mic online meeting: attach Nemotron to System Audio (mic is guaranteed to be "我", 0 CPU).
        bool wantNemoOnMic = recordMic && !singleUserMic;
        bool wantNemoOnSys = !wantNemoOnMic && recordSys;
        NemotronDiarizationInstall? nemoInstall = ResolveLiveNemotronInstall();
        if (mode != "cloud" && _settings.EnableLiveSpeakerTag && nemoInstall is not null && (wantNemoOnMic || wantNemoOnSys))
        {
            try
            {
                LiveNemotronSession liveNemo = await LiveNemotronSession.StartAsync(
                    nemoInstall,
                    snap => OnNemotronSnapshot(sessionGen, forMic: wantNemoOnMic, hasOtherTrack: wantNemoOnMic ? recordSys : recordMic, offsetMs, snap),
                    msg => RecordAsrWarning(msg));
                _liveNemotron = liveNemo;
                if (wantNemoOnMic) micNemo = liveNemo;
                else sysNemo = liveNemo;
            }
            catch (Exception ex)
            {
                RecordAsrWarning($"实时 NVIDIA Nemotron-3-Diarization 启动失败，回退 Sherpa-ONNX：{ex.Message}");
                AppHost.Toast("实时 Nemotron 未启用", $"已自动回退 Sherpa-ONNX：{ex.Message}", ToastTone.Warning);
            }
        }

        // Skip Sherpa embedding extractor (~40 MB RAM + extra CPU thread) whenever Nemotron covers the only track needing diarization.
        bool needSysSherpa = recordSys && sysNemo is null;
        bool needMicSherpa = recordMic && !singleUserMic && micNemo is null;
        // Cloud ASR mode consumes server-side diarization directly; avoid spinning up an unused local voiceprint extractor.
        bool needLocalSpeakerTagger = mode != "cloud" && speakerModel is not null && (needSysSherpa || needMicSherpa);
        if (needLocalSpeakerTagger)
        {
            string embPath = Path.Combine(speakerModel!.Directory, speakerModel.EmbeddingFileName);
            if (File.Exists(embPath))
            {
                string embSha256 = VoiceprintLibrary.ComputeFileSha256Cached(embPath);
                var sharedEmb = new ManagedSpeakerEmbeddingExtractor(embPath, threads: 1);
                _sharedSpeakerExtractor = sharedEmb;
                if (needSysSherpa)
                    _sysSpeakerTagger = new LiveVoiceprintSpeakerTagger(sharedEmb, threshold: 0.54f, prefix: recordMic ? "对方·" : "说话人 ", knownProfiles: knownVoices, knownThreshold: knownMatchThreshold, maxSpeakers: sysMaxSpeakers, modelId: speakerModel.EmbeddingFileName, knownMinMargin: 0.08f, modelSha256: embSha256);
                if (needMicSherpa)
                    _micSpeakerTagger = new LiveVoiceprintSpeakerTagger(sharedEmb, threshold: 0.54f, prefix: "说话人 ", knownProfiles: knownVoices, knownThreshold: knownMatchThreshold, maxSpeakers: micMaxSpeakers, modelId: speakerModel.EmbeddingFileName, knownMinMargin: 0.08f, modelSha256: embSha256);
                StartSpeakerWorker();
                _speakerTagStatus = micNemo is not null ? "nemotron_mic+sherpa_sys"
                    : sysNemo is not null ? "nemotron_sys+sherpa_mic"
                    : $"shared:{speakerModel.EmbeddingFileName}:t1";
            }
            else
            {
                _speakerTagStatus = (micNemo ?? sysNemo) is not null ? "nemotron:streaming:16k" : "missing_model_file";
                RecordAsrWarning($"声纹模型文件缺失：{speakerModel.EmbeddingFileName}");
            }
        }
        else if (_settings.EnableLiveSpeakerTag)
        {
            _speakerTagStatus = micNemo is not null ? "nemotron:streaming:16k:mic"
                : sysNemo is not null ? "nemotron:streaming:16k:sys"
                : mode == "cloud" ? "cloud_native" : (speakerModel is null ? "model_not_installed" : "single_user_mic");
        }
        string nemoBadge = micNemo is not null
            ? " + 实时 NVIDIA Nemotron-3-Diarization(麦克风)"
            : sysNemo is not null
                ? " + 实时 NVIDIA Nemotron-3-Diarization(系统声)"
                : "";
        var sessionCtx = new AudioSessionContext(sessionGen, _sysSpeakerTagger, _micSpeakerTagger);

        // Cloud ASR branch (with explicit privacy consent + automatic fallback to local flagship!)
        if (mode == "cloud")
        {
            AsrChannelProfile cloudProfile = ResolveCloudChannelProfile();
            if (_settings.CloudAsrConsentGranted && _asrChannels.TryGet(cloudProfile.Kind, out IAsrChannelProvider? provider) && provider is not null)
            {
                try
                {
                    string apiKey = await _secrets.GetAsrKeyAsync(cloudProfile);
                    IRecordedAudioObserver? sysCloud = null;
                    IRecordedAudioObserver? micCloud = null;

                    if (recordSys)
                    {
                        var req = BuildAsrRequest(cloudProfile, apiKey, "system");
                        var prog = new Progress<AsrTranscriptSegment>(seg =>
                            OnCloudSegment($"sys{idx}", recordMic ? "对方" : "", offsetMs, seg, isSystem: true));
                        ILiveAsrChannelSession session = await provider.StartLiveAsync(req, prog);
                        _sysAsr = new CloudLiveObserverAdapter(session, _aec, isSystemTrack: true, hostNowUs);
                        sysCloud = _sysAsr;
                    }
                    if (recordMic)
                    {
                        var req = BuildAsrRequest(cloudProfile, apiKey, "microphone");
                        var prog = new Progress<AsrTranscriptSegment>(seg =>
                            OnCloudSegment($"mic{idx}", singleUserMic ? localUser : (recordSys ? "麦·1" : ""), offsetMs, seg, isSystem: false));
                        ILiveAsrChannelSession session = await provider.StartLiveAsync(req, prog);
                        _micAsr = new CloudLiveObserverAdapter(session, _aec, isSystemTrack: false, hostNowUs);
                        micCloud = _micAsr;
                    }

                    ActiveChannelLabel.Value = cloudProfile.DisplayName.Split('(')[0].Trim();
                    LiveStatus.Value = $"● 云端实时（{ActiveChannelLabel.Value}）";
                    return (sysCloud, micCloud);
                }
                catch (Exception ex)
                {
                    if (!cloudProfile.FallbackToLocalOnError)
                    {
                        LiveStatus.Value = "云端通道异常：" + ex.Message;
                        AppHost.Toast("云端 ASR 启动失败", ex.Message, ToastTone.Warning);
                        return (null, null);
                    }
                    AppHost.Toast("云端通道不可用，已回退本地旗舰", ex.Message, ToastTone.Warning);
                    mode = "sentence";
                }
            }
            else
            {
                AppHost.Toast("未授权云端上传", "已自动回退至本地旗舰离线模型（零数据上传）。", ToastTone.Info);
                mode = "sentence";
            }
        }

        InstalledPunctuationModel? punctModel = _settings.EnableLivePunctuation
            ? OfflinePunctuation.FindKnownLocations().FirstOrDefault()
            : null;
        InstalledOfflineModel? offlineModel = (mode is "sentence" or "balanced") ? ResolveOfflineModel() : null;

        // ZERO-DOWNGRADE LOCAL FLAGSHIP: Single SharedOfflineInferenceScheduler serving BOTH System AND Mic!
        if (mode == "sentence" && offlineModel is not null)
        {
            try
            {
                var sentenceOpts = new LiveSentenceOptions(
                    offlineModel,
                    Language: _settings.GetEffectiveAsrLanguage(),
                    PunctuationRequested: _settings.EnableLivePunctuation,
                    PunctuationModel: punctModel,
                    Hotwords: effectiveHotwords,
                    VadProfile: _settings.Dsp.VadProfile,
                    PreferTenVad: _settings.Dsp.PreferTenVad,
                    Glossary: effectiveGlossary);

                SharedOfflineInferenceScheduler scheduler = await GetOrCreateSharedSchedulerAsync(sentenceOpts);
                _sharedOfflineStatus = $"shared:{scheduler.Identity.ModelId}";

                IRecordedAudioObserver? sysObs = null;
                IRecordedAudioObserver? micObs = null;

                if (recordSys)
                {
                    var prog = new Progress<LiveTranscriptionUpdate>(u =>
                        OnLiveUpdate(sessionCtx, $"sys{idx}", recordMic ? "对方" : "", offsetMs, u, sessionCtx.SysTagger, isSystem: true, isMic: false));
                    _sysAsr = scheduler.CreateTrackSession(
                        "system",
                        prog,
                        echoGuard: _echoGuard,
                        isSystemTrack: true,
                        isMicTrack: false,
                        liveDenoiseMode: _settings.Dsp.LiveDenoiseMode,
                        neuralAttenuationLimitDb: _settings.Dsp.NeuralAttenuationLimitDb,
                        auxiliaryModelRoot: _settings.ModelDir);
                    sysObs = new SystemTrackObserver(_sysAsr, sessionCtx.SysTagger, _aec, hostNowUs, sysNemo);
                }

                if (recordMic)
                {
                    string micDefaultSpeaker = singleUserMic ? localUser : (recordSys ? "麦·1" : "");
                    var prog = new Progress<LiveTranscriptionUpdate>(u =>
                        OnLiveUpdate(sessionCtx, $"mic{idx}", micDefaultSpeaker, offsetMs, u, sessionCtx.MicTagger, isSystem: false, isMic: true));
                    _micAsr = scheduler.CreateTrackSession(
                        "microphone",
                        prog,
                        echoGuard: _echoGuard,
                        isSystemTrack: false,
                        isMicTrack: true,
                        liveDenoiseMode: _settings.Dsp.LiveDenoiseMode,
                        neuralAttenuationLimitDb: _settings.Dsp.NeuralAttenuationLimitDb,
                        auxiliaryModelRoot: _settings.ModelDir);
                    _micObserver = new MicTrackObserver(_micAsr, sessionCtx.MicTagger, _aec, hostNowUs, micNemo);
                    micObs = _micObserver;
                }

                string modelShort = offlineModel.DisplayName.Split('·')[0].Trim();
                string vadTag = _settings.Dsp.PreferTenVad && AuxiliaryModelCatalog.FindTenVadPath(_settings.ModelDir) is not null
                    ? "TEN-VAD" : "Silero VAD";
                ActiveChannelLabel.Value = $"{modelShort} · 共享双轨";
                LiveStatus.Value = $"● 本地旗舰双轨（{modelShort} + {vadTag}{nemoBadge}）";
                return (sysObs, micObs);
            }
            catch (Exception ex)
            {
                LiveStatus.Value = "共享旗舰调度器初始化失败：" + ex.Message;
                _sharedScheduler?.Dispose();
                _sharedScheduler = null;
            }
        }

        // Local Streaming (Single shared Zipformer OnlineRecognizer + optional 2nd-pass flagship review sharing warm resident scheduler!)
        bool useReview = mode == "balanced";
        SharedOfflineInferenceScheduler? warmReviewScheduler = null;
        if (useReview && offlineModel is not null)
        {
            try
            {
                var reviewSentenceOpts = new LiveSentenceOptions(
                    offlineModel,
                    Language: _settings.GetEffectiveAsrLanguage(),
                    PunctuationRequested: _settings.EnableLivePunctuation,
                    PunctuationModel: punctModel,
                    Hotwords: effectiveHotwords,
                    VadProfile: _settings.Dsp.VadProfile,
                    PreferTenVad: _settings.Dsp.PreferTenVad,
                    Glossary: effectiveGlossary);
                // Review mode does not require standalone silero_vad.onnx to share the offline recognizer.
                warmReviewScheduler = await GetOrCreateSharedSchedulerAsync(reviewSentenceOpts, requireVad: false);
                _sharedOfflineStatus = $"shared:{warmReviewScheduler.Identity.ModelId}";
            }
            catch (Exception ex)
            {
                warmReviewScheduler = null;
                _sharedOfflineStatus = $"fallback_per_track:{ex.Message}";
                RecordAsrWarning($"二遍共享调度器回退：{ex.Message}");
                AppHost.Toast("二遍共享调度器未启用", $"已回退为独立复核实例：{ex.Message}", ToastTone.Warning);
            }
        }
        else if (useReview && offlineModel is null)
        {
            _sharedOfflineStatus = "missing_offline_model";
            RecordAsrWarning("当前 balanced 模式未找到离线精校模型，已仅运行流式识别。");
        }

        (InstalledOnlineModel? sysOnline, InstalledOnlineModel? micOnline) = ResolveLiveModels(recordSys, recordMic);
        IRecordedAudioObserver? sysStreamObs = null;
        IRecordedAudioObserver? micStreamObs = null;

        ReleaseSharedOnlineScheduler();
        SharedOnlineInferenceScheduler? sharedOnline = null;
        InstalledOnlineModel? onlineModel = sysOnline ?? micOnline;
        if (onlineModel is not null && (sysOnline is null || micOnline is null || string.Equals(sysOnline.Directory, micOnline.Directory, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var onlineOpts = new SharedOnlineSchedulerOptions(
                    onlineModel,
                    Hotwords: effectiveHotwords,
                    Rule3MinUtteranceLength: 18.0f,
                    NumThreads: 1);
                sharedOnline = await SharedOnlineInferenceScheduler.CreateAsync(onlineOpts);
                _sharedOnlineScheduler = sharedOnline;
                _sharedOnlineStatus = $"shared:{sharedOnline.Identity.ModelId}:t{sharedOnline.NumThreads}";
            }
            catch (Exception ex)
            {
                sharedOnline = null;
                _sharedOnlineStatus = $"fallback_per_track:{ex.Message}";
                RecordAsrWarning($"共享流式调度器回退：{ex.Message}");
            }
        }

        if (recordSys && sysOnline is not null)
        {
            try
            {
                var prog = new Progress<LiveTranscriptionUpdate>(u =>
                    OnLiveUpdate(sessionCtx, $"sys{idx}", recordMic ? "对方" : "", offsetMs, u, sessionCtx.SysTagger, isSystem: true, isMic: false));
                _sysAsr = await CreateStreamingSessionAsync(sysOnline, offlineModel, punctModel, useReview,
                    Path.Combine(stage, $"rev_sys_{idx:D3}"), "system", prog, warmReviewScheduler, sharedOnline);
                sysStreamObs = new SystemTrackObserver(_sysAsr, sessionCtx.SysTagger, _aec, hostNowUs, sysNemo);
            }
            catch (Exception ex)
            {
                RecordAsrWarning("系统声流式异常：" + ex.Message);
                LiveStatus.Value = "系统声流式异常：" + ex.Message;
            }
        }

        if (recordMic && micOnline is not null)
        {
            try
            {
                string micDefault = singleUserMic ? localUser : (recordSys ? "麦·1" : "");
                var prog = new Progress<LiveTranscriptionUpdate>(u =>
                    OnLiveUpdate(sessionCtx, $"mic{idx}", micDefault, offsetMs, u, sessionCtx.MicTagger, isSystem: false, isMic: true));
                _micAsr = await CreateStreamingSessionAsync(micOnline, offlineModel, punctModel, useReview,
                    Path.Combine(stage, $"rev_mic_{idx:D3}"), "microphone", prog, warmReviewScheduler, sharedOnline);
                _micObserver = new MicTrackObserver(_micAsr, sessionCtx.MicTagger, _aec, hostNowUs, micNemo);
                micStreamObs = _micObserver;
            }
            catch (Exception ex)
            {
                RecordAsrWarning("麦克风流式异常：" + ex.Message);
                LiveStatus.Value = "麦克风流式异常：" + ex.Message;
            }
        }

        string tag = useReview
            ? (offlineModel is not null ? "流式 + 二遍精校" : "流式（缺二遍模型）")
            : "极速流式";
        string? reviewFallbackErr = (_micAsr?.ReviewStatus?.EffectiveMode == "online_only" ? _micAsr.ReviewStatus.Error : null)
            ?? (_sysAsr?.ReviewStatus?.EffectiveMode == "online_only" ? _sysAsr.ReviewStatus.Error : null);
        int activeTrackCount = (sysStreamObs is not null ? 1 : 0) + (micStreamObs is not null ? 1 : 0);
        int requestedTrackCount = (recordSys ? 1 : 0) + (recordMic ? 1 : 0);
        if (useReview && !string.IsNullOrWhiteSpace(reviewFallbackErr))
        {
            ActiveChannelLabel.Value = "流式（二遍降级）";
            LiveStatus.Value = $"二遍精校未启用：{reviewFallbackErr}";
            RecordAsrWarning($"二遍精校未启用：{reviewFallbackErr}");
            AppHost.Toast("二遍精校未启用", reviewFallbackErr, ToastTone.Warning);
        }
        else
        {
            ActiveChannelLabel.Value = tag;
            string trackDesc = activeTrackCount == requestedTrackCount
                ? (activeTrackCount == 2 ? "双轨" : "单轨")
                : $"{activeTrackCount}/{requestedTrackCount} 轨可用";
            LiveStatus.Value = activeTrackCount > 0
                ? $"● {tag}（{trackDesc}{nemoBadge}）"
                : "未检测到可用本地模型（请先前往模型中心下载）";
        }
        return (sysStreamObs, micStreamObs);
    }

    private async Task<ILiveTranscriptionSession> CreateStreamingSessionAsync(
        InstalledOnlineModel onlineModel,
        InstalledOfflineModel? offlineModel,
        InstalledPunctuationModel? punctModel,
        bool enableReview,
        string evidenceBasePath,
        string sourceName,
        IProgress<LiveTranscriptionUpdate> progress,
        SharedOfflineInferenceScheduler? sharedReviewScheduler = null,
        SharedOnlineInferenceScheduler? sharedOnlineScheduler = null)
    {
        LiveReviewOptions? reviewOpts = null;
        if (enableReview && offlineModel is not null)
        {
            reviewOpts = new LiveReviewOptions(
                offlineModel,
                evidenceBasePath,
                Language: _settings.GetEffectiveAsrLanguage(),
                PunctuationRequested: _settings.EnableLivePunctuation,
                PunctuationModel: punctModel,
                EvidenceQuotaBytes: 512L * 1024 * 1024,
                MediaDestination: evidenceBasePath + ".media",
                SourceName: sourceName,
                RequestedRecognitionMode: "online_with_review",
                SharedScheduler: sharedReviewScheduler);
        }
        var opts = new LiveTranscriptionOptions(
            Review: reviewOpts,
            PunctuationRequested: _settings.EnableLivePunctuation && punctModel is not null,
            PunctuationModel: punctModel,
            Hotwords: _settings.GetEffectiveHotwords());
        if (sharedOnlineScheduler is not null)
            return await sharedOnlineScheduler.CreateTrackSessionAsync(sourceName, opts, progress);
        return await LiveAudioTranscriber.CreateConfiguredAsync(onlineModel, opts, progress);
    }

    private async Task StopAudioAndAsrOnlyAsync(bool stopSharedClock)
    {
        Task<AudioRecordingResult>? sysStop = _sysSession is { } ss
            ? (stopSharedClock ? ss.StopAsync() : ss.StopSegmentAsync())
            : null;
        Task<AudioRecordingResult>? micStop = _micSession is { } ms
            ? (stopSharedClock ? ms.StopAsync() : ms.StopSegmentAsync())
            : null;
        _sysSession = null;
        _micSession = null;

        if (sysStop is not null)
        {
            try
            {
                AudioRecordingResult r = await sysStop;
                string? path = r.Saved ? (r.Path ?? _curSysPath) : null;
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path) && new FileInfo(path).Length > 0)
                {
                    _sysChunks.Add(path);
                    RecordChunkInState(isVideo: false, isSystem: true, path, offsetMs: _activeSysChunkStartMs);
                }
                else
                {
                    _sysTrackFailed = true;
                    RecordAsrWarning($"system: 音轨未正常发布，已保留原始分片 ({r.RecoveryPartialPath ?? r.FragmentPath})。");
                }
            }
            catch (Exception ex) { _sysTrackFailed = true; RecordAsrWarning("system: " + ex.Message); }
        }
        if (micStop is not null)
        {
            try
            {
                AudioRecordingResult r = await micStop;
                string? path = r.Saved ? (r.Path ?? _curMicPath) : null;
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path) && new FileInfo(path).Length > 0)
                {
                    _micChunks.Add(path);
                    RecordChunkInState(isVideo: false, isSystem: false, path, offsetMs: _activeMicChunkStartMs);
                }
                else
                {
                    _micTrackFailed = true;
                    RecordAsrWarning($"microphone: 音轨未正常发布，已保留原始分片 ({r.RecoveryPartialPath ?? r.FragmentPath})。");
                }
            }
            catch (Exception ex) { _micTrackFailed = true; RecordAsrWarning("microphone: " + ex.Message); }
        }

        _curSysPath = null;
        _curMicPath = null;

        await AwaitAndAuditSessionAsync("system", _sysAsr); _sysAsr = null;
        await AwaitAndAuditSessionAsync("microphone", _micAsr); _micAsr = null;
        // Flush real-time Nemotron AFTER system ASR finishes so every final utterance receives settled labels.
        LiveNemotronSession? activeNemo = Interlocked.Exchange(ref _liveNemotron, null);
        if (activeNemo is not null)
        {
            try { await activeNemo.CompleteAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
            catch { }
            finally { activeNemo.Dispose(); }
        }
        // Drain pending chronological speaker jobs BEFORE saving transcript or disposing taggers/extractor!
        await TeardownSpeakerResourcesAsync(TimeSpan.FromSeconds(15));
        AccumulateOnlineAndReviewMetrics();
        ReleaseSharedOnlineScheduler();
        _micObserver?.Dispose(); _micObserver = null;
        // Release heavyweight offline recognizer immediately when recording stops so idle RAM stays low.
        // During mid-recording hot-switches (stopSharedClock == false), keep it alive for seamless swap.
        if (stopSharedClock) ReleaseSharedScheduler();
        _aec?.Dispose(); _aec = null;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed) return;

        if (IsRecording.Value)
        {
            TimeSpan ts = _elapsed.Elapsed;
            Elapsed.Value = ts;
            string fmt = ts.TotalHours >= 1
                ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
                : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
            if (_lastTrayClock != fmt)
            {
                _lastTrayClock = fmt;
                DurationText.Value = fmt;
                _onRecordingVisualState?.Invoke(true, IsPaused.Value, fmt);
            }
            if (Stopwatch.GetElapsedTime(_lastJournalFlushTick) >= TimeSpan.FromSeconds(5))
            {
                _lastJournalFlushTick = Stopwatch.GetTimestamp();
                ScheduleTranscriptJournalFlush();
            }
        }

        if (Interlocked.Exchange(ref _liveDirty, 0) != 0)
        {
            List<SimpleSegment> ordered = _liveMap.Values.OrderBy(s => s.StartMs).ToList();
            Dictionary<string, string> badges = new(_liveStateMap);
            LiveSegments.Value = ordered;
            LiveBadges.Value = badges;

            (int pendingSegs, int pendingChars, bool shouldAuto, string triggerReason) =
                _topicEngine.EvaluateDelta(ordered, badges);
            if (!IsSummarizingTopic.Peek())
            {
                int archivedCount = _topicEngine.Topics.Count(t => t.IsFinalized);
                LiveTopicStatus.Value = archivedCount > 0
                    ? $"已归档 {archivedCount} 个话题 · 新增待提炼 {pendingChars} 字（{pendingSegs} 句）"
                    : pendingChars > 0
                        ? $"已积累 {pendingChars} 字（满 180 字或换话题自动提炼）"
                        : "等待足够讨论内容后按话题增量提炼";
            }
            if (AutoTopicSummary.Peek() && shouldAuto && !IsSummarizingTopic.Peek())
            {
                LiveTopicStatus.Value = $"{triggerReason}，正在增量提炼话题…";
                _ = RunIncrementalTopicSummaryAsync(force: false);
            }
        }

        if (_visible || IsRecording.Value || IsListeningOnly.Value)
        {
            float sysNorm = 0f;
            float micNorm = 0f;
            if (IsRecording.Value)
            {
                if (_sysSession is { } ss) sysNorm = NormalizePeak(ss.InputLevel.Peak);
                if (_micSession is { } ms) micNorm = NormalizePeak(ms.InputLevel.Peak);
            }
            else if (IsListeningOnly.Value)
            {
                if (_listenSysTap is { } ls) sysNorm = NormalizePeak(ls.InputLevel.Peak);
                if (_listenMicTap is { } lm) micNorm = NormalizePeak(lm.InputLevel.Peak);
            }
            else if (_visible)
            {
                if (_sysMonitor is { } sm) sysNorm = NormalizePeak(sm.InputLevel.Peak);
                if (_micMonitor is { } mm) micNorm = NormalizePeak(mm.InputLevel.Peak);
            }

            _lastSysPeak = sysNorm;
            _lastMicPeak = micNorm;
            if (IsRecording.Value)
            {
                if (sysNorm > _sessionMaxSysPeak) _sessionMaxSysPeak = sysNorm;
                if (micNorm > _sessionMaxMicPeak) _sessionMaxMicPeak = micNorm;
            }
            bool activeSession = IsRecording.Value || IsListeningOnly.Value;
            bool activeAudio = sysNorm >= 0.025f || micNorm >= 0.025f;
            if (activeSession && activeAudio && !HasAudioActivity.Peek())
                HasAudioActivity.Value = true;
            else if (!activeSession && HasAudioActivity.Peek())
                HasAudioActivity.Value = false;
            AudioLevelsSampled?.Invoke(sysNorm, micNorm);

            if (_visible && _settings.ShowPreview && Mode.Value != 3)
                PollPreviewFrame();
        }
    }

    private void PollPreviewFrame()
    {
        ScreenPreviewInfo info = default;
        bool hasFrame = false;
        if (IsRecording.Value)
        {
            if (_screenSession is IScreenFrameTelemetry tel && tel.TryCopyPreview(_bgraBuffer, out info))
                hasFrame = true;
        }
        else if (_previewSession is { } prev)
        {
            if (prev.TryCopyPreview(_bgraBuffer, out info)) hasFrame = true;
            else if (!string.IsNullOrWhiteSpace(prev.Error) && PreviewError.Value != prev.Error)
                PreviewError.Value = prev.Error;
        }

        if (!hasFrame || info.Width <= 0 || info.Height <= 0 || info.Stride < info.Width * 4) return;
        int w = info.Width, h = info.Height, rowBytes = w * 4;
        if (rowBytes * h > _rgbaBuffer.Length || info.Stride * (h - 1) + rowBytes > _bgraBuffer.Length) return;

        for (int y = 0; y < h; y++)
        {
            int srcRow = y * info.Stride, dstRow = y * rowBytes;
            for (int x = 0; x < w; x++)
            {
                int si = srcRow + x * 4, di = dstRow + x * 4;
                _rgbaBuffer[di] = _bgraBuffer[si + 2];
                _rgbaBuffer[di + 1] = _bgraBuffer[si + 1];
                _rgbaBuffer[di + 2] = _bgraBuffer[si];
                _rgbaBuffer[di + 3] = 255;
            }
        }
        byte[] copy = new byte[rowBytes * h];
        Buffer.BlockCopy(_rgbaBuffer, 0, copy, 0, copy.Length);
        PreviewFrame.Value = ImageSource.FromBitmap(Bitmap.FromRgbaUnpremultiplied(copy, new AwAUI.PixelSize(w, h)));
        if (!string.IsNullOrEmpty(PreviewError.Value)) PreviewError.Value = "";
    }

    private NemotronDiarizationInstall? ResolveLiveNemotronInstall()
    {
        string pref = (_settings.LiveSpeakerEngine ?? "auto").Trim().ToLowerInvariant();
        if (pref == "sherpa") return null;
        NemotronDiarizationInstall? install = NemotronDiarizationRunner.FindLocalInstall(_settings.ModelDir);
        if (install is null) return null;
        // Only auto-enable real-time Nemotron when a GPU backend (Vulkan/CUDA/Metal) is installed;
        // CPU-only builds stay off in "auto" mode to avoid ~3-core burn (users can still opt in explicitly).
        if (pref == "auto" && !install.HasGpuBackend) return null;
        return install;
    }

    private void OnNemotronSnapshot(int sessionGen, bool forMic, bool hasOtherTrack, long baseOffsetMs, OnlineSpeakerSnapshot snap)
    {
        if (sessionGen != Volatile.Read(ref _audioSessionGen) || snap.Intervals.Count == 0) return;
        string targetTrack = forMic ? "麦克风" : "系统声";
        string prefix = forMic
            ? (hasOtherTrack ? "麦·" : "")
            : (hasOtherTrack ? "对方·" : "");
        bool changed = false;
        lock (_liveMapGate)
        {
            if (sessionGen != Volatile.Read(ref _audioSessionGen)) return;
            foreach (KeyValuePair<string, SimpleSegment> kv in _liveMap)
            {
                SimpleSegment seg = kv.Value;
                if (!string.Equals(seg.TrackLabel, targetTrack, StringComparison.Ordinal)) continue;
                if (seg.EndMs < baseOffsetMs) continue;
                long endMs = seg.EndMs > seg.StartMs ? seg.EndMs : seg.StartMs + 1000;
                string? label = LiveNemotronSession.ResolveSegmentSpeakerLabel(
                    seg.StartMs, endMs, baseOffsetMs, snap.Intervals, prefix);
                if (!string.IsNullOrEmpty(label) && !string.Equals(seg.Speaker, label, StringComparison.Ordinal))
                {
                    seg.Speaker = label;
                    _speakerResolved[seg.Id] = label;
                    changed = true;
                }
            }
        }
        if (changed) Volatile.Write(ref _liveDirty, 1);
    }

    private void OnLiveUpdate(
        AudioSessionContext sessionCtx,
        string track,
        string defaultSpeaker,
        long baseOffsetMs,
        LiveTranscriptionUpdate u,
        LiveVoiceprintSpeakerTagger? tagger,
        bool isSystem,
        bool isMic)
    {
        if (sessionCtx.Generation != Volatile.Read(ref _audioSessionGen)) return;

        string text = _glossary.Process(u.Text?.Trim() ?? "");
        long durMs = Math.Max(0, (u.EndSample - u.StartSample) * 1000 / 48_000);
        if (IsJunkHallucination(text, durMs)) return;

        long startMs = Math.Max(0, baseOffsetMs + u.StartSample * 1000 / 48_000);
        long endMs = Math.Max(startMs, baseOffsetMs + u.EndSample * 1000 / 48_000);

        if (_echoGuard is not null && u.Finalized)
        {
            if (isSystem) _echoGuard.RecordSystemUtterance(startMs, endMs, text);
            else if (isMic && _echoGuard.IsEchoFromSystem(startMs, endMs, text)) return;
        }

        string key = $"{track}:{u.Id}";
        string draftText;
        string badge;
        lock (_liveMapGate)
        {
            // Re-verify Generation inside _liveMapGate so callbacks racing with session teardown never write into a new session.
            if (sessionCtx.Generation != Volatile.Read(ref _audioSessionGen)) return;
            _liveMap.TryGetValue(key, out SimpleSegment? prev);
            // Prefer any speaker already resolved asynchronously by the voiceprint worker so revisions never overwrite it.
            string existingSpeaker = _speakerResolved.TryGetValue(key, out string? resolvedSpk) && !string.IsNullOrEmpty(resolvedSpk)
                ? resolvedSpk
                : prev is not null && !string.IsNullOrEmpty(prev.Speaker)
                    ? prev.Speaker : defaultSpeaker;

            // Preserve first-pass draft text so users can compare Pass 1 vs Pass 2 directly in the UI!
            draftText = prev?.DraftText ?? "";
            if (u.Review is { } rev)
            {
                if (!string.IsNullOrWhiteSpace(rev.OriginalText))
                    draftText = _glossary.Process(StripSpecialAsrTokens(rev.OriginalText));
                if (rev.State == "pending")
                {
                    badge = "① 一遍初稿 · ⏳ 二遍精校中";
                }
                else if (rev.State is "pending_verification" or "pending_source" or "completed" or "verified")
                {
                    bool changed = !string.IsNullOrWhiteSpace(draftText) && !string.Equals(draftText, text, StringComparison.Ordinal);
                    badge = changed ? "② 二遍精校 ✓（已修订）" : "② 二遍复核 ✓";
                }
                else
                {
                    badge = u.Finalized ? "① 一遍定稿" : "① 实时草稿…";
                }
            }
            else
            {
                if (!u.Finalized && string.IsNullOrEmpty(draftText))
                    draftText = text;
                badge = u.Finalized
                    ? (_settings.AsrMode == "sentence" ? "旗舰单遍定稿" : "① 一遍定稿")
                    : "① 实时草稿…";
            }

            var seg = new SimpleSegment
            {
                Id = key,
                StartMs = startMs,
                EndMs = endMs,
                Speaker = existingSpeaker,
                TrackLabel = isSystem ? "系统声" : "麦克风",
                DraftText = draftText,
                Text = text
            };
            _liveMap[key] = seg;
            _liveStateMap[key] = badge;
        }
        Volatile.Write(ref _liveDirty, 1);

        // Within a single (sessionGen, track), u.Id strictly increments per utterance, so keying on it prevents
        // Pass-2 revision updates (which may slightly trim EndSample) from triggering duplicate voiceprint inference.
        if (u.Finalized && tagger is not null && u.EndSample - u.StartSample >= 48_000 * 8 / 10)
        {
            string speakerDedupKey = $"{sessionCtx.Generation}:{track}:{u.Id}";
            if (_speakerAttemptedKeys.TryAdd(speakerDedupKey, 0))
            {
                if (_speakerChannel is { } ch)
                {
                    var job = new SpeakerJob(sessionCtx.Generation, key, speakerDedupKey, tagger, u.StartSample, u.EndSample);
                    if (!ch.Writer.TryWrite(job))
                    {
                        Interlocked.Increment(ref _speakerQueueDropped);
                        _speakerAttemptedKeys.TryRemove(speakerDedupKey, out _);
                    }
                }
                else
                {
                    _speakerAttemptedKeys.TryRemove(speakerDedupKey, out _);
                }
            }
            else
            {
                Interlocked.Increment(ref _speakerDedupSkipped);
            }
        }
    }

    /// <summary>Runs a single unified whole-transcript AI polish over the current live/listen-only captions.</summary>
    public async Task CorrectLiveTranscriptWithAiAsync()
    {
        if (IsCorrectingLive.Peek() || LiveSegments.Value.Count == 0) return;
        IsCorrectingLive.Value = true;
        try
        {
            List<SimpleSegment> segs = _liveMap.Values.OrderBy(s => s.StartMs).ToList();
            Dictionary<string, string> beforeTexts = segs.ToDictionary(s => s.Id, s => s.Text, StringComparer.Ordinal);
            MeetingMeta? persistTarget = !IsRecording.Peek() ? LastSavedMeeting.Peek() : null;
            int changed = await AiTranscriptCorrector.CorrectAsync(_settings, _secrets, persistTarget is null ? null : _store, persistTarget, segs);
            if (changed > 0)
            {
                if (persistTarget is not null)
                {
                    try { _store.SaveTranscript(persistTarget, segs); } catch { }
                }
                foreach (SimpleSegment s in segs)
                {
                    if (_liveStateMap.ContainsKey(s.Id) && beforeTexts.TryGetValue(s.Id, out string? oldText) && oldText != s.Text)
                        _liveStateMap[s.Id] = "AI 整篇精校 ✓";
                }
                LiveSegments.Value = segs.ToList();
                LiveBadges.Value = new Dictionary<string, string>(_liveStateMap);
                string savedHint = persistTarget is not null ? "，已同步保存至会议库" : "";
                AppHost.Toast("整篇 AI 校对完成", $"共上下文修订 {changed} 处同音/术语偏差（统一合并调用，非逐句）{savedHint}。", ToastTone.Success);
            }
            else
            {
                AppHost.Toast("AI 校对完成", "整篇字幕语义已很通顺，无需大幅修改。", ToastTone.Info);
            }
        }
        catch (Exception ex)
        {
            AppHost.Toast("整篇 AI 校对失败", ex.Message, ToastTone.Warning);
        }
        finally
        {
            IsCorrectingLive.Value = false;
        }
    }

    private sealed class VoiceprintCaptureCollector(int maxFloats) : IRecordedAudioObserver
    {
        private readonly object _gate = new();
        private readonly List<float> _samples = new(maxFloats);
        public void OnSamples(ReadOnlySpan<float> interleaved, long startSample)
        {
            lock (_gate)
            {
                int room = maxFloats - _samples.Count;
                if (room <= 0) return;
                int take = Math.Min(room, interleaved.Length);
                for (int i = 0; i < take; i++) _samples.Add(interleaved[i]);
            }
        }
        public void OnGap(long startSample, int frames) { }
        public void OnCompleted(long endSample, Exception? error) { }
        public float[] Snapshot() { lock (_gate) return _samples.ToArray(); }
    }

    /// <summary>Captures a live N-second microphone voice sample (zero disk writes) and enrolls it into the Voiceprint Library.</summary>
    public async Task<VoiceprintProfile> EnrollVoiceprintFromMicAsync(
        string speakerName,
        InstalledSpeakerModels speakerModel,
        int durationSeconds = 5,
        Action<double>? onProgress = null,
        CancellationToken ct = default)
    {
        if (IsRecording.Value || IsListeningOnly.Value)
            throw new InvalidOperationException("请先停止当前录制或实时听写，再录制声纹样本。");
        if (_capture.MicrophoneRecorder is not IAudioLevelMonitor micMon)
            throw new PlatformNotSupportedException("当前平台暂不支持麦克风实时采样本，请使用「从音视频文件导入声纹」。");

        int sec = Math.Clamp(durationSeconds, 3, 10);
        var collector = new VoiceprintCaptureCollector(48_000 * 2 * (sec + 1));
        StopAudioMonitors();
        try
        {
            using IDisposable tap = micMon.StartLevelMonitor(NullIfEmpty(_settings.MicrophoneDeviceId), collector);
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < sec)
            {
                ct.ThrowIfCancellationRequested();
                onProgress?.Invoke(Math.Clamp(sw.Elapsed.TotalSeconds / sec * 100.0, 0, 100));
                await Task.Delay(100, ct);
            }
            onProgress?.Invoke(100);
        }
        finally
        {
            if (_visible && !IsRecording.Value && !IsListeningOnly.Value) SyncAudioMonitors();
        }

        float[] raw = collector.Snapshot();
        try
        {
            float[] embedding = await Task.Run(() => VoiceprintService.ExtractFromStereo48k(raw, speakerModel), ct);
            string embSha256 = VoiceprintLibrary.ComputeFileSha256Cached(Path.Combine(speakerModel.Directory, speakerModel.EmbeddingFileName));
            return _voiceprints.EnrollOrUpdate(speakerName, embedding, speakerModel.EmbeddingFileName, $"麦克风 {sec} 秒声纹录入", embSha256);
        }
        finally
        {
            Array.Clear(raw);
        }
    }

    private void OnCloudSegment(string track, string defaultSpeaker, long baseOffsetMs, AsrTranscriptSegment seg, bool isSystem)
    {
        string text = _glossary.Process(seg.Text?.Trim() ?? "");
        if (IsJunkHallucination(text, Math.Max(0, seg.EndMs - seg.StartMs))) return;

        long startMs = Math.Max(0, baseOffsetMs + seg.StartMs);
        long endMs = Math.Max(startMs, baseOffsetMs + seg.EndMs);

        if (_echoGuard is not null && seg.IsFinal)
        {
            if (isSystem) _echoGuard.RecordSystemUtterance(startMs, endMs, text);
            else if (_echoGuard.IsEchoFromSystem(startMs, endMs, text)) return;
        }

        string key = $"{track}:{seg.Id}";
        string speaker = !string.IsNullOrWhiteSpace(seg.Speaker) ? seg.Speaker : defaultSpeaker;
        _liveMap[key] = new SimpleSegment
        {
            Id = key,
            StartMs = startMs,
            EndMs = endMs,
            Speaker = speaker,
            TrackLabel = isSystem ? "系统声" : "麦克风",
            Text = text
        };
        _liveStateMap[key] = seg.IsFinal ? "云端定稿" : "云端识别中…";
        Volatile.Write(ref _liveDirty, 1);
    }

    public AsrTranscriptionRequest BuildAsrRequest(AsrChannelProfile profile, string apiKey, string trackName)
        => new(
            Profile: profile,
            ApiKey: apiKey,
            Language: string.IsNullOrWhiteSpace(profile.Language) ? "auto" : profile.Language,
            Hotwords: _settings.GetEffectiveHotwords(),
            Glossary: _settings.GetGlossaryPairs(),
            EnableDiarization: profile.EnableDiarization,
            VadProfile: _settings.Dsp.VadProfile,
            PreferTenVad: _settings.Dsp.PreferTenVad,
            LocalModelDirectory: NullIfEmpty(_settings.ReviewModelDir),
            PunctuationModelDirectory: _settings.EnableLivePunctuation
                ? OfflinePunctuation.FindKnownLocations().FirstOrDefault()?.Directory
                : null,
            TrackName: trackName);

    public void UpdateLiveStatusText()
    {
        if (_disposed) return;
        _ = Task.Run(() =>
        {
            if (_disposed) return;
            InstalledOnlineModel? onM = ResolveLiveModels(true, true).SysModel;
            InstalledOfflineModel? offM = ResolveOfflineModel();
            InstalledPunctuationModel? punctM = _settings.EnableLivePunctuation ? OfflinePunctuation.FindKnownLocations().FirstOrDefault() : null;
            InstalledSpeakerModels? spkM = _settings.EnableLiveSpeakerTag ? ResolveSpeakerModel() : null;

            string onName = onM is not null ? onM.DisplayName.Split('·')[0].Trim() : "未装";
            string offName = offM is not null ? offM.DisplayName.Split('·')[0].Trim() : "未装";
            string spkName = spkM is not null ? spkM.DisplayName.Split('(')[0].Trim() : "关";
            string punctTag = punctM is not null ? "CT标点 ✓" : "无标点";
            string vadName = _settings.Dsp.PreferTenVad && AuxiliaryModelCatalog.FindTenVadPath(_settings.ModelDir) is not null
                ? "TEN-VAD" : "Silero VAD";

            string channelLabel;
            string liveStatus;
            string detail;
            string summary;

            switch (_settings.AsrMode)
            {
                case "off":
                    channelLabel = "关闭转写";
                    liveStatus = "仅录制";
                    detail = "仅录制音视频，不运行语音识别";
                    summary = "未启用实时转写（零识别 CPU）";
                    break;
                case "offline":
                    channelLabel = "仅录后精转";
                    liveStatus = "录后精转";
                    detail = $"停止后运行 {offName} · 录制期间零识别占用";
                    summary = $"录后精转：{offName}";
                    break;
                case "cloud":
                    AsrChannelProfile cp = ResolveCloudChannelProfile();
                    string cName = cp.DisplayName.Split('(')[0].Trim();
                    channelLabel = cName;
                    liveStatus = _settings.CloudAsrConsentGranted ? $"云端 · {cName}" : "待授权云端";
                    detail = $"云端通道：{cName} · 回退本地：{(cp.FallbackToLocalOnError ? "开" : "关")}";
                    summary = $"云端：{cName}（AEC3：{_settings.Dsp.EnableAec}）";
                    break;
                case "sentence":
                    channelLabel = offM is not null ? $"{offName} · 共享双轨" : "未装旗舰模型";
                    liveStatus = offM is not null ? $"本地旗舰 · {vadName}" : "未装模型";
                    detail = $"共享旗舰调度：{offName} + {vadName} · 声纹：{spkName} · 术语词表：{_settings.Glossary.Count} 条";
                    summary = $"旗舰双轨：{offName} + {vadName} · 声纹：{spkName}";
                    break;
                case "balanced":
                    channelLabel = "流式+二遍精校";
                    liveStatus = offM is not null ? "流式+二遍" : "流式双路";
                    detail = $"流式：{onName} → 精校：{offName} · 声纹：{spkName} · {punctTag}";
                    summary = $"流式 {onName} → 二遍 {offName}";
                    break;
                default:
                    channelLabel = "极速流式";
                    liveStatus = onM is not null ? "极速流式" : "未装模型";
                    detail = $"流式：{onName} · 声纹：{spkName} · {punctTag}";
                    summary = $"极速流式：{onName}";
                    break;
            }

            UiDispatcher.Post(() =>
            {
                if (_disposed) return;
                Reactive.Batch(() =>
                {
                    ActiveChannelLabel.Value = channelLabel;
                    LiveStatus.Value = liveStatus;
                    PipelineDetail.Value = detail;
                    ActiveModelSummary.Value = summary;
                });
            });
        });
    }

    private void ProbeAecBackendLabel()
    {
        if (!_settings.Dsp.EnableAec)
        {
            ActiveAecBackend.Value = "已关闭";
            return;
        }
        _ = Task.Run(() =>
        {
            try
            {
                using var probe = new DualTrackAecCoordinator(preferWebRtc: true);
                string name = probe.ActiveBackendName;
                UiDispatcher.Post(() =>
                {
                    if (!_disposed && _settings.Dsp.EnableAec)
                        ActiveAecBackend.Value = name;
                });
            }
            catch
            {
                UiDispatcher.Post(() =>
                {
                    if (!_disposed && _settings.Dsp.EnableAec)
                        ActiveAecBackend.Value = "NLMS AEC";
                });
            }
        });
    }

    private AsrChannelProfile ResolveCloudChannelProfile()
    {
        AsrChannelProfile active = _settings.EnsureActiveAsrChannel();
        if (active.Kind is not (AsrChannelKind.LocalFlagshipOffline or AsrChannelKind.LocalStreamingWithReview))
            return active;
        return _settings.AsrChannels.FirstOrDefault(c =>
            c.Kind is not (AsrChannelKind.LocalFlagshipOffline or AsrChannelKind.LocalStreamingWithReview))
            ?? active;
    }

    private (InstalledOnlineModel? SysModel, InstalledOnlineModel? MicModel) ResolveLiveModels(bool recordSys, bool recordMic)
    {
        if (_settings.AsrMode is "off" or "offline") return (null, null);
        IReadOnlyList<InstalledOnlineModel> found = InstalledOnlineModelCatalog.FindKnownLocations();
        if (found.Count == 0) return (null, null);
        // Prefer 2025 Enhanced streaming Zipformer -> Standard -> Light (NEVER silently downgrade to 14M Light when Enhanced is installed!)
        InstalledOnlineModel primary = !string.IsNullOrWhiteSpace(_settings.OnlineModelDir)
            ? (found.FirstOrDefault(m => string.Equals(m.Directory, _settings.OnlineModelDir, StringComparison.OrdinalIgnoreCase)) ?? found[0])
            : (found.FirstOrDefault(m => m.Kind == OnlineModelKind.Enhanced)
                ?? found.FirstOrDefault(m => m.Kind == OnlineModelKind.Standard)
                ?? found[0]);
        return (recordSys ? primary : null, recordMic ? primary : null);
    }

    private InstalledOfflineModel? ResolveOfflineModel()
    {
        IReadOnlyList<InstalledOfflineModel> found = InstalledOfflineModelCatalog.FindKnownLocations();
        if (found.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(_settings.ReviewModelDir))
        {
            InstalledOfflineModel? pref = found.FirstOrDefault(m => string.Equals(m.Directory, _settings.ReviewModelDir, StringComparison.OrdinalIgnoreCase));
            if (pref is not null) return pref;
        }
        return found.FirstOrDefault(m => m.DisplayName.Contains("FireRedASR2", StringComparison.OrdinalIgnoreCase))
            ?? found.FirstOrDefault(m => m.DisplayName.Contains("SenseVoice", StringComparison.OrdinalIgnoreCase))
            ?? found.FirstOrDefault(m => m.DisplayName.Contains("Paraformer", StringComparison.OrdinalIgnoreCase))
            ?? found[0];
    }

    private InstalledSpeakerModels? ResolveSpeakerModel()
    {
        IReadOnlyList<InstalledSpeakerModels> found = OfflineSpeakerAnalyzer.FindKnownLocations();
        if (found.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(_settings.SpeakerModelDir))
        {
            InstalledSpeakerModels? pref = found.FirstOrDefault(m => string.Equals(m.Directory, _settings.SpeakerModelDir, StringComparison.OrdinalIgnoreCase));
            if (pref is not null) return pref;
        }
        return found.FirstOrDefault(m => m.Kind == SpeakerModelKind.CamPlusZh) ?? found[0];
    }

    private static async Task<string?> ConcatAudioTrackAsync(List<string> chunks, string outputPath)
    {
        var valid = chunks.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p) && new FileInfo(p).Length > 0).ToList();
        if (valid.Count == 0) return null;
        if (valid.Count == 1) return valid[0];
        if (!FfmpegCli.IsAvailable) return valid[0];
        await FfmpegCli.ConcatMediaAsync(valid, outputPath);
        return outputPath;
    }

    private static bool IsJunkHallucination(string text, long durMs)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        string cleaned = StripSpecialAsrTokens(text);
        if (string.IsNullOrWhiteSpace(cleaned)) return true;
        bool hasWordChar = cleaned.Any(char.IsLetterOrDigit);
        if (!hasWordChar) return true;
        string trimmed = cleaned.Trim().Trim('.', '。', ',', '，', '!', '！', '?', '？', ' ');
        string lower = trimmed.ToLowerInvariant();
        if (lower is "sil" or "unk" or "blk" or "oah" or "oa" or "oh" or "uh" or "ah" or "um" or "hmm" or "e" or "a"
            or "follow later" or "thank you" or "thanks for watching" or "subtitles" or "mbc" or "you")
            return true;
        // Filter short isolated cough/filler glitches (< 800 ms)
        if (durMs < 800 && lower is "咳" or "啊" or "呃" or "嗯" or "哦" or "噢" or "哎" or "诶" or "哈")
            return true;
        // Filter brief all-uppercase ASCII hallucinations generated by CTC on coughs/clicks (< 2200 ms)
        if (durMs < 2200 && trimmed.Length is >= 2 and <= 24 && trimmed.All(c => (c >= 'A' && c <= 'Z') || c == ' '))
            return true;
        return false;
    }

    private static string StripSpecialAsrTokens(string text)
    {
        if (!text.Contains('<')) return text;
        var sb = new StringBuilder(text.Length);
        bool inTag = false;
        foreach (char c in text)
        {
            if (c == '<') { inTag = true; continue; }
            if (c == '>') { inTag = false; continue; }
            if (!inTag) sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    private static float NormalizePeak(float peak)
    {
        if (!float.IsFinite(peak) || peak <= 0.00015f) return 0f;
        return Math.Clamp(MathF.Sqrt(Math.Clamp(peak, 0f, 1f)), 0.02f, 1f);
    }

    private ScreenRecordingRegion? ParseRegion(ScreenRecordingTarget target)
    {
        if (!int.TryParse(RegionX, out int x)) x = 0;
        if (!int.TryParse(RegionY, out int y)) y = 0;
        if (!int.TryParse(RegionWidth, out int w)) w = target.Width;
        if (!int.TryParse(RegionHeight, out int h)) h = target.Height;
        x = Math.Clamp(x, 0, Math.Max(0, target.Width - 64));
        y = Math.Clamp(y, 0, Math.Max(0, target.Height - 64));
        w = Math.Clamp(w & ~1, 64, Math.Max(64, (target.Width - x) & ~1));
        h = Math.Clamp(h & ~1, 64, Math.Max(64, (target.Height - y) & ~1));
        return new ScreenRecordingRegion(x, y, w, h);
    }

    private void StopIdlePreview() { _previewSession?.Dispose(); _previewSession = null; }
    private void StopAudioMonitors() { _sysMonitor?.Dispose(); _sysMonitor = null; _micMonitor?.Dispose(); _micMonitor = null; }

    private async Task AbortSessionsAsync()
    {
        try { _clock?.Stop(); } catch { }
        _clock = null;
        try { if (_screenSession is not null) await _screenSession.StopAsync(); } catch { }
        try { if (_sysSession is not null) await _sysSession.StopAsync(); } catch { }
        try { if (_micSession is not null) await _micSession.StopAsync(); } catch { }
        _screenSession = null; _sysSession = null; _micSession = null;
        _sysAsr?.Dispose(); _sysAsr = null;
        _micAsr?.Dispose(); _micAsr = null;
        await TeardownSpeakerResourcesAsync(TimeSpan.FromSeconds(15));
        ReleaseSharedOnlineScheduler();
        _micObserver?.Dispose(); _micObserver = null;
        _sharedScheduler?.Dispose(); _sharedScheduler = null;
        _aec?.Dispose(); _aec = null;
        IsRecording.Value = false; IsPaused.Value = false;
        _capture.SetCaptureExclusion(false);
        _onRecordingVisualState?.Invoke(false, false, "00:00");
        FlushTranscriptJournal(force: true);
        if (_activeMeeting is { } abortedMeta)
        {
            string fragDir = Path.Combine(abortedMeta.FolderPath, "fragments");
            bool hasDiskFragments = Directory.Exists(fragDir)
                && Directory.EnumerateFiles(fragDir).Any(f => new FileInfo(f).Length > 0);
            bool hasAnyData = _videoChunks.Count > 0 || _sysChunks.Count > 0 || _micChunks.Count > 0
                || hasDiskFragments
                || File.Exists(Path.Combine(abortedMeta.FolderPath, MeetingStore.TranscriptJournalFileName));
            if (!hasAnyData)
            {
                MeetingStore.DeleteRecordingState(abortedMeta.FolderPath);
                TryDeleteDir(abortedMeta.FolderPath);
            }
            else if (_activeRecState is not null)
            {
                _activeRecState.Status = "recovery_pending";
                PersistActiveRecordingState();
            }
            _activeMeeting = null;
            _activeRecState = null;
            _stagingDir = null;
        }
    }

    private static bool IsDirectFragmentsChild(string meetingDir, string candidateDir)
    {
        try
        {
            string expected = Path.GetFullPath(Path.Combine(meetingDir, "fragments"));
            string actual = Path.GetFullPath(candidateDir);
            return string.Equals(
                Path.TrimEndingDirectorySeparator(expected),
                Path.TrimEndingDirectorySeparator(actual),
                StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private void RegisterActiveFragment(string trackId, string? fragmentPath, string? finalPath, long offsetMs)
    {
        if (_activeMeeting is null || _activeRecState is null) return;
        if (string.IsNullOrWhiteSpace(fragmentPath) && string.IsNullOrWhiteSpace(finalPath)) return;
        try
        {
            string relFrag = string.IsNullOrWhiteSpace(fragmentPath) ? "" : Path.GetRelativePath(_activeMeeting.FolderPath, fragmentPath);
            string relFinal = string.IsNullOrWhiteSpace(finalPath) ? "" : Path.GetRelativePath(_activeMeeting.FolderPath, finalPath);
            ActiveTrackFragment? existing = _activeRecState.ActiveFragments.FirstOrDefault(f =>
                string.Equals(f.Track, trackId, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(relFinal)
                && string.Equals(f.FinalPath, relFinal, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.FragmentPath = relFrag;
                existing.OffsetMs = Math.Max(0, offsetMs);
            }
            else
            {
                _activeRecState.ActiveFragments.Add(new ActiveTrackFragment
                {
                    Track = trackId,
                    FragmentPath = relFrag,
                    FinalPath = relFinal,
                    OffsetMs = Math.Max(0, offsetMs),
                    Finalized = false
                });
            }
            PersistActiveRecordingState();
        }
        catch { }
    }

    private void RecordChunkInState(bool isVideo, bool isSystem, string fullPath, long offsetMs)
    {
        if (_activeMeeting is null || _activeRecState is null) return;
        try
        {
            string rel = Path.GetRelativePath(_activeMeeting.FolderPath, fullPath);
            string trackId = isVideo ? "video" : isSystem ? "system" : "microphone";
            ActiveTrackFragment? frag = _activeRecState.ActiveFragments.FirstOrDefault(f =>
                string.Equals(f.Track, trackId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(f.FinalPath, rel, StringComparison.OrdinalIgnoreCase));
            if (frag is not null) frag.Finalized = true;
            if (isVideo)
            {
                if (!_activeRecState.VideoChunks.Contains(rel, StringComparer.OrdinalIgnoreCase))
                    _activeRecState.VideoChunks.Add(rel);
            }
            else if (isSystem)
            {
                if (_activeRecState.SysChunks.Count == 0) _activeRecState.FirstSystemOffsetMs = Math.Max(0, offsetMs);
                if (!_activeRecState.SysChunks.Contains(rel, StringComparer.OrdinalIgnoreCase))
                    _activeRecState.SysChunks.Add(rel);
            }
            else
            {
                if (_activeRecState.MicChunks.Count == 0) _activeRecState.FirstMicOffsetMs = Math.Max(0, offsetMs);
                if (!_activeRecState.MicChunks.Contains(rel, StringComparer.OrdinalIgnoreCase))
                    _activeRecState.MicChunks.Add(rel);
            }
            PersistActiveRecordingState();
        }
        catch { }
    }

    private void PersistActiveRecordingState()
    {
        if (_activeMeeting is not { } meta || _activeRecState is not { } state) return;
        try { _store.SaveRecordingState(meta, state); } catch { }
    }

    private void ScheduleTranscriptJournalFlush()
    {
        if (_activeMeeting is null || Interlocked.CompareExchange(ref _journalFlushing, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                FlushTranscriptJournal(force: false);
                RefreshFlushedDiskSize();
            }
            finally { Volatile.Write(ref _journalFlushing, 0); }
        });
    }

    private void RefreshFlushedDiskSize()
    {
        if (_activeMeeting is not { } meta || string.IsNullOrWhiteSpace(meta.FolderPath)) return;
        try
        {
            long bytes = 0;
            string fragDir = Path.Combine(meta.FolderPath, "fragments");
            if (Directory.Exists(fragDir))
            {
                foreach (string file in Directory.EnumerateFiles(fragDir))
                {
                    if (file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)
                        || file.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase))
                    {
                        try { bytes += new FileInfo(file).Length; } catch { }
                    }
                }
            }
            string formatted = FormatByteSize(bytes);
            UiDispatcher.Post(() =>
            {
                if (_disposed) return;
                RecordedDiskBytes.Value = bytes;
                RecordedSizeText.Value = formatted;
            });
        }
        catch { }
    }

    private static string FormatByteSize(long bytes) => bytes switch
    {
        >= 1_073_741_824L => $"{bytes / 1_073_741_824.0:F2} GB",
        >= 1_048_576L => $"{bytes / 1_048_576.0:F1} MB",
        >= 1024L => $"{bytes / 1024.0:F0} KB",
        _ => "0 KB"
    };

    private void FlushTranscriptJournal(bool force)
    {
        if (_activeMeeting is not { } meta) return;
        List<SimpleSegment> deltas = [];
        var pendingCommit = new List<(string Key, string Text, string Speaker, long EndMs)>();
        lock (_journalGate)
        {
            lock (_liveMapGate)
            {
                foreach ((string key, SimpleSegment seg) in _liveMap)
                {
                    if (!force && _liveStateMap.TryGetValue(key, out string? badge) && badge.Contains("草稿", StringComparison.Ordinal))
                        continue;
                    if (string.IsNullOrWhiteSpace(seg.Text)) continue;
                    string spk = _speakerResolved.TryGetValue(key, out string? resolved) && !string.IsNullOrEmpty(resolved)
                        ? resolved : seg.Speaker;
                    if (_flushedJsonlSnapshot.TryGetValue(key, out var prev)
                        && string.Equals(prev.Text, seg.Text, StringComparison.Ordinal)
                        && string.Equals(prev.Speaker, spk, StringComparison.Ordinal)
                        && prev.EndMs == seg.EndMs)
                        continue;

                    pendingCommit.Add((key, seg.Text, spk, seg.EndMs));
                    deltas.Add(new SimpleSegment
                    {
                        Id = seg.Id,
                        StartMs = seg.StartMs,
                        EndMs = seg.EndMs,
                        Speaker = spk,
                        TrackLabel = seg.TrackLabel,
                        DraftText = seg.DraftText,
                        Text = seg.Text,
                        Deleted = seg.Deleted
                    });
                }
            }
            if (deltas.Count > 0)
            {
                try
                {
                    _store.AppendTranscriptLines(meta, deltas, flushToDisk: true);
                    // Commit snapshot ONLY after disk append succeeds so transient IO errors retry safely.
                    foreach (var entry in pendingCommit)
                        _flushedJsonlSnapshot[entry.Key] = (entry.Text, entry.Speaker, entry.EndMs);
                }
                catch (Exception ex)
                {
                    RecordAsrWarning($"transcript.jsonl 写入失败（将在下次刷新重试）：{ex.Message}");
                }
            }
            else if (force)
            {
                MeetingStore.FlushTranscriptJournalToDisk(meta);
            }
        }
    }

    private void WriteTelemetrySnapshot(string sessionKind, double durationSec, long finalizationMs)
    {
        try
        {
            string logDir = Path.Combine(AppSettings.SettingsDirectory, "logs");
            Directory.CreateDirectory(logDir);
            string target = Path.Combine(logDir, "last_recording_telemetry.json");
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
            {
                w.WriteStartObject();
                w.WriteString("timestampUtc", DateTimeOffset.UtcNow.ToString("O"));
                w.WriteString("sessionKind", sessionKind);
                w.WriteString("asrMode", _settings.AsrMode);
                w.WriteNumber("durationSeconds", Math.Round(durationSec, 3));
                w.WriteNumber("finalizationMs", finalizationMs);
                w.WriteString("sharedOnlineStatus", _sharedOnlineStatus);
                w.WriteString("sharedOfflineStatus", _sharedOfflineStatus);
                w.WriteString("speakerTagStatus", _speakerTagStatus);
                w.WriteString("aecBackend", ActiveAecBackend.Peek());
                w.WriteBoolean("speakerTagEnabled", _settings.EnableLiveSpeakerTag);
                w.WriteString("micSpeakerMode", _settings.MicSpeakerMode.ToString());
                w.WriteStartArray("warnings");
                lock (_asrWarnings)
                {
                    foreach (string msg in _asrWarnings) w.WriteStringValue(msg);
                }
                w.WriteEndArray();
                w.WriteStartObject("onlineMetrics");
                if (!string.IsNullOrEmpty(_onlineModelIdLast))
                {
                    w.WriteString("modelId", _onlineModelIdLast);
                    w.WriteNumber("numThreads", _onlineNumThreadsLast);
                    w.WriteNumber("decodeSteps", _onlineDecodeStepsTotal);
                    w.WriteNumber("submittedSamples16k", _onlineSubmittedSamples16kTotal);
                    w.WriteNumber("droppedFrames48k", _onlineDroppedFrames48kTotal);
                    w.WriteNumber("queueWakeups", _onlineWakeupsTotal);
                }
                w.WriteEndObject();
                w.WriteStartObject("reviewMetrics");
                w.WriteNumber("submitted", _reviewSubmittedTotal);
                w.WriteNumber("completed", _reviewCompletedTotal);
                w.WriteNumber("failed", _reviewFailedTotal);
                w.WriteNumber("cancelled", _reviewCancelledTotal);
                w.WriteNumber("dropped", _reviewDroppedTotal);
                w.WriteNumber("totalQueueMs", _reviewQueueMsTotal);
                w.WriteNumber("totalProcessMs", _reviewProcessMsTotal);
                w.WriteEndObject();
                w.WriteStartObject("speakerMetrics");
                w.WriteNumber("requests", _speakerRequestsTotal);
                w.WriteNumber("dedupSkipped", Interlocked.Read(ref _speakerDedupSkipped));
                w.WriteNumber("inferences", _speakerInferencesTotal);
                w.WriteNumber("evictedSkipped", _speakerEvictedTotal);
                w.WriteNumber("queueDropped", Interlocked.Read(ref _speakerQueueDropped));
                w.WriteEndObject();
                w.WriteStartObject("videoMetrics");
                w.WriteString("encoderName", _lastVideoEncoderName);
                if (_lastVideoHardware.HasValue) w.WriteBoolean("hardwareEncoding", _lastVideoHardware.Value);
                else w.WriteNull("hardwareEncoding");
                w.WriteBoolean("fellBack", _lastVideoFellBack);
                w.WriteNumber("capturedFrames", _lastVideoCapturedFrames);
                w.WriteNumber("encodedFrames", _lastVideoEncodedFrames);
                w.WriteNumber("droppedFrames", _lastVideoDroppedFrames);
                w.WriteNumber("copiedBytes", _lastVideoCopiedBytes);
                w.WriteNumber("contentComparisons", _lastVideoComparisons);
                w.WriteNumber("identicalFrames", _lastVideoIdenticalFrames);
                w.WriteNumber("comparisonBypassedFrames", _lastVideoBypassedFrames);
                w.WriteEndObject();
                w.WriteEndObject();
            }
            string tmp = target + ".tmp";
            File.WriteAllBytes(tmp, ms.ToArray());
            File.Move(tmp, target, overwrite: true);
        }
        catch { }
    }

    private static string? NullIfEmpty(string s) => string.IsNullOrWhiteSpace(s) ? null : s;
    private static void TryDeleteDir(string dir) { try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { } }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop(); _timer.Tick -= OnTick; _timer.Dispose();
        StopIdlePreview(); StopAudioMonitors();
        _listenSysTap?.Dispose(); _listenSysTap = null;
        _listenMicTap?.Dispose(); _listenMicTap = null;
        _sysAsr?.Dispose(); _sysAsr = null;
        _micAsr?.Dispose(); _micAsr = null;
        TeardownSpeakerResourcesSync(TimeSpan.FromSeconds(2));
        ReleaseSharedOnlineScheduler();
        _micObserver?.Dispose(); _micObserver = null;
        _sharedScheduler?.Dispose(); _sharedScheduler = null;
        _aec?.Dispose(); _aec = null;
        if (_listenTempDir is not null) { TryDeleteDir(_listenTempDir); _listenTempDir = null; }
        _capture.SetCaptureExclusion(false);
        _sessionGate.Dispose();
        _warmGate.Dispose();
    }
}

/// <summary>
/// Speaker-aware, terminology-guided full-context AI transcript corrector + Capwise-inspired tools:
///   - CorrectAsync: saves <see cref="TranscriptCorrectionSnapshot"/> for 1-click Revert, enforces strict 1:1 ID &amp; length-ratio sanity guardrails.
///   - MarkFillerWords: 1-click Capwise-style filler/hesitation cleanup.
///   - GenerateBilingualAsync: 1-click bilingual subtitle generation exportable to SRT / Markdown / DOCX.
/// </summary>
public static class AiTranscriptCorrector
{
    private const string SystemPrompt =
        "你是专业录音转写校对员。任务是按说话人和完整会议上下文校正逐字稿，绝不是摘要或翻译。依据热词、术语纠错表和整场语义修正同音错字、错断词和专业词误识别；保留每段原意、口语风格、数字、否定与英文术语；不得新增发言、删去整句或合并拆分句段。只返回 JSON 数组 [{\"id\":\"原段号\",\"text\":\"完整校正文本\"}]，禁止代码围栏或解释。";

    private const string BilingualPrompt =
        "你是专业双语字幕翻译员。给定会议字幕 JSON 数组 [{\"id\":\"...\",\"text\":\"...\"}]，如果原文主要是中文则翻译为地道简洁的英文，如果原文主要是英文则翻译为地道简洁的中文。保留人名、数字和专业缩写。只返回 JSON 数组 [{\"id\":\"原段号\",\"translation\":\"译文\"}]，禁止代码围栏或解释。";

    private static readonly HashSet<string> PureFillers = new(StringComparer.OrdinalIgnoreCase)
    {
        "嗯", "嗯嗯", "呃", "呃呃", "啊", "啊啊", "哦", "哦哦", "噢", "诶", "哎",
        "那个", "那个那个", "就是", "就是说", "然后", "然后呢", "对对", "对对对",
        "好好", "好的好的", "行行", "行行行", "嗯好", "嗯对", "嗯是的",
        "uh", "um", "ah", "oh", "hmm", "hm", "er", "erm", "yeah", "yep", "ok", "okay"
    };

    public static async Task<int> CorrectAsync(
        AppSettings settings,
        SecretVault secrets,
        MeetingStore? store,
        MeetingMeta? meta,
        IList<SimpleSegment> segments,
        CancellationToken ct = default)
    {
        AiProfile prof = settings.EnsureActiveAiProfile();
        string apiKey = await secrets.GetAiKeyAsync(prof, ct);
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(prof.BaseUrl))
            throw new InvalidOperationException("请先在「设置 → 云端 ASR 与 AI」配置 API 地址与 Key。");

        var targets = segments.Where(s => !s.Deleted && !string.IsNullOrWhiteSpace(s.Text)).ToList();
        if (targets.Count == 0) return 0;

        // Snapshot originals BEFORE modifying so the user always has 1-click Revert
        List<SimpleSegment> originals = segments.Select(s => new SimpleSegment
        {
            Id = s.Id, StartMs = s.StartMs, EndMs = s.EndMs, Speaker = s.Speaker, Text = s.Text, Deleted = s.Deleted
        }).ToList();

        var client = new AiStreamClient();
        AiProtocol proto = prof.Protocol.Equals("OpenAI", StringComparison.OrdinalIgnoreCase)
            ? AiProtocol.Responses : AiProtocol.Anthropic;
        var conn = new AiConnection(proto, prof.BaseUrl, prof.Model);

        string context = string.Join("\n", targets.Select(s =>
            $"{s.Id} ({(string.IsNullOrWhiteSpace(s.Speaker) ? "未知" : s.Speaker)}): {s.Text}"));
        if (context.Length > 60_000) context = context[..60_000];

        string glossaryText = settings.FormatGlossaryText();
        string contextualHints = settings.FormatContextualHintsText();
        string effectiveHotwords = settings.GetEffectiveHotwords();
        int changed = 0;

        for (int offset = 0; offset < targets.Count; offset += 40)
        {
            ct.ThrowIfCancellationRequested();
            List<SimpleSegment> batch = targets.Skip(offset).Take(40).ToList();
            string batchJson = string.Join(",\n", batch.Select(s =>
                $"{{\"id\":{JsonSerializer.Serialize(s.Id, SimpleJsonContext.Default.String)},\"speaker\":{JsonSerializer.Serialize(s.Speaker ?? "", SimpleJsonContext.Default.String)},\"text\":{JsonSerializer.Serialize(s.Text, SimpleJsonContext.Default.String)}}}"));

            string prompt =
                $"热词提示：{effectiveHotwords}\n" +
                (string.IsNullOrWhiteSpace(glossaryText) ? "" : $"术语纠错表（错词 => 正词）：\n{glossaryText}\n") +
                (string.IsNullOrWhiteSpace(contextualHints) ? "" : $"上下文专有词提示：\n{contextualHints}\n") +
                $"\n整场上下文参考：\n{context}\n\n请严格保持 1:1 段号，仅校正以下目标段并返回 JSON 数组：\n[\n{batchJson}\n]";

            string reply = await client.GenerateAsync(conn, apiKey, SystemPrompt, prompt, cancellationToken: ct);
            string trimmed = reply.Trim();
            int start = trimmed.IndexOf('['), end = trimmed.LastIndexOf(']');
            if (start < 0 || end <= start) continue;

            using JsonDocument doc = JsonDocument.Parse(trimmed[start..(end + 1)]);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;

            var map = batch.ToDictionary(s => s.Id, StringComparer.Ordinal);
            var seenIds = new HashSet<string>(StringComparer.Ordinal);

            foreach (JsonElement el in doc.RootElement.EnumerateArray())
            {
                if (!el.TryGetProperty("id", out JsonElement idEl) || !el.TryGetProperty("text", out JsonElement txEl))
                    continue;
                string? id = idEl.GetString();
                string? txt = txEl.GetString()?.Trim();
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(txt) || !seenIds.Add(id)) continue;
                if (!map.TryGetValue(id, out SimpleSegment? seg) || seg.Text == txt) continue;

                // Length-ratio sanity guardrail so an LLM cannot replace a line with a summary or blank it
                if (seg.Text.Length >= 8)
                {
                    double ratio = (double)txt.Length / seg.Text.Length;
                    if (ratio is < 0.35 or > 2.40) continue;
                }

                seg.Text = txt;
                changed++;
            }
        }

        if (changed > 0 && store is not null && meta is not null)
        {
            store.SaveCorrectionSnapshot(meta, new TranscriptCorrectionSnapshot
            {
                CreatedAt = DateTimeOffset.UtcNow,
                Model = $"{prof.Name} ({prof.Model})",
                ChangedCount = changed,
                OriginalSegments = originals
            });
        }

        return changed;
    }

    /// <summary>Capwise-style 1-click filler/hesitation word marker: marks pure filler segments as Deleted.</summary>
    public static int MarkFillerWords(IList<SimpleSegment> segments)
    {
        int marked = 0;
        foreach (SimpleSegment seg in segments)
        {
            if (seg.Deleted) continue;
            string cleaned = NormalizeForFillerCheck(seg.Text);
            if (cleaned.Length == 0 || PureFillers.Contains(cleaned))
            {
                seg.Deleted = true;
                marked++;
            }
        }
        return marked;
    }

    /// <summary>1-click bilingual subtitle generator: appends translated line onto active segments (exportable to SRT/MD).</summary>
    public static async Task<int> GenerateBilingualAsync(
        AppSettings settings,
        SecretVault secrets,
        IList<SimpleSegment> segments,
        CancellationToken ct = default)
    {
        AiProfile prof = settings.EnsureActiveAiProfile();
        string apiKey = await secrets.GetAiKeyAsync(prof, ct);
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(prof.BaseUrl))
            throw new InvalidOperationException("请先在「设置 → 云端 ASR 与 AI」配置 API 地址与 Key。");

        var targets = segments
            .Where(s => !s.Deleted && !string.IsNullOrWhiteSpace(s.Text) && !s.Text.Contains('\n'))
            .ToList();
        if (targets.Count == 0) return 0;

        var client = new AiStreamClient();
        AiProtocol proto = prof.Protocol.Equals("OpenAI", StringComparison.OrdinalIgnoreCase)
            ? AiProtocol.Responses : AiProtocol.Anthropic;
        var conn = new AiConnection(proto, prof.BaseUrl, prof.Model);

        int translated = 0;
        for (int offset = 0; offset < targets.Count; offset += 35)
        {
            ct.ThrowIfCancellationRequested();
            List<SimpleSegment> batch = targets.Skip(offset).Take(35).ToList();
            string batchJson = string.Join(",\n", batch.Select(s =>
                $"{{\"id\":{JsonSerializer.Serialize(s.Id, SimpleJsonContext.Default.String)},\"text\":{JsonSerializer.Serialize(s.Text, SimpleJsonContext.Default.String)}}}"));

            string reply = await client.GenerateAsync(conn, apiKey, BilingualPrompt,
                $"请为以下字幕逐条生成译文并返回 JSON 数组：\n[\n{batchJson}\n]", cancellationToken: ct);
            string trimmed = reply.Trim();
            int start = trimmed.IndexOf('['), end = trimmed.LastIndexOf(']');
            if (start < 0 || end <= start) continue;

            using JsonDocument doc = JsonDocument.Parse(trimmed[start..(end + 1)]);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) continue;

            var map = batch.ToDictionary(s => s.Id, StringComparer.Ordinal);
            foreach (JsonElement el in doc.RootElement.EnumerateArray())
            {
                if (!el.TryGetProperty("id", out JsonElement idEl) || !el.TryGetProperty("translation", out JsonElement trEl))
                    continue;
                string? id = idEl.GetString();
                string? tr = trEl.GetString()?.Trim();
                if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(tr) && map.TryGetValue(id, out SimpleSegment? seg))
                {
                    seg.Text = $"{seg.Text}\n{tr}";
                    translated++;
                }
            }
        }
        return translated;
    }

    private static string NormalizeForFillerCheck(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }
}
