using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using OpenCap.Core;
using OpenCap.Core.Meetings;
using OpenCap.Media;
using OpenCap.Storage.Meetings;
using SherpaOnnx;

namespace OpenCap.Speech;

public enum SpeakerModelKind { ERes2NetBase, CamPlusZh, CamPlusZhEn }

public sealed record InstalledSpeakerModels(string DisplayName, string Directory,
    SpeakerModelKind Kind = SpeakerModelKind.ERes2NetBase,
    string EmbeddingFileName = "3dspeaker_speech_eres2net_base_sv_zh-cn_3dspeaker_16k.onnx",
    string EmbeddingHash = "1a331345f04805badbb495c775a6ddffcdd1a732567d5ec8b3d5749e3c7a5e4b");

/// <summary>Runs whole-recording CPU speaker diarization and voiceprint extraction with ERes2Net or CAM++.</summary>
public static class OfflineSpeakerAnalyzer
{
    private const string Segmentation = "model.int8.onnx";
    private const string DefaultEmbedding = "3dspeaker_speech_eres2net_base_sv_zh-cn_3dspeaker_16k.onnx";
    private const string SegmentationHash = "d582f4b4c6b48205de7e0643c57df0df5615a3c176189be3fc461e9d18827b5d";
    private const string DefaultEmbeddingHash = "1a331345f04805badbb495c775a6ddffcdd1a732567d5ec8b3d5749e3c7a5e4b";
    private sealed record SpeakerEmbeddingProfile(SpeakerModelKind Kind, string Directory, string Label,
        string FileName, long Size, string Hash, string Url);

    private static readonly VerifiedModelFile SegmentationFile = new(Segmentation, 1_540_506, SegmentationHash,
        "https://huggingface.co/csukuangfj/sherpa-onnx-pyannote-segmentation-3-0/resolve/9403a6902bb58e3d5ae8c7e77c3422de279db2e0/model.int8.onnx");

    private static readonly SpeakerEmbeddingProfile[] Profiles =
    [
        new(SpeakerModelKind.CamPlusZh, "diarization-campplus", "CAM++ 中文说话人 (28 MB)",
            "3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx", 28_281_139,
            "e6af4d4c444f3dab01d991bb9b7d5af98eb979e329f6c8880a19d5553561ed25",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/3dspeaker_speech_campplus_sv_zh-cn_16k-common.onnx"),
        new(SpeakerModelKind.CamPlusZhEn, "diarization-campplus-en", "CAM++ 中英增强说话人 (28 MB)",
            "3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx", 28_281_165,
            "53cab20ba8f2eb2f6e2d89ecc18e88ef3222169b61b4419cbc13666744a4574b",
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/speaker-recongition-models/3dspeaker_speech_campplus_sv_zh_en_16k-common_advanced.onnx"),
        new(SpeakerModelKind.ERes2NetBase, "diarization", "ERes2Net 中文说话人 (40 MB)",
            DefaultEmbedding, 39_593_761, DefaultEmbeddingHash,
            "https://huggingface.co/csukuangfj/speaker-embedding-models/resolve/0743f301363dec56491a490f6d6cbc9d67f9a3bf/3dspeaker_speech_eres2net_base_sv_zh-cn_3dspeaker_16k.onnx")
    ];

    public static IReadOnlyList<InstalledSpeakerModels> FindKnownLocations()
    {
        var roots = new List<(string Path, string Label)>();
        InstalledOnlineModelCatalog.AddCurrentAndDevelopmentRoots(roots);
        string? configured = Environment.GetEnvironmentVariable("OPENCAP_MODEL_DIR");
        if (!string.IsNullOrWhiteSpace(configured)) roots.Add((configured, "自定义"));
        if (OperatingSystem.IsMacOS())
        {
            string support = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(support))
            {
                roots.Add((Path.Combine(support, "org.OpenCap.OpenCap-Dev", "models"), "旧版缓存"));
                roots.Add((Path.Combine(support, "org.OpenCap.OpenCap", "models"), "旧版"));
            }
        }
        var found = new List<InstalledSpeakerModels>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach ((string root, string label) in roots)
        {
            foreach (SpeakerEmbeddingProfile profile in Profiles)
            {
                foreach (string dirName in new[] { profile.Directory, "diarization" }.Distinct(StringComparer.Ordinal))
                {
                    try
                    {
                        string path = Path.GetFullPath(Path.Combine(root, dirName));
                        string key = path + "|" + profile.FileName;
                        if (seen.Add(key) && File.Exists(Path.Combine(path, Segmentation))
                            && File.Exists(Path.Combine(path, profile.FileName)))
                            found.Add(new InstalledSpeakerModels($"{profile.Label} · {label}（开始时校验）",
                                path, profile.Kind, profile.FileName, profile.Hash));
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
                }
            }
        }
        return found;
    }

    public static Task<(InstalledSpeakerModels Model, string? Warning)> InstallAsync(string root,
        IProgress<ModelInstallProgress>? progress = null, CancellationToken cancellationToken = default)
        => InstallAsync(SpeakerModelKind.ERes2NetBase, root, progress, cancellationToken);

    public static async Task<(InstalledSpeakerModels Model, string? Warning)> InstallAsync(SpeakerModelKind kind, string root,
        IProgress<ModelInstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        SpeakerEmbeddingProfile profile = Profiles.FirstOrDefault(item => item.Kind == kind)
            ?? throw new ArgumentOutOfRangeException(nameof(kind));
        string target = Path.Combine(Path.GetFullPath(root), profile.Directory);
        var model = new InstalledSpeakerModels(profile.Label + " · 本地",
            target, profile.Kind, profile.FileName, profile.Hash);
        VerifiedModelFile[] files = [SegmentationFile, new(profile.FileName, profile.Size, profile.Hash, profile.Url)];
        string? warning = await VerifiedModelInstaller.InstallAsync(root, profile.Directory, files,
            (dir, token) => VerifyModel(dir, profile, token), progress, cancellationToken).ConfigureAwait(false);
        return (model, warning);
    }

    public static Task<SpeakerAnalysisResult> AnalyzeAsync(MeetingSnapshot meeting, InstalledSpeakerModels models,
        int speakers, float threshold, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
        => Task.Run(() => Analyze(meeting, models, speakers, threshold, progress, cancellationToken), cancellationToken);

    private static SpeakerAnalysisResult Analyze(MeetingSnapshot meeting, InstalledSpeakerModels models, int speakers, float threshold,
        IProgress<string>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(meeting);
        ArgumentNullException.ThrowIfNull(models);
        if (speakers is < 0 or > 20 || !float.IsFinite(threshold) || threshold is < 0.1f or > 1f)
            throw new ArgumentOutOfRangeException(nameof(speakers), "人数应为 0–20，聚类阈值应为 0.1–1.0。");
        Transcript transcript = meeting.Transcript ?? throw new InvalidDataException("会议没有逐字稿。");
        if (transcript.Run is not { ValueKind: JsonValueKind.Object } run
            || !run.TryGetProperty("state", out JsonElement state) || state.ValueKind != JsonValueKind.String || state.GetString() == "running"
            || !run.TryGetProperty("input_integrity", out JsonElement integrity) || integrity.ValueKind != JsonValueKind.String
            || integrity.GetString() != "hash_matched_before_and_after"
            || !run.TryGetProperty("input_audio", out JsonElement inputAudio) || inputAudio.ValueKind != JsonValueKind.Object
            || !inputAudio.TryGetProperty("audio_stream_index", out JsonElement streamValue) || streamValue.ValueKind != JsonValueKind.Number
            || !streamValue.TryGetInt32(out int streamIndex)
            || streamIndex < 0)
            throw new InvalidDataException("识别运行缺少已核验的原媒体或音轨信息，不能自动关联说话人。");

        var timer = Stopwatch.StartNew();
        progress?.Report("正在准备本地说话人声纹分析…");
        string? resolvedPath = Directory.Exists(meeting.BasePath)
            ? Directory.EnumerateFiles(meeting.BasePath).FirstOrDefault(f => f.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase))
            : null;
        if (resolvedPath is null)
            throw new InvalidDataException("未找到会议媒体文件。");
        string modelDirectory = Path.GetFullPath(models.Directory);
        SpeakerEmbeddingProfile profile = Profiles.FirstOrDefault(item => item.Kind == models.Kind)
            ?? Profiles.First(item => item.Kind == SpeakerModelKind.ERes2NetBase);
        VerifyModel(modelDirectory, profile, cancellationToken);
        using var diarizer = new ManagedOfflineSpeakerDiarizer(Path.Combine(modelDirectory, Segmentation), Path.Combine(modelDirectory, profile.FileName),
            Math.Clamp(Environment.ProcessorCount, 1, 4), speakers, threshold);
        VerifyModel(modelDirectory, profile, cancellationToken);
        if (diarizer.SampleRate != 16_000) throw new InvalidDataException("说话人模型采样率不匹配。");

        using ReadOnlyMediaSession source = ReadOnlyMediaFile.OpenSession(resolvedPath);
        MediaFingerprint before = source.Fingerprint(cancellationToken);
        if (!MatchesRecordedFingerprint(run, before)) throw new IOException("媒体已与识别时的指纹不一致。");
        source.Stream.Position = 0;
        progress?.Report("正在读取原音轨并检查整场分析所需内存…");
        using var audio = new SpeakerSampleBuffer();
        var gaps = new List<(long Start, long End)>();
        DecodedAudioInfo info = FfmpegAudioDecoder.Decode(source.Stream, streamIndex, block =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!block.TimelineAnchored || block.StartSample < audio.Count)
                    throw new InvalidDataException("媒体时间基准未知或音频时间倒退，不能可靠关联说话人。");
                if (block.StartSample > audio.Count)
                {
                    gaps.Add((audio.Count, block.StartSample));
                    audio.AppendSilence(block.StartSample - audio.Count);
                }
                audio.Append(block.Samples);
            }
            finally { Array.Clear(block.Samples); }
        }, cancellationToken);
        if (info.StreamIndex != streamIndex || !info.ContainerOriginKnown || audio.Count == 0)
            throw new InvalidDataException("音轨或媒体时间基准无法确认。");
        foreach (ulong[] gap in transcript.Gaps)
        {
            if (gap.Length != 2 || gap[1] <= gap[0]) throw new InvalidDataException("逐字稿缺口范围无效。");
            ulong max = (ulong)audio.Count;
            ulong start = gap[0] > max / 16 ? max : gap[0] * 16;
            ulong end = gap[1] > max / 16 ? max : gap[1] * 16;
            if (end > start) gaps.Add(((long)start, (long)end));
        }
        gaps.Sort(static (left, right) => left.Start != right.Start ? left.Start.CompareTo(right.Start) : left.End.CompareTo(right.End));
        long gapCount = 0, gapSamples = 0, gapStart = -1, gapEnd = -1;
        foreach ((long start, long end) in gaps)
        {
            if (gapStart < 0) { gapStart = start; gapEnd = end; }
            else if (start <= gapEnd) gapEnd = Math.Max(gapEnd, end);
            else { gapCount++; gapSamples = checked(gapSamples + gapEnd - gapStart); gapStart = start; gapEnd = end; }
        }
        if (gapStart >= 0) { gapCount++; gapSamples = checked(gapSamples + gapEnd - gapStart); }
        if (source.Fingerprint(cancellationToken) != before) throw new IOException("媒体在解码期间发生变化。");
        progress?.Report($"本机 CPU 正在分析说话人，音频 {audio.Count / 960_000d:F1} 分钟…");
        SpeakerTurn[] turns = diarizer.Process(audio.Samples, cancellationToken, progress);
        cancellationToken.ThrowIfCancellationRequested();
        if (turns.Length == 0) throw new InvalidDataException("没有检测到可区分的说话人。");
        Dictionary<uint, SpeakerVoiceprint>? voiceprints = null;
        string? voiceprintWarning = null;
        try
        {
            progress?.Report("正在提取不含重叠发言和音频缺口的声纹…");
            voiceprints = SpeakerVoiceprintExtractor.Extract(audio.Samples, turns, gaps,
                Path.Combine(modelDirectory, profile.FileName), $"{profile.FileName}:sha256:{profile.Hash}",
                Math.Clamp(Environment.ProcessorCount, 1, 4), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        { voiceprintWarning = "声纹提取不可用：" + error.Message; }
        // The embedding identity must describe the bytes actually used, including across inference.
        VerifyModel(modelDirectory, profile, cancellationToken);
        if (source.Fingerprint(cancellationToken) != before) throw new IOException("媒体在说话人分析期间发生变化。");
        return new SpeakerAnalysisResult(Path.GetFullPath(resolvedPath), before, streamIndex, turns,
            gapCount, gapSamples, timer.Elapsed.TotalSeconds, SegmentationHash, profile.Hash, voiceprints, voiceprintWarning);
    }

    private static bool MatchesRecordedFingerprint(JsonElement run, MediaFingerprint actual)
    {
        if (!run.TryGetProperty("input_media_fingerprint", out JsonElement fingerprint) || fingerprint.ValueKind != JsonValueKind.Object
            || !fingerprint.TryGetProperty("sha256", out JsonElement sha) || sha.ValueKind != JsonValueKind.String
            || !fingerprint.TryGetProperty("size_bytes", out JsonElement size) || !size.TryGetInt64(out long bytes)) return false;
        return bytes == actual.SizeBytes && string.Equals(sha.GetString(), actual.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    private static void VerifyModel(string directory, SpeakerEmbeddingProfile profile, CancellationToken cancellationToken)
    {
        VerifyFile(Path.Combine(directory, Segmentation), 1_540_506, SegmentationHash, cancellationToken);
        VerifyFile(Path.Combine(directory, profile.FileName), profile.Size, profile.Hash, cancellationToken);
    }

    private static void VerifyFile(string path, long size, string expected, CancellationToken cancellationToken)
    {
        using ReadOnlyMediaSession file = ReadOnlyMediaFile.OpenSession(path);
        MediaFingerprint fingerprint = file.Fingerprint(cancellationToken);
        if (fingerprint.SizeBytes != size || !CryptographicOperations.FixedTimeEquals(Convert.FromHexString(fingerprint.Sha256), Convert.FromHexString(expected)))
            throw new InvalidDataException("说话人模型校验失败：" + Path.GetFileName(path));
    }
}

internal sealed class SpeakerSampleBuffer : IDisposable
{
    private readonly int _maximum;
    private float[] _buffer = [];
    public int Count { get; private set; }
    public ReadOnlySpan<float> Samples => _buffer.AsSpan(0, Count);

    public SpeakerSampleBuffer()
    {
        long available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        long budget = Math.Max(0, available - 512L * 1024 * 1024) / 12;
        _maximum = checked((int)Math.Min(int.MaxValue - 1, budget));
    }

    public void AppendSilence(long count)
    {
        if (count < 0 || count > int.MaxValue) throw new InvalidDataException("音频时间缺口过大。");
        int end = EnsureCapacity(count);
        _buffer.AsSpan(Count, end - Count).Clear();
        Count = end;
    }

    public void Append(ReadOnlySpan<float> samples)
    {
        int end = EnsureCapacity(samples.Length);
        samples.CopyTo(_buffer.AsSpan(Count));
        Count = end;
    }

    private int EnsureCapacity(long additional)
    {
        long end = checked(Count + additional);
        if (end > _maximum) throw new InvalidDataException("整场音频超出当前说话人分析内存预算；原稿未修改。");
        if (end > _buffer.Length)
        {
            int capacity = (int)Math.Min(_maximum, Math.Max(end, Math.Max(16_000L, (long)_buffer.Length * 2)));
            float[] next = GC.AllocateUninitializedArray<float>(capacity);
            _buffer.AsSpan(0, Count).CopyTo(next);
            Array.Clear(_buffer);
            _buffer = next;
        }
        return (int)end;
    }

    public void Dispose() { Array.Clear(_buffer); _buffer = []; Count = 0; }
}

internal sealed class ManagedOfflineSpeakerDiarizer : IDisposable
{
    private readonly OfflineSpeakerDiarization _diarizer;
    private bool _disposed;

    public ManagedOfflineSpeakerDiarizer(string segmentation, string embedding, int threads, int speakers, float threshold)
    {
        var config = new OfflineSpeakerDiarizationConfig();
        config.Segmentation.Pyannote.Model = segmentation;
        config.Segmentation.Pyannote.WindowShiftRatio = 0.1f;
        config.Segmentation.NumThreads = Math.Clamp(threads, 1, 8);
        config.Segmentation.Provider = "cpu";
        config.Embedding.Model = embedding;
        config.Embedding.NumThreads = Math.Clamp(threads, 1, 8);
        config.Embedding.Provider = "cpu";
        config.Clustering.NumClusters = speakers == 0 ? -1 : speakers;
        config.Clustering.Threshold = threshold;
        config.MinDurationOn = 0.3f;
        config.MinDurationOff = 0.5f;

        _diarizer = new OfflineSpeakerDiarization(config);
        if (_diarizer.SampleRate <= 0)
        {
            _diarizer.Dispose();
            throw new InvalidOperationException("无法创建本地说话人分析器。");
        }
    }

    public int SampleRate
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _diarizer.SampleRate;
        }
    }

    public SpeakerTurn[] Process(ReadOnlySpan<float> samples, CancellationToken cancellationToken, IProgress<string>? progress = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        float[] audio = samples.ToArray();
        try { return ProcessArray(audio, cancellationToken, progress); }
        finally { Array.Clear(audio); }
    }

    public SpeakerTurn[] ProcessArray(float[] samples, CancellationToken cancellationToken, IProgress<string>? progress = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(samples);
        cancellationToken.ThrowIfCancellationRequested();

        long lastReportTick = 0;
        int lastPercent = -1;
        OfflineSpeakerDiarizationProgressCallback callback = (processed, total, _) =>
        {
            if (cancellationToken.IsCancellationRequested) return 1;
            if (progress is not null && total > 0)
            {
                int pct = Math.Clamp(processed * 100 / total, 0, 100);
                long now = Stopwatch.GetTimestamp();
                if (pct != lastPercent && (pct == 100 || Stopwatch.GetElapsedTime(lastReportTick, now).TotalMilliseconds >= 200))
                {
                    lastPercent = pct;
                    lastReportTick = now;
                    progress.Report($"说话人分析进度：{processed}/{total}（{pct}%）…");
                }
            }
            return 0;
        };

        OfflineSpeakerDiarizationSegment[] raw = _diarizer.ProcessWithCallback(samples, callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        cancellationToken.ThrowIfCancellationRequested();

        if (raw.Length > 1_000_000) throw new InvalidDataException("说话人分段数量无效。");
        if (raw.Length == 0) return [];

        var turns = new List<SpeakerTurn>(raw.Length);
        var labels = new Dictionary<int, uint>();
        ulong maxMs = checked((ulong)((long)samples.Length * 1000 / 16_000));
        for (int i = 0; i < raw.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            OfflineSpeakerDiarizationSegment segment = raw[i];
            if (!float.IsFinite(segment.Start) || !float.IsFinite(segment.End) || segment.Speaker < 0
                || segment.Start < 0 || segment.End <= segment.Start || segment.Start * 1000d >= maxMs) continue;
            ulong start = (ulong)(segment.Start * 1000d);
            ulong end = (ulong)Math.Min(maxMs, segment.End * 1000d);
            if (end <= start) continue;
            if (!labels.TryGetValue(segment.Speaker, out uint label))
                labels.Add(segment.Speaker, label = checked((uint)labels.Count + 1));
            turns.Add(new SpeakerTurn(start, end, label));
        }
        return turns.ToArray();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _diarizer.Dispose();
    }
}
