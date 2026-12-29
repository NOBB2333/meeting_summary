using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenCap.Core.Recording;

namespace OpenCap.Platform.Windows;

internal sealed record WindowsWindow(nint Handle, uint ProcessId, ulong ProcessCreated, string Title, int Width, int Height, bool IsMinimized = false)
{
    internal string Id => string.Create(CultureInfo.InvariantCulture,
        $"win-window:{unchecked((ulong)Handle.ToInt64()):X}:{ProcessId:X}:{ProcessCreated:X}");
    internal ScreenRecordingTarget Target => new(
        Id,
        IsMinimized ? $"{Title}（已最小化） · {Width} × {Height}" : $"{Title} · {Width} × {Height}",
        Width,
        Height);
}

internal static unsafe partial class WindowsWindowEnumerator
{
    private const int MaximumWindows = 512;

    internal static IReadOnlyList<WindowsWindow> Windows(CancellationToken token)
    {
        var state = new EnumerationState(token);
        GCHandle handle = GCHandle.Alloc(state);
        try
        {
            int result = EnumWindows(&Callback, GCHandle.ToIntPtr(handle));
            token.ThrowIfCancellationRequested();
            if (state.Error is not null) throw new IOException("读取 Windows 窗口失败。", state.Error);
            if (result == 0) throw new IOException("无法枚举 Windows 窗口，错误码 " + Marshal.GetLastPInvokeError());
            return state.Items;
        }
        finally { handle.Free(); }
    }

    internal static WindowsWindow Resolve(string id)
    {
        string[] parts = id.Split(':');
        if (parts.Length != 4 || parts[0] != "win-window"
            || !ulong.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong raw)
            || !uint.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint process)
            || !ulong.TryParse(parts[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong created)
            || raw == 0 || process == 0 || created == 0 || IntPtr.Size != 8)
            throw new InvalidDataException("窗口标识无效，请刷新后重试。");
        nint window = (nint)unchecked((long)raw);
        WindowsWindow? current = Read(window);
        if (current is null || current.ProcessId != process || current.ProcessCreated != created)
            throw new IOException("窗口已关闭或身份已变化，请刷新后重试。");
        return current;
    }

    internal static void Verify(WindowsWindow expected)
    {
        if (IsWindow(expected.Handle) == 0
            || GetWindowThreadProcessId(expected.Handle, out uint process) == 0 || process != expected.ProcessId
            || ProcessCreation(process) != expected.ProcessCreated)
            throw new IOException("录制窗口已关闭或身份已变化。");
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int Callback(nint window, nint user)
    {
        EnumerationState? state = null;
        try
        {
            state = (EnumerationState?)GCHandle.FromIntPtr(user).Target;
            if (state is null) return 0;
            if (state.Token.IsCancellationRequested) return 0;
            if (state.Items.Count < MaximumWindows && Read(window, state.PidCreatedCache) is { } item) state.Items.Add(item);
            return 1;
        }
        catch (Exception error) { if (state is not null) state.Error = error; return 0; }
    }

    private static WindowsWindow? Read(nint window, Dictionary<uint, ulong>? pidCache = null)
    {
        // Run cheapest user32 metadata filters first so hidden/untitled/tiny helper windows skip DWM & OpenProcess entirely.
        if (window == 0 || IsWindowVisible(window) == 0)
            return null;
        int style = GetWindowLong(window, -20);
        if ((style & 0x80) != 0 && (style & 0x40000) == 0) return null; // Tool windows without WS_EX_APPWINDOW.
        int length = GetWindowTextLength(window);
        if (length <= 0) return null;
        if (GetAncestor(window, 2) != window) return null;
        uint cloaked = 0;
        if (DwmGetWindowAttribute(window, 14, &cloaked, sizeof(uint)) >= 0 && cloaked != 0) return null;
        if (GetWindowThreadProcessId(window, out uint process) == 0 || process == 0 || process == (uint)Environment.ProcessId)
            return null;

        bool isMinimized = IsIconic(window) != 0;
        int width, height;
        if (isMinimized)
        {
            // Keep minimized desktop apps visible in the window picker using their restored placement dimensions.
            WindowPlacement placement = new() { Length = (uint)sizeof(WindowPlacement) };
            if (!GetWindowPlacement(window, ref placement)) return null;
            width = checked(placement.NormalPosition.Right - placement.NormalPosition.Left) & ~1;
            height = checked(placement.NormalPosition.Bottom - placement.NormalPosition.Top) & ~1;
            if (width is < 64 or > 8192 || height is < 64 or > 8192) return null;
        }
        else
        {
            if (!GetWindowRect(window, out GdiNative.Rect rect)) return null;
            width = checked(rect.Right - rect.Left) & ~1;
            height = checked(rect.Bottom - rect.Top) & ~1;
            if (width is < 64 or > 8192 || height is < 64 or > 8192) return null;
        }

        ulong created;
        if (pidCache is not null)
        {
            if (!pidCache.TryGetValue(process, out created))
            {
                created = ProcessCreation(process);
                pidCache[process] = created;
            }
        }
        else
        {
            created = ProcessCreation(process);
        }
        if (created == 0) return null;

        int capacity = Math.Min(length, 2048) + 1;
        char* title = stackalloc char[capacity];
        int written = GetWindowText(window, title, capacity);
        if (written <= 0) return null;
        string name = new(title, 0, written);
        if (string.IsNullOrWhiteSpace(name) || string.Equals(name, "Program Manager", StringComparison.OrdinalIgnoreCase))
            return null;
        return new WindowsWindow(window, process, created, name, width, height, isMinimized);
    }

    private static ulong ProcessCreation(uint processId)
    {
        nint process = OpenProcess(0x1000, 0, processId); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process == 0) return 0;
        try
        {
            return GetProcessTimes(process, out long created, out _, out _, out _)
                ? unchecked((ulong)created) : 0;
        }
        finally { _ = CloseHandle(process); }
    }

    private sealed class EnumerationState(CancellationToken token)
    {
        internal CancellationToken Token { get; } = token;
        internal List<WindowsWindow> Items { get; } = [];
        internal Dictionary<uint, ulong> PidCreatedCache { get; } = [];
        internal Exception? Error { get; set; }
    }

    [LibraryImport("user32.dll", EntryPoint = "EnumWindows", SetLastError = true)]
    private static partial int EnumWindows(delegate* unmanaged[Stdcall]<nint, nint, int> callback, nint user);
    [LibraryImport("user32.dll", EntryPoint = "IsWindow")] private static partial int IsWindow(nint window);
    [LibraryImport("user32.dll", EntryPoint = "IsWindowVisible")] private static partial int IsWindowVisible(nint window);
    [LibraryImport("user32.dll", EntryPoint = "IsIconic")] private static partial int IsIconic(nint window);
    [LibraryImport("user32.dll", EntryPoint = "GetAncestor")] private static partial nint GetAncestor(nint window, uint flags);
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW")] private static partial int GetWindowLong(nint window, int index);
    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextLengthW")] private static partial int GetWindowTextLength(nint window);
    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextW")] private static partial int GetWindowText(nint window, char* text, int capacity);
    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowPlacement
    {
        public uint Length, Flags, ShowCmd;
        public PointStruct MinPosition, MaxPosition;
        public GdiNative.Rect NormalPosition;
    }

    [LibraryImport("user32.dll", EntryPoint = "GetWindowPlacement")]
    [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetWindowPlacement(nint window, ref WindowPlacement placement);
    [LibraryImport("user32.dll", EntryPoint = "GetWindowRect")]
    [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetWindowRect(nint window, out GdiNative.Rect rectangle);
    [LibraryImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    private static partial uint GetWindowThreadProcessId(nint window, out uint process);
    [LibraryImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static partial int DwmGetWindowAttribute(nint window, uint attribute, void* value, uint size);
    [LibraryImport("kernel32.dll", EntryPoint = "OpenProcess", SetLastError = true)]
    private static partial nint OpenProcess(uint access, int inherit, uint processId);
    [LibraryImport("kernel32.dll", EntryPoint = "GetProcessTimes", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessTimes(nint process, out long creation, out long exit, out long kernel, out long user);
    [LibraryImport("kernel32.dll", EntryPoint = "CloseHandle")]
    [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseHandle(nint handle);
}
