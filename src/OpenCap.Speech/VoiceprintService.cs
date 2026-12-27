using System.Diagnostics;
using OpenCap.Core.Simple;
using OpenCap.Media;

namespace OpenCap.Speech;

/// <summary>
/// Extracts L2-normalized CAM++ / ERes2Net speaker embeddings from live microphone PCM,
/// standalone audio/video clips, or specific time ranges of a recorded meeting.
/// </summary>
public static class VoiceprintService
{
    private const int SampleRate16k = 16_000;
    private const int MinSamples = SampleRate16k * 12 / 10; // >= 1.2s speech
    private const int MaxSamples = SampleRate16k * 12;      // up to 12s clean speech

    public static float[] ExtractFromMono16k(ReadOnlySpan<float> mono16k, InstalledSpeakerModels model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (mono16k.Length < MinSamples)
            throw new InvalidDataException("有效人声不足 1.2 秒，请多说几秒再录入声纹。");

        string embPath = Path.Combine(model.Directory, model.EmbeddingFileName);
        if (!File.Exists(embPath))
            throw new FileNotFoundException("找不到声纹嵌入模型：" + model.EmbeddingFileName, embPath);

        int len = Math.Min(mono16k.Length, MaxSamples);
        ReadOnlySpan<float> slice = mono16k[..len];

        double energy = 0;
        foreach (float v in slice)
        {
            if (!float.IsFinite(v)) throw new InvalidDataException("音频包含无效采样。");
            energy += (double)v * v;
        }
        if (energy / slice.Length < 0.000012)
            throw new InvalidDataException("音量过低或为静音，请靠近麦克风清晰朗读 3–5 秒。");

        using var extractor = new ManagedSpeakerEmbeddingExtractor(embPath, Math.Clamp(Environment.ProcessorCount, 1, 2));
        float[] vec = extractor.Extract(slice) ?? throw new InvalidDataException("声纹模型未能提取出有效特征向量。");
        if (!VoiceprintLibrary.Normalize(vec))
            throw new InvalidDataException("提取出的声纹特征向量无效。");
        return vec;
    }

    public static float[] ExtractFromStereo48k(ReadOnlySpan<float> interleaved48k, InstalledSpeakerModels model)
    {
        int frames = interleaved48k.Length / 2;
        if (frames < 48_000)
            throw new InvalidDataException("录音时长不足 1 秒，请至少朗读 3 秒。");

        using var resampler = new StreamingPcmResampler(48_000, 2, SampleRate16k, 1);
        float[] mono = new float[resampler.GetOutputCapacity(frames) + 256];
        int produced = resampler.Convert(interleaved48k[..(frames * 2)], mono);
        produced += resampler.Flush(mono.AsSpan(produced));
        try
        {
            return ExtractFromMono16k(mono.AsSpan(0, produced), model);
        }
        finally
        {
            Array.Clear(mono);
        }
    }

    public static Task<float[]> ExtractFromMediaAsync(
        string mediaPath,
        InstalledSpeakerModels model,
        IReadOnlyList<(long StartMs, long EndMs)>? ranges = null,
        CancellationToken cancellationToken = default)
        => Task.Run(() =>
        {
            if (!File.Exists(mediaPath))
                throw new FileNotFoundException("找不到媒体文件。", mediaPath);

            float[] allSamples = DecodeMono16k(mediaPath, cancellationToken);
            try
            {
                if (allSamples.Length < MinSamples)
                    throw new InvalidDataException("媒体音频过短，无法提取声纹。");

                if (ranges is null || ranges.Count == 0)
                    return ExtractFromMono16k(allSamples, model);

                // Concatenate up to 12 s of the longest clean utterances spoken by this speaker
                float[] collected = new float[MaxSamples];
                int used = 0;
                foreach ((long sMs, long eMs) in ranges.OrderByDescending(r => r.EndMs - r.StartMs))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    long durMs = eMs - sMs;
                    if (durMs < 400) continue;
                    int trimMs = durMs > 1000 ? 80 : 0;
                    long startIdx = Math.Clamp((sMs + trimMs) * 16, 0, allSamples.Length);
                    long endIdx = Math.Clamp((eMs - trimMs) * 16, startIdx, allSamples.Length);
                    int take = (int)Math.Min(endIdx - startIdx, collected.Length - used);
                    if (take <= 0) continue;
                    Array.Copy(allSamples, startIdx, collected, used, take);
                    used += take;
                    if (used >= collected.Length) break;
                }

                try
                {
                    if (used < MinSamples)
                        throw new InvalidDataException("该说话人在本场会议中的有效发言不足 1.2 秒，无法可靠录入音色库。");
                    return ExtractFromMono16k(collected.AsSpan(0, used), model);
                }
                finally
                {
                    Array.Clear(collected);
                }
            }
            finally
            {
                Array.Clear(allSamples);
            }
        }, cancellationToken);

    private static float[] DecodeMono16k(string path, CancellationToken ct)
    {
        string ffmpeg = FfmpegCli.FindFfmpeg() ?? throw new InvalidOperationException("未找到 ffmpeg，无法解码音频提取声纹。");
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        foreach (string a in new[] { "-v", "error", "-i", path, "-vn", "-ac", "1", "-ar", "16000", "-f", "f32le", "pipe:1" })
            proc.StartInfo.ArgumentList.Add(a);
        proc.Start();

        using var ms = new MemoryStream();
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(ct);
        proc.StandardOutput.BaseStream.CopyTo(ms);
        proc.WaitForExit();
        string err = stderrTask.GetAwaiter().GetResult();
        ct.ThrowIfCancellationRequested();
        if (proc.ExitCode != 0)
            throw new InvalidOperationException("FFmpeg 解码音频失败：" + err);

        byte[] raw = ms.ToArray();
        float[] samples = new float[raw.Length / sizeof(float)];
        Buffer.BlockCopy(raw, 0, samples, 0, samples.Length * sizeof(float));
        return samples;
    }
}
