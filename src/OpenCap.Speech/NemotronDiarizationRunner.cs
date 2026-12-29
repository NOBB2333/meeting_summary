using System.Diagnostics;
using OpenCap.Core.Recording;
using OpenCap.Media;

namespace OpenCap.Speech;

public sealed record NemotronDiarizationInstall(
    string LibraryPath,
    string ModelPath,
    bool HasGpuBackend = false,
    string GpuBackendName = "CPU");

public sealed record NemotronDiarizationReport(
    double AudioSeconds,
    double ElapsedSeconds,
    double RealTimeFactor,
    int DistinctSpeakers,
    int TurnCount,
    ulong TotalOverlapMs,
    int OverlapPairs,
    IReadOnlyList<OnlineSpeakerInterval> Intervals,
    string LibraryVersion,
    string ComputeBackend = "CPU");

/// <summary>
/// Opt-in silent file/stream runner for NVIDIA Nemotron-3-Diarization (Sortformer V3, 8 slots, 10 ms overlap)
/// backed by user-installed <c>nemo_speech_asr_c.dll</c> (v0.3.0) + <c>Nemotron-3-Diarization.q8_0.gguf</c>.
/// Keeps third-party native DLLs and weights outside git/release artifacts.
/// </summary>
public static class NemotronDiarizationRunner
{
    public const string NativeLibraryName = "nemo_speech_asr_c.dll";
    public const string ModelFileName = "Nemotron-3-Diarization.q8_0.gguf";

    public static NemotronDiarizationInstall? FindLocalInstall(string? modelDir = null)
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(modelDir)) roots.Add(modelDir);
        string? envDir = Environment.GetEnvironmentVariable("OPENCAP_MODEL_DIR");
        if (!string.IsNullOrWhiteSpace(envDir)) roots.Add(envDir);
        roots.Add(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OpenCap", "models"));

        foreach (string root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string nemoDir = Path.Combine(root, "diarization", "nemo");
            string modelPath = Path.Combine(nemoDir, ModelFileName);
            if (!File.Exists(modelPath)) continue;

            string? libPath = FindNativeLibrary(nemoDir, out bool hasGpu, out string backendName);
            if (libPath is not null)
                return new NemotronDiarizationInstall(libPath, modelPath, hasGpu, backendName);
        }
        return null;
    }

    internal static (bool HasGpu, string Name) DetectGpuBackend(string libraryPath)
    {
        string? dir = Path.GetDirectoryName(libraryPath);
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return (false, "CPU");
        if (File.Exists(Path.Combine(dir, "ggml-cuda.dll")) || File.Exists(Path.Combine(dir, "libggml-cuda.so")))
            return (true, "CUDA");
        if (File.Exists(Path.Combine(dir, "ggml-metal.dylib")) || File.Exists(Path.Combine(dir, "libggml-metal.dylib")))
            return (true, "Metal");
        if (File.Exists(Path.Combine(dir, "ggml-vulkan.dll")) || File.Exists(Path.Combine(dir, "libggml-vulkan.so")) || File.Exists(Path.Combine(dir, "libggml-vulkan.dylib")))
            return (true, "Vulkan");
        return (false, "CPU");
    }

    private static string? FindNativeLibrary(string nemoDir, out bool hasGpu, out string backendName)
    {
        var candidates = new List<string>();
        string direct = Path.Combine(nemoDir, NativeLibraryName);
        if (File.Exists(direct)) candidates.Add(direct);
        string binDir = Path.Combine(nemoDir, "bin");
        if (Directory.Exists(binDir))
            candidates.AddRange(Directory.EnumerateFiles(binDir, NativeLibraryName, SearchOption.AllDirectories));

        if (candidates.Count == 0)
        {
            hasGpu = false;
            backendName = "CPU";
            return null;
        }

        // Prefer GPU-accelerated builds (CUDA > Metal > Vulkan > CPU) whenever multiple runtimes exist side by side.
        var ranked = candidates
            .Select(path =>
            {
                (bool gpu, string name) = DetectGpuBackend(path);
                int score = name switch { "CUDA" => 3, "Metal" => 3, "Vulkan" => 2, _ => 0 };
                return (Path: path, HasGpu: gpu, Name: name, Score: score);
            })
            .OrderByDescending(x => x.Score)
            .First();

        hasGpu = ranked.HasGpu;
        backendName = ranked.Name;
        return ranked.Path;
    }

    public static Task<NemotronDiarizationReport> RunFileAsync(
        string mediaPath,
        NemotronDiarizationInstall install,
        int maxSeconds = 0,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
        => RunFileCoreAsync(mediaPath, install, maxSeconds, progress, cancellationToken);

    private static async Task<NemotronDiarizationReport> RunFileCoreAsync(
        string mediaPath,
        NemotronDiarizationInstall install,
        int maxSeconds,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        if (!File.Exists(mediaPath)) throw new FileNotFoundException("找不到媒体文件。", mediaPath);
        string ffmpeg = FfmpegCli.FindFfmpeg() ?? throw new InvalidOperationException("未找到 ffmpeg，无法解码音频。");

        progress?.Report("正在使用 FFmpeg 静默解码为 16 kHz 单声道…");
        float[] samples = await DecodeMono16kAsync(ffmpeg, mediaPath, maxSeconds, ct).ConfigureAwait(false);
        try
        {
            double audioSec = samples.Length / 16_000.0;
            if (samples.Length < 1600)
                throw new InvalidDataException("音频过短，无法执行 NVIDIA Nemotron-3-Diarization 说话人分离。");

            progress?.Report($"正在校验并加载 NVIDIA Nemotron-3-Diarization（{audioSec:F0}s 音频，16 kHz 直通）…");
            var sw = Stopwatch.StartNew();
            using var backend = new OnlineSpeakerNemoBackend(install.LibraryPath, install.ModelPath, ct, sampleRate: 16_000);
            const int chunkSamples = 16_000; // 1 s chunks
            long lastReportMs = -500;
            for (int offset = 0; offset < samples.Length; offset += chunkSamples)
            {
                ct.ThrowIfCancellationRequested();
                int take = Math.Min(chunkSamples, samples.Length - offset);
                backend.Push(samples.AsSpan(offset, take), 16_000);
                long nowMs = sw.ElapsedMilliseconds;
                int processed = Math.Min(samples.Length, offset + take);
                if (nowMs - lastReportMs >= 250 || processed >= samples.Length)
                {
                    lastReportMs = nowMs;
                    double doneSec = processed / 16_000.0;
                    int pct = audioSec > 0 ? Math.Clamp((int)Math.Round(doneSec * 100.0 / audioSec), 0, 100) : 0;
                    progress?.Report($"NVIDIA Nemotron-3-Diarization 分析中：{doneSec:F0}s / {audioSec:F0}s（{pct}%）");
                }
            }

            OnlineSpeakerSnapshot snap = backend.Snapshot(samples.Length, finish: true, sw.ElapsedMilliseconds, 0, 0);
            sw.Stop();
            (ulong overlapMs, int overlapPairs) = ComputeOverlapStats(snap.Intervals);
            int distinct = snap.Intervals.Select(i => i.Slot).Distinct().Count();
            double elapsedSec = sw.Elapsed.TotalSeconds;
            double rtf = audioSec > 0 ? elapsedSec / audioSec : 0;

            return new NemotronDiarizationReport(
                audioSec,
                elapsedSec,
                rtf,
                distinct,
                snap.Intervals.Count,
                overlapMs,
                overlapPairs,
                snap.Intervals,
                backend.LibraryVersion,
                backend.ComputeBackend);
        }
        finally
        {
            Array.Clear(samples);
        }
    }

    public static (ulong TotalOverlapMs, int OverlapPairs) ComputeOverlapStats(IReadOnlyList<OnlineSpeakerInterval> intervals)
    {
        if (intervals.Count < 2) return (0, 0);
        int pairs = 0;
        var overlapSpans = new List<(ulong Start, ulong End)>();
        for (int i = 0; i < intervals.Count; i++)
        {
            OnlineSpeakerInterval a = intervals[i];
            for (int j = i + 1; j < intervals.Count; j++)
            {
                OnlineSpeakerInterval b = intervals[j];
                if (b.StartMs >= a.EndMs) break;
                if (a.Slot == b.Slot) continue;
                ulong s = Math.Max(a.StartMs, b.StartMs);
                ulong e = Math.Min(a.EndMs, b.EndMs);
                if (e > s)
                {
                    pairs++;
                    overlapSpans.Add((s, e));
                }
            }
        }
        if (overlapSpans.Count == 0) return (0, 0);
        overlapSpans.Sort(static (x, y) => x.Start.CompareTo(y.Start));
        ulong total = 0;
        ulong curS = overlapSpans[0].Start;
        ulong curE = overlapSpans[0].End;
        for (int i = 1; i < overlapSpans.Count; i++)
        {
            if (overlapSpans[i].Start <= curE) curE = Math.Max(curE, overlapSpans[i].End);
            else { total += curE - curS; curS = overlapSpans[i].Start; curE = overlapSpans[i].End; }
        }
        total += curE - curS;
        return (total, pairs);
    }

    internal static async Task<float[]> DecodeMono16kAsync(string ffmpeg, string path, int maxSeconds, CancellationToken ct)
    {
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
        proc.StartInfo.ArgumentList.Add("-v");
        proc.StartInfo.ArgumentList.Add("error");
        if (maxSeconds > 0)
        {
            proc.StartInfo.ArgumentList.Add("-t");
            proc.StartInfo.ArgumentList.Add(maxSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        foreach (string a in new[] { "-i", path, "-vn", "-ac", "1", "-ar", "16000", "-f", "f32le", "pipe:1" })
            proc.StartInfo.ArgumentList.Add(a);

        try
        {
            proc.Start();
            using var ms = new MemoryStream();
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.StandardOutput.BaseStream.CopyToAsync(ms, ct).ConfigureAwait(false);
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            string err = await stderrTask.ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"FFmpeg 解码失败：{err}");

            byte[] raw = ms.ToArray();
            int count = raw.Length / 4;
            float[] samples = new float[count];
            Buffer.BlockCopy(raw, 0, samples, 0, count * 4);
            return samples;
        }
        catch
        {
            try { if (!proc.HasExited) { proc.Kill(entireProcessTree: true); await proc.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } } catch { }
            throw;
        }
    }
}
