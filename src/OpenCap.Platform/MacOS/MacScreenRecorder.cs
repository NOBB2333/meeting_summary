using System.Globalization;
using OpenCap.Core.Recording;

namespace OpenCap.Platform.MacOS;

/// <summary>
/// ScreenCaptureKit screen, window, and region recorder for macOS sharing the <c>macos-mach</c> host clock.
/// </summary>
public sealed class MacScreenRecorder :
    IScreenRecorder,
    IScreenPreviewRecorder,
    ISharedClockScreenRecorder,
    IApplicationCaptureExclusion,
    ICursorCaptureControl,
    IRestartableScreenRecorder,
    IVideoEncodingControl
{
    private readonly VideoEncodingState _encoding = new();
    private int _includeCursor = 1;
    private int _excludeApplication = 1;

    public VideoEncodingOptions VideoEncoding { get => _encoding.Value; set => _encoding.Value = value; }
    public string? SharedClockDomain => OperatingSystem.IsMacOS() ? "macos-mach" : null;
    public long SharedClockNowMicroseconds()
    {
        MacNativeBridge.EnsureMacOS();
        return MacNativeBridge.HostNowMicroseconds();
    }

    public bool HasPermission => OperatingSystem.IsMacOS() && MacNativeBridge.HasScreenPermission();
    public bool SupportsWindows => OperatingSystem.IsMacOS();
    public bool SupportsRegions => OperatingSystem.IsMacOS();
    public bool SupportsSynchronizedRecording => OperatingSystem.IsMacOS();
    public bool SupportsEncoderSelection => true;
    public string CaptureNotice => "使用 macOS ScreenCaptureKit 采集显示器、窗口或自定义区域，与系统声音/麦克风共享 mach 单调时钟。";

    public bool IncludeCursor
    {
        get => Volatile.Read(ref _includeCursor) != 0;
        set => Volatile.Write(ref _includeCursor, value ? 1 : 0);
    }

    public bool ExcludeApplication
    {
        get => Volatile.Read(ref _excludeApplication) != 0;
        set => Volatile.Write(ref _excludeApplication, value ? 1 : 0);
    }

    public bool RequestPermission()
    {
        if (!OperatingSystem.IsMacOS()) return false;
        return MacNativeBridge.RequestScreenPermission();
    }

    public Task<IReadOnlyList<ScreenRecordingTarget>> GetDisplaysAsync(CancellationToken cancellationToken = default)
        => Task.Run<IReadOnlyList<ScreenRecordingTarget>>(() =>
        {
            MacNativeBridge.EnsureMacOS();
            cancellationToken.ThrowIfCancellationRequested();
            MacSourcesResponseDto response = MacNativeBridge.ListSources();
            return (response.Displays ?? [])
                .Select(d => new ScreenRecordingTarget(d.Id, d.Label, d.Width, d.Height)
                {
                    DisplayIdentity = new ScreenDisplayIdentity("CGDirectDisplayID", d.DisplayId)
                })
                .ToArray();
        }, cancellationToken);

    public Task<IReadOnlyList<ScreenRecordingTarget>> GetWindowsAsync(CancellationToken cancellationToken = default)
        => Task.Run<IReadOnlyList<ScreenRecordingTarget>>(() =>
        {
            MacNativeBridge.EnsureMacOS();
            cancellationToken.ThrowIfCancellationRequested();
            MacSourcesResponseDto response = MacNativeBridge.ListSources();
            return (response.Windows ?? [])
                .Select(w => new ScreenRecordingTarget(w.Id, w.Label, w.Width, w.Height))
                .OrderBy(t => t.Label, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
        }, cancellationToken);

    public IScreenPreviewSession StartPreview(string targetId, ScreenRecordingRegion? region = null)
    {
        MacNativeBridge.EnsureMacOS();
        ArgumentException.ThrowIfNullOrWhiteSpace(targetId);
        bool cursor = IncludeCursor;
        bool excludeApp = ExcludeApplication;
        // GPU-scale idle preview frames directly in ScreenCaptureKit (<= 960x540) to cut memory bandwidth 12x.
        return BufferedScreenPreviewSession.Start(
            () => CreateFrameSource(targetId, 5, region, cursor, excludeApp, maxWidth: 960, maxHeight: 540),
            fps: 5);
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

    public Task<IScreenRecordingSession> StartWithSharedClockAsync(string targetId, string destination, int framesPerSecond,
        ScreenRecordingRegion? region, VideoEncoderPreference encoderPreference, SharedRecordingClock clock,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clock);
        if (clock.Domain != SharedClockDomain)
            throw new ArgumentException("屏幕采集时钟域不匹配。", nameof(clock));
        return StartCoreAsync(targetId, destination, framesPerSecond, region, encoderPreference, cancellationToken, clock);
    }

    private Task<IScreenRecordingSession> StartCoreAsync(
        string targetId,
        string destination,
        int framesPerSecond,
        ScreenRecordingRegion? region,
        VideoEncoderPreference encoderPreference,
        CancellationToken cancellationToken,
        SharedRecordingClock? sharedClock = null)
    {
        bool cursor = IncludeCursor;
        bool excludeApp = ExcludeApplication;
        VideoEncodingOptions encoding = VideoEncoding;

        return Task.Run<IScreenRecordingSession>(() =>
        {
            MacNativeBridge.EnsureMacOS();
            ArgumentException.ThrowIfNullOrWhiteSpace(targetId);
            if (framesPerSecond is < 1 or > 60)
                throw new ArgumentOutOfRangeException(nameof(framesPerSecond));
            cancellationToken.ThrowIfCancellationRequested();

            sharedClock ??= new SharedRecordingClock("macos-mach", MacNativeBridge.HostNowMicroseconds);
            MacScreenFrameSource? source = CreateFrameSource(targetId, framesPerSecond, region, cursor, excludeApp, encoding.MaxWidth, encoding.MaxHeight);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                BufferedScreenRecordingSession session = BufferedScreenRecordingSession.Start(
                    source, destination, framesPerSecond, encoderPreference, cancellationToken, sharedClock, encoding);
                source = null;
                return session;
            }
            finally
            {
                source?.Dispose();
            }
        }, cancellationToken);
    }

    private static MacScreenFrameSource CreateFrameSource(
        string targetId,
        int fps,
        ScreenRecordingRegion? region,
        bool cursor,
        bool excludeApp,
        int? maxWidth = null,
        int? maxHeight = null)
    {
        MacSourcesResponseDto sources = MacNativeBridge.ListSources();

        if (targetId.StartsWith("mac-window:", StringComparison.Ordinal))
        {
            if (region is not null)
                throw new NotSupportedException("区域录制请选择显示器。");
            uint wid = ParseNumericId(targetId, "mac-window:");
            MacWindowDto window = (sources.Windows ?? []).FirstOrDefault(w => w.WindowId == wid)
                ?? throw new IOException("所选窗口已关闭或不可用，请刷新后重试。");
            (int outW, int outH) = VideoEncodingOptions.FitWithin(window.Width, window.Height, maxWidth, maxHeight);
            var options = new MacVideoStartOptionsDto
            {
                WindowId = wid,
                Fps = fps,
                Cursor = cursor,
                ExcludeApp = excludeApp,
                OutputWidth = outW,
                OutputHeight = outH
            };
            return new MacScreenFrameSource(options, outW, outH);
        }

        MacDisplayDto display;
        if (targetId.StartsWith("mac-display:", StringComparison.Ordinal))
        {
            uint did = ParseNumericId(targetId, "mac-display:");
            display = (sources.Displays ?? []).FirstOrDefault(d => d.DisplayId == did)
                ?? throw new IOException("所选显示器已变化，请刷新后重试。");
        }
        else
        {
            display = (sources.Displays ?? []).FirstOrDefault(d => d.Id == targetId)
                ?? (sources.Displays ?? []).FirstOrDefault()
                ?? throw new IOException("没有可用的 macOS 显示器。");
        }

        int width = display.Width;
        int height = display.Height;
        int[]? regionArray = null;
        if (region is not null)
        {
            var target = new ScreenRecordingTarget(display.Id, display.Label, display.Width, display.Height);
            region.ValidateWithin(target);
            width = region.Width;
            height = region.Height;
            regionArray = [region.X, region.Y, region.Width, region.Height];
        }

        (int scaledW, int scaledH) = VideoEncodingOptions.FitWithin(width, height, maxWidth, maxHeight);
        var displayOptions = new MacVideoStartOptionsDto
        {
            DisplayId = display.DisplayId,
            Region = regionArray,
            Fps = fps,
            Cursor = cursor,
            ExcludeApp = excludeApp,
            OutputWidth = scaledW,
            OutputHeight = scaledH
        };
        return new MacScreenFrameSource(displayOptions, scaledW, scaledH);
    }

    internal static uint ParseNumericId(string targetId, string prefix)
    {
        string raw = targetId[prefix.Length..];
        if (!uint.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint value))
            throw new InvalidDataException($"无效的 macOS 录制目标标识：{targetId}");
        return value;
    }
}
