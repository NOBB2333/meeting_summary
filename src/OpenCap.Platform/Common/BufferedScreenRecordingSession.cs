using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCap.Core.Recording;
using OpenCap.Media;
using OpenCap.Storage.Meetings;

namespace OpenCap.Platform;

public delegate void ScreenFrameReceiver(ReadOnlySpan<byte> pixels, int stride);
public delegate void TimestampedScreenFrameReceiver(ReadOnlySpan<byte> pixels, int stride, long hostTimestampMicroseconds);

/// <summary>A single-threaded source whose frame memory remains valid only inside the callback.</summary>
public interface IScreenFrameSource : IDisposable
{
    int Width { get; }
    int Height { get; }
    string CompletionNotice { get; }
    bool HasHostClock => false;
    long DroppedFrames => 0;
    void Read(ScreenFrameReceiver receive);
}

/// <summary>The source guarantees fixed dimensions and packed 32-bit BGRA for its lifetime.</summary>
public interface IFixedBgraScreenFrameSource : IScreenFrameSource { }

/// <summary>An event-driven source reports the capture timestamp in the host monotonic clock domain.</summary>
public interface IEventDrivenScreenFrameSource : IScreenFrameSource
{
    void Read(TimestampedScreenFrameReceiver receive, WaitHandle stopSignal);
    void Drain(TimestampedScreenFrameReceiver receive, TimeSpan timeout) { }
}

/// <summary>Uses one capture thread and a bounded two-frame encoder queue.</summary>
public sealed class BufferedScreenRecordingSession : IScreenRecordingSession, IScreenFrameTelemetry, IScreenBlackoutSession, IVideoEncodingSession
{
    private static readonly ConcurrentDictionary<BufferedScreenRecordingSession, byte> LiveSessions = new();
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(15);
    private readonly IScreenFrameSource _source;
    private readonly int _fps;
    private readonly RecordingFileTransaction _file;
    private readonly BoundedBgraFrameQueue _frames;
    private readonly FfmpegFragmentedMp4Writer _writer;
    private readonly RecordingVideoTelemetry _telemetry;
    private readonly IdenticalFrameCoalescer _coalescer;
    private readonly bool _adaptive;
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly PauseAdjustedClock _clock = new();
    private readonly SharedRecordingClock? _sharedClock;
    private readonly SynchronizedBlackoutController? _blackout;
    private readonly CancellationTokenSource _blackoutStop = new();
    private Task? _blackoutTask;
    private readonly object _gate = new();
    private readonly ScreenFrameReceiver _receiveFrame;
    private readonly TimestampedScreenFrameReceiver _receiveTimestampedFrame;
    private readonly TaskCompletionSource<ScreenRecordingResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _captureTask, _encodeTask;
    private Exception? _failure;
    private long _firstTimestamp = -1, _lastTimestamp = -1, _lastWriterTimestamp = -1, _endTimestamp, _captured, _encoded;
    private long _captureTimestamp;
    private int _captureGeneration;
    private int _generation, _hasPaused, _started, _sourceReleaseFailed, _draining;
    private bool _stopping;

    private BufferedScreenRecordingSession(IScreenFrameSource source, int fps,
        RecordingFileTransaction file, BoundedBgraFrameQueue frames, FfmpegFragmentedMp4Writer writer, SharedRecordingClock? sharedClock, bool adaptive)
    {
        (_source, _fps, _file, _frames, _writer) = (source, fps, file, frames, writer);
        _sharedClock = sharedClock;
        _adaptive = adaptive;
        EncodingEvidence = new VideoEncodingEvidence(writer.EncoderName, writer.UsesHardwareEncoder,
            !writer.UsesHardwareEncoder && writer.EncoderFallbackNotice is not null, writer.OutputWidth, writer.OutputHeight, fps,
            writer.RequestedEncoding, writer.EncoderMaxBitRate, writer.EncoderGopSize);
        _blackout = sharedClock is not null && source is IFixedBgraScreenFrameSource
            ? new SynchronizedBlackoutController(sharedClock, frames) : null;
        _receiveFrame = ReceiveFrame;
        _receiveTimestampedFrame = ReceiveTimestampedFrame;
        _coalescer = new IdenticalFrameCoalescer(source.Width, source.Height);
        _telemetry = new RecordingVideoTelemetry(source.Width, source.Height, frames,
            () => Interlocked.Read(ref _captured), () => Interlocked.Read(ref _encoded), () => source.DroppedFrames,
            () => writer.FragmentConfirmedThroughMicroseconds);
    }

    public VideoEncodingEvidence? EncodingEvidence { get; }
    public string PartialPath => _file.PartialPath;
    public bool CanPause => true;
    public bool IsPaused => _sharedClock?.IsPaused ?? _clock.IsPaused;
    public Task<ScreenRecordingResult> Completion => _completion.Task;
    public bool PreviewEnabled { get => _telemetry.PreviewEnabled; set => _telemetry.PreviewEnabled = value; }
    public bool TryCopyPreview(Span<byte> destination, out ScreenPreviewInfo info) => _telemetry.TryCopyPreview(destination, out info);
    public ScreenFrameMetrics GetFrameMetrics() => _telemetry.GetFrameMetrics();
    public bool CanSetBlackout { get { lock (_gate) return !_stopping && _blackout is not null
        && Interlocked.Read(ref _firstTimestamp) >= 0 && !IsPaused; } }
    public bool IsBlackout => _blackout?.IsBlackout == true;
    public bool WaitingForVideoFrame => _blackout?.WaitingForVideoFrame == true;
    public bool HasBlackout => _blackout?.HasBlackout == true;
    public IReadOnlyList<ScreenBlackoutInterval> BlackoutIntervals => _blackout?.Snapshot() ?? [];
    public long? OpenBlackoutStartMicroseconds => _blackout?.OpenStartMicroseconds;
    public void SetBlackout(bool enabled)
    {
        lock (_gate)
        {
            if (_stopping || _blackout is null || Interlocked.Read(ref _firstTimestamp) < 0)
                throw new InvalidOperationException("尚无可核验的画面或公共时钟。");
            _blackout.SetBlackout(enabled);
        }
    }

    public static BufferedScreenRecordingSession Start(IScreenFrameSource source, string destination, int fps,
        VideoEncoderPreference encoderPreference = VideoEncoderPreference.Automatic, CancellationToken cancellationToken = default,
        SharedRecordingClock? sharedClock = null, VideoEncodingOptions? encoding = null)
    {
        encoding ??= VideoEncodingOptions.Default;
        ArgumentNullException.ThrowIfNull(source);
        if (fps is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(fps));
        if (!string.Equals(Path.GetExtension(destination), ".mp4", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("视频目标必须使用 .mp4 扩展名。", nameof(destination));
        RecordingFileTransaction? file = null;
        BoundedBgraFrameQueue? frames = null;
        FfmpegFragmentedMp4Writer? writer = null;
        try
        {
            file = RecordingFileTransaction.Create(destination);
            frames = new BoundedBgraFrameQueue(source.Width, source.Height);
            writer = new FfmpegFragmentedMp4Writer(file.Stream, source.Width, source.Height, fps, encoderPreference, cancellationToken, encoding);
            cancellationToken.ThrowIfCancellationRequested();
            if (sharedClock is not null && !source.HasHostClock) throw new InvalidOperationException("画面来源没有可核对的主机时钟。");
            var session = new BufferedScreenRecordingSession(source, fps, file, frames, writer, sharedClock, encoding.Adaptive);
            lock (session._gate)
            {
                LiveSessions.TryAdd(session, 0);
                try
                {
                    session._encodeTask = Task.Factory.StartNew(session.Encode, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    session._captureTask = Task.Factory.StartNew(session.Capture, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                    Volatile.Write(ref session._started, 1);
                    if (session._blackout is not null) session._blackoutTask = session.ConfirmBlackAsync();
                    if (Volatile.Read(ref session._failure) is not null) session.RequestStopAfterFailure();
                }
                catch
                {
                    session._stop.Set();
                    frames.Complete();
                    session._encodeTask?.GetAwaiter().GetResult();
                    LiveSessions.TryRemove(session, out _);
                    session._stop.Dispose();
                    session._blackoutStop.Dispose();
                    throw;
                }
            }
            file = null;
            frames = null;
            writer = null;
            return session;
        }
        catch (Exception error)
        {
            string? partial = file?.PartialPath;
            try { writer?.Dispose(); } catch (Exception) { }
            try { frames?.Dispose(); } catch (Exception) { }
            try { file?.Dispose(); } catch (Exception) { }
            if (error is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            throw new RecordingStartException("屏幕录制未能启动：" + error.Message
                + (partial is null ? "" : "；暂存保留：" + partial), error, false);
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (_stopping) throw new InvalidOperationException("录制正在停止。");
            if (_sharedClock is not null) _sharedClock.Pause(); else _clock.Pause(Now());
            Interlocked.Increment(ref _generation);
            Volatile.Write(ref _hasPaused, 1);
        }
    }

    public void Resume()
    {
        lock (_gate)
        {
            if (_stopping) throw new InvalidOperationException("录制正在停止。");
            if (_sharedClock is not null) _sharedClock.Resume(); else _clock.Resume(Now());
            Interlocked.Increment(ref _generation);
        }
    }

    public Task<ScreenRecordingResult> StopAsync() => StopInternalAsync(stopSharedClock: true);

    public Task<ScreenRecordingResult> StopSegmentAsync() => StopInternalAsync(stopSharedClock: false);

    private Task<ScreenRecordingResult> StopInternalAsync(bool stopSharedClock)
    {
        lock (_gate)
        {
            if (_stopping) return _completion.Task;
            _stopping = true;
            try
            {
                if (_sharedClock is not null)
                    _endTimestamp = stopSharedClock ? _sharedClock.Stop() : _sharedClock.SnapshotCurrentBoundary().AdjustedMicroseconds;
                else
                    _endTimestamp = _clock.Stop(Now());
            }
            catch (Exception error) { Interlocked.CompareExchange(ref _failure, error, null); }
            _stop.Set();
            _blackoutStop.Cancel();
            _ = StopCoreAsync();
            return _completion.Task;
        }
    }

    private void Capture()
    {
        try
        {
            long interval = Math.Max(1, Stopwatch.Frequency / _fps);
            while (!_stop.IsSet)
            {
                long began = Stopwatch.GetTimestamp();
                _captureTimestamp = Now();
                _captureGeneration = Volatile.Read(ref _generation);
                if (_source is IEventDrivenScreenFrameSource eventSource)
                {
                    if (_sharedClock is not null || !_clock.IsPaused) eventSource.Read(_receiveTimestampedFrame, _stop.WaitHandle);
                    else _stop.Wait(100);
                    continue;
                }
                if (!IsPaused) _source.Read(_receiveFrame);
                long remaining = interval - (Stopwatch.GetTimestamp() - began);
                if (remaining > 0)
                {
                    int milliseconds = (int)Math.Clamp((remaining * 1000L + Stopwatch.Frequency - 1) / Stopwatch.Frequency, 1, 1000);
                    _stop.Wait(milliseconds);
                }
            }
        }
        catch (Exception error) { SignalFailure(error); }
        finally
        {
            if (_source is IEventDrivenScreenFrameSource eventSource && _stop.IsSet)
            {
                try
                {
                    Volatile.Write(ref _draining, 1);
                    eventSource.Drain(_receiveTimestampedFrame, TimeSpan.FromMilliseconds(250));
                }
                catch (Exception error) { SignalFailure(error); }
                finally { Volatile.Write(ref _draining, 0); }
            }
            try { _source.Dispose(); }
            catch (Exception error) { Volatile.Write(ref _sourceReleaseFailed, 1); SignalFailure(error); }
            try { _frames.Complete(); } catch (ObjectDisposedException) { }
        }
    }

    private void ReceiveFrame(ReadOnlySpan<byte> pixels, int stride)
        => ReceiveTimestampedFrame(pixels, stride, _captureTimestamp);

    private void ReceiveTimestampedFrame(ReadOnlySpan<byte> pixels, int stride, long hostTimestampMicroseconds)
    {
        if (_sharedClock is { } shared)
        {
            lock (shared.Gate)
            {
                if (_blackout is not null)
                {
                    if (!_blackout.Submit(pixels, stride, hostTimestampMicroseconds)) return;
                }
                else
                {
                    if (!shared.TryMap(hostTimestampMicroseconds, out long timestamp)) return;
                    if (!_frames.Submit(pixels, stride, timestamp)) return;
                }
                Interlocked.Increment(ref _captured);
            }
            return;
        }
        bool draining = Volatile.Read(ref _draining) != 0;
        if ((_stop.IsSet && !draining) || _captureGeneration != Volatile.Read(ref _generation)) return;
        bool accepted = draining ? _clock.TryMapBeforeStop(hostTimestampMicroseconds, out long adjusted)
            : _clock.TryMap(hostTimestampMicroseconds, out adjusted);
        if (!accepted) return;
        Interlocked.Increment(ref _captured);
        _frames.Submit(pixels, stride, adjusted);
    }

    private async Task ConfirmBlackAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(_blackoutStop.Token).ConfigureAwait(false)) _blackout!.ConfirmBlack();
        }
        catch (OperationCanceledException) when (_blackoutStop.IsCancellationRequested) { }
        catch (Exception error) { SignalFailure(error); }
    }

    private void Encode()
    {
        try
        {
            _frames.Consume((pixels, timestamp) =>
            {
                if (_firstTimestamp < 0) _firstTimestamp = timestamp;
                if (timestamp <= _lastTimestamp) throw new InvalidDataException("画面时间戳没有递增。");
                try { _telemetry.PublishPreview(pixels.Span, checked(_source.Width * 4), timestamp); }
                catch (Exception) { _telemetry.PreviewEnabled = false; }
                bool identical = false;
                if (_adaptive)
                {
                    long comparisonStarted = Stopwatch.GetTimestamp();
                    identical = _coalescer.IsIdentical(pixels.Span, timestamp, out bool compared, out bool bypassed);
                    _telemetry.RecordContentComparison(compared, identical, bypassed, Stopwatch.GetTimestamp() - comparisonStarted);
                }
                if (!identical || timestamp - _lastWriterTimestamp >= 1_000_000)
                {
                    long started = Stopwatch.GetTimestamp();
                    try
                    {
                        if (identical) _writer.ConfirmUnchangedThrough(timestamp - _firstTimestamp);
                        else _writer.AppendFrame(pixels.Span, checked(_source.Width * 4), timestamp - _firstTimestamp);
                        _lastWriterTimestamp = timestamp;
                    }
                    finally { _telemetry.RecordEncoderSubmission(Stopwatch.GetTimestamp() - started); }
                }
                _lastTimestamp = timestamp;
                Interlocked.Exchange(ref _encoded, _writer.EncodedFrames);
            }, _writer.UsesHardwareEncoder ? () =>
            {
                _writer.Poll();
                Interlocked.Exchange(ref _encoded, _writer.EncodedFrames);
            } : null);
        }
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
        bool captureStopped = false, encoderStopped = false, finalizationStopped = true, saved = false, restart = false;
        string? path = null, message = null;
        long duration = 0;
        IReadOnlyList<ScreenBlackoutInterval>? blackouts = null;
        long? unclosedBlackout = null;
        try
        {
            if (_blackoutTask is not null) await _blackoutTask.ConfigureAwait(false);
            try { await _captureTask!.WaitAsync(StopTimeout).ConfigureAwait(false); captureStopped = true; }
            catch (TimeoutException) { restart = true; message = "屏幕采集线程未能停止，请退出应用。"; }
            _frames.Complete();
            try { await _encodeTask!.WaitAsync(StopTimeout).ConfigureAwait(false); encoderStopped = true; }
            catch (TimeoutException) { restart = true; message = "视频编码线程未能停止，请退出应用。"; }
            Exception? failure = Volatile.Read(ref _failure);
            try { blackouts = _blackout?.Snapshot(_endTimestamp); }
            catch (InvalidDataException error)
            {
                blackouts = _blackout?.Snapshot();
                unclosedBlackout = _blackout?.OpenStartMicroseconds;
                failure ??= error;
            }
            if (failure is not null) throw failure;
            if (restart) throw new InvalidOperationException(message);
            if (_firstTimestamp < 0) throw new InvalidOperationException("没有收到可保存的画面。");
            duration = checked(_endTimestamp - _firstTimestamp);
            if (duration <= _lastTimestamp - _firstTimestamp)
                duration = checked((_lastTimestamp - _firstTimestamp) + Math.Max(1_000L, 1_000_000L / _fps));
            Task finishing = Task.Run(() => _writer.Complete(duration));
            try { await finishing.WaitAsync(StopTimeout).ConfigureAwait(false); }
            catch (TimeoutException error)
            {
                finalizationStopped = false;
                restart = true;
                _ = finishing.ContinueWith(task => _ = task.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw new TimeoutException("视频封装未能结束，请退出应用。", error);
            }
            Interlocked.Exchange(ref _encoded, _writer.EncodedFrames);
            _writer.Dispose();
            RecordingFilePublication publication = await Task.Run(_file.Publish).ConfigureAwait(false);
            saved = true;
            path = publication.Path;
            message = _source.CompletionNotice
                + (publication.DurabilityWarning is null ? "" : " " + publication.DurabilityWarning);
        }
        catch (Exception error) { message = error.Message; }
        finally
        {
            _telemetry.PreviewEnabled = false;
            if (Volatile.Read(ref _sourceReleaseFailed) != 0) restart = true;
            if (captureStopped && encoderStopped && finalizationStopped)
            {
                void Cleanup(Action action)
                {
                    try { action(); }
                    catch (Exception error) { restart = true; message = (message is null ? "" : message + " ") + "资源释放失败：" + error.Message; }
                }
                Cleanup(_writer.Dispose);
                Cleanup(_coalescer.Dispose);
                Cleanup(_file.Dispose);
                Cleanup(_frames.Dispose);
                Cleanup(_stop.Dispose);
                Cleanup(_blackoutStop.Dispose);
                if (!restart) LiveSessions.TryRemove(this, out _);
            }
            else restart = true;
            if (restart && (message is null || !message.Contains("退出应用", StringComparison.Ordinal)))
                message = (message is null ? "" : message + " ") + "采集资源未确认释放，请退出应用。";
            long queueDrops = Math.Max(0, _frames.DroppedFrames), captureDrops = Math.Max(0, _source.DroppedFrames);
            long totalDrops = captureDrops > long.MaxValue - queueDrops ? long.MaxValue : queueDrops + captureDrops;
            if (!saved)
            {
                try { message = (message is null ? "" : message + " ") + _source.CompletionNotice; }
                catch (Exception error) { message = (message is null ? "" : message + " ") + "采集方式信息不可用：" + error.Message; }
            }
            message = (message is null ? "" : message + " ") + (_adaptive ? _telemetry.GetCoalescingNotice() : "已关闭相同画面合并；采集源可能自行减少静态画面。");
            if (!saved) message = (message is null ? "" : message + " ")
                + "暂存仅包含已确认并写出的分片；若只有首帧或没有后续采样确认，可能没有可解码画面或缺少尾段。";
            _completion.TrySetResult(new ScreenRecordingResult(saved, path, PartialPath, Interlocked.Read(ref _captured),
                Interlocked.Read(ref _encoded), totalDrops, duration,
                saved ? message : (message ?? "录制未完成；分片暂存已保留。"), restart,
                HostOriginMicroseconds: saved && _source.HasHostClock && (_sharedClock is not null || Volatile.Read(ref _hasPaused) == 0) && _firstTimestamp >= 0
                    ? _firstTimestamp : null,
                HasPause: _sharedClock?.HasPause ?? (Volatile.Read(ref _hasPaused) != 0),
                EncoderName: _writer.EncoderName, HardwareEncoding: _writer.UsesHardwareEncoder,
                EncoderFellBack: !_writer.UsesHardwareEncoder && _writer.EncoderFallbackNotice is not null,
                PauseTimelineId: _sharedClock?.Id, BlackoutIntervals: blackouts, UnclosedBlackoutStartMicroseconds: unclosedBlackout));
        }
    }

    private static long Now() => checked((long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency));
}
