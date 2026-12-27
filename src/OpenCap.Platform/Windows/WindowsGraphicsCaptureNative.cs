using System.Runtime.InteropServices;

namespace OpenCap.Platform.Windows;

/// <summary>Small NativeAOT-safe WinRT and D3D11 ABI surface; every pointer is owned by the caller.</summary>
internal static unsafe partial class WindowsGraphicsCaptureNative
{
    internal const int StillDrawing = unchecked((int)0x887A000A);
    internal const int Bgra8 = 87;
    private static readonly Guid ItemInteropId = new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");
    private static readonly Guid ItemId = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid PoolStatics2Id = new("589B103F-6BBC-5DF5-A991-02E28B3B66D5");
    private static readonly Guid SessionStaticsId = new("2224A540-5974-49AA-B232-0882536F4CB5");
    private static readonly Guid SessionCursorId = new("2C39AE40-7D2E-5044-804E-8B6799D4CF9E");
    private static readonly Guid SessionBorderId = new("F2CDD966-22AE-5EA1-9596-3A289344C3BE");
    private static readonly Guid DxgiDeviceId = new("54EC77FA-1377-44E6-8C32-88FD5F44C84C");
    private static readonly Guid Direct3DDeviceId = new("A37624AB-8D5F-4650-9D3E-9EAE3D9BC670");
    private static readonly Guid DxgiAccessId = new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");
    private static readonly Guid TextureId = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");
    private static readonly Guid ClosableId = new("30D5A829-7FA4-4026-83BB-D75BAE4EA99E");
    private static int _cachedSupported = -1; // -1=unknown, 0=false, 1=true

    [StructLayout(LayoutKind.Sequential)] internal struct Size { internal int Width, Height; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct TextureDescription
    {
        internal uint Width, Height, MipLevels, ArraySize;
        internal int Format;
        internal uint SampleCount, SampleQuality;
        internal int Usage;
        internal uint BindFlags, CpuAccessFlags, MiscFlags;
    }
    [StructLayout(LayoutKind.Sequential)] internal struct Mapped { internal nint Data; internal uint RowPitch, DepthPitch; }
    [StructLayout(LayoutKind.Sequential)] internal struct Box { internal uint Left, Top, Front, Right, Bottom, Back; }

    internal static void InitializeApartment() => Check(RoInitialize(1), "初始化 Windows 图形采集线程");
    internal static void UninitializeApartment() => RoUninitialize();

    internal static bool IsSupported()
    {
        int cached = Volatile.Read(ref _cachedSupported);
        if (cached >= 0) return cached == 1;
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362))
        {
            Volatile.Write(ref _cachedSupported, 0);
            return false;
        }
        nint factory = 0;
        bool initialized = false;
        try
        {
            InitializeApartment();
            initialized = true;
            factory = ActivationFactory("Windows.Graphics.Capture.GraphicsCaptureSession", SessionStaticsId);
            byte supported = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, byte*, int>)Vtable(factory)[6])(factory, &supported), "检查图形采集能力");
            bool ok = supported != 0;
            Volatile.Write(ref _cachedSupported, ok ? 1 : 0);
            return ok;
        }
        catch (Exception error) when (error is IOException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Volatile.Write(ref _cachedSupported, 0);
            return false;
        }
        finally { Release(ref factory); if (initialized) UninitializeApartment(); }
    }

    /// <summary>
    /// Captures a single GPU-composited frame directly via WGC/D3D11 (no GDI WM_PAINT / PrintWindow stall)
    /// and downscales it into an aspect-preserving RGBA thumbnail buffer.
    /// </summary>
    internal static (int Width, int Height, byte[] Rgba)? TryCaptureSingleFrameThumbnail(
        nint target,
        bool isWindow,
        int maxWidth,
        int maxHeight,
        int timeoutMs = 280)
    {
        if (!IsSupported() || target == 0 || maxWidth < 16 || maxHeight < 16) return null;
        bool initialized = false;
        nint item = 0, device = 0, context = 0, direct3d = 0, pool = 0, session = 0, frameHandler = 0;
        nint frame = 0, texture = 0, staging = 0;
        long frameToken = 0;
        bool subscribed = false;
        WinRtCaptureSignal? signal = null;
        try
        {
            InitializeApartment();
            initialized = true;
            item = CreateItem(target, isWindow);
            Size itemSize = GetItemSize(item);
            if (itemSize.Width is < 16 or > 8192 || itemSize.Height is < 16 or > 8192) return null;

            CreateDevice(out device, out context, out direct3d, out _);
            pool = CreatePool(direct3d, itemSize);
            session = CreateSession(pool, item);
            TryDisableBorder(session);

            signal = new WinRtCaptureSignal();
            frameHandler = WinRtCaptureEvents.Create(signal, closed: false);
            frameToken = AddFrameArrived(pool, frameHandler);
            subscribed = true;
            Start(session);

            long deadline = System.Diagnostics.Stopwatch.GetTimestamp()
                + Math.Max(1, timeoutMs) * System.Diagnostics.Stopwatch.Frequency / 1000;
            while (frame == 0)
            {
                frame = NextFrame(pool);
                if (frame != 0) break;
                long remainingTicks = deadline - System.Diagnostics.Stopwatch.GetTimestamp();
                if (remainingTicks <= 0) return null;
                int waitMs = (int)Math.Clamp(remainingTicks * 1000 / System.Diagnostics.Stopwatch.Frequency, 1, 80);
                signal.FrameArrived.WaitOne(waitMs);
            }

            texture = FrameTexture(frame, out TextureDescription desc);
            if (desc.Format != Bgra8 || desc.Width < 16 || desc.Height < 16) return null;

            int srcW = (int)Math.Min(desc.Width, (uint)itemSize.Width);
            int srcH = (int)Math.Min(desc.Height, (uint)itemSize.Height);
            if (srcW < 16 || srcH < 16) return null;

            staging = CreateStagingTexture(device, srcW, srcH);
            var box = new Box { Left = 0, Top = 0, Front = 0, Right = (uint)srcW, Bottom = (uint)srcH, Back = 1 };
            CopyRegion(context, staging, texture, box);
            Flush(context);

            Mapped mapped = default;
            int mapResult = StillDrawing;
            long mapDeadline = System.Diagnostics.Stopwatch.GetTimestamp()
                + 200 * System.Diagnostics.Stopwatch.Frequency / 1000;
            while ((mapResult = TryMap(context, staging, out mapped)) == StillDrawing)
            {
                if (System.Diagnostics.Stopwatch.GetTimestamp() >= mapDeadline) return null;
                Thread.Sleep(2);
            }
            if (mapResult < 0 || mapped.Data == 0 || mapped.RowPitch < (uint)(srcW * 4)) return null;

            try
            {
                double scale = Math.Min(1.0, Math.Min(maxWidth / (double)srcW, maxHeight / (double)srcH));
                int outW = Math.Max(2, (int)Math.Round(srcW * scale, MidpointRounding.AwayFromZero));
                int outH = Math.Max(2, (int)Math.Round(srcH * scale, MidpointRounding.AwayFromZero));
                byte[] rgba = new byte[checked(outW * outH * 4)];
                byte* basePtr = (byte*)mapped.Data;
                int pitch = checked((int)mapped.RowPitch);

                for (int y = 0; y < outH; y++)
                {
                    int sy = (int)((long)y * srcH / outH);
                    byte* srcRow = basePtr + sy * pitch;
                    int dstRow = y * outW * 4;
                    for (int x = 0; x < outW; x++)
                    {
                        int sx = (int)((long)x * srcW / outW) * 4;
                        int di = dstRow + x * 4;
                        rgba[di] = srcRow[sx + 2];
                        rgba[di + 1] = srcRow[sx + 1];
                        rgba[di + 2] = srcRow[sx];
                        rgba[di + 3] = 255;
                    }
                }
                return (outW, outH, rgba);
            }
            finally
            {
                Unmap(context, staging);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (subscribed && pool != 0)
            {
                try { RemoveFrameArrived(pool, frameToken); } catch { }
            }
            Release(ref staging);
            Release(ref texture);
            try { Close(ref frame); } catch { Release(ref frame); }
            try { Close(ref session); } catch { Release(ref session); }
            try { Close(ref pool); } catch { Release(ref pool); }
            try { Close(ref direct3d); } catch { Release(ref direct3d); }
            Release(ref context);
            Release(ref device);
            Release(ref item);
            WinRtCaptureEvents.Release(frameHandler);
            signal?.ReleaseReference();
            if (initialized) UninitializeApartment();
        }
    }

    internal static Size ProbeSize(nint target, bool window)
    {
        bool initialized = false;
        nint item = 0;
        try
        {
            InitializeApartment();
            initialized = true;
            item = CreateItem(target, window);
            return GetItemSize(item);
        }
        finally { Release(ref item); if (initialized) UninitializeApartment(); }
    }

    internal static nint CreateItem(nint target, bool window)
    {
        if (target == 0) throw new ArgumentException("图形采集目标为空。", nameof(target));
        nint factory = ActivationFactory("Windows.Graphics.Capture.GraphicsCaptureItem", ItemInteropId);
        nint item = 0;
        try
        {
            Guid iid = ItemId;
            int slot = window ? 3 : 4;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)Vtable(factory)[slot])
                (factory, target, &iid, &item), window ? "打开窗口采集目标" : "打开显示器采集目标");
            return Require(item, "系统未返回图形采集目标。");
        }
        catch { Release(ref item); throw; }
        finally { Release(ref factory); }
    }

    internal static Size GetItemSize(nint item)
    {
        Size size = default;
        Check(((delegate* unmanaged[Stdcall]<nint, Size*, int>)Vtable(item)[7])(item, &size), "读取采集目标尺寸");
        return size;
    }

    internal static void CreateDevice(out nint device, out nint context, out nint direct3d, out bool warp)
    {
        device = context = direct3d = 0;
        warp = false;
        nint localDevice = 0, localContext = 0, dxgi = 0, inspectable = 0, localDirect3d = 0;
        try
        {
            int level = 0;
            int result = D3D11CreateDevice(0, 1, 0, 0x20, null, 0, 7, &localDevice, &level, &localContext);
            if (result < 0)
            {
                Release(ref localContext);
                Release(ref localDevice);
                warp = true;
                result = D3D11CreateDevice(0, 5, 0, 0x20, null, 0, 7, &localDevice, &level, &localContext);
            }
            Check(result, "创建设备以读取图形采集画面");
            _ = Require(localDevice, "系统未返回 D3D11 设备。");
            _ = Require(localContext, "系统未返回 D3D11 设备上下文。");
            dxgi = Query(localDevice, DxgiDeviceId);
            Check(CreateDirect3D11DeviceFromDXGIDevice(dxgi, &inspectable), "创建 WinRT 图形设备");
            _ = Require(inspectable, "系统未返回 WinRT 图形设备。");
            localDirect3d = Query(inspectable, Direct3DDeviceId);
            (device, context, direct3d) = (localDevice, localContext, localDirect3d);
            localDevice = localContext = localDirect3d = 0;
        }
        finally
        {
            Release(ref dxgi);
            Release(ref inspectable);
            Release(ref localDirect3d);
            Release(ref localContext);
            Release(ref localDevice);
        }
    }

    internal static nint CreatePool(nint device, Size size)
    {
        nint factory = ActivationFactory("Windows.Graphics.Capture.Direct3D11CaptureFramePool", PoolStatics2Id);
        nint pool = 0;
        try
        {
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int, int, Size, nint*, int>)Vtable(factory)[6])
                (factory, device, Bgra8, 2, size, &pool), "创建图形采集帧池");
            return Require(pool, "系统未返回图形采集帧池。");
        }
        catch { Release(ref pool); throw; }
        finally { Release(ref factory); }
    }

    internal static nint CreateSession(nint pool, nint item)
    {
        nint session = 0;
        try
        {
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)Vtable(pool)[10])(pool, item, &session), "创建图形采集会话");
            return Require(session, "系统未返回图形采集会话。");
        }
        catch { Release(ref session); throw; }
    }

    internal static void SetCursorCapture(nint session, bool enabled)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            if (!enabled) throw new NotSupportedException("当前 Windows 版本无法关闭图形采集中的鼠标指针。");
            return; // Earlier WGC versions include the cursor by default.
        }
        nint cursorSession = Query(session, SessionCursorId);
        try
        {
            Check(((delegate* unmanaged[Stdcall]<nint, byte, int>)Vtable(cursorSession)[7])
                (cursorSession, enabled ? (byte)1 : (byte)0), "设置鼠标指针采集");
        }
        finally { Release(ref cursorSession); }
    }

    internal static void TryDisableBorder(nint session)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348)) return;
        nint borderSession = 0;
        try
        {
            Guid iid = SessionBorderId;
            if (Marshal.QueryInterface(session, in iid, out borderSession) >= 0 && borderSession != 0)
            {
                // Best-effort IGraphicsCaptureSession3::put_IsBorderRequired(false)
                _ = ((delegate* unmanaged[Stdcall]<nint, byte, int>)Vtable(borderSession)[7])(borderSession, 0);
            }
        }
        catch { }
        finally { Release(ref borderSession); }
    }

    internal static long AddFrameArrived(nint pool, nint handler)
    {
        long token = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, long*, int>)Vtable(pool)[8])(pool, handler, &token), "订阅图形采集帧");
        return token;
    }
    internal static long AddClosed(nint item, nint handler)
    {
        long token = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, long*, int>)Vtable(item)[8])(item, handler, &token), "订阅采集目标关闭事件");
        return token;
    }
    internal static void RemoveFrameArrived(nint pool, long token)
        => Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Vtable(pool)[9])(pool, token), "取消图形采集帧订阅");
    internal static void RemoveClosed(nint item, long token)
        => Check(((delegate* unmanaged[Stdcall]<nint, long, int>)Vtable(item)[9])(item, token), "取消采集目标关闭订阅");
    internal static void Start(nint session) => Check(((delegate* unmanaged[Stdcall]<nint, int>)Vtable(session)[6])(session), "启动图形采集");
    internal static void Recreate(nint pool, nint device, Size size)
        => Check(((delegate* unmanaged[Stdcall]<nint, nint, int, int, Size, int>)Vtable(pool)[6])
            (pool, device, Bgra8, 2, size), "调整图形采集帧池尺寸");

    internal static nint NextFrame(nint pool)
    {
        nint frame = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtable(pool)[7])(pool, &frame), "读取图形采集帧");
        return frame;
    }
    internal static Size FrameSize(nint frame)
    {
        Size size = default;
        Check(((delegate* unmanaged[Stdcall]<nint, Size*, int>)Vtable(frame)[8])(frame, &size), "读取图形帧尺寸");
        return size;
    }
    internal static long FrameHostMicroseconds(nint frame)
    {
        long ticks = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, long*, int>)Vtable(frame)[7])(frame, &ticks), "读取图形帧时钟");
        if (ticks <= 0) throw new InvalidDataException("图形帧没有可用的系统时钟。");
        return ticks / 10;
    }
    internal static nint FrameTexture(nint frame, out TextureDescription description)
    {
        nint surface = 0, access = 0, texture = 0;
        description = default;
        try
        {
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtable(frame)[6])(frame, &surface), "读取图形帧表面");
            _ = Require(surface, "系统未返回图形帧表面。");
            access = Query(surface, DxgiAccessId);
            Guid iid = TextureId;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Vtable(access)[3])(access, &iid, &texture), "读取 D3D11 纹理");
            _ = Require(texture, "系统未返回 D3D11 纹理。");
            TextureDescription value = default;
            ((delegate* unmanaged[Stdcall]<nint, TextureDescription*, void>)Vtable(texture)[10])(texture, &value);
            description = value;
            return texture;
        }
        catch { Release(ref texture); throw; }
        finally { Release(ref access); Release(ref surface); }
    }

    internal static nint CreateStagingTexture(nint device, int width, int height)
    {
        TextureDescription description = new() { Width = checked((uint)width), Height = checked((uint)height), MipLevels = 1,
            ArraySize = 1, Format = Bgra8, SampleCount = 1, Usage = 3, CpuAccessFlags = 0x20000 };
        nint texture = 0;
        try
        {
            Check(((delegate* unmanaged[Stdcall]<nint, TextureDescription*, nint, nint*, int>)Vtable(device)[5])
                (device, &description, 0, &texture), "创建画面读回缓冲区");
            return Require(texture, "系统未返回画面读回缓冲区。");
        }
        catch { Release(ref texture); throw; }
    }

    internal static void CopyRegion(nint context, nint destination, nint source, Box region)
        => ((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, uint, nint, uint, Box*, void>)Vtable(context)[46])
            (context, destination, 0, 0, 0, 0, source, 0, &region);
    internal static int TryMap(nint context, nint texture, out Mapped mapped)
    {
        Mapped value = default;
        int result = ((delegate* unmanaged[Stdcall]<nint, nint, uint, int, uint, Mapped*, int>)Vtable(context)[14])
            (context, texture, 0, 1, 0x100000, &value);
        mapped = value;
        return result;
    }
    internal static void Unmap(nint context, nint texture)
        => ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Vtable(context)[15])(context, texture, 0);
    internal static void Flush(nint context) => ((delegate* unmanaged[Stdcall]<nint, void>)Vtable(context)[111])(context);
    // ID3D11Device::GetDeviceRemovedReason, including the three IUnknown slots.
    internal static int DeviceRemovedReason(nint device)
        => ((delegate* unmanaged[Stdcall]<nint, int>)Vtable(device)[39])(device);

    internal static void Close(ref nint value)
    {
        nint original = value;
        value = 0;
        if (original == 0) return;
        nint closable = 0;
        try
        {
            closable = Query(original, ClosableId);
            Check(((delegate* unmanaged[Stdcall]<nint, int>)Vtable(closable)[6])(closable), "关闭图形采集资源");
        }
        finally { Release(ref closable); Release(ref original); }
    }

    internal static void Release(ref nint value)
    {
        nint current = value;
        value = 0;
        if (current != 0) _ = ((delegate* unmanaged[Stdcall]<nint, uint>)Vtable(current)[2])(current);
    }

    internal static void Check(int result, string operation)
    {
        if (result < 0) throw new IOException(operation + "失败，HRESULT 0x" + unchecked((uint)result).ToString("X8"));
    }

    private static nint Query(nint value, Guid interfaceId)
    {
        nint result = 0;
        try
        {
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Vtable(value)[0])(value, &interfaceId, &result), "查询系统图形接口");
            return Require(result, "系统未返回图形接口。");
        }
        catch { Release(ref result); throw; }
    }

    private static nint ActivationFactory(string name, Guid interfaceId)
    {
        nint text = 0, factory = 0;
        try
        {
            fixed (char* chars = name) Check(WindowsCreateString(chars, checked((uint)name.Length), &text), "创建 Windows 运行时类名");
            Check(RoGetActivationFactory(text, &interfaceId, &factory), "打开 Windows 图形采集接口");
            return Require(factory, "系统未返回图形采集接口。");
        }
        catch { Release(ref factory); throw; }
        finally { if (text != 0) _ = WindowsDeleteString(text); }
    }

    private static nint Require(nint value, string message) => value != 0 ? value : throw new IOException(message);
    private static nint* Vtable(nint value) => value != 0 ? *(nint**)value : throw new IOException("系统图形接口为空。");

    [LibraryImport("combase.dll", EntryPoint = "RoInitialize")] private static partial int RoInitialize(uint type);
    [LibraryImport("combase.dll", EntryPoint = "RoUninitialize")] private static partial void RoUninitialize();
    [LibraryImport("combase.dll", EntryPoint = "WindowsCreateString")]
    private static partial int WindowsCreateString(char* text, uint length, nint* result);
    [LibraryImport("combase.dll", EntryPoint = "WindowsDeleteString")] private static partial int WindowsDeleteString(nint value);
    [LibraryImport("combase.dll", EntryPoint = "RoGetActivationFactory")]
    private static partial int RoGetActivationFactory(nint type, Guid* iid, nint* result);
    [LibraryImport("d3d11.dll", EntryPoint = "D3D11CreateDevice")]
    private static partial int D3D11CreateDevice(nint adapter, int driverType, nint software, uint flags, int* levels,
        uint levelCount, uint sdkVersion, nint* device, int* selectedLevel, nint* context);
    [LibraryImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice")]
    private static partial int CreateDirect3D11DeviceFromDXGIDevice(nint dxgi, nint* device);
}
