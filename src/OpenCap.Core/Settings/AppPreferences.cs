using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCap.Core.Settings;

public sealed class AppPreferences
{
    public int SchemaVersion { get; set; } = 1;
    public string Theme { get; set; } = "light";
    public bool ReduceMotion { get; set; }
    public string LibraryPath { get; set; } = "";
    public string LibraryGrouping { get; set; } = "month";
    public bool LibraryCompact { get; set; }
    public double PlaybackVolume { get; set; } = 1;
    public bool PlaybackMediaOnRight { get; set; }
    public string OfflineModelDirectory { get; set; } = "";
    public string VideoEncoderPreference { get; set; } = "automatic";
    public int RecordingFrameRate { get; set; } = 15;
    public string RecordingVideoCodec { get; set; } = "h264";
    public string? RecordingVideoEncoderName { get; set; }
    public bool RecordingPreferH264 { get; set; }
    public int? RecordingVideoQuality { get; set; }
    public int? RecordingVideoMaxBitRateKbps { get; set; }
    public int? RecordingVideoGopSeconds { get; set; }
    public bool RecordingFastSoftware { get; set; }
    public bool RecordingAdaptive { get; set; } = true;
    public bool RecordingSystemAudio { get; set; }
    public float SystemAudioGain { get; set; } = 1;
    public bool RecordingMicrophone { get; set; }
    public int RecordingAudioChannels { get; set; } = 2;
    public int RecordingAudioBitRateKbps { get; set; } = 96;
    public bool RecordingExcludeApp { get; set; } = !OperatingSystem.IsLinux();
    public bool RecordingCursor { get; set; } = true;
    public bool ShowRecordingPreview { get; set; } = true;
    public bool ShowFloatingControls { get; set; }
    public bool SaveSeparateRecordingAudio { get; set; }
    public string HotkeyRecord { get; set; } = "Ctrl+Alt+F9";
    public string HotkeyPause { get; set; } = "Ctrl+Alt+F10";
    public string? RecordingSystemDevice { get; set; }
    public string? RecordingMicrophoneDevice { get; set; }
    public bool MicrophoneDenoise { get; set; } = true;
    public bool RecordingLiveTranscription { get; set; }
    public string RecordingLiveModel { get; set; } = "auto";
    public string RecordingHotwords { get; set; } = "录屏,语音转录,会议纪要,实时字幕";
    public bool RecordingLiveReview { get; set; }
    public string RecordingReviewModel { get; set; } = "sensevoice";
    public string RecordingReviewLanguage { get; set; } = "auto";
    public bool RecordingReviewPunctuation { get; set; }
    public long RecordingReviewQuotaBytes { get; set; } = 2L * 1024 * 1024 * 1024;
    public string AiProtocol { get; set; } = "openai";
    public string AiBaseUrl { get; set; } = "";
    public string AiModel { get; set; } = "";
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = true)]
[JsonSerializable(typeof(AppPreferences))]
public partial class AppPreferencesJsonContext : JsonSerializerContext;
