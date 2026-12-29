namespace OpenCap.Core.Simple;

public enum DenoiseMode
{
    Auto,
    Anlmdn,
    NeuralGtcrn,
    NeuralDpdfnet,
    Off
}

public enum VadProfile
{
    MeetingRobust,
    StudioClean
}

public enum MicSpeakerMode
{
    SingleUserMe,
    MultiPersonRoom
}

public enum AsrChannelKind
{
    LocalFlagshipOffline,
    LocalStreamingWithReview,
    CloudOpenAiCompatible,
    CloudAlibabaDashScope,
    CloudVolcengineDoubao,
    CloudDeepgram
}

[Flags]
public enum AsrCapabilities
{
    None = 0,
    LiveStreaming = 1 << 0,
    LiveSentenceVad = 1 << 1,
    BatchFile = 1 << 2,
    NativeDiarization = 1 << 3,
    NativePunctuation = 1 << 4,
    NativeHotwords = 1 << 5,
    WordTimestamps = 1 << 6,
    RequiresNetwork = 1 << 7
}

public sealed class DspOptions
{
    public bool EnableAec { get; set; } = true;
    public bool EnableWebRtcAgc2 { get; set; } = true;
    public bool EnableHighPassFilter { get; set; } = true;
    public DenoiseMode LiveDenoiseMode { get; set; } = DenoiseMode.Auto;
    public DenoiseMode FileDenoiseMode { get; set; } = DenoiseMode.Anlmdn;
    public bool EnableAutoClarityEq { get; set; } = true;
    public bool EnableLoudnorm { get; set; } = true;
    public float NeuralAttenuationLimitDb { get; set; } = 12f;
    public VadProfile VadProfile { get; set; } = VadProfile.MeetingRobust;
    public bool PreferTenVad { get; set; } = true;
    public string LocalPluginLibraryPath { get; set; } = "";
}

public sealed class AsrChannelProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string DisplayName { get; set; } = "本地旗舰 (FireRedASR2 / SenseVoice)";
    public AsrChannelKind Kind { get; set; } = AsrChannelKind.LocalFlagshipOffline;
    public string ModelId { get; set; } = "";
    public string EndpointUrl { get; set; } = "";
    public string CredentialKeyId { get; set; } = "";
    public string AppId { get; set; } = "";
    public string ResourceId { get; set; } = "volc.bigasr.sauc.duration";
    public string Language { get; set; } = "auto";
    public bool EnableDiarization { get; set; } = true;
    public bool EnableNeuralDenoise { get; set; } = true;
    public bool FallbackToLocalOnError { get; set; } = true;
}

public enum TermMode
{
    HintOnly,
    Exact,
    Contextual
}

public sealed class GlossaryEntry
{
    public string Wrong { get; set; } = "";
    public string Correct { get; set; } = "";
    public TermMode Mode { get; set; } = TermMode.Exact;
    public float Weight { get; set; } = 1.0f;
    public List<string> Aliases { get; set; } = [];
}

/// <summary>Scene/project/attendee-scoped correction dictionary and hotword profile.</summary>
public sealed class TermProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Name { get; set; } = "通用会议";
    public string Description { get; set; } = "";
    public string Hotwords { get; set; } = "";
    public List<GlossaryEntry> Entries { get; set; } = [];
}

public sealed class DualTrackManifest
{
    public long AnchorUnixMs { get; set; }
    public long SystemOffsetMs { get; set; }
    public long MicOffsetMs { get; set; }
    public MicSpeakerMode MicSpeakerMode { get; set; } = MicSpeakerMode.SingleUserMe;
    public bool HasSystemTrack { get; set; }
    public bool HasMicTrack { get; set; }
    public string SystemTrackFile { get; set; } = "tracks/system.m4a";
    public string MicTrackFile { get; set; } = "tracks/microphone.m4a";
    public string AudioFilterApplied { get; set; } = "";
}

public sealed class TranscriptCorrectionSnapshot
{
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string Model { get; set; } = "";
    public int ChangedCount { get; set; }
    public List<SimpleSegment> OriginalSegments { get; set; } = [];
}

public sealed record ModelCatalogSnapshot(
    int OfflineCount,
    int OnlineCount,
    int SpeakerCount,
    int PunctuationCount,
    int DenoiserCount,
    int VadCount,
    string RecommendedOfflineName,
    string RecommendedOnlineName,
    DateTimeOffset RefreshedAt)
{
    public static ModelCatalogSnapshot Empty { get; } = new(0, 0, 0, 0, 0, 0, "未安装", "未安装", DateTimeOffset.MinValue);
    public int TotalInstalled => OfflineCount + OnlineCount + SpeakerCount + PunctuationCount + DenoiserCount + VadCount;
}
