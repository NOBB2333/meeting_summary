using OpenCap.Core.Simple;
using SherpaOnnx;

namespace OpenCap.Speech;

public sealed record VadSelection(
    VadModelConfig Config,
    string EngineName,
    string ModelPath,
    int WindowSize,
    float Threshold,
    float MinSilenceDuration,
    float MinSpeechDuration,
    float MaxSpeechDuration,
    string VadSha256);

/// <summary>
/// Unified VAD factory supporting TEN-VAD (window 256, 16 ms hop) and Silero VAD (window 512, 32 ms hop),
/// with MeetingRobust and StudioClean sensitivity profiles.
/// </summary>
public static class VadModelFactory
{
    public const int TenVadWindowSize = 256;
    public const int SileroVadWindowSize = 512;
    public const int SampleRate = 16_000;

    public static (float Threshold, float MinSilenceDuration, float MinSpeechDuration, float MaxSpeechDuration) GetProfileParameters(VadProfile profile)
        => profile switch
        {
            VadProfile.MeetingRobust => (Threshold: 0.32f, MinSilenceDuration: 0.35f, MinSpeechDuration: 0.18f, MaxSpeechDuration: 12f),
            VadProfile.StudioClean => (Threshold: 0.45f, MinSilenceDuration: 0.40f, MinSpeechDuration: 0.22f, MaxSpeechDuration: 10f),
            _ => throw new ArgumentOutOfRangeException(nameof(profile))
        };

    /// <summary>
    /// Resolves and configures the optimal VAD model. Automatically selects <c>ten-vad.onnx</c>
    /// (or <c>ten-vad.int8.onnx</c>) when present and <paramref name="preferTenVad"/> is true,
    /// seamlessly falling back to <c>silero_vad.onnx</c> / <c>silero_vad_v5.onnx</c>.
    /// </summary>
    public static VadSelection Create(
        string? modelDirectory,
        VadProfile profile = VadProfile.MeetingRobust,
        bool preferTenVad = true,
        string? auxiliaryModelRoot = null,
        CancellationToken cancellationToken = default)
    {
        (float threshold, float minSilence, float minSpeech, float maxSpeech) = GetProfileParameters(profile);

        string? tenPath = preferTenVad
            ? AuxiliaryModelCatalog.FindTenVadPath(modelDirectory)
                ?? (auxiliaryModelRoot is not null ? AuxiliaryModelCatalog.FindTenVadPath(auxiliaryModelRoot) : null)
            : null;

        if (!string.IsNullOrEmpty(tenPath) && File.Exists(tenPath))
        {
            AuxiliaryModelCatalog.VerifyKnownTenVadIfPinned(tenPath, cancellationToken);
            var config = new VadModelConfig();
            config.TenVad.Model = tenPath;
            config.TenVad.Threshold = threshold;
            config.TenVad.MinSilenceDuration = minSilence;
            config.TenVad.MinSpeechDuration = minSpeech;
            config.TenVad.MaxSpeechDuration = maxSpeech;
            config.TenVad.WindowSize = TenVadWindowSize;
            config.SileroVad.Model = "";
            config.SampleRate = SampleRate;
            config.NumThreads = 1;
            config.Provider = "cpu";

            string sha = Path.GetFileName(tenPath).Equals(AuxiliaryModelCatalog.TenVadInt8FileName, StringComparison.OrdinalIgnoreCase)
                ? "880c072f188efa169ea028b2159d1b3a438e153d080b87eac31b74ecad511e61"
                : AuxiliaryModelCatalog.TenVadSha256;

            return new VadSelection(
                config, "ten_vad", tenPath, TenVadWindowSize,
                threshold, minSilence, minSpeech, maxSpeech, sha);
        }

        string? sileroPath = ResolveSileroPath(modelDirectory, auxiliaryModelRoot);
        if (string.IsNullOrEmpty(sileroPath) || !File.Exists(sileroPath))
            throw new FileNotFoundException("未找到可用的 VAD 模型（ten-vad.onnx 或 silero_vad.onnx）。");

        var sileroConfig = new VadModelConfig();
        sileroConfig.SileroVad.Model = sileroPath;
        sileroConfig.SileroVad.Threshold = threshold;
        sileroConfig.SileroVad.MinSilenceDuration = minSilence;
        sileroConfig.SileroVad.MinSpeechDuration = minSpeech;
        sileroConfig.SileroVad.MaxSpeechDuration = maxSpeech;
        sileroConfig.SileroVad.WindowSize = SileroVadWindowSize;
        sileroConfig.TenVad.Model = "";
        sileroConfig.SampleRate = SampleRate;
        sileroConfig.NumThreads = 1;
        sileroConfig.Provider = "cpu";

        return new VadSelection(
            sileroConfig, "silero_vad", sileroPath, SileroVadWindowSize,
            threshold, minSilence, minSpeech, maxSpeech, OfflineModelValidation.VadSha256);
    }

    public static VoiceActivityDetector CreateDetector(VadSelection selection, float bufferSizeSeconds = 30f)
    {
        ArgumentNullException.ThrowIfNull(selection);
        return new VoiceActivityDetector(selection.Config, bufferSizeSeconds);
    }

    private static string? ResolveSileroPath(string? modelDirectory, string? auxiliaryModelRoot)
    {
        if (!string.IsNullOrWhiteSpace(modelDirectory))
        {
            string local = Path.Combine(Path.GetFullPath(modelDirectory), "silero_vad.onnx");
            if (File.Exists(local)) return local;
            string localV5 = Path.Combine(Path.GetFullPath(modelDirectory), "silero_vad_v5.onnx");
            if (File.Exists(localV5)) return localV5;
        }
        return AuxiliaryModelCatalog.FindSileroVadPath(modelDirectory)
            ?? (auxiliaryModelRoot is not null ? AuxiliaryModelCatalog.FindSileroVadPath(auxiliaryModelRoot) : null);
    }
}
