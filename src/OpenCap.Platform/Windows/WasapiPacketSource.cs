using System.Runtime.InteropServices;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using OpenCap.Platform;

namespace OpenCap.Platform.Windows;

/// <summary>Owns WASAPI COM interfaces on one capture thread and copies each native packet before releasing it.</summary>
internal sealed unsafe partial class WasapiPacketSource(bool loopback, string? requestedDevice = null, Action<string, string>? actualChanged = null, Action<string>? failureChanged = null) : IStopDrainingAudioPacketSource
{
    private static readonly Guid AudioClientInterface = new("1cb9ad4c-dbfa-4c32-b178-c2f568a703b2");
    private static readonly Guid CaptureClientInterface = new("c8adbd64-e71e-48a0-a4de-185c395cd317");
    private static readonly Guid RenderClientInterface = new("f294acfc-3146-4483-a7bf-addca7c260e2");
    private static readonly Guid IeeeFloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");
    private nint _enumerator, _device, _client, _capture, _renderClient, _renderService;
    private uint _renderBufferFrames;
    private bool _comInitialized, _running, _disposed, _continuityKnown = true, _haveTimestamp, _haveDevicePosition;
    private bool _hostClockReliable = true, _drainStarted, _drainComplete;
    private bool _switching, _requireSwitchTimestamp, _markNextBlock;
    private string? _actualId;
    private long _lastDefaultCheck;
    private int _switches;
    private int _ownerThread, _packetFrames, _packetOffset;
    private float[]? _packet;
    private ulong _firstQpc, _lastDeviceEnd;
    private long _packetStart, _nextSample;
    private long _observedFrames, _silentFlagFrames;
    private float _maxAbsSample;
    private bool _usingDirectMixFormat;
    private Exception? _disposeFailure;
    private ExceptionDispatchInfo? _deferredFailure;

    private sealed class WasapiDeviceInvalidatedException : IOException
    {
        public WasapiDeviceInvalidatedException(int hr, string message) : base(message, hr) { }
    }

    internal static bool IsDeviceInvalidated(int hr) => unchecked((uint)hr) is
        0x88890004u // AUDCLNT_E_DEVICE_INVALIDATED
        or 0x8889000Fu // AUDCLNT_E_ENDPOINT_CREATE_FAILED
        or 0x88890010u // AUDCLNT_E_SERVICE_NOT_RUNNING
        or 0x88890026u // AUDCLNT_E_RESOURCES_INVALIDATED
        or 0x80070490u // E_NOTFOUND (default endpoint temporarily absent during unplug)
        or 0x800706BAu; // RPC_S_SERVER_UNAVAILABLE (audio engine restart)

    public string SourceId => loopback ? "system" : "microphone";
    public bool UpstreamContinuityKnown => _continuityKnown;
    public bool PreserveInFlightPacketOnStop => true;
    public long? HostOriginMicroseconds => _haveTimestamp && _hostClockReliable && _firstQpc / 10 <= long.MaxValue
        ? (long)(_firstQpc / 10) : null;
    public string CompletionNotice => (loopback
        ? "WASAPI 系统回环包含本应用播放，长静音可能保留未完成分片。"
        : "WASAPI 麦克风录制。")
        + (_usingDirectMixFormat ? " [MixFormat直通]" : " [AutoConvert]")
        + (loopback && _observedFrames > 0 && _maxAbsSample <= 0.0001f
            ? $" 系统回环全程未检测到非零声音（静音标记 {_silentFlagFrames}/{_observedFrames} 帧），请检查播放设备/系统音量/音效增强。"
            : "")
        + (_switches > 0 ? $" 默认设备切换 {_switches} 次，切换间隔按设备时钟记录。" : "")
        + (_drainComplete ? " 停止时已读取可用缓冲；上游连续性尚未核验。" : " 停止尾部连续性尚未核验。");

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    internal struct WaveFormat
    {
        public ushort FormatTag, Channels;
        public uint SampleRate, BytesPerSecond;
        public ushort BlockAlign, BitsPerSample, ExtraSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    private struct WaveFormatExtensible
    {
        public WaveFormat Format;
        public ushort ValidBitsPerSample;
        public uint ChannelMask;
        public Guid SubFormat;
    }

    [LibraryImport("ole32.dll", EntryPoint = "CoInitializeEx")] private static partial int CoInitializeEx(nint reserved, uint flags);
    [LibraryImport("ole32.dll", EntryPoint = "CoUninitialize")] private static partial void CoUninitialize();
    [LibraryImport("ole32.dll", EntryPoint = "CoTaskMemFree")] private static partial void CoTaskMemFree(nint pointer);

    public CapturedAudioPacket Read(float[] left, float[] right, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        if (_drainStarted) throw new InvalidOperationException("WASAPI 已经停止，不能继续读取实时音频。");
        try
        {
            if (_ownerThread == 0) Initialize();
            if (_ownerThread != Environment.CurrentManagedThreadId) throw new InvalidOperationException("WASAPI 必须在创建接口的线程读取。");
            if (_deferredFailure is not null) return ReadPendingOrThrow(left, right);
            if (!_switching && requestedDevice is null && Stopwatch.GetElapsedTime(_lastDefaultCheck) >= TimeSpan.FromSeconds(1.5))
                CheckDefault();
            if (_switching)
            {
                try
                {
                    CapturedAudioPacket drained = ReadCore(left, right, cancellationToken, waitForInput: false);
                    if (drained.Frames > 0) return drained;
                }
                catch (WasapiDeviceInvalidatedException)
                {
                    if (requestedDevice is not null) throw;
                    ClearBufferedPacket();
                }
                if (requestedDevice is null)
                {
                    TryRecoverDefaultDevice(cancellationToken);
                    return new CapturedAudioPacket(0, _nextSample);
                }
                CloseDevice();
                OpenDevice();
                _switching = false;
                _requireSwitchTimestamp = true;
                _markNextBlock = true;
                _switches++;
            }
            try
            {
                return ReadCore(left, right, cancellationToken, waitForInput: true);
            }
            catch (WasapiDeviceInvalidatedException) when (requestedDevice is null && !cancellationToken.IsCancellationRequested)
            {
                // HDMI unplug / headset disconnect invalidated the active endpoint:
                // reopen the new Windows default endpoint transparently without killing recording.
                ClearBufferedPacket();
                TryRecoverDefaultDevice(cancellationToken);
                return new CapturedAudioPacket(0, _nextSample);
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            failureChanged?.Invoke(error.Message);
            if (_deferredFailure is null && _packetOffset < _packetFrames)
            {
                // The native packet was already copied and released. A later
                // default-device query or stop failure must not discard its tail.
                _deferredFailure = ExceptionDispatchInfo.Capture(error);
                return ReadPendingOrThrow(left, right);
            }
            throw;
        }
    }

    public void StopCapture()
    {
        try { StopCaptureCore(); }
        catch (Exception error) { failureChanged?.Invoke(error.Message); throw; }
    }

    private void StopCaptureCore()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_ownerThread != 0 && _ownerThread != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("WASAPI 必须在采集线程停止。");
        if (_drainStarted) return;
        if (_deferredFailure is not null) { _drainStarted = true; return; }
        if (_running)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, int>)Vtable(_client)[11])(_client);
            if (hr < 0 && !IsDeviceInvalidated(hr))
                Check(hr, "停止音频设备");
            _running = false;
        }
        StopSilenceKeepalive();
        _drainStarted = true;
    }

    public CapturedAudioPacket ReadBuffered(float[] left, float[] right)
    {
        try { return ReadBufferedCore(left, right); }
        catch (Exception error) { failureChanged?.Invoke(error.Message); throw; }
    }

    private CapturedAudioPacket ReadBufferedCore(float[] left, float[] right)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_drainStarted) throw new InvalidOperationException("必须先停止 WASAPI 才能读取剩余音频。");
        if (_ownerThread == 0) { _drainComplete = true; return new CapturedAudioPacket(0, _nextSample); }
        if (_ownerThread != Environment.CurrentManagedThreadId) throw new InvalidOperationException("WASAPI 必须在采集线程读取剩余音频。");
        if (_deferredFailure is not null) return ReadPendingOrThrow(left, right);
        if (_capture == 0 || _client == 0)
        {
            ClearBufferedPacket();
            _continuityKnown = false;
            _drainComplete = true;
            return new CapturedAudioPacket(0, _nextSample);
        }
        CapturedAudioPacket packet;
        try
        {
            packet = ReadCore(left, right, CancellationToken.None, waitForInput: false);
        }
        catch (WasapiDeviceInvalidatedException)
        {
            ClearBufferedPacket();
            _continuityKnown = false;
            _drainComplete = true;
            return new CapturedAudioPacket(0, _nextSample);
        }
        if (packet.Frames == 0)
        {
            if (_switching || _requireSwitchTimestamp)
                _continuityKnown = false;
            _drainComplete = true;
        }
        return packet;
    }

    private CapturedAudioPacket ReadPendingOrThrow(float[] left, float[] right)
    {
        if (_packetOffset < _packetFrames) return ReadCore(left, right, CancellationToken.None, waitForInput: false);
        _deferredFailure!.Throw();
        throw new InvalidOperationException("WASAPI 音频设备中断。");
    }

    private CapturedAudioPacket ReadCore(float[] left, float[] right, CancellationToken cancellationToken, bool waitForInput)
    {
        if (_packetOffset >= _packetFrames)
        {
            if (waitForInput) PumpSilenceKeepalive();
            if (_packet is not null && _packetFrames > 0) Array.Clear(_packet, 0, checked(_packetFrames * 2));
            _packetOffset = _packetFrames = 0;
            uint available = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Vtable(_capture)[5])(_capture, &available), "查询音频包");
            if (available == 0)
            {
                if (waitForInput)
                {
                    cancellationToken.WaitHandle.WaitOne(10);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                return new CapturedAudioPacket(0, _nextSample);
            }
            nint data = 0;
            uint frames = 0, flags = 0;
            ulong devicePosition = 0, qpcPosition = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, uint*, uint*, ulong*, ulong*, int>)Vtable(_capture)[3])
                (_capture, &data, &frames, &flags, &devicePosition, &qpcPosition), "读取音频包");
            if (frames == 0) return new CapturedAudioPacket(0, _nextSample);
            try
            {
                if (_packet is null || frames > _packet.Length / 2 || frames > int.MaxValue / 2)
                    throw new InvalidDataException("WASAPI 音频包超过缓冲区上限。");
                int count = checked((int)frames * 2);
                _observedFrames += frames;
                if ((flags & 2) != 0)
                {
                    _silentFlagFrames += frames;
                    Array.Clear(_packet, 0, count);
                }
                else
                {
                    if (data == 0) throw new InvalidDataException("WASAPI 音频包没有采样数据。");
                    new ReadOnlySpan<float>((void*)data, count).CopyTo(_packet);
                    for (int s = 0; s < count; s++)
                    {
                        float abs = MathF.Abs(_packet[s]);
                        if (abs > _maxAbsSample) _maxAbsSample = abs;
                    }
                }
                if ((flags & 1) != 0) _continuityKnown = false;
                bool switchFallback = false;
                if (_requireSwitchTimestamp && ((flags & 4) != 0 || qpcPosition == 0 || (_haveTimestamp && qpcPosition < _firstQpc)))
                {
                    _continuityKnown = false;
                    _hostClockReliable = false;
                    switchFallback = true;
                }
                else if ((flags & 4) != 0 || qpcPosition == 0) { _continuityKnown = false; _hostClockReliable = false; }
                if (_haveDevicePosition && devicePosition != _lastDeviceEnd) _continuityKnown = false;
                _lastDeviceEnd = checked(devicePosition + frames);
                _haveDevicePosition = true;
                long start = _nextSample;
                if (!switchFallback && (flags & 4) == 0 && qpcPosition > 0)
                {
                    if (!_haveTimestamp) { if (_nextSample != 0) _hostClockReliable = false; _firstQpc = qpcPosition; _haveTimestamp = true; }
                    if (qpcPosition < _firstQpc) { _continuityKnown = false; _hostClockReliable = false; }
                    else
                    {
                        long estimated = checked((long)(((Int128)(qpcPosition - _firstQpc) * 48_000 + 5_000_000) / 10_000_000));
                        long difference = checked(estimated - _nextSample);
                        if (_requireSwitchTimestamp && difference < 0)
                        {
                            // Hardware clocks differ across endpoints (e.g. HDMI -> laptop speakers).
                            // Anchor forward from _nextSample instead of aborting the recording.
                            _continuityKnown = false;
                            _hostClockReliable = false;
                            start = _nextSample;
                        }
                        else if (_requireSwitchTimestamp && difference > 0) start = estimated;
                        else if (Math.Abs((decimal)difference) <= 240) start = _nextSample;
                        else if (difference > 0) start = estimated;
                        else
                        {
                            _continuityKnown = false; _hostClockReliable = false; start = _nextSample;
                        }
                    }
                }
                _requireSwitchTimestamp = false;
                _packetStart = start;
                _packetFrames = checked((int)frames);
                _nextSample = checked(start + frames);
            }
            finally { Check(((delegate* unmanaged[Stdcall]<nint, uint, int>)Vtable(_capture)[4])(_capture, frames), "释放音频包"); }
        }
        int take = Math.Min(Math.Min(left.Length, right.Length), _packetFrames - _packetOffset);
        if (take <= 0) throw new InvalidDataException("WASAPI 音频块长度无效。");
        for (int index = 0; index < take; index++)
        {
            left[index] = _packet![(_packetOffset + index) * 2];
            right[index] = _packet[(_packetOffset + index) * 2 + 1];
        }
        long position = checked(_packetStart + _packetOffset);
        _packetOffset += take;
        bool newSegment = _markNextBlock;
        _markNextBlock = false;
        return new CapturedAudioPacket(take, position, StartNewSegment: newSegment);
    }

    private void Initialize()
    {
        _ownerThread = Environment.CurrentManagedThreadId;
        try
        {
            int initialization = CoInitializeEx(0, 0);
            if (initialization >= 0) _comInitialized = true;
            else if (initialization != unchecked((int)0x80010106)) Check(initialization, "初始化 COM");
            _enumerator = WasapiDevices.CreateEnumerator();
            OpenDevice();
            _lastDefaultCheck = Stopwatch.GetTimestamp();
        }
        catch
        {
            try { Dispose(); } catch (Exception) { }
            throw;
        }
    }

    private void CheckDefault()
    {
        _lastDefaultCheck = Stopwatch.GetTimestamp();
        nint current = 0;
        string id;
        try
        {
            current = WasapiDevices.OpenEndpoint(_enumerator, loopback, null);
            id = WasapiDevices.GetId(current);
        }
        catch (Exception ex) when (IsDeviceInvalidated(ex.HResult))
        {
            _continuityKnown = false;
            _switching = true;
            return;
        }
        finally
        {
            WasapiDevices.Release(ref current);
        }
        if (id == _actualId) return;
        if (!_haveTimestamp || !_hostClockReliable)
            _continuityKnown = false;
        if (_client != 0 && _running)
        {
            int hr = ((delegate* unmanaged[Stdcall]<nint, int>)Vtable(_client)[11])(_client);
            if (hr < 0 && !IsDeviceInvalidated(hr))
                Check(hr, "停止旧音频设备");
            _running = false;
        }
        _switching = true;
    }

    private void ClearBufferedPacket()
    {
        if (_packet is not null && _packetFrames > 0)
            Array.Clear(_packet, 0, checked(_packetFrames * 2));
        _packetOffset = _packetFrames = 0;
    }

    private void AdvanceNextSampleToHostClock()
    {
        if (!_haveTimestamp || _firstQpc == 0) return;
        long freq = Stopwatch.Frequency;
        if (freq <= 0) return;
        long nowQpc100ns = checked((long)((Int128)Stopwatch.GetTimestamp() * 10_000_000 / freq));
        if (nowQpc100ns <= 0 || (ulong)nowQpc100ns <= _firstQpc) return;
        long estimated = checked((long)(((Int128)((ulong)nowQpc100ns - _firstQpc) * 48_000 + 5_000_000) / 10_000_000));
        if (estimated > _nextSample)
            _nextSample = estimated;
    }

    private void TryRecoverDefaultDevice(CancellationToken cancellationToken)
    {
        CloseDevice();
        const int maxAttempts = 10;
        Exception? lastError = null;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                OpenDevice();
                AdvanceNextSampleToHostClock();
                _switching = false;
                _requireSwitchTimestamp = true;
                _markNextBlock = true;
                _continuityKnown = false;
                _switches++;
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && (attempt < maxAttempts || IsDeviceInvalidated(ex.HResult)))
            {
                lastError = ex;
                CloseDevice();
                if (attempt == maxAttempts) break;
                int waitMs = Math.Min(500, 200 + attempt * 50);
                cancellationToken.WaitHandle.WaitOne(waitMs);
            }
        }
        throw lastError ?? new IOException("默认音频设备断开后未能恢复。");
    }

    private void OpenDevice()
    {
        _device = WasapiDevices.OpenEndpoint(_enumerator, loopback, requestedDevice);
        _actualId = WasapiDevices.GetId(_device);
        string deviceName = WasapiDevices.GetName(_device, _actualId);
        try
        {
            Guid audioIid = AudioClientInterface;
            nint client = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, nint*, int>)Vtable(_device)[3])
                (_device, &audioIid, 23, 0, &client), "打开音频设备");
            _client = client;
            var format = new WaveFormat { FormatTag = 3, Channels = 2, SampleRate = 48_000,
                BytesPerSecond = 48_000 * 2 * 4, BlockAlign = 8, BitsPerSample = 32, ExtraSize = 0 };
            // Prefer initializing directly with the endpoint's native 48 kHz stereo float32 mix format
            // (bypassing AUTOCONVERTPCM / SRC_DEFAULT_QUALITY APO quirks); fall back to auto-convert if needed.
            WaveFormat* mixFormat = null;
            bool initializedDirect = false;
            uint loopbackFlag = loopback ? 0x00020000u : 0u;
            try
            {
                if (((delegate* unmanaged[Stdcall]<nint, WaveFormat**, int>)Vtable(_client)[8])(_client, &mixFormat) >= 0
                    && IsDirectStereoFloat48k(mixFormat))
                {
                    int hrDirect = ((delegate* unmanaged[Stdcall]<nint, int, uint, long, long, WaveFormat*, nint, int>)Vtable(_client)[3])
                        (_client, 0, loopbackFlag, 1_000_000, 0, mixFormat, 0);
                    if (hrDirect >= 0) initializedDirect = true;
                }
                if (!initializedDirect)
                {
                    uint flags = 0x88000000u | loopbackFlag;
                    Check(((delegate* unmanaged[Stdcall]<nint, int, uint, long, long, WaveFormat*, nint, int>)Vtable(_client)[3])
                        (_client, 0, flags, 1_000_000, 0, &format, 0), "初始化共享音频流");
                }
                _usingDirectMixFormat = initializedDirect;
                uint bufferFrames = 0;
                Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Vtable(_client)[4])(_client, &bufferFrames), "读取音频缓冲区大小");
                if (bufferFrames is 0 or > 192_000) throw new InvalidDataException("音频设备缓冲区大小不受支持。");
                _packet = new float[checked((int)bufferFrames * 2)];
                Guid captureIid = CaptureClientInterface;
                nint capture = 0;
                Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Vtable(_client)[14])
                    (_client, &captureIid, &capture), "打开音频采集服务");
                _capture = capture;
                // Start a silent shared render stream before loopback capture so the
                // Windows audio engine emits continuous zero packets even while idle.
                if (loopback)
                {
                    WaveFormat* keepaliveFmt = initializedDirect ? mixFormat : &format;
                    OpenSilenceKeepalive(keepaliveFmt, useAutoConvert: !initializedDirect);
                }
            }
            finally
            {
                if (mixFormat != null) CoTaskMemFree((nint)mixFormat);
            }
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Vtable(_client)[10])(_client), "启动音频设备");
            _running = true;
            _lastDefaultCheck = Stopwatch.GetTimestamp();
            actualChanged?.Invoke(_actualId, deviceName);
        }
        catch
        {
            CloseDevice();
            throw;
        }
    }

    private static bool IsDirectStereoFloat48k(WaveFormat* format)
    {
        if (format == null || format->SampleRate != 48_000 || format->Channels != 2
            || format->BitsPerSample != 32 || format->BlockAlign != 8)
            return false;
        if (format->FormatTag == 3) return true;
        if (format->FormatTag == 0xFFFE && format->ExtraSize >= 22)
        {
            WaveFormatExtensible* ext = (WaveFormatExtensible*)format;
            return ext->SubFormat == IeeeFloatSubFormat;
        }
        return false;
    }

    private void OpenSilenceKeepalive(WaveFormat* format, bool useAutoConvert)
    {
        nint renderClient = 0;
        nint renderService = 0;
        try
        {
            Guid audioIid = AudioClientInterface;
            int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, uint, nint, nint*, int>)Vtable(_device)[3])
                (_device, &audioIid, 23, 0, &renderClient);
            if (hr < 0 || renderClient == 0) return;
            uint renderFlags = useAutoConvert ? 0x88000000u : 0u;
            hr = ((delegate* unmanaged[Stdcall]<nint, int, uint, long, long, WaveFormat*, nint, int>)Vtable(renderClient)[3])
                (renderClient, 0, renderFlags, 1_000_000, 0, format, 0);
            if (hr < 0) { Release(ref renderClient); return; }
            uint bufferFrames = 0;
            hr = ((delegate* unmanaged[Stdcall]<nint, uint*, int>)Vtable(renderClient)[4])(renderClient, &bufferFrames);
            if (hr < 0 || bufferFrames is 0 or > 192_000) { Release(ref renderClient); return; }
            Guid renderIid = RenderClientInterface;
            hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Vtable(renderClient)[14])
                (renderClient, &renderIid, &renderService);
            if (hr < 0 || renderService == 0) { Release(ref renderService); Release(ref renderClient); return; }
            _renderClient = renderClient;
            _renderService = renderService;
            _renderBufferFrames = bufferFrames;
            renderClient = 0;
            renderService = 0;
            PumpSilenceKeepalive();
            if (((delegate* unmanaged[Stdcall]<nint, int>)Vtable(_renderClient)[10])(_renderClient) < 0)
                CloseSilenceKeepalive();
        }
        catch
        {
            Release(ref renderService);
            Release(ref renderClient);
        }
    }

    private void PumpSilenceKeepalive()
    {
        if (_renderClient == 0 || _renderService == 0 || _renderBufferFrames == 0) return;
        uint padding = 0;
        if (((delegate* unmanaged[Stdcall]<nint, uint*, int>)Vtable(_renderClient)[6])(_renderClient, &padding) < 0)
            return;
        if (padding >= _renderBufferFrames) return;
        uint available = _renderBufferFrames - padding;
        nint data = 0;
        if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Vtable(_renderService)[3])(_renderService, available, &data) < 0)
            return;
        _ = ((delegate* unmanaged[Stdcall]<nint, uint, uint, int>)Vtable(_renderService)[4])(_renderService, available, 2);
    }

    private void StopSilenceKeepalive()
    {
        if (_renderClient != 0) _ = ((delegate* unmanaged[Stdcall]<nint, int>)Vtable(_renderClient)[11])(_renderClient);
    }

    private void CloseSilenceKeepalive()
    {
        StopSilenceKeepalive();
        Release(ref _renderService);
        Release(ref _renderClient);
        _renderBufferFrames = 0;
    }

    private void CloseDevice()
    {
        _running = false;
        CloseSilenceKeepalive();
        Release(ref _capture);
        Release(ref _client);
        Release(ref _device);
        if (_packet is not null) Array.Clear(_packet);
        _packet = null;
        _packetFrames = _packetOffset = 0;
        _haveDevicePosition = false;
    }

    private static nint* Vtable(nint instance)
        => instance == 0 ? throw new InvalidOperationException("音频 COM 接口为空。") : *(nint**)instance;

    private static void Check(int result, string operation)
    {
        if (result >= 0) return;
        string msg = operation + "失败，HRESULT 0x" + unchecked((uint)result).ToString("X8");
        if (IsDeviceInvalidated(result)) throw new WasapiDeviceInvalidatedException(result, msg);
        throw new IOException(msg, result);
    }

    private static void Release(ref nint instance)
    {
        nint value = instance;
        instance = 0;
        if (value != 0) _ = ((delegate* unmanaged[Stdcall]<nint, uint>)Vtable(value)[2])(value);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            if (_disposeFailure is not null) throw new IOException("WASAPI 资源释放未确认。", _disposeFailure);
            return;
        }
        if (_ownerThread != 0 && _ownerThread != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("WASAPI 接口必须在采集线程释放。");
        _disposed = true;
        // Native packet and device continuity still require validation on a real Windows endpoint.
        _continuityKnown = false;
        Exception? failure = null;
        if (_running && _client != 0)
        {
            int result = ((delegate* unmanaged[Stdcall]<nint, int>)Vtable(_client)[11])(_client);
            if (result < 0) failure = new IOException("停止音频设备失败，HRESULT 0x" + unchecked((uint)result).ToString("X8"));
        }
        CloseSilenceKeepalive();
        Release(ref _capture);
        Release(ref _client);
        Release(ref _device);
        Release(ref _enumerator);
        if (_comInitialized) { CoUninitialize(); _comInitialized = false; }
        if (_packet is not null) Array.Clear(_packet);
        _packet = null;
        if (failure is not null) { _disposeFailure = failure; throw failure; }
    }
}
