using System.Diagnostics;
using System.Text.Json;
using OpenCap.Core.Meetings;
using OpenCap.Core.Simple;
using OpenCap.Media;

namespace OpenCap.Speech;

/// <summary>
/// Clean, direct offline speaker diarization runner for OpenCap.
/// Decodes media to 16 kHz mono f32le via FFmpeg CLI and runs official Sherpa-ONNX 2.0.4
/// <see cref="SherpaOnnx.OfflineSpeakerDiarization"/> with real progress callback support.
/// Supports both track-aware system-only diarization (leaving Mic segments attributed to "我")
/// and legacy single-file diarization for imported media.
/// </summary>
public static class SimpleSpeakerRunner
{
    public sealed record SpeakerSegmentTurn(long StartMs, long EndMs, uint SpeakerId, string? ResolvedName = null);

    public static Task<List<SpeakerSegmentTurn>> RunAsync(
        string mediaPath,
        InstalledSpeakerModels models,
        int speakerCount = 0,
        float threshold = 0.55f,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<VoiceprintProfile>? knownProfiles = null)
        => Task.Run(() => Run(mediaPath, models, speakerCount, threshold, progress, cancellationToken, knownProfiles), cancellationToken);

    /// <summary>
    /// Runs speaker diarization on the meeting's isolated system audio track (<c>tracks/system.m4a</c>)
    /// OR on the full mixed recording when <paramref name="includeAllTracks"/> is true (for multi-speaker mic recordings!).
    /// Automatically matches speaker clusters against <paramref name="knownProfiles"/> (音色库) when provided.
    /// </summary>
    public static Task<List<SpeakerSegmentTurn>> RunOnSystemTrackAsync(
        string meetingFolderPath,
        InstalledSpeakerModels models,
        IList<SimpleSegment>? segments = null,
        string localUserName = "我",
        int speakerCount = 0,
        float threshold = 0.55f,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default,
        IReadOnlyList<VoiceprintProfile>? knownProfiles = null,
        bool includeAllTracks = false)
        => Task.Run(() =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(meetingFolderPath);
            ArgumentNullException.ThrowIfNull(models);

            string folder = Path.GetFullPath(meetingFolderPath);
            DualTrackManifest? manifest = TryLoadManifest(folder);
            long systemOffsetMs = manifest?.SystemOffsetMs ?? 0;

            string? systemTrackPath = includeAllTracks ? null : ResolveSystemTrackPath(folder, manifest);
            if (systemTrackPath is null)
            {
                string? fallbackMedia = FindFallbackMedia(folder);
                if (fallbackMedia is null)
                    throw new FileNotFoundException("未找到会议系统音轨或媒体文件。", folder);

                progress?.Report(includeAllTracks
                    ? "正在对全音轨（含麦克风多人）执行声纹分人与音色库匹配…"
                    : "未检测到独立系统音轨，将对主媒体文件执行说话人分析…");
                List<SpeakerSegmentTurn> fallbackTurns = Run(fallbackMedia, models, speakerCount, threshold, progress, cancellationToken, knownProfiles);
                if (segments is not null)
                    ApplyToSegments(segments, fallbackTurns);
                return fallbackTurns;
            }

            progress?.Report("正在仅对远端系统音轨执行说话人聚类与音色库匹配（保留麦克风本人身份）…");
            List<SpeakerSegmentTurn> rawTurns = Run(systemTrackPath, models, speakerCount, threshold, progress, cancellationToken, knownProfiles);
            List<SpeakerSegmentTurn> alignedTurns = systemOffsetMs == 0
                ? rawTurns
                : rawTurns.Select(t => new SpeakerSegmentTurn(
                    Math.Max(0, t.StartMs + systemOffsetMs),
                    Math.Max(0, t.EndMs + systemOffsetMs),
                    t.SpeakerId,
                    t.ResolvedName)).ToList();

            if (segments is not null)
                ApplyToTrackSegments(segments, alignedTurns, localUserName);

            return alignedTurns;
        }, cancellationToken);

    private static List<SpeakerSegmentTurn> Run(
        string mediaPath,
        InstalledSpeakerModels models,
        int speakerCount,
        float threshold,
        IProgress<string>? progress,
        CancellationToken ct,
        IReadOnlyList<VoiceprintProfile>? knownProfiles = null)
    {
        if (!File.Exists(mediaPath)) throw new FileNotFoundException("找不到媒体文件。", mediaPath);
        string ffmpeg = FfmpegCli.FindFfmpeg() ?? throw new InvalidOperationException("未找到 ffmpeg，无法解码音频进行说话人分析。");
        string segPath = Path.Combine(models.Directory, "model.int8.onnx");
        string embPath = Path.Combine(models.Directory, models.EmbeddingFileName);
        if (!File.Exists(segPath) || !File.Exists(embPath))
            throw new FileNotFoundException("说话人模型文件不完整，请在「设置与模型」重新下载。");

        progress?.Report("正在使用 FFmpeg 解码为 16 kHz 单声道…");
        float[] samples = DecodeMono16k(ffmpeg, mediaPath, ct);
        try
        {
            if (samples.Length < 1600)
                throw new InvalidDataException("音频过短，无法分析说话人。");

            progress?.Report($"本地 CPU 正在分析说话人（音频 {samples.Length / 960_000.0:F1} 分钟）…");
            int threads = Math.Clamp(Environment.ProcessorCount, 1, 4);
            using var diarizer = new ManagedOfflineSpeakerDiarizer(
                segPath, embPath, threads,
                Math.Clamp(speakerCount, 0, 20),
                Math.Clamp(threshold, 0.1f, 1f));
            SpeakerTurn[] turns = diarizer.ProcessArray(samples, ct, progress);

            Dictionary<uint, string>? nameMap = null;
            if (knownProfiles is { Count: > 0 } && turns.Length > 0)
            {
                progress?.Report($"正在将说话人声纹与音色库（{knownProfiles.Count} 人）进行匹配…");
                nameMap = MatchClustersAgainstVoiceprints(samples, turns, embPath, threads, knownProfiles, ct);
            }

            return turns.Select(t =>
            {
                string? matchedName = nameMap is not null && nameMap.TryGetValue(t.Speaker, out string? n) ? n : null;
                return new SpeakerSegmentTurn((long)t.StartMs, (long)t.EndMs, t.Speaker, matchedName);
            }).ToList();
        }
        finally
        {
            Array.Clear(samples);
        }
    }

    private static Dictionary<uint, string> MatchClustersAgainstVoiceprints(
        float[] samples,
        SpeakerTurn[] turns,
        string embPath,
        int threads,
        IReadOnlyList<VoiceprintProfile> knownProfiles,
        CancellationToken ct)
    {
        var map = new Dictionary<uint, string>();
        try
        {
            using var extractor = new ManagedSpeakerEmbeddingExtractor(embPath, threads);
            var bySpeaker = turns.GroupBy(t => t.Speaker).ToList();
            var candidates = new List<(uint SpeakerId, string Name, float Sim)>();

            foreach (var grp in bySpeaker)
            {
                ct.ThrowIfCancellationRequested();
                float[] buf = new float[16_000 * 10];
                int used = 0;
                foreach (SpeakerTurn t in grp.OrderByDescending(x => x.EndMs - x.StartMs))
                {
                    if (t.EndMs - t.StartMs < 350) continue;
                    int s = (int)Math.Clamp((long)t.StartMs * 16, 0, samples.Length);
                    int e = (int)Math.Clamp((long)t.EndMs * 16, s, samples.Length);
                    int take = Math.Min(e - s, buf.Length - used);
                    if (take <= 0) continue;
                    Array.Copy(samples, s, buf, used, take);
                    used += take;
                    if (used >= buf.Length) break;
                }
                try
                {
                    if (used < 16_000) continue;
                    float[]? vec = extractor.Extract(buf.AsSpan(0, used));
                    if (vec is null || !VoiceprintLibrary.Normalize(vec)) continue;
                    (VoiceprintProfile? prof, float sim) = VoiceprintLibrary.MatchAgainst(knownProfiles, vec, threshold: 0.48f);
                    if (prof is not null && !string.IsNullOrWhiteSpace(prof.Name))
                        candidates.Add((grp.Key, prof.Name, sim));
                }
                finally { Array.Clear(buf); }
            }

            // 1) Greedy highest-similarity 1-to-1 assignment so distinct clusters first claim their best match.
            var claimedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in candidates.OrderByDescending(x => x.Sim))
            {
                if (!map.ContainsKey(c.SpeakerId) && claimedNames.Add(c.Name))
                    map[c.SpeakerId] = c.Name;
            }

            // 2) Secondary strong-match merge: if diarization split one enrolled speaker into multiple clusters
            //    (e.g., 4 attendees -> 8 voices), fold any remaining cluster with very high similarity (>= 0.60).
            foreach (var c in candidates.OrderByDescending(x => x.Sim))
            {
                if (!map.ContainsKey(c.SpeakerId) && c.Sim >= 0.60f)
                    map[c.SpeakerId] = c.Name;
            }
        }
        catch { /* Best-effort voiceprint name lookup */ }
        return map;
    }

    /// <summary>Assigns each transcript segment the speaker with maximum temporal overlap.</summary>
    public static void ApplyToSegments(IList<SimpleSegment> segments, IReadOnlyList<SpeakerSegmentTurn> turns)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(turns);
        var nameBySpeaker = turns
            .Where(t => !string.IsNullOrWhiteSpace(t.ResolvedName))
            .GroupBy(t => t.SpeakerId)
            .ToDictionary(g => g.Key, g => g.First().ResolvedName!);

        foreach (SimpleSegment seg in segments)
        {
            if (FindBestSpeaker(seg, turns) is { } best)
                seg.Speaker = nameBySpeaker.TryGetValue(best, out string? name) ? name : $"说话人 {best}";
        }
    }

    /// <summary>
    /// Attributes microphone segments to <paramref name="localUserName"/> (e.g., "我") and
    /// attributes system/remote segments by maximum overlap against <paramref name="systemTurns"/>.
    /// </summary>
    public static void ApplyToTrackSegments(
        IList<SimpleSegment> segments,
        IReadOnlyList<SpeakerSegmentTurn> systemTurns,
        string localUserName = "我")
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(systemTurns);
        string resolvedLocal = string.IsNullOrWhiteSpace(localUserName) ? "我" : localUserName.Trim();
        var nameBySpeaker = systemTurns
            .Where(t => !string.IsNullOrWhiteSpace(t.ResolvedName))
            .GroupBy(t => t.SpeakerId)
            .ToDictionary(g => g.Key, g => g.First().ResolvedName!);

        foreach (SimpleSegment seg in segments)
        {
            if (IsMicrophoneSegment(seg, resolvedLocal))
            {
                seg.Speaker = resolvedLocal;
                continue;
            }

            if (FindBestSpeaker(seg, systemTurns) is { } best)
                seg.Speaker = nameBySpeaker.TryGetValue(best, out string? name) ? name : $"说话人 {best}";
        }
    }

    private static bool IsMicrophoneSegment(SimpleSegment seg, string localUserName)
    {
        if (!string.IsNullOrEmpty(seg.Id)
            && (seg.Id.StartsWith("mic", StringComparison.OrdinalIgnoreCase)
                || seg.Id.Contains(":mic", StringComparison.OrdinalIgnoreCase)))
            return true;

        if (!string.IsNullOrWhiteSpace(seg.Speaker))
        {
            string s = seg.Speaker.Trim();
            if (string.Equals(s, localUserName, StringComparison.Ordinal)
                || string.Equals(s, "我", StringComparison.Ordinal)
                || s.StartsWith("麦·", StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static uint? FindBestSpeaker(SimpleSegment seg, IReadOnlyList<SpeakerSegmentTurn> turns)
    {
        long sStart = seg.StartMs;
        long sEnd = seg.EndMs > seg.StartMs ? seg.EndMs : seg.StartMs + 2000;
        var overlap = new Dictionary<uint, long>();
        foreach (SpeakerSegmentTurn t in turns)
        {
            if (t.EndMs <= sStart) continue;
            if (t.StartMs >= sEnd) break;
            long dur = Math.Min(sEnd, t.EndMs) - Math.Max(sStart, t.StartMs);
            if (dur > 0) overlap[t.SpeakerId] = overlap.GetValueOrDefault(t.SpeakerId) + dur;
        }
        return overlap.Count > 0 ? overlap.MaxBy(kv => kv.Value).Key : null;
    }

    private static DualTrackManifest? TryLoadManifest(string meetingFolder)
    {
        string path = Path.Combine(meetingFolder, "tracks", "tracks.json");
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize(File.ReadAllText(path), SimpleJsonContext.Utf8.DualTrackManifest); }
        catch { return null; }
    }

    private static string? ResolveSystemTrackPath(string meetingFolder, DualTrackManifest? manifest)
    {
        if (manifest is { HasSystemTrack: true } && !string.IsNullOrWhiteSpace(manifest.SystemTrackFile))
        {
            string fromManifest = Path.Combine(meetingFolder, manifest.SystemTrackFile.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(fromManifest) && new FileInfo(fromManifest).Length > 0)
                return fromManifest;
        }

        string nested = Path.Combine(meetingFolder, "tracks", "system.m4a");
        if (File.Exists(nested) && new FileInfo(nested).Length > 0) return nested;

        string flat = Path.Combine(meetingFolder, "system.m4a");
        if (File.Exists(flat) && new FileInfo(flat).Length > 0) return flat;

        return null;
    }

    private static string? FindFallbackMedia(string meetingFolder)
    {
        foreach (string pattern in new[] { "recording.*", "*.mp4", "*.m4a", "*.wav", "*.mp3", "*.mkv" })
        {
            string? found = Directory.EnumerateFiles(meetingFolder, pattern).FirstOrDefault();
            if (found is not null) return found;
        }
        return null;
    }

    private static float[] DecodeMono16k(string ffmpeg, string path, CancellationToken ct)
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
            throw new InvalidOperationException($"FFmpeg 解码失败：{err}");

        byte[] raw = ms.ToArray();
        int count = raw.Length / 4;
        float[] samples = new float[count];
        Buffer.BlockCopy(raw, 0, samples, 0, count * 4);
        return samples;
    }
}
