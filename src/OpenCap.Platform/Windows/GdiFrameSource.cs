using System.Runtime.InteropServices;
using OpenCap.Core.Recording;
using OpenCap.Platform;

namespace OpenCap.Platform.Windows;

/// <summary>Owns its GDI objects on the capture thread; the 32-bit DIB is reused for every frame.</summary>
internal sealed unsafe class GdiFrameSource(GdiMonitor monitor, ScreenRecordingRegion region) : IFixedBgraScreenFrameSource
{
    private nint _screenDc, _memoryDc, _bitmap, _previousBitmap, _pixels;
    private PerMonitorDpiScope? _dpi;
    private int _ownerThread;
    private bool _disposed;
    private Exception? _disposeFailure;
    public int Width => region.Width;
    public int Height => region.Height;
    public bool HasHostClock => true;
    public string CompletionNotice => "Windows GDI 画面已保存；画面可能包含遮挡，不含鼠标指针，画面时间仅为采集开始时的近似值。";

    public void Read(ScreenFrameReceiver receive)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(receive);
        if (_ownerThread == 0) Initialize();
        if (_ownerThread != Environment.CurrentManagedThreadId) throw new InvalidOperationException("GDI 采集必须在创建资源的线程运行。");
        GdiMonitor current = GdiNative.ReadMonitor(monitor.Handle);
        if (current != monitor) throw new IOException("显示器位置或身份已变化，录制已停止。");
        int x = checked(monitor.Left + region.X), y = checked(monitor.Top + region.Y);
        if (GdiNative.BitBlt(_memoryDc, 0, 0, Width, Height, _screenDc, x, y, 0x40cc0020) == 0 || GdiNative.GdiFlush() == 0)
            throw new IOException("无法读取 Windows 屏幕画面，错误码 " + Marshal.GetLastPInvokeError());
        int stride = checked(Width * 4);
        receive(new ReadOnlySpan<byte>((void*)_pixels, checked(stride * Height)), stride);
    }

    private void Initialize()
    {
        _ownerThread = Environment.CurrentManagedThreadId;
        try
        {
            _dpi = new PerMonitorDpiScope();
            _screenDc = GdiNative.GetDC(0);
            if (_screenDc == 0) throw new IOException("无法打开屏幕设备上下文。");
            _memoryDc = GdiNative.CreateCompatibleDC(_screenDc);
            if (_memoryDc == 0) throw new IOException("无法创建画面设备上下文。");
            var info = new GdiNative.BitmapInfo
            {
                Header = new GdiNative.BitmapHeader { Size = (uint)sizeof(GdiNative.BitmapHeader), Width = Width, Height = -Height,
                    Planes = 1, BitCount = 32, Compression = 0 }
            };
            _bitmap = GdiNative.CreateDIBSection(_screenDc, in info, 0, out _pixels, 0, 0);
            if (_bitmap == 0 || _pixels == 0) throw new IOException("无法创建屏幕画面缓冲区。");
            _previousBitmap = GdiNative.SelectObject(_memoryDc, _bitmap);
            if (_previousBitmap == 0 || _previousBitmap == (nint)(-1))
            {
                _previousBitmap = 0;
                throw new IOException("无法绑定屏幕画面缓冲区。");
            }
        }
        catch
        {
            try { Dispose(); } catch (Exception) { }
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            if (_disposeFailure is not null) throw new IOException("GDI 资源释放未确认。", _disposeFailure);
            return;
        }
        if (_ownerThread != 0 && _ownerThread != Environment.CurrentManagedThreadId)
            throw new InvalidOperationException("GDI 资源必须在采集线程释放。");
        _disposed = true;
        Exception? error = null;
        void Release(bool success, string operation)
        { if (!success && error is null) error = new IOException(operation + "失败，错误码 " + Marshal.GetLastPInvokeError()); }
        if (_previousBitmap != 0 && _memoryDc != 0)
        {
            nint restored = GdiNative.SelectObject(_memoryDc, _previousBitmap);
            Release(restored != 0 && restored != (nint)(-1), "恢复画面对象");
        }
        if (_bitmap != 0) Release(GdiNative.DeleteObject(_bitmap) != 0, "释放画面缓冲区");
        if (_memoryDc != 0) Release(GdiNative.DeleteDC(_memoryDc) != 0, "释放画面上下文");
        if (_screenDc != 0) Release(GdiNative.ReleaseDC(0, _screenDc) != 0, "释放屏幕上下文");
        try { _dpi?.Dispose(); } catch (Exception failure) { error ??= failure; }
        (_previousBitmap, _bitmap, _memoryDc, _screenDc, _pixels) = (0, 0, 0, 0, 0);
        _dpi = null;
        if (error is not null) { _disposeFailure = error; throw error; }
    }
}
