using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using OpenCap.Core.Recording;
using OpenCap.Media;

namespace OpenCap.Platform.MacOS;

/// <summary>
/// Bounded, thread-safe 48 kHz stereo audio packet source backed by macOS ScreenCaptureKit (system audio)
/// or AVAudioEngine (microphone) using the shared <c>macos-mach</c> monotonic host clock.
/// </summary>
internal sealed unsafe class MacAudioPacketSource : IStopDrainingAudioPacketSource
{
    private const int MaxQueuedPackets = 256;
    private const long JitterToleranceFrames = 4_800; // 100 ms @ 48 kHz (absorbs AVAudioEngine/SCStream callback jitter without creating fake ASR gaps)

    private readonly bool _isSystemAudio;
    private readonly string? _requestedDeviceId;
    private readonly Action<string, string>? _actualChanged;
    private readonly Action<string>? _failureChanged;
    private readonly Lock _gate = new();
    private readonly Queue<QueuedPacket> _queue = new();
    private readonly AutoResetEvent _dataReady = new(false);

    private nint _nativeHandle;
    private GCHandle _selfHandle;
    private int _ownerThread;
    private bool _initialized;
    private bool _drainStarted;
    private bool _drainComplete;
    private bool _disposed;
    private bool _continuityKnown = true;
    private bool _haveOrigin;
    private long _firstHostUs;
    private long _nextSample;
    private long _lastHealthCheckTicks;
    private string? _actualDeviceId;
    private string? _errorMessage;

    private QueuedPacket? _activePacket;
    private int _activeOffset;
    private long _activeStartSample;

    internal MacAudioPacketSource(
        bool isSystemAudio,
        string? requestedDeviceId = null,
        Action<string, string>? actualChanged = null,
        Action<string>? failureChanged = null)
    {
        _isSystemAudio = isSystemAudio;
        _requestedDeviceId = requestedDeviceId;
        _actualChanged = actualChanged;
        _failureChanged = failureChanged;
    }

    public string SourceId => _isSystemAudio ? "system" : "microphone";
    public bool UpstreamContinuityKnown => _continuityKnown;
    public bool PreserveInFlightPacketOnStop => true;
    public long? HostOriginMicroseconds => _haveOrigin ? _firstHostUs : null;
    public string CompletionNotice => (_isSystemAudio
        ? "macOS ScreenCaptureKit 系统声音录制。"
        : "macOS AVAudioEngine / CoreAudio 麦克风录制。")
        + (_drainComplete ? " 停止时已排空缓冲。" : "");

    public CapturedAudioPacket Read(float[] left, float[] right, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (_drainStarted)
            throw new InvalidOperationException("macOS 音频采集已停止，不能继续读取实时包。");

        try
        {
            if (_ownerThread == 0) Initialize();
            if (_ownerThread != Environment.CurrentManagedThreadId)
                throw new InvalidOperationException("macOS 音频源必须在所属采集线程读取。");

            if (!_isSystemAudio && Stopwatch.GetElapsedTime(_lastHealthCheckTicks) >= TimeSpan.FromSeconds(2))
                CheckMicrophoneHealth();

            return ReadCore(left, right, cancellationToken, waitForInput: true);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _failureChanged?.Invoke(error.Message);
            throw;
        }
    }

    public void StopCapture()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_drainStarted) return;
        _drainStarted = true;
        StopNativeHandle();
    }

    public CapturedAudioPacket ReadBuffered(float[] left, float[] right)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_drainStarted)
            throw new InvalidOperationException("必须先停止采集才能排空剩余音频。");
        if (!_initialized)
        {
            _drainComplete = true;
            return new CapturedAudioPacket(0, _nextSample);
        }

        CapturedAudioPacket packet = ReadCore(left, right, CancellationToken.None, waitForInput: false);
        if (packet.Frames == 0)
            _drainComplete = true;
        return packet;
    }

    private void Initialize()
    {
        _ownerThread = Environment.CurrentManagedThreadId;
        MacNativeBridge.EnsureMacOS();
        _selfHandle = GCHandle.Alloc(this);
        try
        {
            string? resolvedRequested = _requestedDeviceId;
            if (!_isSystemAudio && resolvedRequested is null)
                resolvedRequested = MacNativeBridge.TryGetDefaultMicrophone()?.Id;

            nint handle;
            nint errorPtr;
            if (_isSystemAudio)
            {
                handle = MacNativeBridge.StartSystemAudio("{}", &OnNativeAudioEvent, GCHandle.ToIntPtr(_selfHandle), out errorPtr);
            }
            else
            {
                string json = JsonSerializer.Serialize(
                    new MacMicrophoneStartOptionsDto { DeviceId = resolvedRequested },
                    MacBridgeJsonContext.Default.MacMicrophoneStartOptionsDto);
                handle = MacNativeBridge.StartMicrophone(json, &OnNativeAudioEvent, GCHandle.ToIntPtr(_selfHandle), out errorPtr);
            }

            if (handle == 0)
                throw new IOException(MacNativeBridge.TakeString(errorPtr, "无法启动 macOS 音频采集。"));

            _nativeHandle = handle;
            _lastHealthCheckTicks = Stopwatch.GetTimestamp();

            if (_isSystemAudio)
            {
                _actualDeviceId = "system:all-outputs";
                _actualChanged?.Invoke(_actualDeviceId, "系统声音（所有输出设备）");
            }
            else
            {
                MacAudioDeviceDto? actual = MacNativeBridge.TryGetMicInfo(handle);
                string actualId = actual?.Id ?? resolvedRequested ?? "default";
                string actualName = actual?.Name ?? "默认麦克风";
                _actualDeviceId = actualId;
                _actualChanged?.Invoke(actualId, actualName);
            }

            _initialized = true;
        }
        catch
        {
            StopNativeHandle();
            if (_selfHandle.IsAllocated) _selfHandle.Free();
            throw;
        }
    }

    private void CheckMicrophoneHealth()
    {
        _lastHealthCheckTicks = Stopwatch.GetTimestamp();
        nint handle = Volatile.Read(ref _nativeHandle);
        if (handle == 0 || !MacNativeBridge.IsMicRunning(handle))
            throw new IOException("macOS 麦克风采集流已停止。");

        if (_requestedDeviceId is null)
        {
            MacAudioDeviceDto? currentDefault = MacNativeBridge.TryGetDefaultMicrophone();
            if (currentDefault is not null && _actualDeviceId is not null && currentDefault.Id != _actualDeviceId)
                throw new IOException("系统默认麦克风已切换，正在重新连接。");
        }
        else if (_actualDeviceId is not null)
        {
            List<MacAudioDeviceDto> devices = MacNativeBridge.ListAudioDevices();
            if (!devices.Any(d => d.Id == _actualDeviceId))
                throw new IOException("所选麦克风设备已断开。");
        }
    }

    private CapturedAudioPacket ReadCore(float[] left, float[] right, CancellationToken cancellationToken, bool waitForInput)
    {
        while (_activePacket is null || _activeOffset >= _activePacket.Frames)
        {
            _activePacket = null;
            _activeOffset = 0;

            QueuedPacket? next = null;
            string? err;
            lock (_gate)
            {
                err = _errorMessage;
                if (_queue.Count > 0)
                    next = _queue.Dequeue();
            }

            if (next is not null)
            {
                long startSample = MapPacketStartSample(next.HostUs, next.Frames);
                _activePacket = next;
                _activeOffset = 0;
                _activeStartSample = startSample;
                break;
            }

            if (err is not null)
                throw new IOException("macOS 音频流中断：" + err);

            if (!waitForInput)
                return new CapturedAudioPacket(0, _nextSample);

            WaitHandle[] handles = [_dataReady, cancellationToken.WaitHandle];
            int signaled = WaitHandle.WaitAny(handles, 50);
            if (signaled == 1)
                cancellationToken.ThrowIfCancellationRequested();
            if (signaled == WaitHandle.WaitTimeout)
                return new CapturedAudioPacket(0, _nextSample);
        }

        QueuedPacket active = _activePacket!;
        int take = Math.Min(Math.Min(left.Length, right.Length), active.Frames - _activeOffset);
        for (int i = 0; i < take; i++)
        {
            int idx = (_activeOffset + i) * 2;
            left[i] = active.Interleaved[idx];
            right[i] = active.Interleaved[idx + 1];
        }

        long position = checked(_activeStartSample + _activeOffset);
        _activeOffset += take;
        if (_activeOffset >= active.Frames)
            _activePacket = null;

        return new CapturedAudioPacket(take, position);
    }

    private long MapPacketStartSample(long hostUs, int frames)
    {
        long start = _nextSample;
        if (hostUs > 0)
        {
            if (!_haveOrigin)
            {
                _firstHostUs = hostUs;
                _haveOrigin = true;
                start = 0;
            }
            else if (hostUs < _firstHostUs)
            {
                _continuityKnown = false;
                start = _nextSample;
            }
            else
            {
                long estimated = checked((long)(((Int128)(hostUs - _firstHostUs) * 48_000 + 500_000) / 1_000_000));
                long diff = checked(estimated - _nextSample);
                if (Math.Abs(diff) <= JitterToleranceFrames)
                    start = _nextSample;
                else if (diff > 0)
                    start = estimated;
                else
                {
                    _continuityKnown = false;
                    start = _nextSample;
                }
            }
        }
        _nextSample = checked(start + frames);
        return start;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeAudioEvent(nint user, int kind, nint data, nint count, long hostTimestampUs)
    {
        if (user == 0) return;
        if (GCHandle.FromIntPtr(user).Target is not MacAudioPacketSource self) return;
        self.HandleNativeAudioEvent(kind, data, (int)Math.Clamp((long)count, 0, int.MaxValue), hostTimestampUs);
    }

    private void HandleNativeAudioEvent(int kind, nint data, int count, long hostTimestampUs)
    {
        if (kind == -1)
        {
            string msg = data != 0 ? (Marshal.PtrToStringUTF8(data, Math.Min(count, 4096)) ?? "未知错误") : "未知错误";
            lock (_gate)
                _errorMessage = msg;
            try { _dataReady.Set(); } catch (ObjectDisposedException) { }
            return;
        }

        if (data == 0 || count <= 0) return;
        int floatCount = checked(count * 2);
        var copy = new float[floatCount];
        new ReadOnlySpan<float>((void*)data, floatCount).CopyTo(copy);

        lock (_gate)
        {
            if (_disposed) return;
            while (_queue.Count >= MaxQueuedPackets)
            {
                _queue.Dequeue();
                _continuityKnown = false;
            }
            _queue.Enqueue(new QueuedPacket(copy, count, hostTimestampUs));
        }
        try { _dataReady.Set(); } catch (ObjectDisposedException) { }
    }

    private void StopNativeHandle()
    {
        nint handle = Interlocked.Exchange(ref _nativeHandle, 0);
        if (handle != 0)
            MacNativeBridge.StopCapture(handle);
    }

    public void Dispose()
    {
        if (_disposed) return;
        StopNativeHandle();
        lock (_gate)
        {
            _disposed = true;
            _queue.Clear();
            _activePacket = null;
        }
        if (_selfHandle.IsAllocated) _selfHandle.Free();
        _dataReady.Dispose();
    }

    private sealed record QueuedPacket(float[] Interleaved, int Frames, long HostUs);
}

/// <summary>Live audio level monitor session for macOS (system audio or microphone) without writing a file.
/// Optionally streams 48 kHz stereo PCM directly to an <see cref="IRecordedAudioObserver"/> for standalone Listen-Only live captions.</summary>
internal sealed unsafe class MacAudioLevelMonitorSession : IAudioLevelMonitorSession
{
    private readonly Func<float>? _systemGain;
    private readonly IRecordedAudioObserver? _observer;
    private readonly InputAudioMeter _meter = new();
    private nint _nativeHandle;
    private GCHandle _selfHandle;
    private string? _error;
    private long _sampleCursor;
    private float[] _gainScratch = [];
    private int _disposed;

    internal MacAudioLevelMonitorSession(bool isSystemAudio, string? deviceId, Func<float>? systemGain = null, IRecordedAudioObserver? observer = null)
    {
        _systemGain = systemGain;
        _observer = observer;
        if (!OperatingSystem.IsMacOS())
        {
            _error = "macOS 电平监控仅在 macOS 上可用。";
            return;
        }

        _selfHandle = GCHandle.Alloc(this);
        try
        {
            nint handle;
            nint errorPtr;
            if (isSystemAudio)
            {
                handle = MacNativeBridge.StartSystemAudio("{}", &OnLevelSamples, GCHandle.ToIntPtr(_selfHandle), out errorPtr);
            }
            else
            {
                string json = JsonSerializer.Serialize(
                    new MacMicrophoneStartOptionsDto { DeviceId = deviceId },
                    MacBridgeJsonContext.Default.MacMicrophoneStartOptionsDto);
                handle = MacNativeBridge.StartMicrophone(json, &OnLevelSamples, GCHandle.ToIntPtr(_selfHandle), out errorPtr);
            }

            if (handle == 0)
            {
                _error = MacNativeBridge.TakeString(errorPtr, "无法启动 macOS 音频电平监控。");
                _selfHandle.Free();
                return;
            }
            _nativeHandle = handle;
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            if (_selfHandle.IsAllocated) _selfHandle.Free();
        }
    }

    public AudioInputLevel InputLevel => Volatile.Read(ref _disposed) != 0 ? default : _meter.Read(Stopwatch.GetTimestamp());
    public string? Error => Volatile.Read(ref _error);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnLevelSamples(nint user, int kind, nint data, nint count, long hostTimestampUs)
    {
        _ = hostTimestampUs;
        if (user == 0) return;
        if (GCHandle.FromIntPtr(user).Target is not MacAudioLevelMonitorSession self) return;
        if (Volatile.Read(ref self._disposed) != 0) return;

        if (kind == -1)
        {
            string msg = data != 0 ? (Marshal.PtrToStringUTF8(data, (int)Math.Clamp((long)count, 0, 4096)) ?? "未知错误") : "未知错误";
            Volatile.Write(ref self._error, msg);
            return;
        }

        int frames = (int)Math.Clamp((long)count, 0, 48_000);
        if (data == 0 || frames <= 0) return;

        float gain = self._systemGain?.Invoke() ?? 1f;
        var interleaved = new ReadOnlySpan<float>((void*)data, frames * 2);
        Span<float> left = frames <= 1024 ? stackalloc float[frames] : new float[frames];
        Span<float> right = frames <= 1024 ? stackalloc float[frames] : new float[frames];
        for (int i = 0; i < frames; i++)
        {
            left[i] = Math.Clamp(interleaved[i * 2] * gain, -1f, 1f);
            right[i] = Math.Clamp(interleaved[i * 2 + 1] * gain, -1f, 1f);
        }
        self._meter.Submit(left, right, Stopwatch.GetTimestamp());

        if (self._observer is { } obs)
        {
            long pos = self._sampleCursor;
            self._sampleCursor = checked(pos + frames);
            try
            {
                if (Math.Abs(gain - 1f) <= 0.001f)
                {
                    obs.OnSamples(interleaved, pos);
                }
                else
                {
                    int floats = frames * 2;
                    if (self._gainScratch.Length < floats) self._gainScratch = new float[Math.Max(floats, 4096)];
                    for (int i = 0; i < frames; i++)
                    {
                        self._gainScratch[i * 2] = left[i];
                        self._gainScratch[i * 2 + 1] = right[i];
                    }
                    obs.OnSamples(self._gainScratch.AsSpan(0, floats), pos);
                }
            }
            catch { }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        nint handle = Interlocked.Exchange(ref _nativeHandle, 0);
        if (handle != 0)
            MacNativeBridge.StopCapture(handle);
        if (_selfHandle.IsAllocated) _selfHandle.Free();
        try { _observer?.OnCompleted(_sampleCursor, null); } catch { }
        _meter.Reset();
    }
}
