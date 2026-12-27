using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCap.Platform.MacOS;

internal sealed class MacDisplayDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("display_id")] public uint DisplayId { get; set; }
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
}

internal sealed class MacWindowDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("window_id")] public uint WindowId { get; set; }
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("width")] public int Width { get; set; }
    [JsonPropertyName("height")] public int Height { get; set; }
}

internal sealed class MacSourcesResponseDto
{
    [JsonPropertyName("displays")] public List<MacDisplayDto>? Displays { get; set; }
    [JsonPropertyName("windows")] public List<MacWindowDto>? Windows { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
}

internal sealed class MacAudioDeviceDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("error")] public string? Error { get; set; }
}

internal sealed class MacAudioDeviceListDto
{
    [JsonPropertyName("devices")] public List<MacAudioDeviceDto>? Devices { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
}

internal sealed class MacVideoStartOptionsDto
{
    [JsonPropertyName("display_id")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint? DisplayId { get; set; }
    [JsonPropertyName("window_id")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public uint? WindowId { get; set; }
    [JsonPropertyName("region")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int[]? Region { get; set; }
    [JsonPropertyName("fps")] public int Fps { get; set; } = 30;
    [JsonPropertyName("cursor")] public bool Cursor { get; set; } = true;
    [JsonPropertyName("exclude_app")] public bool ExcludeApp { get; set; } = true;
    [JsonPropertyName("output_width")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? OutputWidth { get; set; }
    [JsonPropertyName("output_height")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? OutputHeight { get; set; }
}

internal sealed class MacMicrophoneStartOptionsDto
{
    [JsonPropertyName("device_id")] [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? DeviceId { get; set; }
}

[JsonSerializable(typeof(MacSourcesResponseDto))]
[JsonSerializable(typeof(MacAudioDeviceListDto))]
[JsonSerializable(typeof(MacAudioDeviceDto))]
[JsonSerializable(typeof(MacVideoStartOptionsDto))]
[JsonSerializable(typeof(MacMicrophoneStartOptionsDto))]
internal sealed partial class MacBridgeJsonContext : JsonSerializerContext;

/// <summary>
/// NativeAOT-safe P/Invoke bindings to <c>libopencap_macos.dylib</c>.
/// </summary>
internal static unsafe partial class MacNativeBridge
{
    private const string LibraryName = "opencap_macos";

    static MacNativeBridge()
    {
        if (OperatingSystem.IsMacOS())
        {
            NativeLibrary.SetDllImportResolver(typeof(MacNativeBridge).Assembly, static (name, assembly, searchPath) =>
            {
                if (!string.Equals(name, LibraryName, StringComparison.Ordinal))
                    return 0;

                string baseDir = AppContext.BaseDirectory;
                string direct = Path.Combine(baseDir, "libopencap_macos.dylib");
                if (File.Exists(direct) && NativeLibrary.TryLoad(direct, out nint handle))
                    return handle;

                string trimmed = Path.TrimEndingDirectorySeparator(baseDir);
                DirectoryInfo? macOs = new DirectoryInfo(trimmed);
                DirectoryInfo? contents = macOs.Parent;
                if (macOs.Name == "MacOS" && contents?.Name == "Contents")
                {
                    string monoBundle = Path.Combine(contents.FullName, "MonoBundle", "libopencap_macos.dylib");
                    if (File.Exists(monoBundle) && NativeLibrary.TryLoad(monoBundle, out nint bundleHandle))
                        return bundleHandle;
                }

                return NativeLibrary.TryLoad(name, assembly, searchPath, out nint fallback) ? fallback : 0;
            });
        }
    }

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_free")]
    internal static partial void Free(nint pointer);

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_host_now_us")]
    internal static partial long HostNowMicroseconds();

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_has_screen_permission")]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static partial bool HasScreenPermission();

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_request_screen_permission")]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static partial bool RequestScreenPermission();

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_open_screen_permission_settings")]
    internal static partial void OpenScreenPermissionSettings();

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_permission_host_hint")]
    private static partial nint PermissionHostHintRaw();

    internal static string GetPermissionHostHint()
    {
        if (!OperatingSystem.IsMacOS()) return "OpenCap";
        try
        {
            nint ptr = PermissionHostHintRaw();
            if (ptr == 0) return "OpenCap";
            try { return Marshal.PtrToStringUTF8(ptr) ?? "OpenCap"; }
            finally { Free(ptr); }
        }
        catch { return "OpenCap"; }
    }

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_has_microphone_permission")]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static partial bool HasMicrophonePermission();

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_request_microphone_permission")]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static partial bool RequestMicrophonePermission();

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_list_sources")]
    internal static partial nint ListSourcesRaw();

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_list_audio_devices")]
    internal static partial nint ListAudioDevicesRaw();

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_default_microphone")]
    internal static partial nint DefaultMicrophoneRaw();

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_start_video_capture", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint StartVideoCapture(
        string optionsJson,
        delegate* unmanaged[Cdecl]<nint, int, nint, nint, int, int, int, long, void> callback,
        nint user,
        out nint errorOut);

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_start_system_audio", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint StartSystemAudio(
        string optionsJson,
        delegate* unmanaged[Cdecl]<nint, int, nint, nint, long, void> callback,
        nint user,
        out nint errorOut);

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_start_microphone", StringMarshalling = StringMarshalling.Utf8)]
    internal static partial nint StartMicrophone(
        string optionsJson,
        delegate* unmanaged[Cdecl]<nint, int, nint, nint, long, void> callback,
        nint user,
        out nint errorOut);

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_stop_capture")]
    internal static partial void StopCapture(nint handle);

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_mic_running")]
    [return: MarshalAs(UnmanagedType.I1)]
    internal static partial bool IsMicRunning(nint handle);

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_mic_info")]
    internal static partial nint MicInfoRaw(nint handle);

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_capture_thumbnail")]
    internal static partial nint CaptureThumbnail(
        int targetKind,
        uint targetId,
        int maxWidth,
        int maxHeight,
        out int outWidth,
        out int outHeight,
        out int outByteLength);

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_set_capture_exclusion")]
    internal static partial void SetCaptureExclusion([MarshalAs(UnmanagedType.I1)] bool exclude);

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_pick_region")]
    internal static partial nint PickRegion(
        int maxWidth,
        int maxHeight,
        delegate* unmanaged[Cdecl]<nint, int, int, int, int, int, void> callback,
        nint user);

    [LibraryImport(LibraryName, EntryPoint = "oc_mac_pick_region_cancel")]
    internal static partial void CancelPickRegion(nint handle);

    internal static string TakeString(nint pointer, string fallbackMessage = "macOS 原生桥接未返回结果。")
    {
        if (pointer == 0) return fallbackMessage;
        try
        {
            return Marshal.PtrToStringUTF8(pointer) ?? fallbackMessage;
        }
        finally
        {
            Free(pointer);
        }
    }

    internal static MacSourcesResponseDto ListSources()
    {
        EnsureMacOS();
        string json = TakeString(ListSourcesRaw());
        MacSourcesResponseDto dto = JsonSerializer.Deserialize(json, MacBridgeJsonContext.Default.MacSourcesResponseDto)
            ?? throw new IOException("无法解析 macOS 屏幕与窗口列表。");
        if (!string.IsNullOrWhiteSpace(dto.Error))
            throw new IOException(dto.Error);
        return dto;
    }

    internal static List<MacAudioDeviceDto> ListAudioDevices()
    {
        EnsureMacOS();
        string json = TakeString(ListAudioDevicesRaw());
        MacAudioDeviceListDto dto = JsonSerializer.Deserialize(json, MacBridgeJsonContext.Default.MacAudioDeviceListDto)
            ?? throw new IOException("无法解析 macOS 麦克风列表。");
        if (!string.IsNullOrWhiteSpace(dto.Error))
            throw new IOException(dto.Error);
        return dto.Devices ?? [];
    }

    internal static MacAudioDeviceDto? TryGetDefaultMicrophone()
    {
        EnsureMacOS();
        string json = TakeString(DefaultMicrophoneRaw());
        MacAudioDeviceDto? dto = JsonSerializer.Deserialize(json, MacBridgeJsonContext.Default.MacAudioDeviceDto);
        return dto is null || !string.IsNullOrWhiteSpace(dto.Error) || string.IsNullOrWhiteSpace(dto.Id) ? null : dto;
    }

    internal static MacAudioDeviceDto? TryGetMicInfo(nint handle)
    {
        if (handle == 0) return null;
        string json = TakeString(MicInfoRaw(handle));
        MacAudioDeviceDto? dto = JsonSerializer.Deserialize(json, MacBridgeJsonContext.Default.MacAudioDeviceDto);
        return dto is null || !string.IsNullOrWhiteSpace(dto.Error) || string.IsNullOrWhiteSpace(dto.Id) ? null : dto;
    }

    internal static void EnsureMacOS()
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("macOS 采集服务仅在 macOS 上可用。");
    }
}
