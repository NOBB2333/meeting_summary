using OpenCap.Core.Recording;
using OpenCap.Platform;

namespace OpenCap.Platform.Windows;

/// <summary>GDI fallback for visible monitor pixels. This is not Windows Graphics Capture.</summary>
public sealed class GdiScreenRecorder : IScreenRecorder, IRestartableScreenRecorder, IVideoEncodingControl
{
    private readonly VideoEncodingState _encoding = new();
    public VideoEncodingOptions VideoEncoding { get => _encoding.Value; set => _encoding.Value = value; }
    public bool HasPermission => OperatingSystem.IsWindows();
    public bool SupportsRegions => true;
    public bool SupportsSynchronizedRecording => true;
    public bool SupportsEncoderSelection => true;
    public string CaptureNotice => "Windows GDI 采集包含可见遮挡和本应用，不含鼠标指针；受保护画面可能为空。";
    public bool RequestPermission() => HasPermission;

    public Task<IReadOnlyList<ScreenRecordingTarget>> GetDisplaysAsync(CancellationToken cancellationToken = default)
        => Task.Run<IReadOnlyList<ScreenRecordingTarget>>(() =>
        {
            EnsureWindows();
            cancellationToken.ThrowIfCancellationRequested();
            using var dpi = new PerMonitorDpiScope();
            IReadOnlyList<GdiMonitor> monitors = GdiNative.Monitors();
            cancellationToken.ThrowIfCancellationRequested();
            return monitors.Select(ToTarget).ToArray();
        }, cancellationToken);

    public Task<IScreenRecordingSession> StartAsync(string displayId, string destination, int framesPerSecond,
        CancellationToken cancellationToken = default) => StartCoreAsync(displayId, destination, framesPerSecond, null,
            VideoEncoderPreference.Automatic, cancellationToken);

    public Task<IScreenRecordingSession> StartAsync(string displayId, string destination, int framesPerSecond,
        VideoEncoderPreference encoderPreference, CancellationToken cancellationToken = default)
        => StartCoreAsync(displayId, destination, framesPerSecond, null, encoderPreference, cancellationToken);

    public Task<IScreenRecordingSession> StartRegionAsync(string displayId, string destination, int framesPerSecond,
        ScreenRecordingRegion region, CancellationToken cancellationToken = default)
        => StartCoreAsync(displayId, destination, framesPerSecond, region, VideoEncoderPreference.Automatic, cancellationToken);

    public Task<IScreenRecordingSession> StartRegionAsync(string displayId, string destination, int framesPerSecond,
        ScreenRecordingRegion region, VideoEncoderPreference encoderPreference, CancellationToken cancellationToken = default)
        => StartCoreAsync(displayId, destination, framesPerSecond, region, encoderPreference, cancellationToken);

    private Task<IScreenRecordingSession> StartCoreAsync(string displayId, string destination, int fps,
        ScreenRecordingRegion? requested, VideoEncoderPreference encoderPreference, CancellationToken token)
    {
        VideoEncodingOptions encoding = VideoEncoding;
        return Task.Run<IScreenRecordingSession>(() =>
        {
            EnsureWindows();
            token.ThrowIfCancellationRequested();
            GdiMonitor[] matches;
            using (var dpi = new PerMonitorDpiScope())
                matches = GdiNative.Monitors().Where(monitor => monitor.Id == displayId).ToArray();
            if (matches.Length != 1) throw new InvalidOperationException("显示器已变化或设备名称不唯一，请刷新后重试。");
            GdiMonitor monitor = matches[0];
            ScreenRecordingRegion region = requested ?? new ScreenRecordingRegion(0, 0, monitor.Width, monitor.Height);
            region.ValidateWithin(ToTarget(monitor));
            token.ThrowIfCancellationRequested();
            GdiFrameSource? source = new(monitor, region);
            try
            {
                BufferedScreenRecordingSession session = BufferedScreenRecordingSession.Start(source, destination, fps, encoderPreference, token, encoding: encoding);
                source = null;
                return session;
            }
            finally { source?.Dispose(); }
        }, token);
    }

    private static ScreenRecordingTarget ToTarget(GdiMonitor monitor)
        => new(monitor.Id, $"{monitor.Device} · {monitor.Width} × {monitor.Height}（GDI）", monitor.Width, monitor.Height)
            { DisplayIdentity = new ScreenDisplayIdentity("HMonitor", monitor.Handle.ToInt64()) };
    private static void EnsureWindows() { if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("此录屏方式需要 Windows。"); }
}
