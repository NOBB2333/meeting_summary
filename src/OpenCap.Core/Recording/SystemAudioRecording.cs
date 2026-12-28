using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCap.Core.Recording;

public readonly record struct AudioGapRange(long StartSample, long EndSample);
public readonly record struct AudioInputLevel(float Rms, float Peak);
public readonly record struct RecordingInputLevels(AudioInputLevel SystemAudio, AudioInputLevel Microphone);

/// <summary>Streams live audio input levels without creating a recording file.</summary>
public interface IAudioLevelMonitorSession : IDisposable
{
    AudioInputLevel InputLevel { get; }
    string? Error => null;
}

public interface IAudioLevelMonitor
{
    IAudioLevelMonitorSession StartLevelMonitor(string? deviceId = null);
    /// <summary>
    /// Starts live 48 kHz stereo metering AND forwards audio frames to <paramref name="observer"/>
    /// with ZERO disk writes or media files (used for standalone Listen-Only live subtitles).
    /// </summary>
    IAudioLevelMonitorSession StartLevelMonitor(string? deviceId, IRecordedAudioObserver? observer)
        => StartLevelMonitor(deviceId);
}

public interface IDefaultAudioDeviceNameProvider
{
    Task<string?> GetDefaultDeviceNameAsync(CancellationToken cancellationToken = default);
}

/// <summary>Independent input levels for a recording that may combine several sources.</summary>
public interface IRecordingInputLevelSource
{
    RecordingInputLevels InputLevels { get; }
}

public sealed record AudioRecordingResult(bool Saved, string? Path, string FragmentPath, string? RecoveryPartialPath, string? MetadataPath,
    long CapturedFrames, long OutputFrames, long DroppedFrames, long GapFrames, long GapCount, long OverlapFrames,
    IReadOnlyList<AudioGapRange> Gaps, bool GapListTruncated, bool RequiresApplicationRestart, string? Message,
    long? StartedUnixMs = null, long? FinishedUnixMs = null, long? HostOriginMicroseconds = null, bool HasPause = false,
    bool UpstreamContinuityKnown = false, string? PauseTimelineId = null);

public sealed class AudioCaptureMetadata
{
    public int SchemaVersion { get; set; } = 1;
    public string MediaSha256 { get; set; } = "";
    public long MediaSizeBytes { get; set; }
    public string Source { get; set; } = "system";
    public int InputSampleRate { get; set; } = 48_000;
    public int InputChannels { get; set; } = 2;
    public int SampleRate { get; set; } = 48_000;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? EncodingChannels { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? RequestedBitRateKbps { get; set; }
    public long CapturedFrames { get; set; }
    public long OutputFrames { get; set; }
    public long DroppedFrames { get; set; }
    public long GapFrames { get; set; }
    public long GapCount { get; set; }
    public long OverlapFrames { get; set; }
    public bool GapListTruncated { get; set; }
    public bool UpstreamContinuityKnown { get; set; } = true;
    public AudioGapRange[] Gaps { get; set; } = [];
    /// <summary>Input frames actually conditioned, excluding gaps; null means unknown or not a microphone route.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? MicrophoneDenoisedFrames { get; set; }
    /// <summary>Smallest gain observed on queued system-audio blocks, not a per-sample history.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? SystemGainMinimum { get; set; }
    /// <summary>Largest gain observed on queued system-audio blocks, not a per-sample history.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? SystemGainMaximum { get; set; }
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = true)]
[JsonSerializable(typeof(AudioCaptureMetadata))]
public partial class AudioCaptureJsonContext : JsonSerializerContext;

public interface IAudioRecordingSession
{
    string FragmentPath { get; }
    AudioInputLevel InputLevel => default;
    bool CanPause => false;
    bool IsPaused => false;
    Task<AudioRecordingResult> Completion { get; }
    Task<AudioRecordingResult> StopAsync();
    /// <summary>Stops only this audio segment without stopping a shared recording clock used by other active tracks.</summary>
    Task<AudioRecordingResult> StopSegmentAsync() => StopAsync();
    void CancelFinalization();
    void ResetInputLevel() { }
    void Pause() => throw new NotSupportedException("当前平台不支持暂停录音。");
    void Resume() => throw new NotSupportedException("当前平台不支持继续录音。");
}

public interface ISystemAudioRecorder
{
    bool HasPermission { get; }
    bool SupportsSynchronizedRecording => false;
    string SourceDisplayName => "系统音频";
    bool PermissionIsProvisional => false;
    string? CaptureNotice => null;
    bool RequestPermission();
    Task<IAudioRecordingSession> StartAsync(string destination, CancellationToken cancellationToken = default);
}

/// <summary>Changes the system route's gain for subsequently captured packets.</summary>
public interface ISystemAudioGainControl
{
    float SystemAudioGain { get; set; }
}

public sealed class SystemAudioGainState
{
    private float _value = 1;
    public float Value
    {
        get => Volatile.Read(ref _value);
        set { Validate(value); Volatile.Write(ref _value, value); }
    }

    public static void Validate(float value)
    {
        if (!float.IsFinite(value) || value is < 1 or > 3)
            throw new ArgumentOutOfRangeException(nameof(value), "系统声音增益必须在 100%–300% 之间。");
    }
}

/// <summary>Receives the recorded 48 kHz stereo timeline. Callbacks must return promptly.</summary>
public interface IRecordedAudioObserver
{
    void OnSamples(ReadOnlySpan<float> interleaved, long startSample);
    void OnGap(long startSample, int frames);
    void OnCompleted(long endSample, Exception? error);
}

/// <summary>Optional zero-roundtrip fast path for observers that directly consume 16 kHz mono PCM.</summary>
public interface IMono16kAudioObserver
{
    void OnMono16kSamples(ReadOnlySpan<float> mono16k, long startSample16k);
}

public interface IRealtimeAudioRecorder
{
    Task<IAudioRecordingSession> StartAsync(string destination, IRecordedAudioObserver observer,
        CancellationToken cancellationToken = default);
}

/// <summary>Controls microphone conditioning for active and subsequent recordings.</summary>
public interface IMicrophoneDenoiseControl
{
    bool MicrophoneDenoiseEnabled { get; set; }
}

public interface IMicrophoneRecorder
{
    bool IsSupported { get; }
    bool SupportsSynchronizedRecording => false;
    string SourceDisplayName => "麦克风";
    string AudioSourceId => "microphone";
    bool PermissionIsProvisional => false;
    string? CaptureNotice => null;
    bool RequiresScreenPermission => true;
    bool HasScreenPermission { get; }
    bool HasMicrophonePermission { get; }
    bool RequestScreenPermission();
    Task<bool> RequestMicrophonePermissionAsync();
    Task<IAudioRecordingSession> StartAsync(string destination, CancellationToken cancellationToken = default);
}
