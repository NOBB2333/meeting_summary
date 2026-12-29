using System.Runtime.InteropServices;
using OpenCap.Core.Recording;

namespace OpenCap.Platform.Windows;

/// <summary>WASAPI endpoint IDs are persistent OS IDs, never display names or collection indexes.</summary>
internal static unsafe partial class WasapiDevices
{
    private static readonly Guid EnumeratorClass = new("bcde0395-e52f-467c-8e3d-c4579291692e");
    private static readonly Guid EnumeratorInterface = new("a95664d2-9614-4f35-a746-de8db63617e6");
    private static readonly Guid EndpointInterface = new("1be09788-6894-4089-8586-9a2a6c265ac5");
    private static readonly PropertyKey FriendlyName = new() { Format = new("a45c254e-df1c-4efd-8020-67d146a850e0"), Id = 14 };
    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid Format; public uint Id; }
    [StructLayout(LayoutKind.Explicit, Size = 24)] private struct PropVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public nint Pointer;
    }
    [LibraryImport("ole32.dll")] private static partial int CoInitializeEx(nint reserved, uint flags);
    [LibraryImport("ole32.dll")] private static partial void CoUninitialize();
    [LibraryImport("ole32.dll")] private static partial int CoCreateInstance(Guid* clsid, nint outer, uint context, Guid* iid, nint* result);
    [LibraryImport("ole32.dll")] private static partial void CoTaskMemFree(nint pointer);
    [LibraryImport("ole32.dll")] private static partial int PropVariantClear(PropVariant* variant);

    internal static nint* Vtable(nint instance)
        => instance == 0 ? throw new InvalidOperationException("音频 COM 接口为空。") : *(nint**)instance;
    internal static void Check(int result, string operation)
    {
        if (result < 0) throw new IOException(operation + "失败，HRESULT 0x" + unchecked((uint)result).ToString("X8"), result);
    }
    internal static void Release(ref nint instance)
    {
        nint value = instance;
        instance = 0;
        if (value != 0) _ = ((delegate* unmanaged[Stdcall]<nint, uint>)Vtable(value)[2])(value);
    }
    internal static nint CreateEnumerator()
    {
        Guid clsid = EnumeratorClass, iid = EnumeratorInterface;
        nint result = 0;
        Check(CoCreateInstance(&clsid, 0, 23, &iid, &result), "打开音频设备枚举器");
        return result;
    }
    internal static string GetId(nint device)
    {
        nint pointer = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Vtable(device)[5])(device, &pointer), "读取音频设备 ID");
        try { return Marshal.PtrToStringUni(pointer) is { Length: > 0 } id ? id : throw new InvalidDataException("系统未返回音频设备 ID。"); }
        finally { if (pointer != 0) CoTaskMemFree(pointer); }
    }
    internal static string GetName(nint device, string fallback)
    {
        nint store = 0;
        try
        {
            if (((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Vtable(device)[4])(device, 0, &store) < 0 || store == 0) return fallback;
            PropertyKey key = FriendlyName;
            PropVariant value = default;
            try
            {
                if (((delegate* unmanaged[Stdcall]<nint, PropertyKey*, PropVariant*, int>)Vtable(store)[5])(store, &key, &value) < 0 || value.Type != 31)
                    return fallback;
                return Marshal.PtrToStringUni(value.Pointer) is { Length: > 0 } name ? name : fallback;
            }
            finally { _ = PropVariantClear(&value); }
        }
        finally { Release(ref store); }
    }
    internal static nint OpenEndpoint(nint enumerator, bool loopback, string? requested)
    {
        nint device = 0;
        try
        {
            if (requested is null)
                Check(((delegate* unmanaged[Stdcall]<nint, int, int, nint*, int>)Vtable(enumerator)[4])
                    (enumerator, loopback ? 0 : 1, 0, &device), "选择默认音频设备");
            else
            {
                fixed (char* id = requested)
                {
                    int hr = ((delegate* unmanaged[Stdcall]<nint, char*, nint*, int>)Vtable(enumerator)[5])(enumerator, id, &device);
                    if (hr < 0) throw new IOException("所选音频设备不可用；不会改用默认设备。HRESULT 0x" + unchecked((uint)hr).ToString("X8"), hr);
                }
                if (GetId(device) != requested) throw new InvalidDataException("Windows 返回的设备与所选设备不一致。");
            }
            uint state = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Vtable(device)[6])(device, &state), "读取音频设备状态");
            if (state != 1) throw new IOException("所选音频设备不可用；不会改用其他设备。");
            Guid endpointIid = EndpointInterface;
            nint endpoint = 0;
            try
            {
                Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Vtable(device)[0])(device, &endpointIid, &endpoint), "核验音频设备类型");
                int flow = -1;
                Check(((delegate* unmanaged[Stdcall]<nint, int*, int>)Vtable(endpoint)[3])(endpoint, &flow), "读取音频设备类型");
                if (flow != (loopback ? 0 : 1)) throw new InvalidDataException("所选设备类型与音频来源不匹配。");
            }
            finally { Release(ref endpoint); }
            nint result = device;
            device = 0;
            return result;
        }
        finally { Release(ref device); }
    }
    internal static IReadOnlyList<AudioDevice> Enumerate(bool loopback, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("WASAPI 需要 Windows。");
        int initialization = CoInitializeEx(0, 0);
        bool uninitialize = initialization >= 0;
        if (initialization < 0 && initialization != unchecked((int)0x80010106)) Check(initialization, "初始化 COM");
        nint enumerator = 0, collection = 0;
        try
        {
            enumerator = CreateEnumerator();
            Check(((delegate* unmanaged[Stdcall]<nint, int, uint, nint*, int>)Vtable(enumerator)[3])
                (enumerator, loopback ? 0 : 1, 1, &collection), "枚举音频设备");
            uint count = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)Vtable(collection)[3])(collection, &count), "读取音频设备数量");
            if (count > 4096) throw new InvalidDataException("音频设备数量超出上限。");
            var devices = new List<AudioDevice>(checked((int)count));
            for (uint i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                nint device = 0;
                try
                {
                    Check(((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Vtable(collection)[4])(collection, i, &device), "读取音频设备");
                    string id = GetId(device);
                    devices.Add(new AudioDevice(id, GetName(device, id)));
                }
                finally { Release(ref device); }
            }
            return devices;
        }
        finally { Release(ref collection); Release(ref enumerator); if (uninitialize) CoUninitialize(); }
    }

    internal static string? TryGetDefaultName(bool loopback, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) return null;
        token.ThrowIfCancellationRequested();
        int initialization = CoInitializeEx(0, 0);
        bool uninitialize = initialization >= 0;
        if (initialization < 0 && initialization != unchecked((int)0x80010106)) return null;
        nint enumerator = 0, device = 0;
        try
        {
            enumerator = CreateEnumerator();
            int hr = ((delegate* unmanaged[Stdcall]<nint, int, int, nint*, int>)Vtable(enumerator)[4])
                (enumerator, loopback ? 0 : 1, 0, &device);
            if (hr < 0 || device == 0) return null;
            return GetName(device, "");
        }
        catch (Exception) { return null; }
        finally { Release(ref device); Release(ref enumerator); if (uninitialize) CoUninitialize(); }
    }
}
