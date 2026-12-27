using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace OpenCap.Media;

public sealed record MediaProbeInfo(double DurationSeconds, bool HasVideo, bool HasAudio, int Width, int Height, string FormatName);
public sealed record MediaTimeRange(long StartMs, long EndMs);

/// <summary>
/// Clean FFmpeg CLI wrapper for all post-processing (probe, waveform, audio extraction,
/// mix, mux, single-range fast cut, and Capwise-style multi-range text-based trimming).
/// Auto-discovers system PATH ffmpeg/ffprobe or bundled runtime binaries.
/// </summary>
public static class FfmpegCli
{
    public static string? FindFfmpeg() => FindTool("ffmpeg.exe", "ffmpeg");
    public static string? FindFfprobe() => FindTool("ffprobe.exe", "ffprobe");

    public static bool IsAvailable => FindFfmpeg() is not null;

    public static async Task<MediaProbeInfo> ProbeAsync(string path, CancellationToken ct = default)
    {
        string ffprobe = FindFfprobe() ?? throw new InvalidOperationException("未找到 ffprobe，请确认 FFmpeg 已安装或在 PATH 中。");
        string json = await RunCaptureAsync(ffprobe,
            ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", path], ct);

        using JsonDocument doc = JsonDocument.Parse(json);
        double duration = 0;
        string formatName = "";
        if (doc.RootElement.TryGetProperty("format", out JsonElement fmt))
        {
            if (fmt.TryGetProperty("duration", out JsonElement d) && double.TryParse(d.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                duration = dv;
            if (fmt.TryGetProperty("format_name", out JsonElement fn))
                formatName = fn.GetString() ?? "";
        }
        bool hasVideo = false, hasAudio = false;
        int w = 0, h = 0;
        if (doc.RootElement.TryGetProperty("streams", out JsonElement streams))
        {
            foreach (JsonElement s in streams.EnumerateArray())
            {
                string type = s.TryGetProperty("codec_type", out JsonElement ctEl) ? ctEl.GetString() ?? "" : "";
                if (type == "video")
                {
                    hasVideo = true;
                    if (s.TryGetProperty("width", out JsonElement we)) w = we.GetInt32();
                    if (s.TryGetProperty("height", out JsonElement he)) h = he.GetInt32();
                }
                else if (type == "audio") hasAudio = true;
            }
        }
        return new MediaProbeInfo(duration, hasVideo, hasAudio, w, h, formatName);
    }

    public static async Task<float[]> ExtractWaveformAsync(string path, int barCount = 120, CancellationToken ct = default)
    {
        string ffmpeg = FindFfmpeg() ?? throw new InvalidOperationException("未找到 ffmpeg。");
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
        foreach (string a in new[] { "-v", "error", "-i", path, "-ac", "1", "-ar", "4000", "-f", "f32le", "pipe:1" })
            proc.StartInfo.ArgumentList.Add(a);
        proc.Start();

        using var ms = new MemoryStream();
        await proc.StandardOutput.BaseStream.CopyToAsync(ms, ct);
        await proc.WaitForExitAsync(ct);

        byte[] raw = ms.ToArray();
        int sampleCount = raw.Length / 4;
        if (sampleCount == 0) return [];
        int bars = Math.Clamp(barCount, 16, 400);
        int perBar = Math.Max(1, sampleCount / bars);
        float[] peaks = new float[bars];
        float maxPeak = 0.001f;
        for (int i = 0; i < bars; i++)
        {
            int start = i * perBar;
            int end = Math.Min(sampleCount, start + perBar);
            float peak = 0;
            for (int j = start; j < end; j++)
            {
                float sample = Math.Abs(BitConverter.ToSingle(raw, j * 4));
                if (sample > peak) peak = sample;
            }
            peaks[i] = peak;
            if (peak > maxPeak) maxPeak = peak;
        }
        for (int i = 0; i < peaks.Length; i++) peaks[i] /= maxPeak;
        return peaks;
    }

    public static Task ExtractAudioAsync(string inputPath, string outputM4a, CancellationToken ct = default)
        => RunAsync(["-y", "-i", inputPath, "-vn", "-c:a", "aac", "-b:a", "128k", outputM4a], ct);

    public static Task MixAudioAsync(string pathA, string pathB, string outputM4a, int offsetMs = 0, CancellationToken ct = default)
    {
        string filter = offsetMs >= 0
            ? $"[1:a]adelay={offsetMs}|{offsetMs}[b];[0:a][b]amix=inputs=2:duration=longest:dropout_transition=0:normalize=0[out]"
            : $"[0:a]adelay={-offsetMs}|{-offsetMs}[a];[a][1:a]amix=inputs=2:duration=longest:dropout_transition=0:normalize=0[out]";
        return RunAsync(["-y", "-i", pathA, "-i", pathB, "-filter_complex", filter, "-map", "[out]", "-c:a", "aac", "-b:a", "128k", outputM4a], ct);
    }

    public static Task MuxVideoAudioAsync(string videoPath, string audioPath, string outputMp4, CancellationToken ct = default)
        => RunAsync(["-y", "-i", videoPath, "-i", audioPath, "-c:v", "copy", "-c:a", "aac", "-b:a", "128k", "-shortest", outputMp4], ct);

    /// <summary>Creates a clean black-slate MP4 segment from an audio-only chunk so it can concat with video chunks seamlessly.</summary>
    public static Task PadAudioToVideoAsync(string audioPath, string outputMp4, int width = 1280, int height = 720, int fps = 15, CancellationToken ct = default)
    {
        int evenW = Math.Max(2, width / 2 * 2);
        int evenH = Math.Max(2, height / 2 * 2);
        return RunAsync(
        [
            "-y", "-f", "lavfi", "-i", $"color=c=0x0c1018:s={evenW}x{evenH}:r={Math.Clamp(fps, 5, 30)}",
            "-i", audioPath, "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "128k", "-shortest", outputMp4
        ], ct);
    }

    /// <summary>
    /// Simple, reliable FFmpeg concatenation for both multi-segment hot-switched recordings and user clip splicing.
    /// Automatically normalizes resolution/fps/audio via filter_complex concat when inputs differ.
    /// </summary>
    public static async Task ConcatMediaAsync(IReadOnlyList<string> inputPaths, string outputPath, CancellationToken ct = default)
    {
        var valid = inputPaths.Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p)).ToList();
        if (valid.Count == 0) throw new InvalidOperationException("没有可拼接的媒体文件。");
        if (valid.Count == 1)
        {
            if (!string.Equals(Path.GetFullPath(valid[0]), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
                File.Copy(valid[0], outputPath, overwrite: true);
            return;
        }

        // Probe every input to decide video+audio vs audio-only concat
        var probes = new List<MediaProbeInfo>(valid.Count);
        foreach (string p in valid) probes.Add(await ProbeAsync(p, ct));
        bool anyVideo = probes.Any(p => p.HasVideo);
        bool audioOut = outputPath.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase)
            || outputPath.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase)
            || outputPath.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)
            || !anyVideo;

        var args = new List<string> { "-y" };
        foreach (string p in valid) { args.Add("-i"); args.Add(p); }

        var sb = new StringBuilder();
        var concatInputs = new StringBuilder();
        int targetW = probes.Where(p => p.HasVideo && p.Width > 0).Select(p => p.Width).DefaultIfEmpty(1280).Max();
        int targetH = probes.Where(p => p.HasVideo && p.Height > 0).Select(p => p.Height).DefaultIfEmpty(720).Max();
        targetW = Math.Clamp(targetW / 2 * 2, 320, 1920);
        targetH = Math.Clamp(targetH / 2 * 2, 240, 1080);

        for (int i = 0; i < valid.Count; i++)
        {
            MediaProbeInfo info = probes[i];
            if (!audioOut)
            {
                if (info.HasVideo)
                {
                    sb.AppendLine($"[{i}:v]scale={targetW}:{targetH}:force_original_aspect_ratio=decrease,pad={targetW}:{targetH}:(ow-iw)/2:(oh-ih)/2:color=0x0c1018,setsar=1,fps=15,format=yuv420p[v{i}];");
                }
                else
                {
                    string dur = Math.Max(0.2, info.DurationSeconds).ToString("F3", CultureInfo.InvariantCulture);
                    sb.AppendLine($"color=c=0x0c1018:s={targetW}x{targetH}:r=15:d={dur},format=yuv420p[v{i}];");
                }
                concatInputs.Append($"[v{i}]");
            }
            if (info.HasAudio)
            {
                sb.AppendLine($"[{i}:a]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo[a{i}];");
            }
            else
            {
                string dur = Math.Max(0.2, info.DurationSeconds).ToString("F3", CultureInfo.InvariantCulture);
                sb.AppendLine($"anullsrc=r=48000:cl=stereo,atrim=0:{dur}[a{i}];");
            }
            concatInputs.Append($"[a{i}]");
        }

        if (audioOut)
        {
            sb.AppendLine($"{concatInputs}concat=n={valid.Count}:v=0:a=1[outa]");
            string scriptFile = Path.Combine(Path.GetTempPath(), $"opencap-concat-{Guid.NewGuid():N}.txt");
            await File.WriteAllTextAsync(scriptFile, sb.ToString(), ct);
            try
            {
                args.AddRange(["-/filter_complex", scriptFile, "-map", "[outa]", "-c:a", "aac", "-b:a", "128k", outputPath]);
                await RunAsync(args, ct);
            }
            finally { try { File.Delete(scriptFile); } catch { } }
        }
        else
        {
            sb.AppendLine($"{concatInputs}concat=n={valid.Count}:v=1:a=1[outv][outa]");
            string scriptFile = Path.Combine(Path.GetTempPath(), $"opencap-concat-{Guid.NewGuid():N}.txt");
            await File.WriteAllTextAsync(scriptFile, sb.ToString(), ct);
            try
            {
                args.AddRange(["-/filter_complex", scriptFile, "-map", "[outv]", "-map", "[outa]",
                    "-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-c:a", "aac", "-b:a", "128k", outputPath]);
                await RunAsync(args, ct);
            }
            finally { try { File.Delete(scriptFile); } catch { } }
        }
    }

    /// <summary>Fast single-range cut (optional stream copy).</summary>
    public static Task TrimSingleRangeAsync(string inputPath, string outputPath, long startMs, long endMs, bool fastCopy = false, CancellationToken ct = default)
    {
        string ss = FormatSec(startMs);
        string to = FormatSec(endMs);
        if (fastCopy)
            return RunAsync(["-y", "-ss", ss, "-to", to, "-i", inputPath, "-c", "copy", outputPath], ct);
        return RunAsync(["-y", "-ss", ss, "-to", to, "-i", inputPath, "-c:v", "libx264", "-preset", "veryfast", "-crf", "23", "-c:a", "aac", "-b:a", "128k", outputPath], ct);
    }

    /// <summary>
    /// Capwise-style text-based edit: keeps only the specified time ranges and stitches them seamlessly via ffmpeg.
    /// Automatically chooses audio-only or audio+video filter graph based on probe info.
    /// </summary>
    public static async Task TrimKeepRangesAsync(string inputPath, string outputPath, IReadOnlyList<MediaTimeRange> keepRanges, CancellationToken ct = default)
    {
        List<MediaTimeRange> merged = MergeRanges(keepRanges);
        if (merged.Count == 0)
            throw new InvalidOperationException("没有可保留的时间片段。");

        MediaProbeInfo info = await ProbeAsync(inputPath, ct);
        if (merged.Count == 1)
        {
            await TrimSingleRangeAsync(inputPath, outputPath, merged[0].StartMs, merged[0].EndMs, fastCopy: false, ct);
            return;
        }

        // Write a filter_complex script file to handle dozens/hundreds of kept segments cleanly without hitting Windows cmd line limits.
        var sb = new StringBuilder();
        var concatInputs = new StringBuilder();
        for (int i = 0; i < merged.Count; i++)
        {
            string s = FormatSec(merged[i].StartMs);
            string e = FormatSec(merged[i].EndMs);
            if (info.HasVideo)
            {
                sb.AppendLine($"[0:v]trim=start={s}:end={e},setpts=PTS-STARTPTS[v{i}];");
                concatInputs.Append($"[v{i}]");
            }
            if (info.HasAudio)
            {
                sb.AppendLine($"[0:a]atrim=start={s}:end={e},asetpts=PTS-STARTPTS[a{i}];");
                concatInputs.Append($"[a{i}]");
            }
        }
        int vFlag = info.HasVideo ? 1 : 0;
        int aFlag = info.HasAudio ? 1 : 0;
        string outLabels = (info.HasVideo ? "[outv]" : "") + (info.HasAudio ? "[outa]" : "");
        sb.AppendLine($"{concatInputs}concat=n={merged.Count}:v={vFlag}:a={aFlag}{outLabels}");

        string scriptFile = Path.Combine(Path.GetTempPath(), $"opencap-trim-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(scriptFile, sb.ToString(), ct);
        try
        {
            var args = new List<string> { "-y", "-i", inputPath, "-/filter_complex", scriptFile };
            if (info.HasVideo) args.AddRange(["-map", "[outv]", "-c:v", "libx264", "-preset", "veryfast", "-crf", "23"]);
            if (info.HasAudio) args.AddRange(["-map", "[outa]", "-c:a", "aac", "-b:a", "128k"]);
            args.Add(outputPath);
            await RunAsync(args, ct);
        }
        finally
        {
            try { File.Delete(scriptFile); } catch { }
        }
    }

    public static List<MediaTimeRange> MergeRanges(IReadOnlyList<MediaTimeRange> ranges)
    {
        var sorted = ranges.Where(r => r.EndMs > r.StartMs).OrderBy(r => r.StartMs).ToList();
        var merged = new List<MediaTimeRange>();
        foreach (MediaTimeRange r in sorted)
        {
            if (merged.Count == 0 || r.StartMs > merged[^1].EndMs + 150)
                merged.Add(r);
            else
                merged[^1] = merged[^1] with { EndMs = Math.Max(merged[^1].EndMs, r.EndMs) };
        }
        return merged;
    }

    private static string FormatSec(long ms) => (Math.Max(0, ms) / 1000.0).ToString("F3", CultureInfo.InvariantCulture);

    private static async Task RunAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        string ffmpeg = FindFfmpeg() ?? throw new InvalidOperationException("未找到 ffmpeg，请确认已安装或在 PATH 中。");
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        foreach (string a in args) proc.StartInfo.ArgumentList.Add(a);
        proc.Start();
        Task<string> errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        string err = await errTask;
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"FFmpeg 执行失败 ({proc.ExitCode})：{(err.Length > 400 ? err[^400..] : err)}");
    }

    private static async Task<string> RunCaptureAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = exe,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        foreach (string a in args) proc.StartInfo.ArgumentList.Add(a);
        proc.Start();
        Task<string> outTask = proc.StandardOutput.ReadToEndAsync(ct);
        Task<string> errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        string stdout = await outTask;
        string stderr = await errTask;
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"命令失败 ({proc.ExitCode})：{stderr}");
        return stdout;
    }

    private static string? FindTool(string winName, string unixName)
    {
        string target = OperatingSystem.IsWindows() ? winName : unixName;
        string baseDir = AppContext.BaseDirectory;

        string local = Path.Combine(baseDir, target);
        if (File.Exists(local)) return local;

        if (OperatingSystem.IsMacOS())
        {
            string trimmed = Path.TrimEndingDirectorySeparator(baseDir);
            DirectoryInfo? macOsDir = new DirectoryInfo(trimmed);
            DirectoryInfo? contentsDir = macOsDir.Parent;
            if (macOsDir.Name == "MacOS" && contentsDir?.Name == "Contents"
                && contentsDir.Parent?.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase) == true)
            {
                string monoBundle = Path.Combine(contentsDir.FullName, "MonoBundle", target);
                if (File.Exists(monoBundle)) return monoBundle;
            }
        }

        string currentRid = RuntimeInformation.RuntimeIdentifier;
        if (!string.IsNullOrWhiteSpace(currentRid))
        {
            string currentRuntime = Path.Combine(baseDir, "runtimes", currentRid, "native", target);
            if (File.Exists(currentRuntime)) return currentRuntime;
        }

        ReadOnlySpan<string> knownRids =
        [
            "osx-arm64",
            "osx-x64",
            "win-x64",
            "win-arm64",
            "linux-x64",
            "linux-arm64"
        ];
        foreach (string rid in knownRids)
        {
            string candidate = Path.Combine(baseDir, "runtimes", rid, "native", target);
            if (File.Exists(candidate)) return candidate;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (pathEnv is not null)
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string p = Path.Combine(dir.Trim(), target);
                if (File.Exists(p)) return p;
            }
        }

        if (OperatingSystem.IsMacOS())
        {
            string homebrew = Path.Combine("/opt/homebrew/bin", target);
            if (File.Exists(homebrew)) return homebrew;
            string usrLocal = Path.Combine("/usr/local/bin", target);
            if (File.Exists(usrLocal)) return usrLocal;
        }

        return null;
    }
}
