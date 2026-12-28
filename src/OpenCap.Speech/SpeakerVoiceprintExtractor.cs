using OpenCap.Core.Meetings;
using SherpaOnnx;

namespace OpenCap.Speech;

/// <summary>Extracts bounded embeddings only from speech with exactly one active speaker.</summary>
internal static class SpeakerVoiceprintExtractor
{
    internal static Dictionary<uint, SpeakerVoiceprint> Extract(ReadOnlySpan<float> samples, IReadOnlyList<SpeakerTurn> turns,
        IReadOnlyList<(long Start, long End)> gaps, string modelPath, string identity, int threads, CancellationToken token)
    {
        SpeakerSpeechRange[] gapRanges = gaps.Where(gap => gap.Start >= 0 && gap.End > gap.Start)
            .Select(gap => new SpeakerSpeechRange((ulong)gap.Start / 16,
                (ulong)gap.End / 16 + (gap.End % 16 == 0 ? 0UL : 1UL))).ToArray();
        IReadOnlyDictionary<uint, IReadOnlyList<SpeakerSpeechRange>> regions = SpeakerCleanSpeech.Find(turns, gapRanges, token);

        var prints = new Dictionary<uint, SpeakerVoiceprint>();
        using var extractor = new ManagedSpeakerEmbeddingExtractor(modelPath, threads);
        foreach ((uint id, IReadOnlyList<SpeakerSpeechRange> ranges) in regions)
        {
            token.ThrowIfCancellationRequested();
            float[] voice = new float[16_000 * 8];
            try
            {
                int used = 0;
                foreach (SpeakerSpeechRange region in ranges.OrderByDescending(item => item.EndMs - item.StartMs))
                {
                    if (region.EndMs - region.StartMs <= 240) continue;
                    ulong start = Math.Min((ulong)samples.Length, (region.StartMs + 120) * 16);
                    ulong end = Math.Min((ulong)samples.Length, (region.EndMs - 120) * 16);
                    if (end <= start) continue;
                    ReadOnlySpan<float> part = samples.Slice((int)start, (int)(end - start));
                    double energy = 0;
                    bool finite = true;
                    foreach (float value in part) { if (!float.IsFinite(value)) { finite = false; break; } energy += (double)value * value; }
                    if (!finite || energy / part.Length < 0.000009) continue;
                    int count = Math.Min(part.Length, voice.Length - used);
                    part[..count].CopyTo(voice.AsSpan(used));
                    used += count;
                    if (used == voice.Length) break;
                }
                if (used < 16_000 * 3) continue;
                float[]? vector = extractor.Extract(voice.AsSpan(0, used));
                if (vector is not null && SpeakerVoiceprintMath.Normalize(vector))
                    prints[id] = new SpeakerVoiceprint(identity, vector, (ulong)used / 16);
            }
            finally { Array.Clear(voice); }
        }
        return prints;
    }
}

internal interface ISpeakerEmbeddingExtractor : IDisposable
{
    float[]? Extract(ReadOnlySpan<float> samples);
}

public sealed class ManagedSpeakerEmbeddingExtractor : ISpeakerEmbeddingExtractor
{
    private readonly object _gate = new();
    private readonly SpeakerEmbeddingExtractor _extractor;
    private bool _disposed;

    public ManagedSpeakerEmbeddingExtractor(string modelPath, int threads)
    {
        if (!File.Exists(modelPath)) throw new FileNotFoundException("找不到声纹嵌入模型文件。", modelPath);
        var config = new SpeakerEmbeddingExtractorConfig();
        config.Model = modelPath;
        config.NumThreads = Math.Clamp(threads, 1, 8);
        config.Provider = "cpu";
        _extractor = new SpeakerEmbeddingExtractor(config);
        int dim = _extractor.Dim;
        if (dim is < 1 or > 4096)
        {
            _extractor.Dispose();
            throw new InvalidOperationException("无法创建声纹提取器或声纹维度无效。");
        }
    }

    public float[]? Extract(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return null;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using OnlineStream stream = _extractor.CreateStream();
            if (stream.Handle == IntPtr.Zero) throw new InvalidOperationException("无法创建声纹音频流。");
            NativeOnlineStream.AcceptWaveformSpan(stream, samples, 16_000);
            stream.InputFinished();
            if (!_extractor.IsReady(stream)) return null;
            float[] result = _extractor.Compute(stream);
            if (result.Length is < 1 or > 4096) throw new InvalidDataException("声纹维度无效。");
            return result;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _extractor.Dispose();
        }
    }
}
