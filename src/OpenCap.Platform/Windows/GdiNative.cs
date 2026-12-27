using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace OpenCap.Platform.Windows;

internal static unsafe partial class GdiNative
{
    [StructLayout(LayoutKind.Sequential)] internal struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct MonitorInfo
    {
        public uint Size;
        public Rect Monitor, Work;
        public uint Flags;
        public fixed char Device[32];
    }
    [StructLayout(LayoutKind.Sequential)]
    internal struct BitmapHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, ImageSize;
        public int XPixelsPerMeter, YPixelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct BitmapInfo { public BitmapHeader Header; public uint Color; }

    [LibraryImport("user32.dll", EntryPoint = "EnumDisplayMonitors", SetLastError = true)]
    internal static partial int EnumDisplayMonitors(nint dc, nint clip,
        delegate* unmanaged[Stdcall]<nint, nint, Rect*, nint, int> callback, nint state);
    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true)]
    internal static partial int GetMonitorInfo(nint monitor, MonitorInfo* info);
    [LibraryImport("user32.dll", EntryPoint = "SetThreadDpiAwarenessContext", SetLastError = true)]
    internal static partial nint SetThreadDpiAwarenessContext(nint context);
    [LibraryImport("user32.dll", EntryPoint = "GetDC", SetLastError = true)] internal static partial nint GetDC(nint window);
    [LibraryImport("user32.dll", EntryPoint = "ReleaseDC", SetLastError = true)] internal static partial int ReleaseDC(nint window, nint dc);
    [LibraryImport("gdi32.dll", EntryPoint = "CreateCompatibleDC", SetLastError = true)] internal static partial nint CreateCompatibleDC(nint dc);
    [LibraryImport("gdi32.dll", EntryPoint = "DeleteDC", SetLastError = true)] internal static partial int DeleteDC(nint dc);
    [LibraryImport("gdi32.dll", EntryPoint = "CreateDIBSection", SetLastError = true)]
    internal static partial nint CreateDIBSection(nint dc, in BitmapInfo bitmap, uint usage, out nint pixels, nint section, uint offset);
    [LibraryImport("gdi32.dll", EntryPoint = "SelectObject", SetLastError = true)] internal static partial nint SelectObject(nint dc, nint item);
    [LibraryImport("gdi32.dll", EntryPoint = "DeleteObject", SetLastError = true)] internal static partial int DeleteObject(nint item);
    [LibraryImport("gdi32.dll", EntryPoint = "BitBlt", SetLastError = true)]
    internal static partial int BitBlt(nint target, int x, int y, int width, int height, nint source, int sourceX, int sourceY, uint operation);
    [LibraryImport("gdi32.dll", EntryPoint = "GdiFlush", SetLastError = true)] internal static partial int GdiFlush();

    internal static IReadOnlyList<GdiMonitor> Monitors()
    {
        var state = new MonitorState();
        GCHandle handle = GCHandle.Alloc(state);
        try
        {
            int result = EnumDisplayMonitors(0, 0, &MonitorCallback, GCHandle.ToIntPtr(handle));
            if (state.Error is not null) throw new IOException("读取显示器失败。", state.Error);
            if (result == 0) throw new IOException("无法枚举 Windows 显示器，错误码 " + Marshal.GetLastPInvokeError());
            return state.Monitors;
        }
        finally { handle.Free(); }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int MonitorCallback(nint monitor, nint dc, Rect* rectangle, nint user)
    {
        MonitorState? state = null;
        try
        {
            state = (MonitorState?)GCHandle.FromIntPtr(user).Target;
            if (state is null) return 0;
            if (state.Monitors.Count >= 64) throw new InvalidDataException("显示器数量超过支持上限。");
            GdiMonitor info = ReadMonitor(monitor);
            if (info.Width >= 2 && info.Height >= 2 && info.Width <= 8192 && info.Height <= 8192)
                state.Monitors.Add(info);
            return 1;
        }
        catch (Exception error) { if (state is not null) state.Error = error; return 0; }
    }

    internal static GdiMonitor ReadMonitor(nint monitor)
    {
        var info = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) };
        if (monitor == 0 || GetMonitorInfo(monitor, &info) == 0)
            throw new IOException("显示器已不可用，错误码 " + Marshal.GetLastPInvokeError());
        MonitorInfo* pointer = &info;
        char* value = pointer->Device;
        int length = 0;
        while (length < 32 && value[length] != '\0') length++;
        if (length == 32) throw new InvalidDataException("显示器设备名称未正确结束。");
        string name = new(value, 0, length);
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidDataException("显示器没有可确认的设备名称。");
        return new GdiMonitor(monitor, name, info.Monitor.Left, info.Monitor.Top, info.Monitor.Right, info.Monitor.Bottom);
    }

    private sealed class MonitorState
    {
        public List<GdiMonitor> Monitors { get; } = [];
        public Exception? Error { get; set; }
    }
}

internal sealed record GdiMonitor(nint Handle, string Device, int Left, int Top, int Right, int Bottom)
{
    public int Width => checked(Right - Left) & ~1;
    public int Height => checked(Bottom - Top) & ~1;
    public string Id => "win-display:" + Device;
}

internal sealed class PerMonitorDpiScope : IDisposable
{
    private nint _previous;
    public PerMonitorDpiScope()
    {
        _previous = GdiNative.SetThreadDpiAwarenessContext((nint)(-4));
        if (_previous == 0) throw new InvalidOperationException("无法启用显示器物理像素坐标，错误码 " + Marshal.GetLastPInvokeError());
    }
    public void Dispose()
    {
        nint previous = Interlocked.Exchange(ref _previous, 0);
        if (previous != 0 && GdiNative.SetThreadDpiAwarenessContext(previous) == 0)
            throw new InvalidOperationException("无法恢复线程显示缩放状态。");
    }
}
