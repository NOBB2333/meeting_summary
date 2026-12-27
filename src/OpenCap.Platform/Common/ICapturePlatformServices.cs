using OpenCap.Core.Recording;

namespace OpenCap.Platform;

public sealed record CapturedThumbnailImage(int Width, int Height, byte[] RgbaPixels);

/// <summary>
/// Cross-platform desktop capture & OS integration contract.
/// Implemented by OpenCap.Platform.Windows (WGC/WASAPI) and OpenCap.Platform.MacOS (ScreenCaptureKit/CoreAudio).
/// </summary>
public interface ICapturePlatformServices : IDisposable
{
    string PlatformName { get; }
    bool IsSupported { get; }
    IScreenRecorder ScreenRecorder { get; }
    IScreenPreviewRecorder? ScreenPreviewRecorder { get; }
    ISystemAudioRecorder SystemAudioRecorder { get; }
    IMicrophoneRecorder MicrophoneRecorder { get; }

    /// <summary>Creates a single monotonic host clock shared by Screen, System Audio, and Mic.</summary>
    SharedRecordingClock CreateSharedClock();

    /// <summary>Excludes the OpenCap application window from screen capture (WDA_EXCLUDEFROMCAPTURE / NSWindow.sharingType).</summary>
    void SetCaptureExclusion(bool exclude);

    /// <summary>Captures a static RGBA thumbnail for display/window target picker modals.</summary>
    CapturedThumbnailImage? CaptureTargetThumbnail(ScreenRecordingTarget target);

    /// <summary>Launches an interactive screen-region drag selector overlay.</summary>
    Task<ScreenRecordingRegion?> PickRegionAsync(int maxWidth, int maxHeight, CancellationToken cancellationToken = default);

    /// <summary>Human-readable app name that OS privacy settings expect to be enabled (e.g. "OpenCap" or host terminal).</summary>
    string PermissionTargetAppHint => "OpenCap";

    /// <summary>Requests screen recording permission and opens the exact OS privacy settings page in foreground.</summary>
    void OpenScreenPermissionSettings() { }
}
