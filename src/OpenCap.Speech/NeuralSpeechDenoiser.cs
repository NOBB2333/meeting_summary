using OpenCap.Core.Simple;
using SherpaOnnx;

namespace OpenCap.Speech;

public sealed record ResolvedDenoiserModel(AuxiliaryModelKind Kind, string EngineName, string ModelPath);

/// <summary>
/// Factory and resolution helpers for Sherpa-ONNX 2.0.4 neural speech denoisers (GTCRN &amp; DPDFNet).
/// Gracefully returns <c>null</c> when the requested neural model is not installed yet.
/// </summary>
public static class NeuralSpeechDenoiser
{
    public static ResolvedDenoiserModel? ResolveModel(DenoiseMode mode, string? modelRoot = null, bool preferLowLatency = true)
    {
        if (mode is DenoiseMode.Off or DenoiseMode.Anlmdn)
            return null;

        if (mode == DenoiseMode.NeuralGtcrn)
            return TryResolve(AuxiliaryModelKind.GtcrnDenoiser, "gtcrn", modelRoot);

        if (mode == DenoiseMode.NeuralDpdfnet)
            return TryResolve(AuxiliaryModelKind.DpdfnetDenoiser, "dpdfnet", modelRoot);

        // DenoiseMode.Auto: prefer GTCRN for live low-latency, DPDFNet for offline batch quality.
        if (preferLowLatency)
        {
            return TryResolve(AuxiliaryModelKind.GtcrnDenoiser, "gtcrn", modelRoot)
                ?? TryResolve(AuxiliaryModelKind.DpdfnetDenoiser, "dpdfnet", modelRoot);
        }

        return TryResolve(AuxiliaryModelKind.DpdfnetDenoiser, "dpdfnet", modelRoot)
            ?? TryResolve(AuxiliaryModelKind.GtcrnDenoiser, "gtcrn", modelRoot);
    }

    internal static OfflineSpeechDenoiserModelConfig BuildModelConfig(
        ResolvedDenoiserModel resolved,
        float attenuationLimitDb,
        int numThreads)
    {
        var model = new OfflineSpeechDenoiserModelConfig
        {
            NumThreads = Math.Clamp(numThreads, 1, 4),
            Provider = "cpu",
            Debug = 0
        };

        if (resolved.Kind == AuxiliaryModelKind.GtcrnDenoiser)
        {
            model.Gtcrn.Model = resolved.ModelPath;
            model.Dpdfnet.Model = "";
        }
        else
        {
            model.Gtcrn.Model = "";
            model.Dpdfnet.Model = resolved.ModelPath;
            model.Dpdfnet.AttenuationLimitDb = Math.Clamp(attenuationLimitDb, 0f, 100f);
        }

        return model;
    }

    private static ResolvedDenoiserModel? TryResolve(AuxiliaryModelKind kind, string engineName, string? modelRoot)
    {
        string? path = AuxiliaryModelCatalog.FindDenoiserPath(kind, modelRoot);
        return string.IsNullOrEmpty(path) || !File.Exists(path)
            ? null
            : new ResolvedDenoiserModel(kind, engineName, path);
    }
}

/// <summary>
/// Streaming frame-by-frame neural speech denoiser backed by Sherpa-ONNX 2.0.4 <see cref="OnlineSpeechDenoiser"/>.
/// </summary>
public sealed class OnlineNeuralSpeechDenoiser : IDisposable
{
    private readonly OnlineSpeechDenoiser _denoiser;
    private readonly object _gate = new();
    private bool _disposed;

    private OnlineNeuralSpeechDenoiser(OnlineSpeechDenoiser denoiser, ResolvedDenoiserModel resolved)
    {
        _denoiser = denoiser;
        Kind = resolved.Kind;
        EngineName = resolved.EngineName;
        ModelPath = resolved.ModelPath;
        SampleRate = denoiser.SampleRate > 0 ? denoiser.SampleRate : 16_000;
        FrameShiftInSamples = denoiser.FrameShiftInSamples > 0 ? denoiser.FrameShiftInSamples : 256;
    }

    public AuxiliaryModelKind Kind { get; }
    public string EngineName { get; }
    public string ModelPath { get; }
    public int SampleRate { get; }
    public int FrameShiftInSamples { get; }

    /// <summary>
    /// Attempts to create a streaming neural denoiser; returns <c>null</c> gracefully if no neural model is installed
    /// or if the native model fails to initialize.
    /// </summary>
    public static OnlineNeuralSpeechDenoiser? TryCreate(
        DenoiseMode mode,
        string? modelRoot = null,
        float attenuationLimitDb = 12f,
        int numThreads = 1)
    {
        ResolvedDenoiserModel? resolved = NeuralSpeechDenoiser.ResolveModel(mode, modelRoot, preferLowLatency: true);
        if (resolved is null) return null;

        try
        {
            var config = new OnlineSpeechDenoiserConfig
            {
                Model = NeuralSpeechDenoiser.BuildModelConfig(resolved, attenuationLimitDb, numThreads)
            };
            var denoiser = new OnlineSpeechDenoiser(config);
            if (denoiser.SampleRate <= 0)
            {
                denoiser.Dispose();
                return null;
            }
            return new OnlineNeuralSpeechDenoiser(denoiser, resolved);
        }
        catch
        {
            return null;
        }
    }

    public float[] Process(ReadOnlySpan<float> monoSamples, int sampleRate = 16_000)
    {
        if (monoSamples.IsEmpty) return [];
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            float[] input = monoSamples.ToArray();
            try
            {
                DenoisedAudio output = _denoiser.Run(input, sampleRate);
                try { return output.Samples ?? []; }
                finally { output.Dispose(); }
            }
            finally { Array.Clear(input); }
        }
    }

    public float[] Flush()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            DenoisedAudio output = _denoiser.Flush();
            try { return output.Samples ?? []; }
            finally { output.Dispose(); }
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _denoiser.Reset();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _denoiser.Dispose();
        }
    }
}

/// <summary>
/// Offline batch neural speech denoiser backed by Sherpa-ONNX 2.0.4 <see cref="OfflineSpeechDenoiser"/>.
/// </summary>
public sealed class OfflineNeuralSpeechDenoiser : IDisposable
{
    private readonly OfflineSpeechDenoiser _denoiser;
    private bool _disposed;

    private OfflineNeuralSpeechDenoiser(OfflineSpeechDenoiser denoiser, ResolvedDenoiserModel resolved)
    {
        _denoiser = denoiser;
        Kind = resolved.Kind;
        EngineName = resolved.EngineName;
        ModelPath = resolved.ModelPath;
        SampleRate = denoiser.SampleRate > 0 ? denoiser.SampleRate : 16_000;
    }

    public AuxiliaryModelKind Kind { get; }
    public string EngineName { get; }
    public string ModelPath { get; }
    public int SampleRate { get; }

    /// <summary>
    /// Attempts to create an offline neural denoiser; returns <c>null</c> gracefully if the model is not downloaded yet.
    /// </summary>
    public static OfflineNeuralSpeechDenoiser? TryCreate(
        DenoiseMode mode,
        string? modelRoot = null,
        float attenuationLimitDb = 12f,
        int numThreads = 2)
    {
        ResolvedDenoiserModel? resolved = NeuralSpeechDenoiser.ResolveModel(mode, modelRoot, preferLowLatency: false);
        if (resolved is null) return null;

        try
        {
            var config = new OfflineSpeechDenoiserConfig
            {
                Model = NeuralSpeechDenoiser.BuildModelConfig(resolved, attenuationLimitDb, numThreads)
            };
            var denoiser = new OfflineSpeechDenoiser(config);
            if (denoiser.SampleRate <= 0)
            {
                denoiser.Dispose();
                return null;
            }
            return new OfflineNeuralSpeechDenoiser(denoiser, resolved);
        }
        catch
        {
            return null;
        }
    }

    public float[] Denoise(ReadOnlySpan<float> monoSamples, int sampleRate = 16_000)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (monoSamples.IsEmpty) return [];
        float[] copy = monoSamples.ToArray();
        try
        {
            DenoisedAudio result = _denoiser.Run(copy, sampleRate);
            try { return result.Samples ?? []; }
            finally { result.Dispose(); }
        }
        finally { Array.Clear(copy); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _denoiser.Dispose();
    }
}
