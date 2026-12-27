namespace OpenCap.Core.Recording;

public enum VideoEncoderPreference { Automatic, SoftwareOnly, HardwareOnly }

/// <summary>A transient platform monitor identity used to match a display to an on-screen selector.</summary>
public sealed record ScreenDisplayIdentity(string HandleKind, long Handle);

public sealed record ScreenRecordingTarget(string Id, string Label, int Width, int Height)
{
    // Native handles are valid only while this display topology is unchanged; they are not persisted.
    public ScreenDisplayIdentity? DisplayIdentity { get; init; }
}
public sealed record ScreenRecordingRegion(int X, int Y, int Width, int Height)
{
    public void ValidateWithin(ScreenRecordingTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (X < 0 || Y < 0 || Width < 2 || Height < 2 || Width % 2 != 0 || Height % 2 != 0
            || (long)X + Width > target.Width || (long)Y + Height > target.Height)
            throw new ArgumentException("区域须位于所选显示器内，宽高至少为 2 且为偶数像素。");
    }
}

/// <summary>Result of an explicitly requested screen-only recording; no audio or transcript is implied.</summary>
public sealed record ScreenRecordingResult(bool Saved, string? Path, string PartialPath, long CapturedFrames,
    long EncodedFrames, long DroppedFrames, long DurationMicroseconds, string? Message, bool RequiresApplicationRestart = false,
    long? HostOriginMicroseconds = null, bool HasPause = false, bool IncludesAudio = false,
    string? EncoderName = null, bool? HardwareEncoding = null, bool EncoderFellBack = false,
    string? PauseTimelineId = null, IReadOnlyList<ScreenBlackoutInterval>? BlackoutIntervals = null,
    long? UnclosedBlackoutStartMicroseconds = null);

public sealed class RecordingStartException(string message, Exception innerException, bool requiresApplicationRestart)
    : InvalidOperationException(message, innerException)
{
    public bool RequiresApplicationRestart { get; } = requiresApplicationRestart;
}

public interface IScreenRecordingSession
{
    string PartialPath { get; }
    bool CanPause => false;
    bool IsPaused => false;
    bool CanCancelFinalization => false;
    Task<ScreenRecordingResult> Completion { get; }
    Task<ScreenRecordingResult> StopAsync();
    /// <summary>Stops only this video segment without stopping a shared recording clock used by active audio tracks.</summary>
    Task<ScreenRecordingResult> StopSegmentAsync() => StopAsync();
    void Pause() => throw new NotSupportedException("当前平台不支持暂停录制。");
    void Resume() => throw new NotSupportedException("当前平台不支持继续录制。");
    void CancelFinalization() { }
}

public interface IScreenRecorder
{
    bool HasPermission { get; }
    bool SupportsWindows => false;
    bool SupportsRegions => false;
    bool SupportsSynchronizedRecording => false;
    bool SupportsEncoderSelection => false;
    string? CaptureNotice => null;
    bool RequestPermission();
    Task<IReadOnlyList<ScreenRecordingTarget>> GetDisplaysAsync(CancellationToken cancellationToken = default);
    Task<IReadOnlyList<ScreenRecordingTarget>> GetWindowsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<ScreenRecordingTarget>>([]);
    Task<IScreenRecordingSession> StartAsync(string displayId, string destination, int framesPerSecond,
        CancellationToken cancellationToken = default);
    Task<IScreenRecordingSession> StartAsync(string displayId, string destination, int framesPerSecond,
        VideoEncoderPreference encoderPreference, CancellationToken cancellationToken = default)
        => encoderPreference == VideoEncoderPreference.Automatic
            ? StartAsync(displayId, destination, framesPerSecond, cancellationToken)
            : throw new NotSupportedException("当前录屏方式不支持选择编码器。");
    Task<IScreenRecordingSession> StartRegionAsync(string displayId, string destination, int framesPerSecond,
        ScreenRecordingRegion region, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("当前平台不支持区域录制。");
    Task<IScreenRecordingSession> StartRegionAsync(string displayId, string destination, int framesPerSecond,
        ScreenRecordingRegion region, VideoEncoderPreference encoderPreference, CancellationToken cancellationToken = default)
        => encoderPreference == VideoEncoderPreference.Automatic
            ? StartRegionAsync(displayId, destination, framesPerSecond, region, cancellationToken)
            : throw new NotSupportedException("当前录屏方式不支持选择编码器。");
}

/// <summary>Capture filter for this application's windows, applied to newly created sessions.</summary>
public interface IApplicationCaptureExclusion
{
    bool ExcludeApplication { get; set; }
}

/// <summary>Controls cursor inclusion for newly created screen capture sessions.</summary>
public interface ICursorCaptureControl
{
    bool IncludeCursor { get; set; }
}

public sealed record RecordingRemuxResult(long VideoPackets, bool DamagedTail, long? DecodedFrames = null);

public interface IRecordingFragmentRemuxer
{
    RecordingRemuxResult Remux(Stream source, Stream destination, CancellationToken cancellationToken = default);
}

public interface IAudioRecordingFinalizer
{
    long Remux(Stream source, Stream destination, CancellationToken cancellationToken = default);
}

public sealed record RecordingRecoveryResult(string Path, long Packets, bool IsAudio, bool DamagedTail, string? DurabilityWarning,
    bool? CaptureIncomplete = null, string? IncompleteAudioEvidencePath = null);
public sealed record RecordingStageDiscovery(IReadOnlyList<string> Paths, bool LimitReached);

public sealed class RecordingRecoveryException(string message, string partialPath, bool cancelled, Exception innerException)
    : IOException(message, innerException)
{
    public string PartialPath { get; } = partialPath;
    public bool Cancelled { get; } = cancelled;
}
