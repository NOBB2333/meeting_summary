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
    public sealed record NemotronMeetingResult(List<SpeakerSegmentTurn> Turns, int OverlapPairs, ulong TotalOverlapMs, double RealTimeFactor);

    /// <summary>
    /// Runs opt-in local NVIDIA Nemotron-3-Diarization (Sortformer V3, 8 slots, overlap-aware)
    /// against the meeting's isolated dual tracks (or fallback mixed recording).
    /// </summary>
    public static async Task<NemotronMeetingResult> RunNemotronOnMeetingAsync(
        string meetingFolderPath,
        NemotronDiarizationInstall install,
        IList<SimpleSegment>? segments = null,
        string localUserName = "我",
        bool includeAllTracks = false,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(meetingFolderPath);
        ArgumentNullException.ThrowIfNull(install);

        string folder = Path.GetFullPath(meetingFolderPath);
        DualTrackManifest? manifest = TryLoadManifest(folder);
        long systemOffsetMs = manifest?.SystemOffsetMs ?? 0;
        long micOffsetMs = manifest?.MicOffsetMs ?? 0;
        bool multiPersonMic = includeAllTracks || manifest?.MicSpeakerMode == MicSpeakerMode.MultiPersonRoom;

        string? systemTrackPath = ResolveTrackPath(folder, manifest?.HasSystemTrack == true ? manifest.SystemTrackFile : null, "tracks/system.m4a", "system.m4a");
        string? micTrackPath = ResolveTrackPath(folder, manifest?.HasMicTrack == true ? manifest.MicTrackFile : null, "tracks/microphone.m4a", "microphone.m4a");

        if (systemTrackPath is not null)
        {
            bool dual = multiPersonMic && micTrackPath is not null;
            IProgress<string>? sysProg = PrefixProgress(progress, dual ? "音轨 1/2（系统声音）· " : "系统声音 · ");
            progress?.Report(dual
                ? "NVIDIA Nemotron-3-Diarization：准备依次分析系统音轨与麦克风音轨（保留双轨隔离与重叠检测）…"
                : "NVIDIA Nemotron-3-Diarization：准备分析远端系统音轨（保留麦克风本人身份）…");

            NemotronDiarizationReport sysReport = await NemotronDiarizationRunner
                .RunFileAsync(systemTrackPath, install, maxSeconds: 0, sysProg, cancellationToken)
                .ConfigureAwait(false);
            List<SpeakerSegmentTurn> sysTurns = ShiftTurns(
                sysReport.Intervals.Select(i => new SpeakerSegmentTurn((long)i.StartMs, (long)i.EndMs, i.Slot)).ToList(),
                systemOffsetMs);

            if (dual && micTrackPath is not null)
            {
                IProgress<string>? micProg = PrefixProgress(progress, "音轨 2/2（麦克风）· ");
                NemotronDiarizationReport micReport = await NemotronDiarizationRunner
                    .RunFileAsync(micTrackPath, install, maxSeconds: 0, micProg, cancellationToken)
                    .ConfigureAwait(false);
                List<SpeakerSegmentTurn> micTurns = ShiftTurns(
                    micReport.Intervals.Select(i => new SpeakerSegmentTurn((long)i.StartMs, (long)i.EndMs, i.Slot)).ToList(),
                    micOffsetMs);
                if (segments is not null)
                    ApplyDualTrackSegments(segments, sysTurns, micTurns, localUserName);
                double avgRtf = (sysReport.RealTimeFactor + micReport.RealTimeFactor) * 0.5;
                return new NemotronMeetingResult(
                    sysTurns.Concat(micTurns).OrderBy(t => t.StartMs).ToList(),
                    sysReport.OverlapPairs + micReport.OverlapPairs,
                    sysReport.TotalOverlapMs + micReport.TotalOverlapMs,
                    avgRtf);
            }

            if (segments is not null)
                ApplyToTrackSegments(segments, sysTurns, localUserName, preserveMicLabels: multiPersonMic);
            return new NemotronMeetingResult(sysTurns, sysReport.OverlapPairs, sysReport.TotalOverlapMs, sysReport.RealTimeFactor);
        }

        string? fallbackMedia = FindFallbackMedia(folder);
        if (fallbackMedia is null)
            throw new FileNotFoundException("未找到会议系统音轨或媒体文件。", folder);

        progress?.Report("未检测到独立系统音轨，NVIDIA Nemotron-3-Diarization 将对主媒体文件执行说话人分离…");
        NemotronDiarizationReport report = await NemotronDiarizationRunner
            .RunFileAsync(fallbackMedia, install, maxSeconds: 0, progress, cancellationToken)
            .ConfigureAwait(false);
        List<SpeakerSegmentTurn> turns = report.Intervals
            .Select(i => new SpeakerSegmentTurn((long)i.StartMs, (long)i.EndMs, i.Slot))
            .ToList();
        if (segments is not null)
            ApplyToSegments(segments, turns);
        return new NemotronMeetingResult(turns, report.OverlapPairs, report.TotalOverlapMs, report.RealTimeFactor);
    }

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
            long micOffsetMs = manifest?.MicOffsetMs ?? 0;
            bool multiPersonMic = includeAllTracks || manifest?.MicSpeakerMode == MicSpeakerMode.MultiPersonRoom;

            string? systemTrackPath = ResolveTrackPath(folder, manifest?.HasSystemTrack == true ? manifest.SystemTrackFile : null, "tracks/system.m4a", "system.m4a");
            string? micTrackPath = ResolveTrackPath(folder, manifest?.HasMicTrack == true ? manifest.MicTrackFile : null, "tracks/microphone.m4a", "microphone.m4a");

            // Keep dual-track acoustic isolation intact: NEVER mix separate stems back into final.mp4!
            if (systemTrackPath is not null)
            {
                bool dual = multiPersonMic && micTrackPath is not null;
                IProgress<string>? sysProg = PrefixProgress(progress, dual ? "音轨 1/2（系统声音）· " : "系统声音 · ");
                progress?.Report(dual
                    ? "正在分别对远端系统音轨与麦克风音轨独立执行声纹聚类（保留双轨隔离）…"
                    : "正在仅对远端系统音轨执行说话人聚类与音色库匹配（保留麦克风本人身份）…");

                List<SpeakerSegmentTurn> sysRaw = Run(systemTrackPath, models, speakerCount, threshold, sysProg, cancellationToken, knownProfiles);
                List<SpeakerSegmentTurn> sysAligned = ShiftTurns(sysRaw, systemOffsetMs);

                if (dual && micTrackPath is not null)
                {
                    IProgress<string>? micProg = PrefixProgress(progress, "音轨 2/2（麦克风）· ");
                    List<SpeakerSegmentTurn> micRaw = Run(micTrackPath, models, speakerCount, threshold, micProg, cancellationToken, knownProfiles);
                    List<SpeakerSegmentTurn> micAligned = ShiftTurns(micRaw, micOffsetMs);
                    if (segments is not null)
                        ApplyDualTrackSegments(segments, sysAligned, micAligned, localUserName);
                    return sysAligned.Concat(micAligned).OrderBy(t => t.StartMs).ToList();
                }

                if (segments is not null)
                    ApplyToTrackSegments(segments, sysAligned, localUserName, preserveMicLabels: multiPersonMic);
                return sysAligned;
            }

            string? fallbackMedia = FindFallbackMedia(folder);
            if (fallbackMedia is null)
                throw new FileNotFoundException("未找到会议系统音轨或媒体文件。", folder);

            progress?.Report("未检测到独立系统音轨，将对主媒体文件执行说话人分析…");
            List<SpeakerSegmentTurn> fallbackTurns = Run(fallbackMedia, models, speakerCount, threshold, progress, cancellationToken, knownProfiles);
            if (segments is not null)
                ApplyToSegments(segments, fallbackTurns);
            return fallbackTurns;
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
            string modelId = Path.GetFileName(embPath);
            string modelSha256 = VoiceprintLibrary.ComputeFileSha256Cached(embPath);
            // Extract embeddings strictly from single-speaker NON-overlapping regions (SpeakerCleanSpeech)
            // with 120 ms boundary trimming so overlap/crosstalk never corrupts speaker identity matching.
            IReadOnlyDictionary<uint, IReadOnlyList<SpeakerSpeechRange>> cleanRegions =
                SpeakerCleanSpeech.Find(turns, [], ct);

            using var extractor = new ManagedSpeakerEmbeddingExtractor(embPath, threads);
            var candidates = new List<(uint SpeakerId, string Name, float Sim)>();

            foreach ((uint speakerId, IReadOnlyList<SpeakerSpeechRange> ranges) in cleanRegions)
            {
                ct.ThrowIfCancellationRequested();
                float[] buf = new float[16_000 * 10];
                int used = 0;
                foreach (SpeakerSpeechRange region in ranges.OrderByDescending(x => x.EndMs - x.StartMs))
                {
                    if (region.EndMs - region.StartMs <= 480) continue;
                    ulong s = Math.Min((ulong)samples.Length, (region.StartMs + 120) * 16);
                    ulong e = Math.Min((ulong)samples.Length, (region.EndMs - 120) * 16);
                    if (e <= s) continue;
                    int len = (int)(e - s);
                    ReadOnlySpan<float> part = samples.AsSpan((int)s, len);
                    double energy = 0;
                    bool finite = true;
                    foreach (float v in part)
                    {
                        if (!float.IsFinite(v)) { finite = false; break; }
                        energy += (double)v * v;
                    }
                    if (!finite || energy / len < 0.00001) continue;
                    int take = Math.Min(len, buf.Length - used);
                    part[..take].CopyTo(buf.AsSpan(used));
                    used += take;
                    if (used >= buf.Length) break;
                }
                try
                {
                    if (used < 16_000 * 2) continue;
                    float[]? vec = extractor.Extract(buf.AsSpan(0, used));
                    if (vec is null || !VoiceprintLibrary.Normalize(vec)) continue;
                    (VoiceprintProfile? prof, float sim, _) = VoiceprintLibrary.MatchAgainstWithMargin(
                        knownProfiles, vec, threshold: 0.58f, minMargin: 0.08f, modelId: modelId, modelSha256: modelSha256);
                    if (prof is not null && !string.IsNullOrWhiteSpace(prof.Name))
                        candidates.Add((speakerId, prof.Name, sim));
                }
                finally { Array.Clear(buf); }
            }

            // Conservative greedy 1-to-1 assignment only (no loose secondary merges).
            var claimedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in candidates.OrderByDescending(x => x.Sim))
            {
                if (!map.ContainsKey(c.SpeakerId) && claimedNames.Add(c.Name))
                    map[c.SpeakerId] = c.Name;
            }
        }
        catch { /* Best-effort voiceprint name lookup */ }
        return map;
    }

    /// <summary>Applies independent system and microphone diarization turns without cross-track mixing.</summary>
    public static void ApplyDualTrackSegments(
        IList<SimpleSegment> segments,
        IReadOnlyList<SpeakerSegmentTurn> systemTurns,
        IReadOnlyList<SpeakerSegmentTurn> micTurns,
        string localUserName = "我")
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(systemTurns);
        ArgumentNullException.ThrowIfNull(micTurns);
        string resolvedLocal = string.IsNullOrWhiteSpace(localUserName) ? "我" : localUserName.Trim();
        var sysNames = systemTurns
            .Where(t => !string.IsNullOrWhiteSpace(t.ResolvedName))
            .GroupBy(t => t.SpeakerId)
            .ToDictionary(g => g.Key, g => g.First().ResolvedName!);
        var micNames = micTurns
            .Where(t => !string.IsNullOrWhiteSpace(t.ResolvedName))
            .GroupBy(t => t.SpeakerId)
            .ToDictionary(g => g.Key, g => g.First().ResolvedName!);

        foreach (SimpleSegment seg in segments)
        {
            if (IsMicrophoneSegment(seg, resolvedLocal))
            {
                if (FindBestSpeaker(seg, micTurns) is { } micBest)
                    seg.Speaker = micNames.TryGetValue(micBest, out string? mn) ? mn : $"麦·说话人 {micBest}";
                else if (string.IsNullOrWhiteSpace(seg.Speaker))
                    seg.Speaker = resolvedLocal;
            }
            else if (FindBestSpeaker(seg, systemTurns) is { } sysBest)
            {
                seg.Speaker = sysNames.TryGetValue(sysBest, out string? sn) ? sn : $"对方·说话人 {sysBest}";
            }
        }
    }

    private static List<SpeakerSegmentTurn> ShiftTurns(List<SpeakerSegmentTurn> rawTurns, long offsetMs)
        => offsetMs == 0
            ? rawTurns
            : rawTurns.Select(t => new SpeakerSegmentTurn(
                Math.Max(0, t.StartMs + offsetMs),
                Math.Max(0, t.EndMs + offsetMs),
                t.SpeakerId,
                t.ResolvedName)).ToList();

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
        string localUserName = "我",
        bool preserveMicLabels = false)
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
                // In multi-person rooms without a separate mic track, never falsely overwrite mic speech as "我".
                if (!preserveMicLabels)
                    seg.Speaker = resolvedLocal;
                else if (string.IsNullOrWhiteSpace(seg.Speaker))
                    seg.Speaker = "麦·未分离";
                continue;
            }

            if (FindBestSpeaker(seg, systemTurns) is { } best)
                seg.Speaker = nameBySpeaker.TryGetValue(best, out string? name) ? name : $"说话人 {best}";
        }
    }

    private static bool IsMicrophoneSegment(SimpleSegment seg, string localUserName)
    {
        if (string.Equals(seg.TrackLabel, "麦克风", StringComparison.Ordinal))
            return true;
        if (string.Equals(seg.TrackLabel, "系统声", StringComparison.Ordinal))
            return false;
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

    private static string? ResolveTrackPath(string meetingFolder, string? manifestRelPath, string nestedRel, string flatRel)
    {
        if (!string.IsNullOrWhiteSpace(manifestRelPath))
        {
            string fromManifest = Path.Combine(meetingFolder, manifestRelPath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(fromManifest) && new FileInfo(fromManifest).Length > 0)
                return fromManifest;
        }

        string nested = Path.Combine(meetingFolder, nestedRel.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(nested) && new FileInfo(nested).Length > 0) return nested;

        string flat = Path.Combine(meetingFolder, flatRel.Replace('/', Path.DirectorySeparatorChar));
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

    private static IProgress<string>? PrefixProgress(IProgress<string>? inner, string prefix)
        => inner is null ? null : new InlineProgress(m => inner.Report(prefix + m));

    private sealed class InlineProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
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
        try
        {
            proc.Start();
            using var ms = new MemoryStream();
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(ct);
            proc.StandardOutput.BaseStream.CopyToAsync(ms, ct).GetAwaiter().GetResult();
            proc.WaitForExitAsync(ct).GetAwaiter().GetResult();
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
        catch
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }
    }
}
