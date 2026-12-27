namespace OpenCap.Core.Plugins;

[Flags]
public enum AudioPluginCapability
{
    None = 0,
    Denoise16kMono = 1 << 0,
    AcousticEchoCancel = 1 << 1,
    SpeechQualityScore = 1 << 2,
    SilkDecode = 1 << 3,
    BandwidthExtension = 1 << 4
}

/// <summary>
/// Opt-in, NativeAOT-safe local audio enhancement plugin contract.
/// OpenCap never bundles proprietary third-party client DLLs/dylibs; users may
/// explicitly point local plugin slots to user-provided libraries on their own machine.
/// </summary>
public interface IAudioEnhancementPlugin : IDisposable
{
    string Id { get; }
    string DisplayName { get; }
    bool IsLocalOnly { get; }
    AudioPluginCapability Capabilities { get; }
    int SampleRate { get; }
    int LatencySamples { get; }
    void ProcessBlock(ReadOnlySpan<float> input, Span<float> output);
    void Reset();
}

public sealed record ExternalAsrSegment(long StartMs, long EndMs, string Text, string? SpeakerId = null);

public sealed record ExternalAsrOptions(string Language = "auto", string Hotwords = "", bool EnableDiarization = false);

/// <summary>
/// Opt-in external/local ASR provider slot. Any provider that uploads audio MUST declare
/// <see cref="UploadsAudioToCloud"/> = true so the UI enforces explicit privacy consent.
/// </summary>
public interface IExternalAsrProvider : IDisposable
{
    string Id { get; }
    string DisplayName { get; }
    bool UploadsAudioToCloud { get; }
    bool SupportsDiarization { get; }
    Task<IReadOnlyList<ExternalAsrSegment>> TranscribeFileAsync(string mediaPath, ExternalAsrOptions options, CancellationToken ct = default);
}
