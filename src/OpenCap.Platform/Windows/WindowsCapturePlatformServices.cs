using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using OpenCap.Core.Recording;

namespace OpenCap.Platform.Windows;

/// <summary>
/// Windows desktop capture &amp; OS integration implementation wrapping WGC/GDI screen capture,
/// WASAPI loopback/microphone recorders, the shared <c>windows-qpc</c> monotonic clock,
/// <c>WDA_EXCLUDEFROMCAPTURE</c>, borderless GDI/PrintWindow thumbnails, and a NativeAOT-safe
/// Win32 drag-to-select region overlay.
/// </summary>
public sealed unsafe partial class WindowsCapturePlatformServices : ICapturePlatformServices
{
    private const int ThumbW = 320;
    private const int ThumbH = 180;
    private const uint WDA_NONE = 0x00000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const uint PW_RENDERFULLCONTENT = 2;
    private const uint SRCCOPY = 0x00CC0020;
    private const int HALFTONE = 4;

    private readonly WindowsScreenRecorder _screenRecorder = new();
    private readonly WasapiSystemAudioRecorder _systemAudioRecorder = new();
    private readonly WasapiMicrophoneRecorder _microphoneRecorder = new();

    public string PlatformName => "Windows (WGC / WASAPI)";
    public bool IsSupported => OperatingSystem.IsWindows();
    public IScreenRecorder ScreenRecorder => _screenRecorder;
    public IScreenPreviewRecorder? ScreenPreviewRecorder => _screenRecorder;
    public ISystemAudioRecorder SystemAudioRecorder => _systemAudioRecorder;
    public IMicrophoneRecorder MicrophoneRecorder => _microphoneRecorder;

    public SharedRecordingClock CreateSharedClock()
        => new("windows-qpc", static () => checked((long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency)));

    public void SetCaptureExclusion(bool exclude)
    {
        if (!OperatingSystem.IsWindows()) return;
        ApplyCaptureExclusionWindows(exclude);
    }

    public CapturedThumbnailImage? CaptureTargetThumbnail(ScreenRecordingTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!OperatingSystem.IsWindows()) return null;
        return CaptureTargetThumbnailWindows(target);
    }

    public Task<ScreenRecordingRegion?> PickRegionAsync(
        int maxWidth,
        int maxHeight,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows() || cancellationToken.IsCancellationRequested)
            return Task.FromResult<ScreenRecordingRegion?>(null);
        return PickRegionWindowsAsync(maxWidth, maxHeight, cancellationToken);
    }

    public void Dispose()
    {
        // Underlying recorders are stateless factories; active sessions own their native handles.
    }

    // MARK: - WDA_EXCLUDEFROMCAPTURE

    [SupportedOSPlatform("windows")]
    private static void ApplyCaptureExclusionWindows(bool exclude)
    {
        var state = new AffinityEnumState((uint)Environment.ProcessId, exclude ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE);
        GCHandle handle = GCHandle.Alloc(state);
        try
        {
            _ = EnumWindows(&ApplyAffinityCallback, GCHandle.ToIntPtr(handle));
        }
        finally
        {
            handle.Free();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int ApplyAffinityCallback(nint hwnd, nint user)
    {
        if (user == 0) return 0;
        if (GCHandle.FromIntPtr(user).Target is not AffinityEnumState state) return 0;
        if (IsWindowVisible(hwnd) != 0 && GetWindowThreadProcessId(hwnd, out uint pid) != 0 && pid == state.ProcessId)
            _ = SetWindowDisplayAffinity(hwnd, state.Affinity);
        return 1;
    }

    private sealed class AffinityEnumState(uint processId, uint affinity)
    {
        public uint ProcessId { get; } = processId;
        public uint Affinity { get; } = affinity;
    }

    // MARK: - Borderless GDI / PrintWindow Thumbnails

    [SupportedOSPlatform("windows")]
    private static CapturedThumbnailImage? CaptureTargetThumbnailWindows(ScreenRecordingTarget target)
    {
        try
        {
            using var dpi = new PerMonitorDpiScope();
            if (target.Id.StartsWith("win-window:", StringComparison.Ordinal))
            {
                string raw = target.Id["win-window:".Length..].Split(':')[0];
                if (!ulong.TryParse(raw, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hwndVal) || hwndVal == 0)
                    return null;
                return CaptureWindowThumbnail((nint)unchecked((long)hwndVal));
            }

            return CaptureMonitorThumbnail(target);
        }
        catch
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static CapturedThumbnailImage? CaptureWindowThumbnail(nint hwnd)
    {
        if (IsWindow(hwnd) == 0 || IsIconic(hwnd) != 0) return null;

        // 1) Fast GPU WGC single-frame snapshot (direct D3D11 compositor texture; avoids GDI WM_PAINT / PrintWindow stalls on Chrome/Electron/DirectX).
        if (WindowsGraphicsCaptureNative.TryCaptureSingleFrameThumbnail(hwnd, isWindow: true, ThumbW, ThumbH, timeoutMs: 280) is { } gpuThumb)
            return new CapturedThumbnailImage(gpuThumb.Width, gpuThumb.Height, gpuThumb.Rgba);

        // 2) Legacy GDI PrintWindow fallback when WGC is unavailable or occluded.
        if (!GetWindowRect(hwnd, out GdiNative.Rect rc)) return null;
        int w = rc.Right - rc.Left;
        int h = rc.Bottom - rc.Top;
        if (w < 16 || h < 16) return null;

        nint srcDc = GdiNative.GetDC(hwnd);
        if (srcDc == 0) return null;
        nint memFull = 0, bmpFull = 0, oldFull = 0;
        try
        {
            memFull = GdiNative.CreateCompatibleDC(srcDc);
            bmpFull = CreateCompatibleBitmap(srcDc, w, h);
            if (memFull == 0 || bmpFull == 0) return null;
            oldFull = GdiNative.SelectObject(memFull, bmpFull);

            bool ok = PrintWindow(hwnd, memFull, PW_RENDERFULLCONTENT) != 0
                || PrintWindow(hwnd, memFull, 0) != 0;
            return ok ? ScaleDcToThumbnail(memFull, w, h) : null;
        }
        finally
        {
            if (oldFull != 0 && memFull != 0) _ = GdiNative.SelectObject(memFull, oldFull);
            if (bmpFull != 0) _ = GdiNative.DeleteObject(bmpFull);
            if (memFull != 0) _ = GdiNative.DeleteDC(memFull);
            _ = GdiNative.ReleaseDC(hwnd, srcDc);
        }
    }

    [SupportedOSPlatform("windows")]
    private static CapturedThumbnailImage? CaptureMonitorThumbnail(ScreenRecordingTarget target)
    {
        int sx = 0, sy = 0, sw = target.Width, sh = target.Height;
        GdiMonitor? matched = GdiNative.Monitors().FirstOrDefault(m => m.Id == target.Id);
        if (matched is not null)
        {
            sx = matched.Left;
            sy = matched.Top;
            sw = matched.Width;
            sh = matched.Height;
        }
        if (sw <= 0 || sh <= 0) return null;

        nint screenDc = GdiNative.GetDC(0);
        if (screenDc == 0) return null;
        nint memDc = 0, bmp = 0, old = 0;
        try
        {
            memDc = GdiNative.CreateCompatibleDC(screenDc);
            bmp = CreateCompatibleBitmap(screenDc, ThumbW, ThumbH);
            if (memDc == 0 || bmp == 0) return null;
            old = GdiNative.SelectObject(memDc, bmp);

            _ = SetStretchBltMode(memDc, HALFTONE);
            _ = StretchBlt(memDc, 0, 0, ThumbW, ThumbH, screenDc, sx, sy, sw, sh, SRCCOPY);
            return ReadBitmapToThumbnail(memDc, bmp, ThumbW, ThumbH);
        }
        finally
        {
            if (old != 0 && memDc != 0) _ = GdiNative.SelectObject(memDc, old);
            if (bmp != 0) _ = GdiNative.DeleteObject(bmp);
            if (memDc != 0) _ = GdiNative.DeleteDC(memDc);
            _ = GdiNative.ReleaseDC(0, screenDc);
        }
    }

    [SupportedOSPlatform("windows")]
    private static CapturedThumbnailImage? ScaleDcToThumbnail(nint srcDc, int srcW, int srcH)
    {
        double scale = Math.Min(ThumbW / (double)srcW, ThumbH / (double)srcH);
        int dw = Math.Max(2, (int)(srcW * scale));
        int dh = Math.Max(2, (int)(srcH * scale));
        int ox = (ThumbW - dw) / 2;
        int oy = (ThumbH - dh) / 2;

        nint dstDc = GdiNative.CreateCompatibleDC(srcDc);
        if (dstDc == 0) return null;
        nint dstBmp = 0, old = 0;
        try
        {
            dstBmp = CreateCompatibleBitmap(srcDc, ThumbW, ThumbH);
            if (dstBmp == 0) return null;
            old = GdiNative.SelectObject(dstDc, dstBmp);
            _ = SetStretchBltMode(dstDc, HALFTONE);
            _ = StretchBlt(dstDc, ox, oy, dw, dh, srcDc, 0, 0, srcW, srcH, SRCCOPY);
            return ReadBitmapToThumbnail(dstDc, dstBmp, ThumbW, ThumbH);
        }
        finally
        {
            if (old != 0 && dstDc != 0) _ = GdiNative.SelectObject(dstDc, old);
            if (dstBmp != 0) _ = GdiNative.DeleteObject(dstBmp);
            _ = GdiNative.DeleteDC(dstDc);
        }
    }

    [SupportedOSPlatform("windows")]
    private static CapturedThumbnailImage? ReadBitmapToThumbnail(nint hdc, nint hBmp, int w, int h)
    {
        var bi = new GdiNative.BitmapInfo
        {
            Header = new GdiNative.BitmapHeader
            {
                Size = (uint)sizeof(GdiNative.BitmapHeader),
                Width = w,
                Height = -h,
                Planes = 1,
                BitCount = 32,
                Compression = 0
            }
        };

        byte[] bgra = new byte[checked(w * h * 4)];
        int rows;
        fixed (byte* pBits = bgra)
        {
            rows = GetDIBits(hdc, hBmp, 0, (uint)h, pBits, &bi, 0);
        }
        if (rows == 0) return null;

        byte[] rgba = new byte[bgra.Length];
        for (int i = 0; i < bgra.Length; i += 4)
        {
            rgba[i] = bgra[i + 2];
            rgba[i + 1] = bgra[i + 1];
            rgba[i + 2] = bgra[i];
            rgba[i + 3] = 255;
        }
        return new CapturedThumbnailImage(w, h, rgba);
    }

    // MARK: - NativeAOT-safe Win32 Region Drag Selector Overlay

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_VISIBLE = 0x10000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint LWA_ALPHA = 0x00000002;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_PAINT = 0x000F;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const int VK_ESCAPE = 0x1B;
    private const int IDC_CROSS = 32515;
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;
    private const int GWLP_USERDATA = -21;

    [SupportedOSPlatform("windows")]
    private static Task<ScreenRecordingRegion?> PickRegionWindowsAsync(int maxWidth, int maxHeight, CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<ScreenRecordingRegion?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.TrySetResult(RunRegionModal(maxWidth, maxHeight, cancellationToken)); }
            catch { tcs.TrySetResult(null); }
        })
        {
            IsBackground = true,
            Name = "OpenCap-Win32-RegionPicker"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    [SupportedOSPlatform("windows")]
    private static ScreenRecordingRegion? RunRegionModal(int maxWidth, int maxHeight, CancellationToken cancellationToken)
    {
        using var dpi = new PerMonitorDpiScope();
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(320, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        int vh = Math.Max(240, GetSystemMetrics(SM_CYVIRTUALSCREEN));

        var state = new RegionPickerState(vx, vy, vw, vh, maxWidth, maxHeight);
        GCHandle stateHandle = GCHandle.Alloc(state);
        string className = "OpenCapRegionPicker_" + Guid.NewGuid().ToString("N")[..8];
        nint hInst = GetModuleHandleW(null);
        nint cross = LoadCursorW(0, (nint)IDC_CROSS);

        fixed (char* pClass = className)
        {
            var wc = new WndClassExW
            {
                Size = (uint)sizeof(WndClassExW),
                WndProc = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint>)&RegionWndProc,
                Instance = hInst,
                Cursor = cross,
                ClassName = pClass
            };
            _ = RegisterClassExW(&wc);
        }

        CancellationTokenRegistration cancelReg = default;
        try
        {
            nint hwnd = CreateWindowExW(
                WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_LAYERED,
                className,
                "OpenCap Region",
                WS_POPUP | WS_VISIBLE,
                vx, vy, vw, vh,
                0, 0, hInst, 0);
            if (hwnd == 0) return null;

            _ = SetWindowLongPtrW(hwnd, GWLP_USERDATA, GCHandle.ToIntPtr(stateHandle));
            _ = SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE);
            _ = SetLayeredWindowAttributes(hwnd, 0, 128, LWA_ALPHA);
            _ = SetForegroundWindow(hwnd);

            cancelReg = cancellationToken.Register(static obj =>
            {
                nint h = (nint)obj!;
                _ = PostMessageW(h, WM_CLOSE, 0, 0);
            }, hwnd);

            while (GetMessageW(out WinMsg msg, 0, 0, 0) > 0)
            {
                _ = TranslateMessage(&msg);
                _ = DispatchMessageW(&msg);
            }

            return state.Result;
        }
        finally
        {
            cancelReg.Dispose();
            _ = UnregisterClassW(className, hInst);
            stateHandle.Free();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint RegionWndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        nint userPtr = GetWindowLongPtrW(hwnd, GWLP_USERDATA);
        RegionPickerState? state = userPtr != 0 ? GCHandle.FromIntPtr(userPtr).Target as RegionPickerState : null;

        switch (msg)
        {
            case WM_ERASEBKGND:
                return 1;
            case WM_CLOSE:
                _ = DestroyWindow(hwnd);
                return 0;
            case WM_LBUTTONDOWN when state is not null:
                state.Dragging = true;
                state.StartX = state.CurrentX = (short)(lParam.ToInt64() & 0xFFFF);
                state.StartY = state.CurrentY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                _ = SetCapture(hwnd);
                _ = InvalidateRect(hwnd, 0, 0);
                return 0;
            case WM_MOUSEMOVE when state is { Dragging: true }:
                state.CurrentX = (short)(lParam.ToInt64() & 0xFFFF);
                state.CurrentY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                _ = InvalidateRect(hwnd, 0, 0);
                return 0;
            case WM_LBUTTONUP when state is { Dragging: true }:
                state.Dragging = false;
                _ = ReleaseCapture();
                int x = Math.Min(state.StartX, state.CurrentX);
                int y = Math.Min(state.StartY, state.CurrentY);
                int w = Math.Abs(state.CurrentX - state.StartX);
                int h = Math.Abs(state.CurrentY - state.StartY);
                if (w >= 64 && h >= 64)
                {
                    int maxW = Math.Max(64, state.MaxWidth);
                    int maxH = Math.Max(64, state.MaxHeight);
                    x = Math.Clamp(x + state.VirtualX, 0, Math.Max(0, maxW - 64));
                    y = Math.Clamp(y + state.VirtualY, 0, Math.Max(0, maxH - 64));
                    w = Math.Clamp(w & ~1, 64, Math.Max(64, maxW - x));
                    h = Math.Clamp(h & ~1, 64, Math.Max(64, maxH - y));
                    state.Result = new ScreenRecordingRegion(x, y, w, h);
                }
                _ = DestroyWindow(hwnd);
                return 0;
            case WM_RBUTTONDOWN:
                _ = DestroyWindow(hwnd);
                return 0;
            case WM_KEYDOWN:
                if (wParam.ToInt32() == VK_ESCAPE) _ = DestroyWindow(hwnd);
                return 0;
            case WM_PAINT when state is not null:
            {
                nint hdc = BeginPaint(hwnd, out PaintStruct ps);
                nint bgBrush = CreateSolidBrush(0x0018120C);
                var full = new GdiNative.Rect { Left = 0, Top = 0, Right = state.VirtualWidth, Bottom = state.VirtualHeight };
                _ = FillRect(hdc, &full, bgBrush);
                _ = GdiNative.DeleteObject(bgBrush);

                _ = SetBkMode(hdc, 1);
                _ = SetTextColor(hdc, 0x00FFFFFF);
                string hint = state.Dragging
                    ? $"松开鼠标确认区域  {Math.Abs(state.CurrentX - state.StartX)} × {Math.Abs(state.CurrentY - state.StartY)}   (Esc / 右键取消)"
                    : "按住鼠标左键拖动框选录制区域   (Esc / 右键取消)";
                fixed (char* pHint = hint)
                    _ = TextOutW(hdc, 28, 28, pHint, hint.Length);

                if (state.Dragging)
                {
                    int rx = Math.Min(state.StartX, state.CurrentX);
                    int ry = Math.Min(state.StartY, state.CurrentY);
                    int rw = Math.Abs(state.CurrentX - state.StartX);
                    int rh = Math.Abs(state.CurrentY - state.StartY);

                    nint selBrush = CreateSolidBrush(0x00805020);
                    var selRect = new GdiNative.Rect { Left = rx, Top = ry, Right = rx + rw, Bottom = ry + rh };
                    _ = FillRect(hdc, &selRect, selBrush);
                    _ = GdiNative.DeleteObject(selBrush);

                    nint pen = CreatePen(0, 3, 0x00FF9038);
                    nint oldPen = GdiNative.SelectObject(hdc, pen);
                    nint oldBrush = GdiNative.SelectObject(hdc, GetStockObject(5));
                    _ = Rectangle(hdc, rx, ry, rx + rw, ry + rh);
                    _ = GdiNative.SelectObject(hdc, oldBrush);
                    _ = GdiNative.SelectObject(hdc, oldPen);
                    _ = GdiNative.DeleteObject(pen);

                    string dim = $"{rw} × {rh}";
                    fixed (char* pDim = dim)
                        _ = TextOutW(hdc, rx + 8, Math.Max(4, ry - 22), pDim, dim.Length);
                }

                _ = EndPaint(hwnd, &ps);
                return 0;
            }
            case WM_DESTROY:
                PostQuitMessage(0);
                return 0;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private sealed class RegionPickerState(int virtualX, int virtualY, int virtualWidth, int virtualHeight, int maxWidth, int maxHeight)
    {
        public int VirtualX { get; } = virtualX;
        public int VirtualY { get; } = virtualY;
        public int VirtualWidth { get; } = virtualWidth;
        public int VirtualHeight { get; } = virtualHeight;
        public int MaxWidth { get; } = maxWidth;
        public int MaxHeight { get; } = maxHeight;
        public bool Dragging;
        public int StartX, StartY, CurrentX, CurrentY;
        public ScreenRecordingRegion? Result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WndClassExW
    {
        public uint Size, Style;
        public nint WndProc;
        public int ClsExtra, WndExtra;
        public nint Instance, Icon, Cursor, Background;
        public char* MenuName;
        public char* ClassName;
        public nint IconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaintStruct
    {
        public nint Hdc;
        public int Erase;
        public GdiNative.Rect PaintRect;
        public int Restore, IncUpdate;
        public fixed byte Reserved[32];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinMsg
    {
        public nint Hwnd;
        public uint Message;
        public nint WParam, LParam;
        public uint Time;
        public int PtX, PtY;
    }

    // MARK: - NativeAOT-Safe Win32 P/Invokes ([LibraryImport])

    [LibraryImport("user32.dll", EntryPoint = "EnumWindows", SetLastError = true)]
    private static partial int EnumWindows(delegate* unmanaged[Stdcall]<nint, nint, int> callback, nint user);

    [LibraryImport("user32.dll", EntryPoint = "IsWindow")]
    private static partial int IsWindow(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "IsWindowVisible")]
    private static partial int IsWindowVisible(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "IsIconic")]
    private static partial int IsIconic(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowThreadProcessId")]
    private static partial uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowDisplayAffinity", SetLastError = true)]
    private static partial int SetWindowDisplayAffinity(nint hwnd, uint affinity);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowRect")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint hwnd, out GdiNative.Rect rect);

    [LibraryImport("user32.dll", EntryPoint = "PrintWindow")]
    private static partial int PrintWindow(nint hwnd, nint hdcBlt, uint flags);

    [LibraryImport("gdi32.dll", EntryPoint = "CreateCompatibleBitmap")]
    private static partial nint CreateCompatibleBitmap(nint hdc, int cx, int cy);

    [LibraryImport("gdi32.dll", EntryPoint = "SetStretchBltMode")]
    private static partial int SetStretchBltMode(nint hdc, int mode);

    [LibraryImport("gdi32.dll", EntryPoint = "StretchBlt")]
    private static partial int StretchBlt(nint hdcDest, int xDest, int yDest, int wDest, int hDest, nint hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);

    [LibraryImport("gdi32.dll", EntryPoint = "GetDIBits")]
    private static partial int GetDIBits(nint hdc, nint hbm, uint start, uint lines, byte* bits, GdiNative.BitmapInfo* bmi, uint usage);

    [LibraryImport("kernel32.dll", EntryPoint = "GetModuleHandleW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? moduleName);

    [LibraryImport("user32.dll", EntryPoint = "RegisterClassExW")]
    private static partial ushort RegisterClassExW(WndClassExW* wndClass);

    [LibraryImport("user32.dll", EntryPoint = "UnregisterClassW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int UnregisterClassW(string className, nint instance);

    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowExW(uint exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [LibraryImport("user32.dll", EntryPoint = "DestroyWindow")]
    private static partial int DestroyWindow(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static partial nint DefWindowProcW(nint hwnd, uint msg, nint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "GetMessageW")]
    private static partial int GetMessageW(out WinMsg msg, nint hwnd, uint min, uint max);

    [LibraryImport("user32.dll", EntryPoint = "TranslateMessage")]
    private static partial int TranslateMessage(WinMsg* msg);

    [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static partial nint DispatchMessageW(WinMsg* msg);

    [LibraryImport("user32.dll", EntryPoint = "PostQuitMessage")]
    private static partial void PostQuitMessage(int exitCode);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    private static partial int PostMessageW(nint hwnd, uint msg, nint wParam, nint lParam);

    [LibraryImport("user32.dll", EntryPoint = "GetSystemMetrics")]
    private static partial int GetSystemMetrics(int index);

    [LibraryImport("user32.dll", EntryPoint = "LoadCursorW")]
    private static partial nint LoadCursorW(nint instance, nint cursorName);

    [LibraryImport("user32.dll", EntryPoint = "SetLayeredWindowAttributes")]
    private static partial int SetLayeredWindowAttributes(nint hwnd, uint crKey, byte alpha, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "SetForegroundWindow")]
    private static partial int SetForegroundWindow(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "SetCapture")]
    private static partial nint SetCapture(nint hwnd);

    [LibraryImport("user32.dll", EntryPoint = "ReleaseCapture")]
    private static partial int ReleaseCapture();

    [LibraryImport("user32.dll", EntryPoint = "InvalidateRect")]
    private static partial int InvalidateRect(nint hwnd, nint rect, int erase);

    [LibraryImport("user32.dll", EntryPoint = "BeginPaint")]
    private static partial nint BeginPaint(nint hwnd, out PaintStruct paintStruct);

    [LibraryImport("user32.dll", EntryPoint = "EndPaint")]
    private static partial int EndPaint(nint hwnd, PaintStruct* paintStruct);

    [LibraryImport("user32.dll", EntryPoint = "FillRect")]
    private static partial int FillRect(nint hdc, GdiNative.Rect* rect, nint brush);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static partial nint SetWindowLongPtrW(nint hwnd, int index, nint newLong);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static partial nint GetWindowLongPtrW(nint hwnd, int index);

    [LibraryImport("gdi32.dll", EntryPoint = "CreateSolidBrush")]
    private static partial nint CreateSolidBrush(uint color);

    [LibraryImport("gdi32.dll", EntryPoint = "CreatePen")]
    private static partial nint CreatePen(int style, int width, uint color);

    [LibraryImport("gdi32.dll", EntryPoint = "GetStockObject")]
    private static partial nint GetStockObject(int index);

    [LibraryImport("gdi32.dll", EntryPoint = "Rectangle")]
    private static partial int Rectangle(nint hdc, int left, int top, int right, int bottom);

    [LibraryImport("gdi32.dll", EntryPoint = "SetBkMode")]
    private static partial int SetBkMode(nint hdc, int mode);

    [LibraryImport("gdi32.dll", EntryPoint = "SetTextColor")]
    private static partial uint SetTextColor(nint hdc, uint color);

    [LibraryImport("gdi32.dll", EntryPoint = "TextOutW")]
    private static partial int TextOutW(nint hdc, int x, int y, char* text, int count);
}
