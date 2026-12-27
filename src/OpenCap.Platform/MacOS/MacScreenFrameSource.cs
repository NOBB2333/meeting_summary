using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using OpenCap.Core.Recording;

namespace OpenCap.Platform.MacOS;

/// <summary>
/// ScreenCaptureKit event-driven BGRA frame source backed by <c>libopencap_macos.dylib</c>.
/// Copies each delivered CVPixelBuffer frame into a managed double-buffer before returning to Swift,
/// preserving exact <c>macos-mach</c> host timestamps.
/// </summary>
internal sealed unsafe class MacScreenFrameSource : IEventDrivenScreenFrameSource, IFixedBgraScreenFrameSource
{
    private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(5);

    private readonly MacVideoStartOptionsDto _options;
    private readonly int _width;
    private readonly int _height;
    private readonly int _stride;
    private readonly Lock _gate = new();
    private readonly AutoResetEvent _frameReady = new(false);
    private readonly ManualResetEvent _errorReady = new(false);

    private byte[] _backBuffer;
    private byte[] _frontBuffer;
    private bool _hasPending;
    private long _pendingTimestampUs;
    private long _lastDeliveredUs = -1;
    private long _dropped;
    private long _startedAtTicks;
    private bool _delivered;
    private bool _initialized;
    private bool _stopped;
    private bool _disposed;
    private int _ownerThread;
    private string? _errorMessage;
    private nint _nativeHandle;
    private GCHandle _selfHandle;

    internal MacScreenFrameSource(MacVideoStartOptionsDto options, int width, int height)
    {
        _options = options;
        _width = width;
        _height = height;
        _stride = checked(width * 4);
        int byteCount = checked(_stride * height);
        _backBuffer = GC.AllocateUninitializedArray<byte>(byteCount);
        _frontBuffer = GC.AllocateUninitializedArray<byte>(byteCount);
    }

    public int Width => _width;
    public int Height => _height;
    public bool HasHostClock => true;
    public long DroppedFrames => Interlocked.Read(ref _dropped);
    public string CompletionNotice => "已使用 macOS ScreenCaptureKit 采集"
        + (_options.Cursor ? "（含鼠标指针）。" : "（不含鼠标指针）。");

    public void Read(ScreenFrameReceiver receive)
        => throw new NotSupportedException("macOS ScreenCaptureKit 需要事件驱动的读取方式。");

    public void Read(TimestampedScreenFrameReceiver receive, WaitHandle stopSignal)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(receive);
        ArgumentNullException.ThrowIfNull(stopSignal);
        if (_ownerThread == 0) _ownerThread = Environment.CurrentManagedThreadId;
        if (_ownerThread != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("macOS 屏幕采集必须在所属采集线程运行。");
        if (stopSignal.WaitOne(0)) return;

        if (!_initialized)
            Initialize();

        WaitHandle[] handles = [_frameReady, _errorReady, stopSignal];
        while (!stopSignal.WaitOne(0))
        {
            ThrowIfError();
            if (TryDeliverPending(receive))
                return;

            if (!_delivered && Stopwatch.GetElapsedTime(_startedAtTicks) >= FirstFrameTimeout)
                throw new IOException("macOS ScreenCaptureKit 未在超时前收到首帧，请检查屏幕录制权限或目标状态。");

            int signaled = WaitHandle.WaitAny(handles, 250);
            if (signaled == 2) return;
            if (signaled == 1) ThrowIfError();
        }
    }

    public void Drain(TimestampedScreenFrameReceiver receive, TimeSpan timeout)
    {
        if (!_initialized || _disposed || _ownerThread != Environment.CurrentManagedThreadId)
            return;
        StopNativeHandle();
        _ = TryDeliverPending(receive);
    }

    private void Initialize()
    {
        MacNativeBridge.EnsureMacOS();
        _selfHandle = GCHandle.Alloc(this);
        try
        {
            string json = JsonSerializer.Serialize(_options, MacBridgeJsonContext.Default.MacVideoStartOptionsDto);
            nint handle = MacNativeBridge.StartVideoCapture(json, &OnNativeVideoEvent, GCHandle.ToIntPtr(_selfHandle), out nint errorPtr);
            if (handle == 0)
            {
                string message = MacNativeBridge.TakeString(errorPtr, "无法启动 macOS 屏幕采集。");
                throw new IOException(message);
            }
            _nativeHandle = handle;
            _startedAtTicks = Stopwatch.GetTimestamp();
            _initialized = true;
        }
        catch
        {
            if (_selfHandle.IsAllocated) _selfHandle.Free();
            throw;
        }
    }

    private bool TryDeliverPending(TimestampedScreenFrameReceiver receive)
    {
        long timestamp;
        lock (_gate)
        {
            if (!_hasPending) return false;
            (_frontBuffer, _backBuffer) = (_backBuffer, _frontBuffer);
            timestamp = _pendingTimestampUs;
            _hasPending = false;
        }

        if (_lastDeliveredUs >= 0 && timestamp <= _lastDeliveredUs)
            timestamp = checked(_lastDeliveredUs + 1);
        _lastDeliveredUs = timestamp;
        _delivered = true;

        receive(_frontBuffer, _stride, timestamp);
        return true;
    }

    private void ThrowIfError()
    {
        string? err = Volatile.Read(ref _errorMessage);
        if (err is not null)
            throw new IOException("macOS ScreenCaptureKit 采集流中断：" + err);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeVideoEvent(
        nint user,
        int kind,
        nint data,
        nint byteCount,
        int width,
        int height,
        int stride,
        long hostTimestampUs)
    {
        if (user == 0) return;
        if (GCHandle.FromIntPtr(user).Target is not MacScreenFrameSource self) return;
        self.HandleNativeVideoEvent(kind, data, (long)byteCount, width, height, stride, hostTimestampUs);
    }

    private void HandleNativeVideoEvent(int kind, nint data, long byteCount, int width, int height, int stride, long hostTimestampUs)
    {
        if (kind == -1)
        {
            string message = data != 0 ? (Marshal.PtrToStringUTF8(data, (int)Math.Clamp(byteCount, 0, 4096)) ?? "未知错误") : "未知错误";
            Volatile.Write(ref _errorMessage, message);
            try { _errorReady.Set(); } catch (ObjectDisposedException) { }
            return;
        }

        if (kind != 0 || data == 0 || width <= 0 || height <= 0 || stride < width * 4 || byteCount < (long)stride * height)
            return;

        lock (_gate)
        {
            if (_stopped || _disposed) return;

            var src = new ReadOnlySpan<byte>((void*)data, checked((int)Math.Min(byteCount, int.MaxValue)));
            if (width == _width && height == _height && stride == _stride)
            {
                src[.._backBuffer.Length].CopyTo(_backBuffer);
            }
            else
            {
                Array.Clear(_backBuffer);
                int copyW = Math.Min(width, _width);
                int copyH = Math.Min(height, _height);
                int copyBytes = checked(copyW * 4);
                for (int row = 0; row < copyH; row++)
                {
                    int srcOffset = checked(row * stride);
                    int dstOffset = checked(row * _stride);
                    if (srcOffset + copyBytes <= src.Length)
                        src.Slice(srcOffset, copyBytes).CopyTo(_backBuffer.AsSpan(dstOffset, copyBytes));
                }
            }

            if (_hasPending)
                Interlocked.Increment(ref _dropped);

            _pendingTimestampUs = hostTimestampUs >= 0 ? hostTimestampUs : MacNativeBridge.HostNowMicroseconds();
            _hasPending = true;
        }

        try { _frameReady.Set(); } catch (ObjectDisposedException) { }
    }

    private void StopNativeHandle()
    {
        lock (_gate)
            _stopped = true;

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
            _hasPending = false;
        }
        if (_selfHandle.IsAllocated) _selfHandle.Free();
        _frameReady.Dispose();
        _errorReady.Dispose();
        Array.Clear(_backBuffer);
        Array.Clear(_frontBuffer);
    }
}
