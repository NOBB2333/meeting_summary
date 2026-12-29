using OpenCap.Core.Recording;
using OpenCap.Platform;

namespace OpenCap.Platform.Windows;

/// <summary>Uses Windows Graphics Capture for windows and monitors, with a monitor-only GDI fallback.</summary>
public sealed class WindowsScreenRecorder : IScreenRecorder, IScreenPreviewRecorder, ISharedClockScreenRecorder, ICursorCaptureControl, IRestartableScreenRecorder, IVideoEncodingControl
{
    private readonly VideoEncodingState _encoding = new();
    public VideoEncodingOptions VideoEncoding { get => _encoding.Value; set => _encoding.Value = value; }
    public string? SharedClockDomain => OperatingSystem.IsWindows() ? "windows-qpc" : null;
    public long SharedClockNowMicroseconds()
        => checked((long)((Int128)System.Diagnostics.Stopwatch.GetTimestamp() * 1_000_000 / System.Diagnostics.Stopwatch.Frequency));
    public Task<IScreenRecordingSession> StartWithSharedClockAsync(string targetId, string destination, int framesPerSecond,
        ScreenRecordingRegion? region, VideoEncoderPreference encoderPreference, SharedRecordingClock clock,
        CancellationToken cancellationToken = default)
    {
        if (clock.Domain != SharedClockDomain) throw new ArgumentException("屏幕采集时钟域不匹配。", nameof(clock));
        return StartCoreAsync(targetId, destination, framesPerSecond, region, encoderPreference, cancellationToken, clock);
    }
    public bool HasPermission => OperatingSystem.IsWindows();
    public bool SupportsWindows => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362);
    public bool SupportsRegions => OperatingSystem.IsWindows();
    public bool SupportsSynchronizedRecording => OperatingSystem.IsWindows();
    public bool SupportsEncoderSelection => true;
    public bool IncludeCursor { get; set; } = true;
    public string CaptureNotice => "窗口使用 Windows 图形采集，遮挡窗口不会被录入；显示器可能包含 OpenCap 自身。受保护内容可能为空；图形采集不可用时显示器会回退到 GDI。";
    public bool RequestPermission() => HasPermission;

    public Task<IReadOnlyList<ScreenRecordingTarget>> GetDisplaysAsync(CancellationToken cancellationToken = default)
        => Task.Run<IReadOnlyList<ScreenRecordingTarget>>(() =>
        {
            EnsureWindows();
            cancellationToken.ThrowIfCancellationRequested();
            using var dpi = new PerMonitorDpiScope();
            IReadOnlyList<ScreenRecordingTarget> targets = GdiNative.Monitors().Select(ToTarget).ToArray();
            cancellationToken.ThrowIfCancellationRequested();
            return targets;
        }, cancellationToken);

    public Task<IReadOnlyList<ScreenRecordingTarget>> GetWindowsAsync(CancellationToken cancellationToken = default)
        => Task.Run<IReadOnlyList<ScreenRecordingTarget>>(() =>
        {
            EnsureWindows();
            cancellationToken.ThrowIfCancellationRequested();
            if (!WindowsGraphicsCaptureNative.IsSupported()) return [];
            using var dpi = new PerMonitorDpiScope();
            return WindowsWindowEnumerator.Windows(cancellationToken)
                .OrderBy(w => w.IsMinimized)
                .ThenBy(w => w.Title, StringComparer.CurrentCultureIgnoreCase)
                .Select(window => window.Target)
                .ToArray();
        }, cancellationToken);

    public IScreenPreviewSession StartPreview(string targetId, ScreenRecordingRegion? region = null)
    {
        EnsureWindows();
        ArgumentException.ThrowIfNullOrWhiteSpace(targetId);
        bool includeCursor = IncludeCursor;
        // Use fast borderless GDI (8 fps) for idle monitor preview so Windows NEVER draws a capture highlight border while idle!
        // Window preview uses WGC (10 fps) with best-effort IsBorderRequired=false.
        bool isWindow = targetId.StartsWith("win-window:", StringComparison.Ordinal);
        int previewFps = isWindow ? 10 : 8;
        return BufferedScreenPreviewSession.Start(() =>
        {
            using var dpi = new PerMonitorDpiScope();
            if (isWindow)
            {
                if (region is not null) throw new NotSupportedException("区域预览请选择显示器。");
                if (!WindowsGraphicsCaptureNative.IsSupported()) throw new NotSupportedException("当前 Windows 图形设备不支持窗口预览。");
                return CreateWindowSource(targetId, previewFps, includeCursor);
            }
            GdiMonitor monitor = ResolveMonitor(targetId);
            ScreenRecordingRegion targetRegion = region ?? new ScreenRecordingRegion(0, 0, monitor.Width, monitor.Height);
            targetRegion.ValidateWithin(ToTarget(monitor));
            return new GdiFrameSource(monitor, targetRegion);
        }, fps: previewFps);
    }

    public Task<IScreenRecordingSession> StartAsync(string displayId, string destination, int framesPerSecond,
        CancellationToken cancellationToken = default)
        => StartCoreAsync(displayId, destination, framesPerSecond, null, VideoEncoderPreference.Automatic, cancellationToken);

    public Task<IScreenRecordingSession> StartAsync(string displayId, string destination, int framesPerSecond,
        VideoEncoderPreference encoderPreference, CancellationToken cancellationToken = default)
        => StartCoreAsync(displayId, destination, framesPerSecond, null, encoderPreference, cancellationToken);

    public Task<IScreenRecordingSession> StartRegionAsync(string displayId, string destination, int framesPerSecond,
        ScreenRecordingRegion region, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(region);
        return StartCoreAsync(displayId, destination, framesPerSecond, region, VideoEncoderPreference.Automatic, cancellationToken);
    }

    public Task<IScreenRecordingSession> StartRegionAsync(string displayId, string destination, int framesPerSecond,
        ScreenRecordingRegion region, VideoEncoderPreference encoderPreference, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(region);
        return StartCoreAsync(displayId, destination, framesPerSecond, region, encoderPreference, cancellationToken);
    }

    private Task<IScreenRecordingSession> StartCoreAsync(string id, string destination, int fps,
        ScreenRecordingRegion? requested, VideoEncoderPreference encoderPreference, CancellationToken token, SharedRecordingClock? clock = null)
    {
        bool includeCursor = IncludeCursor;
        VideoEncodingOptions encoding = VideoEncoding;
        return Task.Run<IScreenRecordingSession>(() =>
        {
            EnsureWindows();
            ArgumentException.ThrowIfNullOrWhiteSpace(id);
            clock ??= new SharedRecordingClock("windows-qpc", () => checked((long)((Int128)System.Diagnostics.Stopwatch.GetTimestamp()
                * 1_000_000 / System.Diagnostics.Stopwatch.Frequency)));
            token.ThrowIfCancellationRequested();
            if (fps is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(fps));
            bool graphicsAvailable = WindowsGraphicsCaptureNative.IsSupported();
            IScreenFrameSource? source;
            using (var dpi = new PerMonitorDpiScope())
            {
                if (id.StartsWith("win-window:", StringComparison.Ordinal))
                {
                    if (requested is not null) throw new NotSupportedException("区域录制请选择显示器。");
                    if (!graphicsAvailable) throw new NotSupportedException("当前 Windows 图形设备不支持窗口采集。");
                    source = CreateWindowSource(id, fps, includeCursor);
                }
                else
                {
                    GdiMonitor monitor = ResolveMonitor(id);
                    ScreenRecordingRegion region = requested ?? new ScreenRecordingRegion(0, 0, monitor.Width, monitor.Height);
                    region.ValidateWithin(ToTarget(monitor));
                    source = graphicsAvailable ? new WindowsGraphicsFrameSource(monitor, region, fps, includeCursor) : new GdiFrameSource(monitor, region);
                }
            }
            try
            {
                token.ThrowIfCancellationRequested();
                BufferedScreenRecordingSession session = BufferedScreenRecordingSession.Start(source, destination, fps, encoderPreference, token, clock, encoding);
                source = null;
                return session;
            }
            finally { source?.Dispose(); }
        }, token);
    }

    private static WindowsGraphicsFrameSource CreateWindowSource(string id, int fps, bool includeCursor)
    {
        WindowsWindow window = WindowsWindowEnumerator.Resolve(id);
        WindowsWindowEnumerator.Verify(window);
        // Use the already-resolved window geometry directly (skipping a duplicate WinRT ProbeSize round-trip);
        // WindowsGraphicsFrameSource dynamically adapts to DWM frame pool resize if window borders differ.
        int width = window.Width & ~1, height = window.Height & ~1;
        if (width is < 2 or > 8192 || height is < 2 or > 8192)
            throw new InvalidDataException("窗口采集尺寸超出支持范围。");
        return new WindowsGraphicsFrameSource(window, width, height, fps, includeCursor);
    }

    private static GdiMonitor ResolveMonitor(string id)
    {
        GdiMonitor[] matches = GdiNative.Monitors().Where(monitor => monitor.Id == id).ToArray();
        if (matches.Length != 1) throw new InvalidOperationException("显示器已变化或设备名称不唯一，请刷新后重试。");
        return matches[0];
    }

    private static ScreenRecordingTarget ToTarget(GdiMonitor monitor)
        => new(monitor.Id, $"{monitor.Device} · {monitor.Width} × {monitor.Height}", monitor.Width, monitor.Height)
            { DisplayIdentity = new ScreenDisplayIdentity("HMonitor", monitor.Handle.ToInt64()) };

    private static void EnsureWindows()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("此录屏方式需要 Windows。");
    }
}
