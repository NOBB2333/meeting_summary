using System.Diagnostics;
using OpenCap.Core.Recording;
using OpenCap.Platform;

namespace OpenCap.Platform.Windows;

/// <summary>WGC frame arrival wakes one capture thread; two nonblocking D3D11 staging slots bound readback.</summary>
internal sealed unsafe class WindowsGraphicsFrameSource : IEventDrivenScreenFrameSource, IFixedBgraScreenFrameSource
{
    private const long MaximumStagingBytes = 128L * 1024 * 1024;
    private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReadbackTimeout = TimeSpan.FromSeconds(2);
    private readonly GdiMonitor? _monitor;
    private readonly WindowsWindow? _window;
    private readonly ScreenRecordingRegion _region;
    private readonly int _fps;
    private readonly bool _includeCursor;
    private readonly Slot[] _slots = [new(), new()];
    private readonly ScreenFrameReceiver _fallbackReceiver;
    private TimestampedScreenFrameReceiver? _fallbackTarget;
    private GdiFrameSource? _fallback;
    private PerMonitorDpiScope? _dpi;
    private WinRtCaptureSignal? _signal;
    private WaitHandle[]? _waitHandles;
    private nint _item, _device, _context, _direct3d, _pool, _session, _frameHandler, _closedHandler;
    private long _frameToken, _closedToken, _startedAt, _lastValidationAt, _lastSubmittedUs = -1, _nextFallbackTick, _fallbackTime;
    private long _dropped;
    private int _ownerThread, _head, _count;
    private WindowsGraphicsCaptureNative.Size _poolSize, _pendingSize;
    private bool _apartment, _frameSubscribed, _closedSubscribed, _initialized, _delivered, _resizePending, _warp, _disposed;
    private string? _fallbackReason;
    private Exception? _releaseFailure;
    private byte[]? _padded;

    internal WindowsGraphicsFrameSource(GdiMonitor monitor, ScreenRecordingRegion region, int fps, bool includeCursor = true)
    {
        (_monitor, _region, _fps, _includeCursor) = (monitor, region, fps, includeCursor);
        _fallbackReceiver = ReceiveFallback;
    }

    internal WindowsGraphicsFrameSource(WindowsWindow window, int width, int height, int fps, bool includeCursor = true)
    {
        (_window, _region, _fps, _includeCursor) = (window, new ScreenRecordingRegion(0, 0, width, height), fps, includeCursor);
        _fallbackReceiver = ReceiveFallback;
    }

    public int Width => _region.Width;
    public int Height => _region.Height;
    public bool HasHostClock => true;
    public long DroppedFrames => Interlocked.Read(ref _dropped);
    public string CompletionNotice => _fallback is not null
        ? "Windows 图形采集不可用，已回退到 GDI；可见遮挡会被录入，不含鼠标指针，画面时间为采集开始时的近似值。" + (_fallbackReason is null ? "" : " " + _fallbackReason)
        : "已使用 Windows 图形采集；受保护内容或最小化窗口可能为空，窗口尺寸变化时按原尺寸裁剪或补黑。"
            + (_includeCursor ? " 已启用鼠标指针采集。" : " 已关闭鼠标指针采集。")
            + (_warp ? " 当前图形设备使用软件渲染。" : "");

    public void Read(ScreenFrameReceiver receive) => throw new NotSupportedException("Windows 图形采集需要事件驱动的读取方式。");

    public void Read(TimestampedScreenFrameReceiver receive, WaitHandle stopSignal)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(receive);
        ArgumentNullException.ThrowIfNull(stopSignal);
        if (_ownerThread == 0) _ownerThread = Environment.CurrentManagedThreadId;
        if (_ownerThread != Environment.CurrentManagedThreadId) throw new InvalidOperationException("Windows 图形采集必须在所属线程运行。");
        if (stopSignal.WaitOne(0)) return;
        if (_fallback is not null) { ReadFallback(receive, stopSignal); return; }
        try
        {
            if (!_initialized) Initialize(stopSignal);
            ReadGraphics(receive, stopSignal);
        }
        catch (Exception error) when (_monitor is not null && !stopSignal.WaitOne(0)
            && (error is IOException or InvalidOperationException or NotSupportedException or DllNotFoundException
                or EntryPointNotFoundException or BadImageFormatException))
        {
            // Recreate/NextFrame/texture creation can surface a generic HRESULT before
            // TryMap notices device removal. Do not mistake an unrelated error for a
            // recoverable device loss after capture has already begun.
            int removed = _device == 0 ? 0 : WindowsGraphicsCaptureNative.DeviceRemovedReason(_device);
            if (_delivered && error is not DeviceLostException && removed >= 0) throw;
            if (_count > 0) Interlocked.Add(ref _dropped, _count);
            try { ReleaseGraphics(); }
            catch (Exception cleanup)
            {
                _releaseFailure = cleanup;
                throw new IOException("图形采集启动失败且资源未确认释放。", new AggregateException(error, cleanup));
            }
            _fallbackReason = removed < 0 ? new DeviceLostException(removed).Message + " " + error.Message : error.Message;
            _fallback = new GdiFrameSource(_monitor, _region);
            ReadFallback(receive, stopSignal);
        }
    }

    private void Initialize(WaitHandle stopSignal)
    {
        long row = checked(((long)Width * 4 + 255) & ~255L);
        if (checked(row * Height * _slots.Length) > MaximumStagingBytes)
            throw new IOException("图形采集读回缓冲区超过内存上限。");
        _dpi = new PerMonitorDpiScope();
        if (_monitor is not null && GdiNative.ReadMonitor(_monitor.Handle) != _monitor)
            throw new IOException("显示器身份或布局已变化，请刷新后重试。");
        if (_window is not null) WindowsWindowEnumerator.Verify(_window);
        WindowsGraphicsCaptureNative.InitializeApartment();
        _apartment = true;
        _item = WindowsGraphicsCaptureNative.CreateItem(_window?.Handle ?? _monitor!.Handle, _window is not null);
        _poolSize = WindowsGraphicsCaptureNative.GetItemSize(_item);
        ValidatePoolSize(_poolSize);
        if (_monitor is not null && ((long)_region.X + Width > _poolSize.Width || (long)_region.Y + Height > _poolSize.Height))
            throw new IOException("采集区域已超出显示器实际尺寸。");
        WindowsGraphicsCaptureNative.CreateDevice(out _device, out _context, out _direct3d, out _warp);
        _pool = WindowsGraphicsCaptureNative.CreatePool(_direct3d, _poolSize);
        _session = WindowsGraphicsCaptureNative.CreateSession(_pool, _item);
        WindowsGraphicsCaptureNative.SetCursorCapture(_session, _includeCursor);
        WindowsGraphicsCaptureNative.TryDisableBorder(_session);
        _signal = new WinRtCaptureSignal();
        _frameHandler = WinRtCaptureEvents.Create(_signal, closed: false);
        _closedHandler = WinRtCaptureEvents.Create(_signal, closed: true);
        _frameToken = WindowsGraphicsCaptureNative.AddFrameArrived(_pool, _frameHandler);
        _frameSubscribed = true;
        _closedToken = WindowsGraphicsCaptureNative.AddClosed(_item, _closedHandler);
        _closedSubscribed = true;
        _waitHandles = [_signal.FrameArrived, _signal.Closed, stopSignal];
        WindowsGraphicsCaptureNative.Start(_session);
        _startedAt = _lastValidationAt = Stopwatch.GetTimestamp();
        _initialized = true;
    }

    private void ReadGraphics(TimestampedScreenFrameReceiver receive, WaitHandle stopSignal)
    {
        while (!stopSignal.WaitOne(0))
        {
            if (_signal!.Closed.WaitOne(0)) throw new IOException("Windows 图形采集目标已关闭。");
            if (Stopwatch.GetElapsedTime(_lastValidationAt) >= TimeSpan.FromSeconds(1))
            {
                ValidateTarget();
                ThrowIfDeviceLost();
                _lastValidationAt = Stopwatch.GetTimestamp();
            }
            if (DrainOne(receive)) return;
            if (_resizePending && _count == 0)
            {
                WindowsGraphicsCaptureNative.Recreate(_pool, _direct3d, _pendingSize);
                _poolSize = _pendingSize;
                _resizePending = false;
                // A frame-arrival signal may have been consumed while old readbacks
                // drained. Check the recreated pool once rather than relying on it.
                SubmitNewestFrame();
                continue;
            }
            if (!_delivered && Stopwatch.GetElapsedTime(_startedAt) >= FirstFrameTimeout)
                throw new IOException("图形采集没有及时收到可用画面。");
            int wait = _count > 0 ? 5 : 1000;
            int signaled = WaitHandle.WaitAny(_waitHandles!, wait);
            if (signaled == 2) return;
            if (signaled == 1) throw new IOException("Windows 图形采集目标已关闭。");
            if (signaled == 0 && !_resizePending) SubmitNewestFrame();
        }
    }

    private void SubmitNewestFrame()
    {
        nint frame = 0;
        try
        {
            while (true)
            {
                nint next = WindowsGraphicsCaptureNative.NextFrame(_pool);
                if (next == 0) break;
                if (frame != 0)
                {
                    try { WindowsGraphicsCaptureNative.Close(ref frame); }
                    catch { WindowsGraphicsCaptureNative.Close(ref next); throw; }
                    Interlocked.Increment(ref _dropped);
                }
                frame = next;
            }
            if (frame == 0) return;
            WindowsGraphicsCaptureNative.Size size = WindowsGraphicsCaptureNative.FrameSize(frame);
            if (size.Width <= 0 || size.Height <= 0) return; // A minimized target may temporarily have no drawable area.
            ValidatePoolSize(size);
            if (size.Width != _poolSize.Width || size.Height != _poolSize.Height)
            {
                _pendingSize = size;
                _resizePending = true;
                Interlocked.Increment(ref _dropped);
                return;
            }
            long time = WindowsGraphicsCaptureNative.FrameHostMicroseconds(frame);
            if (_lastSubmittedUs >= 0 && (time <= _lastSubmittedUs || time - _lastSubmittedUs < 1_000_000L / _fps)) return;
            if (_count == _slots.Length) { Interlocked.Increment(ref _dropped); return; }
            nint texture = WindowsGraphicsCaptureNative.FrameTexture(frame, out WindowsGraphicsCaptureNative.TextureDescription description);
            try
            {
                if (description.Format != WindowsGraphicsCaptureNative.Bgra8 || description.SampleCount != 1
                    || description.Width == 0 || description.Height == 0)
                    throw new InvalidDataException("图形采集返回了不支持的纹理格式。");
                long availableWidth = Math.Min((long)description.Width, size.Width) - _region.X;
                long availableHeight = Math.Min((long)description.Height, size.Height) - _region.Y;
                if (_monitor is not null && (availableWidth < Width || availableHeight < Height))
                    throw new IOException("显示器尺寸已变化，录制区域不再有效。");
                int copyWidth = (int)Math.Clamp(availableWidth, 0, Width), copyHeight = (int)Math.Clamp(availableHeight, 0, Height);
                if (copyWidth == 0 || copyHeight == 0) return;
                int index = (_head + _count) % _slots.Length;
                Slot slot = _slots[index];
                if (slot.Texture == 0) slot.Texture = WindowsGraphicsCaptureNative.CreateStagingTexture(_device, Width, Height);
                var box = new WindowsGraphicsCaptureNative.Box { Left = checked((uint)_region.X), Top = checked((uint)_region.Y),
                    Right = checked((uint)(_region.X + copyWidth)), Bottom = checked((uint)(_region.Y + copyHeight)), Back = 1 };
                WindowsGraphicsCaptureNative.CopyRegion(_context, slot.Texture, texture, box);
                slot.Frame = frame;
                frame = 0;
                slot.CopyWidth = copyWidth;
                slot.CopyHeight = copyHeight;
                slot.HostTime = time;
                slot.SubmittedAt = Stopwatch.GetTimestamp();
                slot.Flushed = false;
                _count++;
                _lastSubmittedUs = time;
            }
            finally { WindowsGraphicsCaptureNative.Release(ref texture); }
        }
        finally { if (frame != 0) WindowsGraphicsCaptureNative.Close(ref frame); }
    }

    private bool DrainOne(TimestampedScreenFrameReceiver receive)
    {
        if (_count == 0) return false;
        Slot slot = _slots[_head];
        int result = WindowsGraphicsCaptureNative.TryMap(_context, slot.Texture, out WindowsGraphicsCaptureNative.Mapped mapped);
        if (result == WindowsGraphicsCaptureNative.StillDrawing)
        {
            TimeSpan elapsed = Stopwatch.GetElapsedTime(slot.SubmittedAt);
            if (!slot.Flushed && elapsed >= TimeSpan.FromMilliseconds(100)) { WindowsGraphicsCaptureNative.Flush(_context); slot.Flushed = true; }
            if (elapsed >= ReadbackTimeout) throw new IOException("显卡读取画面超过两秒，录制已停止。");
            return false;
        }
        if (result < 0) ThrowIfDeviceLost();
        WindowsGraphicsCaptureNative.Check(result, "读取显卡采集画面");
        try
        {
            long length = checked((long)mapped.RowPitch * Height);
            if (mapped.Data == 0 || mapped.RowPitch < checked((uint)(Width * 4)) || length > int.MaxValue)
                throw new InvalidDataException("显卡返回的画面缓冲区无效。");
            var pixels = new ReadOnlySpan<byte>((void*)mapped.Data, checked((int)length));
            if (slot.CopyWidth == Width && slot.CopyHeight == Height)
                receive(pixels, checked((int)mapped.RowPitch), slot.HostTime);
            else
            {
                _padded ??= GC.AllocateUninitializedArray<byte>(checked(Width * Height * 4));
                Array.Clear(_padded);
                int outputStride = checked(Width * 4), copiedBytes = checked(slot.CopyWidth * 4), inputStride = checked((int)mapped.RowPitch);
                for (int row = 0; row < slot.CopyHeight; row++)
                    pixels.Slice(checked(row * inputStride), copiedBytes).CopyTo(_padded.AsSpan(checked(row * outputStride), copiedBytes));
                receive(_padded, outputStride, slot.HostTime);
            }
            _delivered = true;
            return true;
        }
        finally
        {
            try
            {
                WindowsGraphicsCaptureNative.Unmap(_context, slot.Texture);
                WindowsGraphicsCaptureNative.Close(ref slot.Frame);
            }
            finally { _head = (_head + 1) % _slots.Length; _count--; }
        }
    }

    public void Drain(TimestampedScreenFrameReceiver receive, TimeSpan timeout)
    {
        if (_fallback is not null || !_initialized || _ownerThread != Environment.CurrentManagedThreadId) return;
        long began = Stopwatch.GetTimestamp();
        while (_count > 0 && Stopwatch.GetElapsedTime(began) < timeout)
            if (!DrainOne(receive)) Thread.Sleep(5);
        if (_count > 0) Interlocked.Add(ref _dropped, _count);
    }

    private void ReadFallback(TimestampedScreenFrameReceiver receive, WaitHandle stopSignal)
    {
        long now = Stopwatch.GetTimestamp();
        if (_nextFallbackTick > now)
        {
            int wait = (int)Math.Clamp((_nextFallbackTick - now) * 1000L / Stopwatch.Frequency, 1, 1000);
            if (stopSignal.WaitOne(wait)) return;
        }
        if (stopSignal.WaitOne(0)) return;
        long started = Stopwatch.GetTimestamp();
        _fallbackTime = checked((long)((Int128)started * 1_000_000 / Stopwatch.Frequency));
        _fallbackTarget = receive;
        try { _fallback!.Read(_fallbackReceiver); }
        finally { _fallbackTarget = null; }
        _nextFallbackTick = checked(started + Math.Max(1, Stopwatch.Frequency / _fps));
    }

    private void ReceiveFallback(ReadOnlySpan<byte> pixels, int stride) => _fallbackTarget?.Invoke(pixels, stride, _fallbackTime);

    private void ValidateTarget()
    {
        if (_window is not null) WindowsWindowEnumerator.Verify(_window);
        else if (_monitor is not null && GdiNative.ReadMonitor(_monitor.Handle) != _monitor)
            throw new IOException("显示器身份或布局已变化，录制已停止。");
    }

    private void ThrowIfDeviceLost()
    {
        int reason = WindowsGraphicsCaptureNative.DeviceRemovedReason(_device);
        if (reason < 0) throw new DeviceLostException(reason);
    }

    private static void ValidatePoolSize(WindowsGraphicsCaptureNative.Size size)
    {
        if (size.Width is < 1 or > 8192 || size.Height is < 1 or > 8192)
            throw new InvalidDataException("图形采集目标尺寸超出支持范围。");
    }

    public void Dispose()
    {
        if (_disposed)
        {
            if (_releaseFailure is not null) throw new IOException("Windows 图形采集资源释放未确认。", _releaseFailure);
            return;
        }
        if (_ownerThread != 0 && _ownerThread != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("Windows 图形资源必须在采集线程释放。");
        _disposed = true;
        Exception? failure = _releaseFailure;
        try { _fallback?.Dispose(); } catch (Exception error) { failure ??= error; }
        try { ReleaseGraphics(); } catch (Exception error) { failure ??= error; }
        if (_padded is not null) Array.Clear(_padded);
        _padded = null;
        if (failure is not null) { _releaseFailure = failure; throw new IOException("Windows 图形采集资源释放未确认。", failure); }
    }

    private void ReleaseGraphics()
    {
        Exception? failure = null;
        void Cleanup(Action action) { try { action(); } catch (Exception error) { failure ??= error; } }
        if (_frameSubscribed) { _frameSubscribed = false; Cleanup(() => WindowsGraphicsCaptureNative.RemoveFrameArrived(_pool, _frameToken)); }
        if (_closedSubscribed) { _closedSubscribed = false; Cleanup(() => WindowsGraphicsCaptureNative.RemoveClosed(_item, _closedToken)); }
        foreach (Slot slot in _slots)
        {
            Cleanup(() => WindowsGraphicsCaptureNative.Close(ref slot.Frame));
            WindowsGraphicsCaptureNative.Release(ref slot.Texture);
        }
        _count = _head = 0;
        Cleanup(() => WindowsGraphicsCaptureNative.Close(ref _session));
        Cleanup(() => WindowsGraphicsCaptureNative.Close(ref _pool));
        Cleanup(() => WindowsGraphicsCaptureNative.Close(ref _direct3d));
        WindowsGraphicsCaptureNative.Release(ref _context);
        WindowsGraphicsCaptureNative.Release(ref _device);
        WindowsGraphicsCaptureNative.Release(ref _item);
        WinRtCaptureEvents.Release(_frameHandler); _frameHandler = 0;
        WinRtCaptureEvents.Release(_closedHandler); _closedHandler = 0;
        _signal?.ReleaseReference(); _signal = null; _waitHandles = null;
        if (_apartment) { WindowsGraphicsCaptureNative.UninitializeApartment(); _apartment = false; }
        Cleanup(() => _dpi?.Dispose()); _dpi = null;
        _initialized = false;
        if (failure is not null) throw new IOException("Windows 图形采集资源释放未确认。", failure);
    }

    private sealed class Slot
    {
        internal nint Texture, Frame;
        internal int CopyWidth, CopyHeight;
        internal long HostTime, SubmittedAt;
        internal bool Flushed;
    }

    private sealed class DeviceLostException(int reason)
        : IOException($"图形设备已丢失（0x{unchecked((uint)reason):X8}）。");
}
