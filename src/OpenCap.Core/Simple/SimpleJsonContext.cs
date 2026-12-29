using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCap.Core.Simple;

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(AiProfile))]
[JsonSerializable(typeof(List<AiProfile>))]
[JsonSerializable(typeof(DspOptions))]
[JsonSerializable(typeof(AsrChannelProfile))]
[JsonSerializable(typeof(List<AsrChannelProfile>))]
[JsonSerializable(typeof(GlossaryEntry))]
[JsonSerializable(typeof(List<GlossaryEntry>))]
[JsonSerializable(typeof(TermProfile))]
[JsonSerializable(typeof(List<TermProfile>))]
[JsonSerializable(typeof(DualTrackManifest))]
[JsonSerializable(typeof(ActiveRecordingState))]
[JsonSerializable(typeof(ActiveTrackFragment))]
[JsonSerializable(typeof(List<ActiveTrackFragment>))]
[JsonSerializable(typeof(TranscriptCorrectionSnapshot))]
[JsonSerializable(typeof(MeetingMeta))]
[JsonSerializable(typeof(SimpleSegment))]
[JsonSerializable(typeof(List<SimpleSegment>))]
[JsonSerializable(typeof(SimpleSegment[]))]
[JsonSerializable(typeof(VoiceprintProfile))]
[JsonSerializable(typeof(List<VoiceprintProfile>))]
[JsonSerializable(typeof(UpdateManifest))]
[JsonSerializable(typeof(UpdateAsset))]
[JsonSerializable(typeof(GitHubReleaseDto))]
[JsonSerializable(typeof(List<GitHubReleaseDto>))]
[JsonSerializable(typeof(GitHubReleaseAssetDto))]
public partial class SimpleJsonContext : JsonSerializerContext
{
    public static SimpleJsonContext Utf8 { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters =
        {
            new JsonStringEnumConverter<DenoiseMode>(),
            new JsonStringEnumConverter<VadProfile>(),
            new JsonStringEnumConverter<MicSpeakerMode>(),
            new JsonStringEnumConverter<AsrChannelKind>(),
            new JsonStringEnumConverter<TermMode>()
        },
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    /// <summary>Single-line UTF-8 context for append-only NDJSON (transcript.jsonl).</summary>
    public static SimpleJsonContext Compact { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters =
        {
            new JsonStringEnumConverter<DenoiseMode>(),
            new JsonStringEnumConverter<VadProfile>(),
            new JsonStringEnumConverter<MicSpeakerMode>(),
            new JsonStringEnumConverter<AsrChannelKind>(),
            new JsonStringEnumConverter<TermMode>()
        },
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}
