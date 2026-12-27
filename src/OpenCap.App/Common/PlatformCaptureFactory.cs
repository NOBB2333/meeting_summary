using System.Diagnostics;
using OpenCap.Core.Recording;
using OpenCap.Platform;

namespace OpenCap.App.Shell;

/// <summary>
/// NativeAOT-safe, zero-reflection factory instantiating the compile-time target OS
/// <see cref="ICapturePlatformServices"/> implementation (Windows WGC/WASAPI or macOS ScreenCaptureKit/CoreAudio),
/// with a safe unsupported-host fallback for Linux / headless environments.
/// </summary>
public static class PlatformCaptureFactory
{
    public static ICapturePlatformServices Create()
    {
#if OPENCAP_MACOS
        if (OperatingSystem.IsMacOS())
            return new OpenCap.Platform.MacOS.MacCapturePlatformServices();
#endif
#if OPENCAP_WINDOWS
        if (OperatingSystem.IsWindows())
            return new OpenCap.Platform.Windows.WindowsCapturePlatformServices();
#endif
        return new NullCapturePlatformServices();
    }
}

/// <summary>Safe no-op fallback capture provider on platforms without native desktop capture bindings.</summary>
public sealed class NullCapturePlatformServices : ICapturePlatformServices
{
    private readonly NullScreenRecorder _screen = new();
    private readonly NullSystemAudioRecorder _sys = new();
    private readonly NullMicrophoneRecorder _mic = new();

    public string PlatformName => OperatingSystem.IsLinux() ? "Linux (暂不支持原生录屏)" : "Unsupported Host";
    public bool IsSupported => false;
    public IScreenRecorder ScreenRecorder => _screen;
    public IScreenPreviewRecorder? ScreenPreviewRecorder => null;
    public ISystemAudioRecorder SystemAudioRecorder => _sys;
    public IMicrophoneRecorder MicrophoneRecorder => _mic;

    public SharedRecordingClock CreateSharedClock()
        => new("monotonic-stopwatch", static () => checked((long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency)));

    public void SetCaptureExclusion(bool exclude) { }

    public CapturedThumbnailImage? CaptureTargetThumbnail(ScreenRecordingTarget target) => null;

    public Task<ScreenRecordingRegion?> PickRegionAsync(int maxWidth, int maxHeight, CancellationToken cancellationToken = default)
        => Task.FromResult<ScreenRecordingRegion?>(null);

    public void Dispose() { }

    private sealed class NullScreenRecorder : IScreenRecorder
    {
        public bool HasPermission => false;
        public string? CaptureNotice => "当前平台尚未接入原生屏幕录制服务，但仍可使用文件转写、会议库与 AI 纪要功能。";
        public bool RequestPermission() => false;
        public Task<IReadOnlyList<ScreenRecordingTarget>> GetDisplaysAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ScreenRecordingTarget>>([]);
        public Task<IScreenRecordingSession> StartAsync(string displayId, string destination, int framesPerSecond, CancellationToken cancellationToken = default)
            => Task.FromException<IScreenRecordingSession>(new PlatformNotSupportedException("当前平台暂不支持屏幕录制。"));
    }

    private sealed class NullSystemAudioRecorder : ISystemAudioRecorder
    {
        public bool HasPermission => false;
        public bool RequestPermission() => false;
        public Task<IAudioRecordingSession> StartAsync(string destination, CancellationToken cancellationToken = default)
            => Task.FromException<IAudioRecordingSession>(new PlatformNotSupportedException("当前平台暂不支持系统音频录制。"));
    }

    private sealed class NullMicrophoneRecorder : IMicrophoneRecorder
    {
        public bool IsSupported => false;
        public bool HasScreenPermission => false;
        public bool HasMicrophonePermission => false;
        public bool RequestScreenPermission() => false;
        public Task<bool> RequestMicrophonePermissionAsync() => Task.FromResult(false);
        public Task<IAudioRecordingSession> StartAsync(string destination, CancellationToken cancellationToken = default)
            => Task.FromException<IAudioRecordingSession>(new PlatformNotSupportedException("当前平台暂不支持麦克风录制。"));
    }
}
