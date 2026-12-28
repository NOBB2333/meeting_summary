using System.Collections.Concurrent;
using System.Buffers;
using System.Diagnostics;
using OpenCap.Core.Recording;
using OpenCap.Media;
using OpenCap.Storage.Meetings;

namespace OpenCap.Platform;

/// <summary>A zero-frame gap marker advances the source timeline without inventing samples.</summary>
public readonly record struct CapturedAudioPacket(int Frames, long StartSample, bool GapOnly = false,
    bool? MicrophoneEligible = null, bool StartNewSegment = false, float SystemGain = 1);

/// <summary>Provides timestamped 48 kHz stereo packets on a single owning capture thread.</summary>
public interface IAudioPacketSource : IDisposable
{
    string SourceId { get; }
    bool UpstreamContinuityKnown { get; }
    /// <summary>The host monotonic time corresponding to source sample zero, if known.</summary>
    long? HostOriginMicroseconds => null;
    /// <summary>Known source timeline origin, including an initial missing range, if available.</summary>
    long? InitialTimelineSample => null;
    /// <summary>A completed read remains usable when the stop request arrived during that read.</summary>
    bool PreserveInFlightPacketOnStop => false;
    string CompletionNotice { get; }
    CapturedAudioPacket Read(float[] left, float[] right, CancellationToken cancellationToken);
}

/// <summary>Stops the native producer and reads already available packets on its owning capture thread.</summary>
public interface IStopDrainingAudioPacketSource : IAudioPacketSource
{
    void StopCapture();
    CapturedAudioPacket ReadBuffered(float[] left, float[] right);
}

/// <summary>Captures on a dedicated reader and encodes on a bounded queue.</summary>
public sealed class BufferedAudioRecordingSession : IAudioRecordingSession, IAudioEncodingSession
{
    private const int BlockFrames = 960;
    // A stopped source may retain one copied packet and one complete device buffer, each up to four seconds.
    private const int MaximumTailFrames = 384_000;
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(15);
    private static readonly ConcurrentDictionary<BufferedAudioRecordingSession, byte> LiveSessions = new();
    private readonly IAudioPacketSource _source;
    private readonly RecordingFileTransaction _fragment;
    private readonly BoundedPlanarAudioQueue _blocks;
    private readonly FfmpegFragmentedM4aWriter _writer;
    private readonly ObservedAudioSink? _observed;
    private readonly MicrophoneDenoisingSink? _microphoneDenoising;
    private readonly Func<bool>? _microphoneDenoiseEnabled;
    private readonly Func<float>? _systemGain;
    private readonly float[]? _gainLeft, _gainRight;
    private float _minimumGain = float.PositiveInfinity, _maximumGain = float.NegativeInfinity;
    private readonly AudioTimelineAssembler _timeline;
    private readonly SharedRecordingClock? _sharedClock;
    private readonly List<SharedAudioRun> _sharedRuns = [];
    private readonly InputAudioMeter _meter = new();
    private readonly CancellationTokenSource _finalization = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource<AudioRecordingResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _gate = new();
    private readonly string _destination;
    private readonly long _startedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private Task? _captureTask, _encoderTask;
    private Exception? _failure;
    private long _captured, _sourceEnd, _outputFrames, _finishedUnixMs, _stopHostMicroseconds = -1;
    private int _started, _sourceReleaseFailed;
    private bool _stopping, _finished;
    private long? _mappingOrigin;
    private bool _relativeMapping, _pendingSegmentReset;

    private BufferedAudioRecordingSession(IAudioPacketSource source, string destination, RecordingFileTransaction fragment,
        BoundedPlanarAudioQueue blocks, FfmpegFragmentedM4aWriter writer, IRecordedAudioObserver? observer,
        SharedRecordingClock? sharedClock, Func<bool>? microphoneDenoiseEnabled, Func<float>? systemGain, AudioEncodingOptions encoding)
    {
        (_source, _destination, _fragment, _blocks, _writer) = (source, destination, fragment, blocks, writer);
        _sharedClock = sharedClock;
        AudioEncoding = encoding;
        _systemGain = systemGain;
        if (systemGain is not null) { _gainLeft = new float[BlockFrames]; _gainRight = new float[BlockFrames]; }
        IInterleavedAudioSink encoded = encoding.Channels == 1 ? new StereoToMonoAudioSink(writer) : writer;
        IInterleavedAudioSink output = encoded;
        if (microphoneDenoiseEnabled is not null)
        {
            _microphoneDenoiseEnabled = microphoneDenoiseEnabled;
            // The producer snapshots the preference for each packet. Reading the
            // live preference here would retroactively change queued audio.
            _microphoneDenoising = new MicrophoneDenoisingSink(output, static () => true);
            output = _microphoneDenoising;
        }
        // Keep the realtime observer UPSTREAM of MicrophoneDenoisingSink so WebRTC AEC3, ASR,
        // and voiceprint receive linear raw microphone audio without nonlinear FFT distortion,
        // while the saved microphone.m4a file stays denoised and soft-limited.
        if (observer is not null)
        {
            _observed = new ObservedAudioSink(output, observer);
            output = _observed;
        }
        // The microphone sink limits after denoising. The system route retains its
        // original limiter and never enters the microphone processing chain.
        _timeline = new AudioTimelineAssembler(output, applySoftLimiter: _microphoneDenoising is null);
        if (source.InitialTimelineSample is long origin) _timeline.StartAt(origin);
    }

    public AudioEncodingOptions AudioEncoding { get; }
    public string FragmentPath => _fragment.PartialPath;
    public AudioInputLevel InputLevel { get { lock (_gate) return _stopping || IsPaused ? default : _meter.Read(Stopwatch.GetTimestamp()); } }
    public bool CanPause => _sharedClock is not null;
    public bool IsPaused => _sharedClock?.IsPaused ?? false;
    public Task<AudioRecordingResult> Completion => _completion.Task;
    public void ResetInputLevel() => _meter.Reset();

    public static BufferedAudioRecordingSession Start(IAudioPacketSource source, string destination, IRecordedAudioObserver? observer,
        SharedRecordingClock? sharedClock = null, Func<bool>? microphoneDenoiseEnabled = null, Func<float>? systemGain = null,
        AudioEncodingOptions? encoding = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source.SourceId is not ("input" or "system" or "microphone")) throw new ArgumentException("音频来源无效。", nameof(source));
        if (source.SourceId == "system" && microphoneDenoiseEnabled is not null)
            throw new ArgumentException("不能对系统声音应用麦克风降噪。", nameof(microphoneDenoiseEnabled));
        if (source.SourceId != "system" && systemGain is not null)
            throw new ArgumentException("系统声音增益只能用于已确认的系统音源。", nameof(systemGain));
        if (!string.Equals(Path.GetExtension(destination), ".m4a", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("音频目标必须使用 .m4a 扩展名。", nameof(destination));
        encoding ??= AudioEncodingOptions.Default;
        RecordingFileTransaction? fragment = null;
        BoundedPlanarAudioQueue? blocks = null;
        FfmpegFragmentedM4aWriter? writer = null;
        try
        {
            fragment = RecordingFileTransaction.Create(destination);
            blocks = new BoundedPlanarAudioQueue();
            writer = new FfmpegFragmentedM4aWriter(fragment.Stream, encoding.Channels, checked(encoding.BitRateKbps * 1000));
            var session = new BufferedAudioRecordingSession(source, Path.GetFullPath(destination), fragment, blocks, writer, observer, sharedClock, microphoneDenoiseEnabled, systemGain, encoding);
            lock (session._gate)
            {
                LiveSessions.TryAdd(session, 0);
                try
                {
                    session._encoderTask = Task.Factory.StartNew(session.Encode, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    session._captureTask = Task.Factory.StartNew(session.Capture, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    Volatile.Write(ref session._started, 1);
                    if (Volatile.Read(ref session._failure) is not null) session.RequestStopAfterFailure();
                }
                catch
                {
                    session._stopping = true;
                    blocks.Complete();
                    session._encoderTask?.GetAwaiter().GetResult();
                    LiveSessions.TryRemove(session, out _);
                    session._finalization.Dispose();
                    session._stop.Dispose();
                    throw;
                }
            }
            fragment = null;
            blocks = null;
            writer = null;
            return session;
        }
        catch (Exception error)
        {
            string? partial = fragment?.PartialPath;
            try { writer?.Dispose(); } catch (Exception) { }
            try { blocks?.Dispose(); } catch (Exception) { }
            try { fragment?.Dispose(); } catch (Exception) { }
            throw new RecordingStartException("音频采集未能启动：" + error.Message
                + (partial is null ? "" : "；分片保留：" + partial), error, false);
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (_stopping) throw new InvalidOperationException("录音正在停止。");
            (_sharedClock ?? throw new NotSupportedException("当前音源不支持暂停。")).Pause();
            _meter.Reset();
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (_stopping) throw new InvalidOperationException("录音正在停止。");
            (_sharedClock ?? throw new NotSupportedException("当前音源不支持继续。")).Resume();
        }
    }

    public Task<AudioRecordingResult> StopAsync() => StopInternalAsync(stopSharedClock: true);

    public Task<AudioRecordingResult> StopSegmentAsync() => StopInternalAsync(stopSharedClock: false);

    private Task<AudioRecordingResult> StopInternalAsync(bool stopSharedClock)
    {
        lock (_gate)
        {
            if (_stopping) return _completion.Task;
            _stopping = true;
            try
            {
                if (_sharedClock is { } shared)
                {
                    if (stopSharedClock)
                    {
                        shared.Stop();
                        _stopHostMicroseconds = shared.StopHostMicroseconds!.Value;
                    }
                    else
                    {
                        _stopHostMicroseconds = shared.SnapshotCurrentBoundary().HostMicroseconds;
                    }
                }
                else _stopHostMicroseconds = HostNowMicroseconds();
            }
            catch (Exception error) { Interlocked.CompareExchange(ref _failure, error, null); }
            _stop.Cancel();
            _finishedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _meter.Reset();
            _ = StopCoreAsync();
            return _completion.Task;
        }
    }

    public void CancelFinalization()
    {
        lock (_gate) { if (!_finished) _finalization.Cancel(); }
    }

    private void Capture()
    {
        float[] left = new float[BlockFrames], right = new float[BlockFrames];
        PendingTail? tail = null;
        try
        {
            while (true)
            {
                lock (_gate) if (_stopping) break;
                CapturedAudioPacket packet = _source.Read(left, right, _stop.Token);
                lock (_gate)
                {
                    ValidatePacket(packet);
                    packet = SnapshotProcessingDecision(packet);
                    if (_stopping)
                    {
                        if ((packet.Frames > 0 || packet.GapOnly) && _source.PreserveInFlightPacketOnStop)
                            (tail ??= new PendingTail()).Add(left, right, packet);
                        break;
                    }
                    if (packet.GapOnly) { RecordGapEnd(packet.StartSample); continue; }
                    if (packet.Frames == 0) continue;
                    SubmitPacket(left.AsSpan(0, packet.Frames), right.AsSpan(0, packet.Frames), packet.StartSample,
                        microphoneEligible: packet.MicrophoneEligible, startNewSegment: packet.StartNewSegment, systemGain: packet.SystemGain);
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception error) { SignalFailure(error); }
        finally
        {
            if (_stop.IsCancellationRequested && _source is IStopDrainingAudioPacketSource draining)
            {
                try
                {
                    draining.StopCapture();
                    int framesRead = 0;
                    while (true)
                    {
                        CapturedAudioPacket packet = draining.ReadBuffered(left, right);
                        ValidatePacket(packet);
                        packet = SnapshotProcessingDecision(packet);
                        if (packet.Frames == 0 && !packet.GapOnly) break;
                        framesRead = checked(framesRead + packet.Frames);
                        if (framesRead > MaximumTailFrames) throw new InvalidDataException("停止后的音频缓冲超过安全上限。");
                        (tail ??= new PendingTail()).Add(left, right, packet);
                    }
                }
                catch (Exception error) { SignalFailure(error); }
            }
            try { tail?.Submit(this, _source.HostOriginMicroseconds, _stopHostMicroseconds); }
            catch (Exception error) { SignalFailure(error); }
            finally { tail?.Dispose(); }
            if (_relativeMapping && _sharedClock?.HasPause == true)
                SignalFailure(new InvalidDataException("音频来源没有可靠的主机时钟，无法核验暂停后的时间轴；原始分片已保留。"));
            Array.Clear(left); Array.Clear(right);
            if (_gainLeft is not null) Array.Clear(_gainLeft);
            if (_gainRight is not null) Array.Clear(_gainRight);
            try { _source.Dispose(); }
            catch (Exception error) { Volatile.Write(ref _sourceReleaseFailed, 1); SignalFailure(error); }
            try { _blocks.Complete(); } catch (ObjectDisposedException) { }
        }
    }

    private static void ValidatePacket(CapturedAudioPacket packet)
    {
        if (packet.Frames is < 0 or > BlockFrames || (packet.GapOnly && packet.Frames != 0)
            || packet.StartSample < 0 || packet.StartSample > long.MaxValue - packet.Frames)
            throw new InvalidDataException("音频源返回了无效的采样块。");
    }

    private CapturedAudioPacket SnapshotProcessingDecision(CapturedAudioPacket packet)
    {
        if (packet.Frames == 0) return packet;
        float gain = _systemGain?.Invoke() ?? 1;
        SystemAudioGainState.Validate(gain);
        packet = packet with { SystemGain = gain };
        if (_microphoneDenoiseEnabled is null) return packet;
        // A generic input can be a monitor source. Trust it only when the
        // source explicitly verified this packet; platform microphone sources
        // are already selected by their dedicated microphone API.
        bool eligible = packet.MicrophoneEligible ?? _source.SourceId == "microphone";
        return packet with { MicrophoneEligible = eligible && _microphoneDenoiseEnabled() };
    }

    private void RecordGapEnd(long end, TimeSpan? drainTimeout = null)
    {
        // Gap-only packets are provided by the unsynchronised Pulse input; a
        // shared clock requires mapping the whole missing range, not just its end.
        if (_sharedClock is not null) throw new InvalidDataException("共同时间轴上的音频缺口无法核验。");
        if (_captured == 0 && _source.InitialTimelineSample is null)
            throw new InvalidDataException("音频源没有提供起始时间，无法记录开头的缺口。");
        if (end <= _sourceEnd) return;
        bool accepted = drainTimeout is TimeSpan wait ? _blocks.SubmitGapEndForDrain(end, wait) : _blocks.SubmitGapEnd(end);
        if (!accepted) throw new IOException("音频缺口事件未能进入编码队列；原始分片已保留。");
        _sourceEnd = end;
    }

    private void Submit(ReadOnlySpan<float> left, ReadOnlySpan<float> right, long start, TimeSpan? drainTimeout = null,
        bool? microphoneEligible = null, bool startNewSegment = false, float systemGain = 1)
    {
        _captured = checked(_captured + left.Length);
        _sourceEnd = Math.Max(_sourceEnd, checked(start + left.Length));
        bool reset = startNewSegment || _pendingSegmentReset;
        bool processed = _systemGain is not null && systemGain != 1;
        ReadOnlySpan<float> queuedLeft = left, queuedRight = right;
        try
        {
            if (processed)
            {
                left.CopyTo(_gainLeft!);
                right.CopyTo(_gainRight!);
                SystemAudioGainProcessor.Apply(_gainLeft!.AsSpan(0, left.Length), _gainRight!.AsSpan(0, right.Length), systemGain);
                queuedLeft = _gainLeft!.AsSpan(0, left.Length);
                queuedRight = _gainRight!.AsSpan(0, right.Length);
            }
            bool accepted;
            if (drainTimeout is TimeSpan wait)
            {
                accepted = _blocks.SubmitForDrain(queuedLeft, queuedRight, start, wait, microphoneEligible, reset);
                if (!accepted) throw new IOException("停止时音频编码队列未能及时排空；分片已保留。");
                _pendingSegmentReset = false;
            }
            else
            {
                accepted = _blocks.Submit(queuedLeft, queuedRight, start, microphoneEligible, reset);
                _pendingSegmentReset = !accepted && reset;
            }
            if (accepted && _systemGain is not null)
            {
                _minimumGain = Math.Min(_minimumGain, systemGain);
                _maximumGain = Math.Max(_maximumGain, systemGain);
            }
        }
        finally
        {
            if (processed) { Array.Clear(_gainLeft!, 0, left.Length); Array.Clear(_gainRight!, 0, right.Length); }
        }
    }

    private void SubmitPacket(ReadOnlySpan<float> left, ReadOnlySpan<float> right, long start, TimeSpan? drainTimeout = null,
        bool? microphoneEligible = null, bool startNewSegment = false, float systemGain = 1)
    {
        if (_sharedClock is not { } shared)
        {
            if (drainTimeout is null) _meter.Submit(left, right, Stopwatch.GetTimestamp());
            Submit(left, right, start, drainTimeout, microphoneEligible, startNewSegment, systemGain);
            return;
        }
        if (_mappingOrigin is null && !_relativeMapping)
        {
            if (_source.HostOriginMicroseconds is >= 0 and long origin) _mappingOrigin = origin;
            else _relativeMapping = true;
        }
        if (_relativeMapping)
        {
            if (shared.HasPause) throw new InvalidDataException("音频来源没有可靠的主机时钟，无法应用共同暂停时间；原始分片已保留。");
            if (drainTimeout is null) _meter.Submit(left, right, Stopwatch.GetTimestamp());
            Submit(left, right, start, drainTimeout, microphoneEligible, startNewSegment, systemGain);
            return;
        }
        long hostSample = checked(SharedRecordingClock.ToSamples(_mappingOrigin!.Value) + start);
        if (drainTimeout is null)
        {
            lock (shared.Gate)
            {
                shared.MapAudio(hostSample, left.Length, 48_000, _sharedRuns);
                if (startNewSegment) _pendingSegmentReset = true;
                foreach (SharedAudioRun run in _sharedRuns)
                {
                    ReadOnlySpan<float> l = left.Slice(run.Offset, run.Frames), r = right.Slice(run.Offset, run.Frames);
                    if (!shared.IsPaused) _meter.Submit(l, r, Stopwatch.GetTimestamp());
                    Submit(l, r, run.StartSample, microphoneEligible: microphoneEligible, systemGain: systemGain);
                }
            }
        }
        else
        {
            // Stop has already fixed the timeline, so do not hold its gate while waiting for encoder capacity.
            shared.MapAudio(hostSample, left.Length, 48_000, _sharedRuns);
            if (startNewSegment) _pendingSegmentReset = true;
            foreach (SharedAudioRun run in _sharedRuns)
                Submit(left.Slice(run.Offset, run.Frames), right.Slice(run.Offset, run.Frames), run.StartSample, drainTimeout,
                    microphoneEligible, systemGain: systemGain);
        }
    }

    private static long HostNowMicroseconds()
        => checked((long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency));

    internal static long? GetStopSample(long? sourceOrigin, long stopHostMicroseconds)
    {
        if (sourceOrigin is not >= 0 || stopHostMicroseconds < 0) return null;
        Int128 delta = (Int128)stopHostMicroseconds - sourceOrigin.Value;
        Int128 samples = delta <= 0 ? 0 : (delta * 48_000 + 999_999) / 1_000_000;
        return samples >= long.MaxValue ? long.MaxValue : (long)samples;
    }

    /// <summary>Holds bounded final packets until all timestamps have been checked for reliability.</summary>
    private sealed class PendingTail : IDisposable
    {
        private readonly float[] _left;
        private readonly float[] _right;
        private readonly List<Segment> _segments = [];
        private int _length;

        internal PendingTail()
        {
            _left = ArrayPool<float>.Shared.Rent(MaximumTailFrames);
            try { _right = ArrayPool<float>.Shared.Rent(MaximumTailFrames); }
            catch { ArrayPool<float>.Shared.Return(_left, clearArray: true); throw; }
        }

        internal void Add(float[] left, float[] right, CapturedAudioPacket packet)
        {
            ValidatePacket(packet);
            if (_segments.Count >= MaximumTailFrames) throw new InvalidDataException("停止后的音频片段数量超过安全上限。");
            if (packet.GapOnly) { _segments.Add(new Segment(_length, 0, packet.StartSample, true, null, false, 1)); return; }
            if (packet.Frames == 0) return;
            if (packet.Frames > MaximumTailFrames - _length) throw new InvalidDataException("停止后的音频缓冲超过安全上限。");
            left.AsSpan(0, packet.Frames).CopyTo(_left.AsSpan(_length));
            right.AsSpan(0, packet.Frames).CopyTo(_right.AsSpan(_length));
            _segments.Add(new Segment(_length, packet.Frames, packet.StartSample, false, packet.MicrophoneEligible, packet.StartNewSegment, packet.SystemGain));
            _length += packet.Frames;
        }

        internal void Submit(BufferedAudioRecordingSession owner, long? sourceOrigin, long stopHostMicroseconds)
        {
            bool segmentStopOnLiveSharedClock = owner._sharedClock is { StopHostMicroseconds: null };
            long? cutoff = (owner._sharedClock is null || segmentStopOnLiveSharedClock)
                ? GetStopSample(sourceOrigin, stopHostMicroseconds) : null;
            long began = Stopwatch.GetTimestamp();
            foreach (Segment segment in _segments)
            {
                if (segment.GapOnly)
                {
                    TimeSpan remainingGap = TimeSpan.FromSeconds(10) - Stopwatch.GetElapsedTime(began);
                    if (remainingGap <= TimeSpan.Zero) throw new TimeoutException("停止时音频编码队列未能及时排空；分片已保留。");
                    owner.RecordGapEnd(cutoff is long limit ? Math.Min(limit, segment.StartSample) : segment.StartSample, remainingGap);
                    continue;
                }
                int count = segment.Frames;
                if (cutoff is long end)
                {
                    if (end <= segment.StartSample) continue;
                    count = (int)Math.Min(count, end - segment.StartSample);
                }
                TimeSpan remaining = TimeSpan.FromSeconds(10) - Stopwatch.GetElapsedTime(began);
                if (remaining <= TimeSpan.Zero) throw new TimeoutException("停止时音频编码队列未能及时排空；分片已保留。");
                owner.SubmitPacket(_left.AsSpan(segment.Offset, count), _right.AsSpan(segment.Offset, count), segment.StartSample, remaining,
                    segment.MicrophoneEligible, segment.StartNewSegment, segment.SystemGain);
            }
        }

        public void Dispose()
        {
            ArrayPool<float>.Shared.Return(_left, clearArray: true);
            ArrayPool<float>.Shared.Return(_right, clearArray: true);
        }

        private readonly record struct Segment(int Offset, int Frames, long StartSample, bool GapOnly, bool? MicrophoneEligible, bool StartNewSegment, float SystemGain);
    }

    private void Encode()
    {
        try { _blocks.ConsumeTagged((left, right, timestamp, eligible, startNewSegment) =>
        {
            if (startNewSegment) _microphoneDenoising?.ResetSegment();
            if (_microphoneDenoising is not null) _microphoneDenoising.SourceEligible = eligible == true;
            _timeline.Append(left.Span, right.Span, timestamp);
        },
            onGapEnd: end => _timeline.AdvanceToGapEnd(end)); }
        catch (Exception error) { SignalFailure(error); }
    }

    private void SignalFailure(Exception error)
    {
        if (Interlocked.CompareExchange(ref _failure, error, null) is not null) return;
        if (Volatile.Read(ref _started) != 0) RequestStopAfterFailure();
    }
    private void RequestStopAfterFailure() => _ = Task.Run(async () => await StopAsync().ConfigureAwait(false));

    private async Task StopCoreAsync()
    {
        bool captureStopped = false, encoderStopped = false, finalizationStopped = true, writerFinalized = false, saved = false, restart = false;
        string? path = null, recoveryPartial = null, metadataPath = null, message = null;
        try
        {
            try { await _captureTask!.WaitAsync(StopTimeout).ConfigureAwait(false); captureStopped = true; }
            catch (TimeoutException) { restart = true; message = "音频输入线程未能停止，请退出应用。"; }
            _blocks.Complete();
            try { await _encoderTask!.WaitAsync(StopTimeout).ConfigureAwait(false); encoderStopped = true; }
            catch (TimeoutException) { restart = true; message = "音频编码线程未能停止，请退出应用。"; }
            Exception? failure = Volatile.Read(ref _failure);
            if (failure is not null) throw failure;
            if (restart) throw new InvalidOperationException(message);
            if (_timeline.Origin < 0 || Interlocked.Read(ref _captured) == 0) throw new InvalidOperationException("没有收到可保存的音频。");
            Task finishing = Task.Run(() =>
            {
                _timeline.FinishAt(Interlocked.Read(ref _sourceEnd));
                _microphoneDenoising?.Complete();
                _writer.Complete();
            });
            try { await finishing.WaitAsync(StopTimeout).ConfigureAwait(false); }
            catch (TimeoutException error)
            {
                finalizationStopped = false;
                restart = true;
                _ = finishing.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw new TimeoutException("音频编码未能结束，请退出应用。", error);
            }
            writerFinalized = true;
            Interlocked.Exchange(ref _outputFrames, _writer.AcceptedFrames);
            _writer.Dispose();
            _fragment.Dispose();
            var recovery = new RecordingFileRecoveryService(new FfmpegRecordingFragmentRemuxer(), new FfmpegAacM4aFinalizer());
            RecordingRecoveryResult result = await recovery.FinalizeRecordedAudioAsync(FragmentPath, _destination, cancellationToken: _finalization.Token).ConfigureAwait(false);
            saved = true;
            path = result.Path;
            message = _source.CompletionNotice
                + (result.DurabilityWarning is null ? "" : " " + result.DurabilityWarning);
            try
            {
                var metadata = new AudioCaptureMetadata
                {
                    Source = _source.SourceId, InputSampleRate = 48_000, InputChannels = 2, CapturedFrames = _captured,
                    EncodingChannels = AudioEncoding.Channels, RequestedBitRateKbps = AudioEncoding.BitRateKbps,
                    OutputFrames = _outputFrames, DroppedFrames = _blocks.DroppedFrames,
                    GapFrames = _timeline.GapFrames, GapCount = _timeline.GapCount, OverlapFrames = _timeline.OverlapFrames,
                    GapListTruncated = _timeline.GapListTruncated, Gaps = _timeline.RecordedGaps.ToArray(), UpstreamContinuityKnown = _source.UpstreamContinuityKnown,
                    MicrophoneDenoisedFrames = _microphoneDenoising?.DenoisedFrames,
                    SystemGainMinimum = float.IsFinite(_minimumGain) ? _minimumGain : null,
                    SystemGainMaximum = float.IsFinite(_maximumGain) ? _maximumGain : null
                };
                AudioMetadataPublication publication = await AudioRecordingMetadataWriter.WriteAsync(path, metadata).ConfigureAwait(false);
                metadataPath = publication.Path;
                if (publication.DurabilityWarning is not null) message += " " + publication.DurabilityWarning;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or OverflowException)
            { message += " 录音信息未保存：" + error.Message; }
        }
        catch (RecordingRecoveryException error) { recoveryPartial = error.PartialPath; message = error.Message; }
        catch (OperationCanceledException) when (_finalization.IsCancellationRequested) { message = "封装已取消；原始分片保留。"; }
        catch (Exception error) { message = error.Message; }
        finally
        {
            if (!saved && !writerFinalized && captureStopped && encoderStopped && finalizationStopped)
            {
                // Failure does not turn the fragment into a successful recording.
                // Once both workers have stopped, however, previously accepted PCM
                // is still valid: drain the filter and AAC encoder into the retained
                // fragment without presenting missing input as captured audio.
                Exception? trailingGapError = null;
                Task<bool> preserving = Task.Run(() =>
                {
                    // A full queue can drop the last captured packet with no
                    // later packet to reveal its endpoint. Record that known tail
                    // as a gap before sealing the fragment, including one frame.
                    try { _timeline.AdvanceToGapEnd(Interlocked.Read(ref _sourceEnd)); }
                    catch (Exception error) { trailingGapError = error; }
                    _microphoneDenoising?.Complete();
                    if (_writer.AcceptedFrames == 0) return false;
                    _writer.Complete();
                    return true;
                });
                try
                {
                    writerFinalized = await preserving.WaitAsync(StopTimeout).ConfigureAwait(false);
                    if (trailingGapError is not null)
                        message = (message is null ? "" : message + " ") + "尾部缺口未能完整封存：" + trailingGapError.Message;
                }
                catch (TimeoutException)
                {
                    finalizationStopped = false;
                    restart = true;
                    _ = preserving.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    message = (message is null ? "" : message + " ") + "保留已采集尾音超时，请退出应用。";
                }
                catch (Exception error)
                { message = (message is null ? "" : message + " ") + "已采集尾音无法完整封存：" + error.Message; }
            }
            if (encoderStopped && finalizationStopped)
            {
                Interlocked.Exchange(ref _outputFrames, _writer.AcceptedFrames);
                _observed?.Complete(saved ? (_source.UpstreamContinuityKnown ? null : new InvalidDataException("音频服务的上游连续性无法核验。"))
                    : new IOException(message ?? "录音未完成。"));
            }
            if (Volatile.Read(ref _sourceReleaseFailed) != 0) restart = true;
            if (captureStopped && encoderStopped && finalizationStopped)
            {
                AudioFragmentEvidence? evidence = !saved
                    ? _timeline.CreateIncompleteEvidence(_source.SourceId,
                        writerFinalized && (_microphoneDenoising?.AcceptedFrames ?? _writer.AcceptedFrames) == _writer.AcceptedFrames)
                    : null;
                bool Cleanup(Action action)
                {
                    try { action(); return true; }
                    catch (Exception error) { restart = true; message = (message is null ? "" : message + " ") + "资源释放失败：" + error.Message; return false; }
                }
                bool writerClosed = Cleanup(_writer.Dispose);
                bool fragmentClosed = Cleanup(_fragment.Dispose);
                _ = Cleanup(_blocks.Dispose);
                _ = Cleanup(_timeline.ClearBuffers);
                if (_microphoneDenoising is not null) _ = Cleanup(_microphoneDenoising.ClearBuffers);
                _ = Cleanup(_stop.Dispose);
                if (evidence is not null && writerClosed && fragmentClosed)
                {
                    try
                    {
                        AudioMetadataPublication publication = await AudioFragmentEvidenceStore.WriteAsync(FragmentPath, evidence).ConfigureAwait(false);
                        metadataPath = publication.Path;
                        message = (message is null ? "" : message + " ") + "不完整录音证据已保留：" + publication.Path;
                        if (publication.DurabilityWarning is not null) message += " " + publication.DurabilityWarning;
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                        or InvalidOperationException or NotSupportedException or OverflowException)
                    { message = (message is null ? "" : message + " ") + "不完整录音证据未能保存：" + error.Message; }
                }
                if (!restart) LiveSessions.TryRemove(this, out _);
            }
            else restart = true;
            if (restart && (message is null || !message.Contains("退出应用", StringComparison.Ordinal)))
                message = (message is null ? "" : message + " ") + "采集资源未确认释放，请退出应用。";
            bool statsSafe = encoderStopped && finalizationStopped;
            lock (_gate) { _finished = true; _finalization.Dispose(); }
            _completion.TrySetResult(new AudioRecordingResult(saved, path, FragmentPath, recoveryPartial, metadataPath,
                Interlocked.Read(ref _captured), Interlocked.Read(ref _outputFrames), _blocks.DroppedFrames,
                statsSafe ? _timeline.GapFrames : 0, statsSafe ? _timeline.GapCount : 0,
                statsSafe ? _timeline.OverlapFrames : 0, statsSafe ? _timeline.RecordedGaps.ToArray() : [],
                statsSafe && _timeline.GapListTruncated, restart, message, _startedUnixMs, _finishedUnixMs,
                HostOriginMicroseconds: statsSafe && _sharedClock is not null && !_relativeMapping && _source.HostOriginMicroseconds is not null && _timeline.Origin >= 0
                    ? SharedRecordingClock.ToMicroseconds(_timeline.Origin)
                    : statsSafe && _sharedClock is null ? GetOutputHostOrigin(_source.HostOriginMicroseconds, _timeline.Origin) : null,
                HasPause: _sharedClock?.HasPause ?? false,
                UpstreamContinuityKnown: saved && captureStopped && _source.UpstreamContinuityKnown,
                PauseTimelineId: _sharedClock is not null && !_relativeMapping ? _sharedClock.Id : null));
        }
    }

    private static long? GetOutputHostOrigin(long? sourceOrigin, long firstSample)
    {
        if (sourceOrigin is null || sourceOrigin < 0 || firstSample < 0) return null;
        try { return checked(sourceOrigin.Value + (long)(((Int128)firstSample * 1_000_000 + 24_000) / 48_000)); }
        catch (OverflowException) { return null; }
    }
}
