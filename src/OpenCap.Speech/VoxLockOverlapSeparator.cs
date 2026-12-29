using System.Buffers.Binary;
using System.Diagnostics;
using OpenCap.Core.Recording;
using OpenCap.Core.Simple;
using OpenCap.Media;
using SherpaOnnx;

namespace OpenCap.Speech;

public sealed record VoxLockInstall(string Directory, string EnrollModelPath, string ChunkModelPath, bool IsInt8);

public sealed record OverlapWindow(long StartMs, long EndMs, uint[] Slots);

public sealed record SeparatedOverlapLine(long StartMs, long EndMs, uint Slot, string Text);

public sealed record OverlapSeparationReport(
    int OverlapWindowsFound,
    int OverlapWindowsProcessed,
    double TotalOverlapSeconds,
    double ElapsedSeconds,
    IReadOnlyList<SeparatedOverlapLine> Lines);

/// <summary>
/// First-principles target-speaker voice extractor backed by Sherpa-ONNX 2.0.4's built-in
/// <see cref="OfflineSpeechDenoiserVoxLockModelConfig"/> (enroll + chunk + clean reference voice sample).
/// NEVER runs on clean single-speaker audio or physical dual-track meetings — ONLY on exact overlap
/// windows detected by NVIDIA Nemotron-3-Diarization.
/// </summary>
public static class VoxLockOverlapSeparator
{
    public const string EnrollFileName = "enroll.onnx";
    public const string ChunkInt8FileName = "chunk_int8.onnx";
    public const string ChunkFp32FileName = "chunk.onnx";

    public static VoxLockInstall? FindLocalInstall(string? modelDir = null)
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
            string baseDir = Path.Combine(root, "separation", "voxlock");
            if (!Directory.Exists(baseDir)) continue;
            foreach (string sub in new[] { baseDir, Path.Combine(baseDir, "sherpa-onnx-voxlock-int8"), Path.Combine(baseDir, "sherpa-onnx-voxlock") })
            {
                if (!Directory.Exists(sub)) continue;
                string enroll = Path.Combine(sub, EnrollFileName);
                if (!File.Exists(enroll)) continue;
                string chunkInt8 = Path.Combine(sub, ChunkInt8FileName);
                if (File.Exists(chunkInt8))
                    return new VoxLockInstall(sub, enroll, chunkInt8, IsInt8: true);
                string chunkFp = Path.Combine(sub, ChunkFp32FileName);
                if (File.Exists(chunkFp))
                    return new VoxLockInstall(sub, enroll, chunkFp, IsInt8: false);
            }
        }
        return null;
    }

    /// <summary>Finds clean, non-overlapping reference windows (up to 6 s) for each speaker slot.</summary>
    public static Dictionary<uint, (long StartMs, long EndMs)> PickCleanReferenceWindows(
        IReadOnlyList<OnlineSpeakerInterval> intervals,
        long minDurationMs = 1800,
        long maxDurationMs = 6000)
    {
        var best = new Dictionary<uint, (long StartMs, long EndMs)>();
        if (intervals.Count == 0) return best;

        foreach (OnlineSpeakerInterval iv in intervals)
        {
            long s = (long)iv.StartMs;
            long e = (long)iv.EndMs;
            if (e - s < minDurationMs) continue;

            // Trim away any overlap with any other speaker slot (+ 150 ms safety margin).
            long cleanStart = s + 150;
            long cleanEnd = e - 150;
            foreach (OnlineSpeakerInterval other in intervals)
            {
                if (other.Slot == iv.Slot) continue;
                long os = (long)other.StartMs - 150;
                long oe = (long)other.EndMs + 150;
                if (oe <= cleanStart || os >= cleanEnd) continue;
                // Keep the longer non-overlapping half.
                long leftLen = Math.Max(0, os - cleanStart);
                long rightLen = Math.Max(0, cleanEnd - oe);
                if (leftLen >= rightLen) cleanEnd = os;
                else cleanStart = oe;
                if (cleanEnd - cleanStart < minDurationMs) break;
            }

            long dur = cleanEnd - cleanStart;
            if (dur < minDurationMs) continue;
            if (dur > maxDurationMs) cleanEnd = cleanStart + maxDurationMs;

            if (!best.TryGetValue(iv.Slot, out var cur) || (cleanEnd - cleanStart) > (cur.EndMs - cur.StartMs))
                best[iv.Slot] = (cleanStart, cleanEnd);
        }

        return best;
    }

    /// <summary>Finds merged overlapping speech windows (2+ active slots simultaneously) with padding.</summary>
    public static List<OverlapWindow> FindOverlapWindows(
        IReadOnlyList<OnlineSpeakerInterval> intervals,
        long minOverlapMs = 400,
        long padMs = 250,
        long totalAudioMs = long.MaxValue)
    {
        var raw = new List<(long Start, long End, HashSet<uint> Slots)>();
        for (int i = 0; i < intervals.Count; i++)
        {
            OnlineSpeakerInterval a = intervals[i];
            for (int j = i + 1; j < intervals.Count; j++)
            {
                OnlineSpeakerInterval b = intervals[j];
                if (b.StartMs >= a.EndMs) break;
                if (a.Slot == b.Slot) continue;
                long s = Math.Max((long)a.StartMs, (long)b.StartMs);
                long e = Math.Min((long)a.EndMs, (long)b.EndMs);
                if (e - s >= minOverlapMs)
                {
                    long ps = Math.Max(0, s - padMs);
                    long pe = Math.Min(totalAudioMs, e + padMs);
                    raw.Add((ps, pe, [a.Slot, b.Slot]));
                }
            }
        }

        if (raw.Count == 0) return [];
        raw.Sort(static (x, y) => x.Start.CompareTo(y.Start));

        var merged = new List<(long Start, long End, HashSet<uint> Slots)>();
        foreach (var item in raw)
        {
            if (merged.Count > 0 && item.Start <= merged[^1].End + 150)
            {
                var prev = merged[^1];
                prev.Slots.UnionWith(item.Slots);
                merged[^1] = (prev.Start, Math.Max(prev.End, item.End), prev.Slots);
            }
            else
            {
                merged.Add((item.Start, item.End, new HashSet<uint>(item.Slots)));
            }
        }

        return merged
            .Select(m => new OverlapWindow(m.Start, m.End, m.Slots.Order().ToArray()))
            .ToList();
    }

    /// <summary>Extracts target speaker audio from 16 kHz mono mix using a 16 kHz mono reference clip.</summary>
    public static float[] ExtractTargetSpeaker16k(
        float[] mix16k,
        float[] referenceVoice16k,
        VoxLockInstall install,
        int numThreads = 2)
    {
        ArgumentNullException.ThrowIfNull(mix16k);
        ArgumentNullException.ThrowIfNull(referenceVoice16k);
        ArgumentNullException.ThrowIfNull(install);

        string tempRef = Path.Combine(Path.GetTempPath(), $"opencap_voxref_{Guid.NewGuid():N}.wav");
        try
        {
            WriteMono16kWav(tempRef, referenceVoice16k);
            var cfg = new OfflineSpeechDenoiserConfig
            {
                Model = new OfflineSpeechDenoiserModelConfig
                {
                    Provider = "cpu",
                    NumThreads = Math.Clamp(numThreads, 1, 4),
                    Debug = 0,
                    Voxlock = new OfflineSpeechDenoiserVoxLockModelConfig
                    {
                        EnrollModel = install.EnrollModelPath,
                        ChunkModel = install.ChunkModelPath,
                        VoiceSample = tempRef
                    }
                }
            };
            using var denoiser = new OfflineSpeechDenoiser(cfg);
            DenoisedAudio output = denoiser.Run(mix16k, 16_000);
            return output.Samples ?? [];
        }
        finally
        {
            try { if (File.Exists(tempRef)) File.Delete(tempRef); } catch { }
        }
    }

    /// <summary>Runs overlap-only VoxLock target-speaker extraction + offline ASR on detected overlap windows.</summary>
    public static async Task<OverlapSeparationReport> SeparateAndTranscribeOverlapsAsync(
        float[] mono16k,
        IReadOnlyList<OnlineSpeakerInterval> intervals,
        VoxLockInstall voxLock,
        InstalledOfflineModel asrModel,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        long totalAudioMs = mono16k.Length * 1000L / 16_000;
        List<OverlapWindow> windows = FindOverlapWindows(intervals, minOverlapMs: 400, padMs: 250, totalAudioMs: totalAudioMs);
        if (windows.Count == 0)
            return new OverlapSeparationReport(0, 0, 0, 0, []);

        Dictionary<uint, (long StartMs, long EndMs)> refs = PickCleanReferenceWindows(intervals);
        var lines = new List<SeparatedOverlapLine>();
        double totalOverlapSec = 0;
        int processed = 0;
        OfflineModelKind modelKind = asrModel.Kind ?? OfflineModelValidation.Verify(asrModel.Directory, includeVad: false, cancellationToken);
        int threads = OfflineModelRuntime.ResolveThreads(modelKind, Math.Clamp(Environment.ProcessorCount, 1, 4), strictSingleThread: false);
        OfflineRecognizerConfig recConfig = OfflineModelRuntime.CreateConfig(asrModel.Directory, modelKind, "auto", threads, hotwords: "");
        using var recognizer = new OfflineRecognizer(recConfig);
        for (int wi = 0; wi < windows.Count; wi++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OverlapWindow w = windows[wi];
            int sIdx = Math.Clamp((int)(w.StartMs * 16), 0, mono16k.Length);
            int eIdx = Math.Clamp((int)(w.EndMs * 16), sIdx, mono16k.Length);
            if (eIdx - sIdx < 3200) continue;

            float[] mixSlice = new float[eIdx - sIdx];
            Array.Copy(mono16k, sIdx, mixSlice, 0, mixSlice.Length);
            totalOverlapSec += mixSlice.Length / 16_000.0;
            progress?.Report($"VoxLock 正在拆分第 {wi + 1}/{windows.Count} 处重叠片段（{mixSlice.Length / 16_000.0:F1}s）…");

            bool anySlotDone = false;
            foreach (uint slot in w.Slots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!refs.TryGetValue(slot, out var refRange)) continue;
                int rs = Math.Clamp((int)(refRange.StartMs * 16), 0, mono16k.Length);
                int re = Math.Clamp((int)(refRange.EndMs * 16), rs, mono16k.Length);
                if (re - rs < 16_000) continue; // need >= 1s clean reference voice

                float[] refSlice = new float[re - rs];
                Array.Copy(mono16k, rs, refSlice, 0, refSlice.Length);
                float[] extracted = await Task.Run(
                    () => ExtractTargetSpeaker16k(mixSlice, refSlice, voxLock, threads),
                    cancellationToken).ConfigureAwait(false);
                if (extracted.Length < 1600) continue;

                OfflineStream stream = recognizer.CreateStream();
                stream.AcceptWaveform(16_000, extracted);
                recognizer.Decode(stream);
                string text = StripTokens(stream.Result.Text?.Trim() ?? "");
                if (!string.IsNullOrWhiteSpace(text))
                    lines.Add(new SeparatedOverlapLine(w.StartMs, w.EndMs, slot, text));
                anySlotDone = true;
            }
            if (anySlotDone) processed++;
        }

        sw.Stop();
        return new OverlapSeparationReport(windows.Count, processed, totalOverlapSec, sw.Elapsed.TotalSeconds, lines);
    }

    /// <summary>
    /// End-to-end single-track overlap separation for a saved meeting:
    ///   - NEVER touches clean non-overlapping segments or mixes physical dual tracks together.
    ///   - Picks <c>tracks/microphone.m4a</c> when <paramref name="multiPersonMic"/> is true,
    ///     else <c>tracks/system.m4a</c>, else fallback primary media.
    ///   - Detects exact overlaps via NVIDIA Nemotron-3-Diarization, runs VoxLock ONLY on overlap windows,
    ///     and returns separated lines aligned to the recording timeline.
    /// </summary>
    public static async Task<(OverlapSeparationReport Report, string TrackLabel, long OffsetMs)> SeparateMeetingTrackAsync(
        string meetingFolderPath,
        NemotronDiarizationInstall nemoInstall,
        VoxLockInstall voxLock,
        InstalledOfflineModel asrModel,
        bool multiPersonMic,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string folder = Path.GetFullPath(meetingFolderPath);
        DualTrackManifest? manifest = null;
        string manifestPath = Path.Combine(folder, "tracks", "tracks.json");
        if (File.Exists(manifestPath))
        {
            try { manifest = System.Text.Json.JsonSerializer.Deserialize(await File.ReadAllTextAsync(manifestPath, cancellationToken).ConfigureAwait(false), SimpleJsonContext.Utf8.DualTrackManifest); }
            catch { }
        }

        string? micPath = ResolveExistingTrack(folder, manifest?.HasMicTrack == true ? manifest.MicTrackFile : null, "tracks/microphone.m4a", "microphone.m4a");
        string? sysPath = ResolveExistingTrack(folder, manifest?.HasSystemTrack == true ? manifest.SystemTrackFile : null, "tracks/system.m4a", "system.m4a");

        string? targetPath;
        string trackLabel;
        long offsetMs;
        if (multiPersonMic && micPath is not null)
        {
            targetPath = micPath;
            trackLabel = "麦克风";
            offsetMs = manifest?.MicOffsetMs ?? 0;
        }
        else if (sysPath is not null)
        {
            targetPath = sysPath;
            trackLabel = "系统声";
            offsetMs = manifest?.SystemOffsetMs ?? 0;
        }
        else
        {
            targetPath = FindFallbackMedia(folder);
            trackLabel = "";
            offsetMs = 0;
        }

        if (targetPath is null)
            throw new FileNotFoundException("未找到可用于重叠分离的音轨或媒体文件。", folder);

        progress?.Report($"重叠分离：正在用 NVIDIA Nemotron-3-Diarization 定位「{(string.IsNullOrEmpty(trackLabel) ? "主音轨" : trackLabel)}」重叠区间…");
        NemotronDiarizationReport diar = await NemotronDiarizationRunner
            .RunFileAsync(targetPath, nemoInstall, maxSeconds: 0, progress, cancellationToken)
            .ConfigureAwait(false);

        if (diar.OverlapPairs == 0)
            return (new OverlapSeparationReport(0, 0, 0, diar.ElapsedSeconds, []), trackLabel, offsetMs);

        string ffmpeg = FfmpegCli.FindFfmpeg() ?? throw new InvalidOperationException("未找到 ffmpeg，无法解码音频。");
        progress?.Report($"检测到 {diar.OverlapPairs} 处重叠，正在解码音轨用于 VoxLock 精准剥离…");
        float[] mono16k = await NemotronDiarizationRunner.DecodeMono16kAsync(ffmpeg, targetPath, maxSeconds: 0, cancellationToken).ConfigureAwait(false);
        try
        {
            OverlapSeparationReport sep = await SeparateAndTranscribeOverlapsAsync(
                mono16k, diar.Intervals, voxLock, asrModel, progress, cancellationToken).ConfigureAwait(false);
            return (sep, trackLabel, offsetMs);
        }
        finally
        {
            Array.Clear(mono16k);
        }
    }

    private static string? ResolveExistingTrack(string folder, string? manifestRel, string nestedRel, string flatRel)
    {
        foreach (string? rel in new[] { manifestRel, nestedRel, flatRel })
        {
            if (string.IsNullOrWhiteSpace(rel)) continue;
            string full = Path.Combine(folder, rel.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(full) && new FileInfo(full).Length > 0) return full;
        }
        return null;
    }

    private static string? FindFallbackMedia(string folder)
    {
        foreach (string pattern in new[] { "recording.*", "*.mp4", "*.m4a", "*.wav", "*.mp3", "*.mkv" })
        {
            string? found = Directory.EnumerateFiles(folder, pattern).FirstOrDefault();
            if (found is not null) return found;
        }
        return null;
    }

    private static string StripTokens(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        // Strip SenseVoice metadata tags like <|zh|><|NEUTRAL|><|Speech|><|woitn|>
        var sb = new System.Text.StringBuilder(raw.Length);
        bool inTag = false;
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '<' && i + 1 < raw.Length && raw[i + 1] == '|') { inTag = true; i++; continue; }
            if (inTag && raw[i] == '|' && i + 1 < raw.Length && raw[i + 1] == '>') { inTag = false; i++; continue; }
            if (!inTag) sb.Append(raw[i]);
        }
        return sb.ToString().Trim();
    }

    private static void WriteMono16kWav(string path, float[] samples)
    {
        int dataBytes = samples.Length * 2;
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 8192, useAsync: false);
        Span<byte> hdr = stackalloc byte[44];
        "RIFF"u8.CopyTo(hdr[..4]);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[4..8], 36 + dataBytes);
        "WAVE"u8.CopyTo(hdr[8..12]);
        "fmt "u8.CopyTo(hdr[12..16]);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[16..20], 16);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[20..22], 1); // PCM
        BinaryPrimitives.WriteInt16LittleEndian(hdr[22..24], 1); // mono
        BinaryPrimitives.WriteInt32LittleEndian(hdr[24..28], 16_000);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[28..32], 32_000);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[32..34], 2);
        BinaryPrimitives.WriteInt16LittleEndian(hdr[34..36], 16);
        "data"u8.CopyTo(hdr[36..40]);
        BinaryPrimitives.WriteInt32LittleEndian(hdr[40..44], dataBytes);
        fs.Write(hdr);

        byte[] pcm = new byte[dataBytes];
        for (int i = 0; i < samples.Length; i++)
        {
            short v = (short)Math.Clamp((int)MathF.Round(samples[i] * 32767f), short.MinValue, short.MaxValue);
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2, 2), v);
        }
        fs.Write(pcm);
    }
}
