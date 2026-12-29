using System.Reflection;
using System.Text.Json;
using OpenCap.Core.Simple;
using OpenCap.Speech;
using OpenCap.Speech.Channels;
using Xunit;

namespace OpenCap.Tests;

public sealed class SpeechPipelineTests : IDisposable
{
    private readonly string _tempDir;

    public SpeechPipelineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "OpenCapSpeechTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    #region SpeechHistoryRing

    [Fact]
    public void SpeechHistoryRing_ExtractsExact250msPreRoll_And150msPostRoll_WithZeroOverlapBetweenAdjacentSegments()
    {
        Assert.Equal(4_000, SpeechHistoryRing.PreRollSamples);
        Assert.Equal(2_400, SpeechHistoryRing.PostRollSamples);
        Assert.Equal(18 * 16_000, SpeechHistoryRing.DefaultCapacitySamples);

        var ring = new SpeechHistoryRing();

        // Push 40,000 samples (2.5 s) where each sample equals its exact sample index.
        float[] timeline = new float[40_000];
        for (int i = 0; i < timeline.Length; i++) timeline[i] = i;
        ring.Push(timeline);

        // Segment 1: VAD speech [10_000, 18_000) -> padded [6_000, 20_400)
        float[] seg1 = ring.ExtractPaddedSegment(
            vadStartSample: 10_000,
            vadSamples: timeline.AsSpan(10_000, 8_000),
            out long s1Start,
            out long s1End);

        Assert.Equal(6_000, s1Start);
        Assert.Equal(20_400, s1End);
        Assert.Equal(SpeechHistoryRing.PreRollSamples + 8_000 + SpeechHistoryRing.PostRollSamples, seg1.Length);
        Assert.Equal(20_400, ring.EmittedEndSample);
        for (int i = 0; i < seg1.Length; i++)
            Assert.Equal((float)(s1Start + i), seg1[i]);

        // Segment 2 starts closely after Segment 1: VAD speech [21_000, 26_000).
        // Desired pre-roll start (17_000) would overlap Segment 1's end (20_400),
        // so it must clamp strictly to 20_400 with ZERO overlap and exact 2400-sample post-roll.
        float[] seg2 = ring.ExtractPaddedSegment(
            vadStartSample: 21_000,
            vadSamples: timeline.AsSpan(21_000, 5_000),
            out long s2Start,
            out long s2End);

        Assert.Equal(s1End, s2Start);
        Assert.Equal(28_400, s2End);
        Assert.Equal(28_400 - 20_400, seg2.Length);
        for (int i = 0; i < seg2.Length; i++)
            Assert.Equal((float)(s2Start + i), seg2[i]);

        // Segment 3 even starting inside already-emitted post-roll [27_000, 32_000) must never overlap s2End.
        float[] seg3 = ring.ExtractPaddedSegment(
            vadStartSample: 27_000,
            vadSamples: timeline.AsSpan(27_000, 5_000),
            out long s3Start,
            out long s3End);

        Assert.Equal(s2End, s3Start);
        Assert.Equal(34_400, s3End);
        Assert.Equal(34_400 - 28_400, seg3.Length);
        for (int i = 0; i < seg3.Length; i++)
            Assert.Equal((float)(s3Start + i), seg3[i]);
    }

    [Fact]
    public void SpeechHistoryRing_Bounded18sEviction_AndResetWorkCleanly()
    {
        var ring = new SpeechHistoryRing();
        const int totalSeconds = 25;
        const int totalSamples = totalSeconds * SpeechHistoryRing.SampleRate; // 400,000 samples (> 288,000 capacity)
        const int chunk = 1_600;

        float[] buf = new float[chunk];
        for (int offset = 0; offset < totalSamples; offset += chunk)
        {
            for (int i = 0; i < chunk; i++) buf[i] = offset + i;
            ring.Push(buf);
        }

        Assert.Equal(SpeechHistoryRing.DefaultCapacitySamples, ring.Capacity);
        Assert.Equal(totalSamples, ring.NextSample);
        Assert.Equal(totalSamples - SpeechHistoryRing.DefaultCapacitySamples, ring.FirstSample); // 112,000

        // Extract near the wrap-around / oldest retained edge (only 1,000 samples exist before vadStart)
        long nearEdgeStart = ring.FirstSample + 1_000;
        float[] vadCore = new float[2_000];
        for (int i = 0; i < vadCore.Length; i++) vadCore[i] = nearEdgeStart + i;

        float[] padded = ring.ExtractPaddedSegment(nearEdgeStart, vadCore, out long actualStart, out long actualEnd);
        Assert.Equal(ring.FirstSample, actualStart);
        Assert.Equal(nearEdgeStart + vadCore.Length + SpeechHistoryRing.PostRollSamples, actualEnd);
        Assert.Equal(1_000 + 2_000 + SpeechHistoryRing.PostRollSamples, padded.Length);
        for (int i = 0; i < padded.Length; i++)
            Assert.Equal((float)(actualStart + i), padded[i]);

        // Reset clears all markers and zeros backing storage
        ring.Reset();
        Assert.Equal(0, ring.FirstSample);
        Assert.Equal(0, ring.NextSample);
        Assert.Equal(0, ring.EmittedEndSample);

        float[] fresh = new float[10_000];
        for (int i = 0; i < fresh.Length; i++) fresh[i] = i + 0.5f;
        ring.Push(fresh);
        float[] afterReset = ring.ExtractPaddedSegment(5_000, fresh.AsSpan(5_000, 1_000), out long rStart, out long rEnd);
        Assert.Equal(1_000, rStart);
        Assert.Equal(8_400, rEnd);
        Assert.Equal(1_000.5f, afterReset[0]);
        Assert.Equal(8_399.5f, afterReset[^1]);
    }

    #endregion

    #region GlossaryPostProcessor

    [Fact]
    public void GlossaryPostProcessor_AppliesLongestFirst_RespectsAsciiWordBoundaries_AndNormalizesCjkSpacing()
    {
        var processor = new GlossaryPostProcessor(
        [
            ("Open", "开放"),
            ("OpenCap", "OpenCap 5"),
            ("OpenCap Pro", "OpenCap 商业版"),
            ("语音", "音频"),
            ("语音转录", "实时字幕转写"),
            ("ai", "AI"),
            ("cap", "CAP"),
            ("go", "Go")
        ]);
        Assert.True(processor.HasRules);

        // 1. Longest-first across both ASCII phrases and CJK terms
        string longestResult = processor.Process("我们 正在 升级 OpenCap Pro 与 OpenCap 的 语音转录 和 语音 功能 。");
        Assert.Equal("我们正在升级 OpenCap 商业版与 OpenCap 5 的实时字幕转写和音频功能。", longestResult);

        // 2. ASCII word-boundary safety: must not corrupt substrings inside words or snake_case identifiers,
        //    while still replacing standalone ASCII words (case-insensitively) and ASCII adjacent to CJK.
        string boundaryResult = processor.Process("ai said cap and capability in golang with go_lang and Go! 使用ai技术");
        Assert.Equal("AI said CAP and capability in golang with go_lang and Go! 使用AI技术", boundaryResult);

        // 3. CJK punctuation spacing normalization preserves English word spacing & decimals
        string spaced = "  今 天 我 们 讨 论 了 ， OpenCap 5 uses 3.14 and foo_bar baz 。 （ 测 试 内 容 ）  ";
        string normalized = GlossaryPostProcessor.NormalizeCjkPunctuationSpacing(spaced);
        Assert.Equal("今天我们讨论了， OpenCap 5 uses 3.14 and foo_bar baz。 （测试内容）", normalized);

        // 4. Pure CJK spacing & punctuation collapsing
        string cjkOnly = "  会 议 纪 要 ， 确 认 （ 第 一 项 ） 上 线 时 间 。  ";
        Assert.Equal("会议纪要，确认（第一项）上线时间。", GlossaryPostProcessor.NormalizeCjkPunctuationSpacing(cjkOnly));

        // 5. Opt-out of CJK spacing normalization leaves spacing intact while still applying glossary rules
        string noNorm = processor.Process("使用 ai  技术", normalizeCjkPunctuation: false);
        Assert.Equal("使用 AI  技术", noNorm);
    }

    #endregion

    #region DualTrackEchoGuard

    [Fact]
    public void DualTrackEchoGuard_SuppressesEchoWithinWindow_AndPreservesDistinctAndLongerMicSpeech()
    {
        var guard = new DualTrackEchoGuard();
        guard.RecordSystemUtterance(10_000, 14_000, "大家好，今天我们来评审季度架构方案。");

        // Exact echo within +300 ms (punctuation differences ignored) -> suppressed
        Assert.True(guard.IsEchoFromSystem(10_300, 14_300, "大家好今天我们来评审季度架构方案"));

        // Shorter partial echo within +1500 ms of system end -> suppressed (overlap = 1.0 >= 0.72)
        Assert.True(guard.IsEchoFromSystem(15_400, 16_500, "今天我们来评审季度架构"));

        // Noisy echo with 8/10 matching characters (overlap = 0.80 >= 0.72) -> suppressed
        Assert.True(guard.IsEchoFromSystem(11_000, 13_500, "今天我们来评省季度架够"));

        // Slight negative clock skew within -1500 ms -> suppressed
        Assert.True(guard.IsEchoFromSystem(8_800, 9_200, "今天我们来评审季度架构"));

        // Outside +/-1500 ms window -> NOT suppressed
        Assert.False(guard.IsEchoFromSystem(15_600, 18_000, "大家好，今天我们来评审季度架构方案。"));

        // Genuinely distinct Mic speech within window -> preserved
        Assert.False(guard.IsEchoFromSystem(11_000, 13_500, "我觉得下周上线风险太大，需要先压测一遍。"));

        // Overlap below 0.72 threshold (5/10 = 0.50) -> preserved
        Assert.False(guard.IsEchoFromSystem(11_000, 13_000, "今天我们来讨论发布计划"));

        // Longer Mic utterance (even containing echoed prefix + user reply) -> preserved
        Assert.False(guard.IsEchoFromSystem(10_500, 14_500, "大家好，今天我们来评审季度架构方案，顺便补充一下我的想法。"));

        // Direct overlap ratio utility sanity check
        Assert.Equal(1.0, DualTrackEchoGuard.ComputeNormalizedOverlapRatio("评审季度架构", "今天评审季度架构方案"));
        Assert.Equal(0.0, DualTrackEchoGuard.ComputeNormalizedOverlapRatio("", "系统语音"));

        // Reset clears retained system history
        guard.Reset();
        Assert.False(guard.IsEchoFromSystem(10_300, 14_300, "大家好，今天我们来评审季度架构方案。"));
    }

    #endregion

    #region VadModelFactory & AuxiliaryModelCatalog

    [Fact]
    public void VadModelFactory_ProfilesAndSileroFallbackConfiguration_AreAccurate()
    {
        Assert.Equal(256, VadModelFactory.TenVadWindowSize);
        Assert.Equal(512, VadModelFactory.SileroVadWindowSize);
        Assert.Equal(16_000, VadModelFactory.SampleRate);

        var robust = VadModelFactory.GetProfileParameters(VadProfile.MeetingRobust);
        var studio = VadModelFactory.GetProfileParameters(VadProfile.StudioClean);

        Assert.Equal(0.32f, robust.Threshold);
        Assert.Equal(0.35f, robust.MinSilenceDuration);
        Assert.Equal(0.18f, robust.MinSpeechDuration);
        Assert.Equal(12f, robust.MaxSpeechDuration);

        Assert.Equal(0.45f, studio.Threshold);
        Assert.Equal(0.40f, studio.MinSilenceDuration);
        Assert.Equal(0.22f, studio.MinSpeechDuration);
        Assert.Equal(10f, studio.MaxSpeechDuration);

        Assert.True(robust.Threshold < studio.Threshold);
        Assert.True(robust.MaxSpeechDuration > studio.MaxSpeechDuration);

        // Verify VadModelFactory.Create wires profile thresholds & Silero fallback cleanly
        string vadDir = Path.Combine(_tempDir, "vad-test");
        Directory.CreateDirectory(vadDir);
        string dummySilero = Path.Combine(vadDir, "silero_vad.onnx");
        File.WriteAllBytes(dummySilero, [1, 2, 3, 4]);

        VadSelection robustSelection = VadModelFactory.Create(
            vadDir,
            VadProfile.MeetingRobust,
            preferTenVad: false,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("silero_vad", robustSelection.EngineName);
        Assert.Equal(Path.GetFullPath(dummySilero), robustSelection.ModelPath);
        Assert.Equal(VadModelFactory.SileroVadWindowSize, robustSelection.WindowSize);
        Assert.Equal(0.32f, robustSelection.Threshold);
        Assert.Equal(0.35f, robustSelection.MinSilenceDuration);
        Assert.Equal(0.18f, robustSelection.MinSpeechDuration);
        Assert.Equal(12f, robustSelection.MaxSpeechDuration);
        AssertValidSha256(robustSelection.VadSha256);

        VadSelection studioSelection = VadModelFactory.Create(
            vadDir,
            VadProfile.StudioClean,
            preferTenVad: false,
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(0.45f, studioSelection.Threshold);
        Assert.Equal(10f, studioSelection.MaxSpeechDuration);
    }

    [Fact]
    public void AuxiliaryModelCatalog_DescribesAndDiscovers_TenVad_Gtcrn_AndDpdfnet()
    {
        IReadOnlyList<AuxiliaryModelDescriptor> all = AuxiliaryModelCatalog.GetAllDescriptors();
        Assert.Equal(3, all.Count);
        Assert.Contains(all, d => d.Kind == AuxiliaryModelKind.TenVad);
        Assert.Contains(all, d => d.Kind == AuxiliaryModelKind.GtcrnDenoiser);
        Assert.Contains(all, d => d.Kind == AuxiliaryModelKind.DpdfnetDenoiser);

        foreach (AuxiliaryModelDescriptor desc in all)
        {
            Assert.Equal(desc, AuxiliaryModelCatalog.Describe(desc.Kind));
            Assert.False(string.IsNullOrWhiteSpace(desc.DisplayName));
            Assert.False(string.IsNullOrWhiteSpace(desc.FileName));
            Assert.False(string.IsNullOrWhiteSpace(desc.SubDirectory));
            Assert.False(string.IsNullOrWhiteSpace(desc.Description));
            Assert.True(desc.SizeBytes > 0);
            Assert.StartsWith("https://", desc.Url, StringComparison.Ordinal);
            AssertValidSha256(desc.Sha256);
        }

        Assert.Equal("ten-vad.onnx", AuxiliaryModelCatalog.Describe(AuxiliaryModelKind.TenVad).FileName);
        Assert.Equal("gtcrn_simple.onnx", AuxiliaryModelCatalog.Describe(AuxiliaryModelKind.GtcrnDenoiser).FileName);
        Assert.Equal("dpdfnet2.onnx", AuxiliaryModelCatalog.Describe(AuxiliaryModelKind.DpdfnetDenoiser).FileName);

        // Verify local directory discovery + NeuralSpeechDenoiser Auto preference ordering
        string auxRoot = Path.Combine(_tempDir, "aux-models");
        Directory.CreateDirectory(Path.Combine(auxRoot, "vad"));
        Directory.CreateDirectory(Path.Combine(auxRoot, "denoiser"));
        string tenPath = Path.Combine(auxRoot, "vad", AuxiliaryModelCatalog.TenVadFileName);
        string gtcrnPath = Path.Combine(auxRoot, "denoiser", AuxiliaryModelCatalog.GtcrnFileName);
        string dpdfPath = Path.Combine(auxRoot, "denoiser", AuxiliaryModelCatalog.DpdfnetFileName);
        File.WriteAllBytes(tenPath, [0x01]);
        File.WriteAllBytes(gtcrnPath, [0x02]);
        File.WriteAllBytes(dpdfPath, [0x03]);

        Assert.Equal(Path.GetFullPath(tenPath), AuxiliaryModelCatalog.FindTenVadPath(auxRoot));
        Assert.Equal(Path.GetFullPath(gtcrnPath), AuxiliaryModelCatalog.FindDenoiserPath(AuxiliaryModelKind.GtcrnDenoiser, auxRoot));
        Assert.Equal(Path.GetFullPath(dpdfPath), AuxiliaryModelCatalog.FindDenoiserPath(AuxiliaryModelKind.DpdfnetDenoiser, auxRoot));

        Assert.Null(NeuralSpeechDenoiser.ResolveModel(DenoiseMode.Off, auxRoot));
        Assert.Null(NeuralSpeechDenoiser.ResolveModel(DenoiseMode.Anlmdn, auxRoot));
        Assert.Equal(AuxiliaryModelKind.GtcrnDenoiser, NeuralSpeechDenoiser.ResolveModel(DenoiseMode.Auto, auxRoot, preferLowLatency: true)?.Kind);
        Assert.Equal(AuxiliaryModelKind.DpdfnetDenoiser, NeuralSpeechDenoiser.ResolveModel(DenoiseMode.Auto, auxRoot, preferLowLatency: false)?.Kind);
    }

    #endregion

    #region InstalledOfflineModelCatalog & OfflineModelValidation

    [Fact]
    public void InstalledOfflineModelCatalog_FireRedAsr2HasValid64CharSha256_AndQwen3AndWhisperTurboDescriptorsExist()
    {
        // 1. Public descriptors & capabilities for FireRedAsr2, Qwen3Asr, WhisperTurbo
        OfflineModelIdentity fireRed2 = InstalledOfflineModelCatalog.Describe(OfflineModelKind.FireRedAsr2);
        Assert.Equal("sherpa-onnx-fire-red-asr2-zh_en-int8-2026-02-26", fireRed2.ModelId);
        Assert.False(fireRed2.HasNativePunctuation);

        OfflineModelIdentity qwen3 = InstalledOfflineModelCatalog.Describe(OfflineModelKind.Qwen3Asr);
        Assert.Equal("sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25", qwen3.ModelId);
        Assert.True(qwen3.HasNativePunctuation);

        OfflineModelIdentity whisperTurbo = InstalledOfflineModelCatalog.Describe(OfflineModelKind.WhisperTurbo);
        Assert.Equal("sherpa-onnx-whisper-turbo", whisperTurbo.ModelId);
        Assert.True(whisperTurbo.HasNativePunctuation);

        Assert.Equal(OfflineModelKind.FireRedAsr2, ModelCapabilityRegistry.OfflineKindFromDirectory(fireRed2.ModelId));
        Assert.Equal(OfflineModelKind.Qwen3Asr, ModelCapabilityRegistry.OfflineKindFromDirectory(qwen3.ModelId));
        Assert.Equal(OfflineModelKind.WhisperTurbo, ModelCapabilityRegistry.OfflineKindFromDirectory(whisperTurbo.ModelId));
        Assert.False(string.IsNullOrWhiteSpace(ModelCapabilityRegistry.Offline(OfflineModelKind.Qwen3Asr).Description));
        Assert.False(string.IsNullOrWhiteSpace(ModelCapabilityRegistry.Offline(OfflineModelKind.WhisperTurbo).Description));

        // 2. Regression check: inspect every pinned archive & file SHA-256 in InstalledOfflineModelCatalog
        //    to guarantee FireRedAsr2 has a valid 64-char SHA-256 (catching the historical 62-char bug!)
        //    and that Qwen3Asr & WhisperTurbo archive profiles are properly configured.
        FieldInfo archivesField = typeof(InstalledOfflineModelCatalog)
            .GetField("Archives", BindingFlags.Static | BindingFlags.NonPublic)!;
        Array archives = (Array)archivesField.GetValue(null)!;

        var archiveByKind = new Dictionary<OfflineModelKind, (string Directory, string Url, long Size, string Hash)>();
        foreach (object entry in archives)
        {
            Type t = entry.GetType();
            var kind = (OfflineModelKind)t.GetProperty("Kind")!.GetValue(entry)!;
            string dir = (string)t.GetProperty("Directory")!.GetValue(entry)!;
            object archiveObj = t.GetProperty("Archive")!.GetValue(entry)!;
            Type at = archiveObj.GetType();
            string url = (string)at.GetProperty("Url")!.GetValue(archiveObj)!;
            long size = (long)at.GetProperty("Size")!.GetValue(archiveObj)!;
            string hash = (string)at.GetProperty("Hash")!.GetValue(archiveObj)!;

            archiveByKind[kind] = (dir, url, size, hash);
            Assert.StartsWith("https://", url, StringComparison.Ordinal);
            Assert.True(size > 0, $"Archive {kind} must have positive size.");
            if (!string.IsNullOrEmpty(hash))
                AssertValidSha256(hash, $"Archive {kind}");
        }

        Assert.True(archiveByKind.ContainsKey(OfflineModelKind.FireRedAsr2));
        AssertValidSha256(archiveByKind[OfflineModelKind.FireRedAsr2].Hash, "FireRedAsr2 archive SHA-256");

        Assert.True(archiveByKind.ContainsKey(OfflineModelKind.Qwen3Asr));
        AssertValidSha256(archiveByKind[OfflineModelKind.Qwen3Asr].Hash, "Qwen3Asr archive SHA-256");

        Assert.True(archiveByKind.ContainsKey(OfflineModelKind.WhisperTurbo));
        Assert.Equal("sherpa-onnx-whisper-turbo", archiveByKind[OfflineModelKind.WhisperTurbo].Directory);

        // 3. Also verify every pinned download profile hash & OfflineModelValidation.VadSha256 are 64-char hex
        FieldInfo downloadsField = typeof(InstalledOfflineModelCatalog)
            .GetField("Downloads", BindingFlags.Static | BindingFlags.NonPublic)!;
        Array downloads = (Array)downloadsField.GetValue(null)!;
        foreach (object profile in downloads)
        {
            Array files = (Array)profile.GetType().GetProperty("Files")!.GetValue(profile)!;
            foreach (object file in files)
            {
                string fileName = (string)file.GetType().GetProperty("Name")!.GetValue(file)!;
                string hash = (string)file.GetType().GetProperty("Hash")!.GetValue(file)!;
                AssertValidSha256(hash, fileName);
            }
        }

        Type validationType = typeof(InstalledOfflineModelCatalog).Assembly.GetType("OpenCap.Speech.OfflineModelValidation")!;
        string vadSha = (string)validationType.GetProperty("VadSha256", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!;
        AssertValidSha256(vadSha, "OfflineModelValidation.VadSha256");

        // 4. Verify FindInRoots discovers FireRedAsr2, Qwen3Asr, and WhisperTurbo directory layouts
        string modelsRoot = Path.Combine(_tempDir, "offline-models");
        CreateFakeModelDir(modelsRoot, fireRed2.ModelId, "encoder.int8.onnx", "tokens.txt", "silero_vad.onnx");
        CreateFakeModelDir(modelsRoot, qwen3.ModelId, "encoder.int8.onnx", "silero_vad.onnx");
        CreateFakeModelDir(modelsRoot, whisperTurbo.ModelId, "turbo-encoder.int8.onnx", "turbo-tokens.txt", "silero_vad.onnx");

        IReadOnlyList<InstalledOfflineModel> discovered = InstalledOfflineModelCatalog.FindInRoots([(modelsRoot, "测试")], requireVad: true);
        Assert.Contains(discovered, m => m.Kind == OfflineModelKind.FireRedAsr2);
        Assert.Contains(discovered, m => m.Kind == OfflineModelKind.Qwen3Asr);
        Assert.Contains(discovered, m => m.Kind == OfflineModelKind.WhisperTurbo);
    }

    [Fact]
    public void OfflineModelValidation_VerifiesArchiveReceipt_AndRejectsTamperedFilesOrPathTraversal()
    {
        Type validationType = typeof(InstalledOfflineModelCatalog).Assembly.GetType("OpenCap.Speech.OfflineModelValidation")!;
        MethodInfo verifyMethod = validationType.GetMethod("Verify", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;

        string modelDir = Path.Combine(_tempDir, "verified-receipt-model");
        Directory.CreateDirectory(modelDir);

        byte[] primaryBytes = "synthetic-encoder-weights"u8.ToArray();
        byte[] tokensBytes = "a 0\nb 1\n"u8.ToArray();
        byte[] extraBytes = "synthetic-decoder-weights"u8.ToArray();
        File.WriteAllBytes(Path.Combine(modelDir, "encoder.int8.onnx"), primaryBytes);
        File.WriteAllBytes(Path.Combine(modelDir, "tokens.txt"), tokensBytes);
        File.WriteAllBytes(Path.Combine(modelDir, "decoder.int8.onnx"), extraBytes);

        string primarySha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(primaryBytes));
        string tokensSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(tokensBytes));
        string extraSha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(extraBytes));

        string validReceiptJson = $$"""
        {
          "kind": {{(int)OfflineModelKind.FireRedAsr2}},
          "model_id": "sherpa-onnx-fire-red-asr2-zh_en-int8-2026-02-26",
          "has_native_punctuation": false,
          "archive_sha256": "43015b3f1643a5688b4821e8ed323473d38b798c4ec291471fe00df1bcfc4f1c",
          "primary_weight_file": "encoder.int8.onnx",
          "primary_weight_sha256": "{{primarySha}}",
          "primary_weight_size": {{primaryBytes.Length}},
          "tokens_file": "tokens.txt",
          "tokens_sha256": "{{tokensSha}}",
          "tokens_size": {{tokensBytes.Length}},
          "extra_files": [
            { "relative_path": "decoder.int8.onnx", "size": {{extraBytes.Length}}, "sha256": "{{extraSha}}" }
          ]
        }
        """;
        File.WriteAllText(Path.Combine(modelDir, ".opencap-verified.json"), validReceiptJson);

        var verifiedKind = (OfflineModelKind)verifyMethod.Invoke(null, [modelDir, false, TestContext.Current.CancellationToken])!;
        Assert.Equal(OfflineModelKind.FireRedAsr2, verifiedKind);

        // Tamper 1 byte of the primary weight file -> must reject with InvalidDataException
        primaryBytes[0] ^= 0xFF;
        File.WriteAllBytes(Path.Combine(modelDir, "encoder.int8.onnx"), primaryBytes);
        var tamperEx = Assert.Throws<TargetInvocationException>(() =>
            verifyMethod.Invoke(null, [modelDir, false, TestContext.Current.CancellationToken]));
        Assert.IsType<InvalidDataException>(tamperEx.InnerException);

        // Restore valid primary weight, inject path traversal in extra_files -> must reject
        primaryBytes[0] ^= 0xFF;
        File.WriteAllBytes(Path.Combine(modelDir, "encoder.int8.onnx"), primaryBytes);
        string traversalReceipt = validReceiptJson.Replace("decoder.int8.onnx", "../escape.onnx", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(modelDir, ".opencap-verified.json"), traversalReceipt);
        var traversalEx = Assert.Throws<TargetInvocationException>(() =>
            verifyMethod.Invoke(null, [modelDir, false, TestContext.Current.CancellationToken]));
        Assert.IsType<InvalidDataException>(traversalEx.InnerException);
    }

    #endregion

    #region SimpleSpeakerRunner.ApplyToTrackSegments

    [Fact]
    public void SimpleSpeakerRunner_ApplyToTrackSegments_KeepsMicAsLocalUser_AndClustersSystemSegments()
    {
        var segments = new List<SimpleSegment>
        {
            new() { Id = "mic-1", StartMs = 0, EndMs = 3_000, Speaker = "", Text = "大家好，我们开始评审。" },
            new() { Id = "sys-1", StartMs = 500, EndMs = 4_000, Speaker = "", Text = "好的，我先同步后端进度。" },
            new() { Id = "rec:mic-2", StartMs = 4_200, EndMs = 7_000, Speaker = "说话人 9", Text = "收到，请继续。" },
            new() { Id = "seg-4", StartMs = 7_500, EndMs = 11_000, Speaker = "麦·本地", Text = "这里有个性能问题。" },
            new() { Id = "sys-2", StartMs = 7_200, EndMs = 12_000, Speaker = "", Text = "这部分我们已经做了基准测试。" },
            new() { Id = "sys-3", StartMs = 20_000, EndMs = 22_000, Speaker = "远端", Text = "无重叠片段保持原样。" }
        };

        // Intentionally overlap system turns with mic segments to prove Mic attribution is never overwritten.
        var systemTurns = new List<SimpleSpeakerRunner.SpeakerSegmentTurn>
        {
            new(0, 4_500, SpeakerId: 1),
            new(4_500, 12_500, SpeakerId: 2)
        };

        SimpleSpeakerRunner.ApplyToTrackSegments(segments, systemTurns, localUserName: "我");

        Assert.Equal("我", segments[0].Speaker);     // mic-1 stays "我" despite overlapping turn 1
        Assert.Equal("说话人 1", segments[1].Speaker); // sys-1 receives clustered speaker 1
        Assert.Equal("我", segments[2].Speaker);     // :mic id stays "我" despite overlapping turn 2
        Assert.Equal("我", segments[3].Speaker);     // 麦· prefix stays "我"
        Assert.Equal("说话人 2", segments[4].Speaker); // sys-2 receives clustered speaker 2
        Assert.Equal("远端", segments[5].Speaker);   // sys-3 with no overlap preserves existing label

        // Verify custom localUserName is applied cleanly to Mic segments
        var customSegments = new List<SimpleSegment>
        {
            new() { Id = "mic-10", StartMs = 0, EndMs = 2_000, Speaker = "", Text = "主持人开场" },
            new() { Id = "sys-10", StartMs = 0, EndMs = 2_000, Speaker = "", Text = "嘉宾发言" }
        };
        SimpleSpeakerRunner.ApplyToTrackSegments(customSegments, systemTurns, localUserName: "主持人");
        Assert.Equal("主持人", customSegments[0].Speaker);
        Assert.Equal("说话人 1", customSegments[1].Speaker);
    }

    #endregion

    #region AsrChannelRegistry & NativeAOT SimpleJsonContext.Utf8 Round-Trip

    [Fact]
    public void AsrChannelRegistry_CreateDefault_RegistersAllSixAsrChannelKinds()
    {
        AsrChannelRegistry registry = AsrChannelRegistry.CreateDefault();
        AsrChannelKind[] allKinds = Enum.GetValues<AsrChannelKind>();

        Assert.Equal(6, allKinds.Length);
        Assert.Equal(6, registry.All.Count);

        foreach (AsrChannelKind kind in allKinds)
        {
            Assert.True(registry.TryGet(kind, out IAsrChannelProvider? provider));
            Assert.NotNull(provider);
            Assert.Same(provider, registry.Get(kind));
            Assert.Equal(kind, provider.Kind);
            Assert.False(string.IsNullOrWhiteSpace(provider.DisplayName));
            Assert.NotEqual(AsrCapabilities.None, provider.Capabilities);

            bool isCloud = kind is AsrChannelKind.CloudOpenAiCompatible
                or AsrChannelKind.CloudAlibabaDashScope
                or AsrChannelKind.CloudVolcengineDoubao
                or AsrChannelKind.CloudDeepgram;
            Assert.Equal(isCloud, provider.Capabilities.HasFlag(AsrCapabilities.RequiresNetwork));
        }

        Assert.IsType<LocalFlagshipAsrChannelProvider>(registry.Get(AsrChannelKind.LocalFlagshipOffline));
        Assert.IsType<LocalStreamingAsrChannelProvider>(registry.Get(AsrChannelKind.LocalStreamingWithReview));
        Assert.IsType<OpenAiCompatibleAsrProvider>(registry.Get(AsrChannelKind.CloudOpenAiCompatible));
        Assert.IsType<AlibabaDashScopeAsrProvider>(registry.Get(AsrChannelKind.CloudAlibabaDashScope));
        Assert.IsType<VolcengineDoubaoAsrProvider>(registry.Get(AsrChannelKind.CloudVolcengineDoubao));
        Assert.IsType<DeepgramAsrProvider>(registry.Get(AsrChannelKind.CloudDeepgram));
    }

    [Fact]
    public async Task CloudAsrProviders_CheckHealthAsync_RejectsMissingCredentialsWithoutNetworkCall()
    {
        AsrChannelRegistry registry = AsrChannelRegistry.CreateDefault();
        CancellationToken ct = TestContext.Current.CancellationToken;

        foreach (AsrChannelKind kind in new[]
        {
            AsrChannelKind.CloudOpenAiCompatible,
            AsrChannelKind.CloudAlibabaDashScope,
            AsrChannelKind.CloudVolcengineDoubao,
            AsrChannelKind.CloudDeepgram
        })
        {
            IAsrChannelProvider provider = registry.Get(kind);
            var req = new AsrTranscriptionRequest(new AsrChannelProfile { Kind = kind }, ApiKey: "");
            AsrChannelHealth health = await provider.CheckHealthAsync(req, ct);
            Assert.False(health.IsHealthy);
            Assert.False(string.IsNullOrWhiteSpace(health.StatusMessage));
        }
    }

    [Fact]
    public void AppSettings_AndCommercialContracts_RoundTripCleanlyThroughNativeAotSimpleJsonContextUtf8()
    {
        // 1. Full AppSettings with DspOptions, AsrChannelProfile, GlossaryEntry via Save/Load & Utf8 context
        string settingsPath = Path.Combine(_tempDir, "settings.json");
        var settings = new AppSettings
        {
            LibraryDir = Path.Combine(_tempDir, "lib"),
            ModelDir = _tempDir,
            MicSpeakerMode = MicSpeakerMode.MultiPersonRoom,
            LocalUserSpeakerName = "主持人",
            AutoAiCorrectionAfterStop = true,
            CloudAsrConsentGranted = true,
            Dsp = new DspOptions
            {
                EnableAec = true,
                EnableWebRtcAgc2 = false,
                EnableHighPassFilter = true,
                LiveDenoiseMode = DenoiseMode.NeuralGtcrn,
                FileDenoiseMode = DenoiseMode.NeuralDpdfnet,
                EnableAutoClarityEq = false,
                EnableLoudnorm = true,
                NeuralAttenuationLimitDb = 14.5f,
                VadProfile = VadProfile.StudioClean,
                PreferTenVad = false,
                LocalPluginLibraryPath = "/opt/plugins/libdenoise.dylib"
            },
            ActiveAsrChannelId = "cloud-deepgram"
        };
        settings.EnsureActiveAsrChannel();
        settings.ParseGlossaryText("# comment\n开帽 => OpenCap\n阿瓦 = AwAUI\n");
        settings.Save(settingsPath);

        string rawJson = File.ReadAllText(settingsPath);
        Assert.Contains("主持人", rawJson, StringComparison.Ordinal); // UnsafeRelaxedJsonEscaping keeps CJK readable
        Assert.Contains("\"NeuralGtcrn\"", rawJson, StringComparison.Ordinal);
        Assert.Contains("\"StudioClean\"", rawJson, StringComparison.Ordinal);

        AppSettings reloaded = AppSettings.Load(settingsPath);
        Assert.Equal(MicSpeakerMode.MultiPersonRoom, reloaded.MicSpeakerMode);
        Assert.Equal("主持人", reloaded.LocalUserSpeakerName);
        Assert.True(reloaded.AutoAiCorrectionAfterStop);
        Assert.True(reloaded.CloudAsrConsentGranted);
        Assert.Equal(DenoiseMode.NeuralGtcrn, reloaded.Dsp.LiveDenoiseMode);
        Assert.Equal(DenoiseMode.NeuralDpdfnet, reloaded.Dsp.FileDenoiseMode);
        Assert.False(reloaded.Dsp.EnableWebRtcAgc2);
        Assert.False(reloaded.Dsp.EnableAutoClarityEq);
        Assert.Equal(14.5f, reloaded.Dsp.NeuralAttenuationLimitDb);
        Assert.Equal(VadProfile.StudioClean, reloaded.Dsp.VadProfile);
        Assert.False(reloaded.Dsp.PreferTenVad);
        Assert.Equal("/opt/plugins/libdenoise.dylib", reloaded.Dsp.LocalPluginLibraryPath);
        Assert.Equal(6, reloaded.AsrChannels.Count);
        Assert.Equal(AsrChannelKind.CloudDeepgram, reloaded.EnsureActiveAsrChannel().Kind);
        Assert.Equal(2, reloaded.EnsureActiveTermProfile().Entries.Count);
        Assert.Equal(("开帽", "OpenCap"), reloaded.GetGlossaryPairs()[0]);
        Assert.Equal(("阿瓦", "AwAUI"), reloaded.GetGlossaryPairs()[1]);

        // 2. Direct SimpleJsonContext.Utf8 round-trips for standalone contracts
        var dspJson = JsonSerializer.Serialize(settings.Dsp, SimpleJsonContext.Utf8.DspOptions);
        DspOptions? dspBack = JsonSerializer.Deserialize(dspJson, SimpleJsonContext.Utf8.DspOptions);
        Assert.NotNull(dspBack);
        Assert.Equal(DenoiseMode.NeuralGtcrn, dspBack.LiveDenoiseMode);
        Assert.Equal(VadProfile.StudioClean, dspBack.VadProfile);

        var profile = new AsrChannelProfile
        {
            Id = "volc-custom",
            DisplayName = "火山定制",
            Kind = AsrChannelKind.CloudVolcengineDoubao,
            ModelId = "bigmodel_async",
            EndpointUrl = "wss://openspeech.bytedance.com/api/v3/sauc/bigmodel_async",
            CredentialKeyId = "asr:volc-custom",
            AppId = "app-123",
            ResourceId = "volc.bigasr.sauc.duration",
            Language = "zh",
            EnableDiarization = true,
            EnableNeuralDenoise = false,
            FallbackToLocalOnError = true
        };
        string profileJson = JsonSerializer.Serialize(profile, SimpleJsonContext.Utf8.AsrChannelProfile);
        AsrChannelProfile? profileBack = JsonSerializer.Deserialize(profileJson, SimpleJsonContext.Utf8.AsrChannelProfile);
        Assert.NotNull(profileBack);
        Assert.Equal(profile.Id, profileBack.Id);
        Assert.Equal(AsrChannelKind.CloudVolcengineDoubao, profileBack.Kind);
        Assert.Equal("app-123", profileBack.AppId);
        Assert.False(profileBack.EnableNeuralDenoise);

        var glossaryEntry = new GlossaryEntry { Wrong = "声纹", Correct = "声纹聚类" };
        string glossaryJson = JsonSerializer.Serialize(glossaryEntry, SimpleJsonContext.Utf8.GlossaryEntry);
        GlossaryEntry? glossaryBack = JsonSerializer.Deserialize(glossaryJson, SimpleJsonContext.Utf8.GlossaryEntry);
        Assert.NotNull(glossaryBack);
        Assert.Equal("声纹", glossaryBack.Wrong);
        Assert.Equal("声纹聚类", glossaryBack.Correct);

        // 3. DualTrackManifest & TranscriptCorrectionSnapshot via both SimpleJsonContext.Utf8 and MeetingStore
        var manifest = new DualTrackManifest
        {
            AnchorUnixMs = 1_766_000_000_000L,
            SystemOffsetMs = 120,
            MicOffsetMs = 85,
            MicSpeakerMode = MicSpeakerMode.SingleUserMe,
            HasSystemTrack = true,
            HasMicTrack = true,
            SystemTrackFile = "tracks/system.m4a",
            MicTrackFile = "tracks/microphone.m4a",
            AudioFilterApplied = "anlmdn,loudnorm=I=-16:TP=-1.5:LRA=11"
        };
        string manifestJson = JsonSerializer.Serialize(manifest, SimpleJsonContext.Utf8.DualTrackManifest);
        DualTrackManifest? manifestBack = JsonSerializer.Deserialize(manifestJson, SimpleJsonContext.Utf8.DualTrackManifest);
        Assert.NotNull(manifestBack);
        Assert.Equal(manifest.AnchorUnixMs, manifestBack.AnchorUnixMs);
        Assert.Equal(manifest.SystemOffsetMs, manifestBack.SystemOffsetMs);
        Assert.Equal(manifest.MicOffsetMs, manifestBack.MicOffsetMs);
        Assert.Equal(manifest.AudioFilterApplied, manifestBack.AudioFilterApplied);

        var snapshot = new TranscriptCorrectionSnapshot
        {
            CreatedAt = new DateTimeOffset(2026, 12, 26, 10, 30, 0, TimeSpan.Zero),
            Model = "deepseek-chat",
            ChangedCount = 2,
            OriginalSegments =
            [
                new() { Id = "seg-1", StartMs = 0, EndMs = 2_000, Speaker = "我", Text = "原始识别文本一" },
                new() { Id = "seg-2", StartMs = 2_500, EndMs = 5_000, Speaker = "说话人 1", Text = "原始识别文本二" }
            ]
        };
        string snapshotJson = JsonSerializer.Serialize(snapshot, SimpleJsonContext.Utf8.TranscriptCorrectionSnapshot);
        TranscriptCorrectionSnapshot? snapshotBack = JsonSerializer.Deserialize(snapshotJson, SimpleJsonContext.Utf8.TranscriptCorrectionSnapshot);
        Assert.NotNull(snapshotBack);
        Assert.Equal("deepseek-chat", snapshotBack.Model);
        Assert.Equal(2, snapshotBack.ChangedCount);
        Assert.Equal(2, snapshotBack.OriginalSegments.Count);
        Assert.Equal("原始识别文本二", snapshotBack.OriginalSegments[1].Text);

        // Also verify MeetingStore persistence of DualTrackManifest & TranscriptCorrectionSnapshot
        var store = new MeetingStore(Path.Combine(_tempDir, "store-contracts"));
        MeetingMeta meta = store.CreateMeeting("双轨契约测试");
        store.SaveDualTrackManifest(meta, manifest);
        store.SaveCorrectionSnapshot(meta, snapshot);

        DualTrackManifest? loadedManifest = store.LoadDualTrackManifest(meta);
        Assert.NotNull(loadedManifest);
        Assert.Equal(manifest.AnchorUnixMs, loadedManifest.AnchorUnixMs);

        TranscriptCorrectionSnapshot? loadedSnapshot = store.LoadCorrectionSnapshot(meta);
        Assert.NotNull(loadedSnapshot);
        Assert.Equal(2, loadedSnapshot.OriginalSegments.Count);

        store.ClearCorrectionSnapshot(meta);
        Assert.Null(store.LoadCorrectionSnapshot(meta));
    }

    #endregion

    #region SharedOnlineInferenceScheduler & LiveVoiceprintSpeakerTagger

    private sealed class FakeSharedOnlineEngine : ISharedOnlineEngine
    {
        public readonly List<string> Events = [];
        public readonly object Gate = new();
        public readonly List<FakeOnlineStream> Streams = [];
        public int EngineDisposedAtSeq = -1;
        public int Seq;

        public IOnlineStreamHandle CreateStream()
        {
            var s = new FakeOnlineStream(this, Streams.Count);
            lock (Gate) Streams.Add(s);
            return s;
        }

        public void Dispose()
        {
            lock (Gate)
            {
                EngineDisposedAtSeq = ++Seq;
                Events.Add("engine:dispose");
            }
        }
    }

    private sealed class FakeOnlineStream(FakeSharedOnlineEngine owner, int id) : IOnlineStreamHandle
    {
        public int Id { get; } = id;
        public int PendingChunks;
        public int DecodeCalls;
        public int ResetCalls;
        public int FinishCalls;
        public int DisposedAtSeq = -1;
        public bool TriggerEndpointOnNextDecode;
        public bool TriggerEndpointOnFirstZeroTail;
        public int? TriggerEndpointAtCall;
        public int ReadyStepsPerAccept = 1;
        public ManualResetEventSlim? BlockFirstDecodeEntered;
        public ManualResetEventSlim? BlockFirstDecodeRelease;
        private int _blockedOnce;
        public string OutputText = "";
        public int TotalAcceptedSamples;

        public bool IsReady => Volatile.Read(ref PendingChunks) > 0;
        public bool IsEndpoint
        {
            get
            {
                if (TriggerEndpointAtCall is int target && Volatile.Read(ref DecodeCalls) == target)
                {
                    TriggerEndpointAtCall = null;
                    return true;
                }
                if (!TriggerEndpointOnNextDecode) return false;
                TriggerEndpointOnNextDecode = false;
                return true;
            }
        }
        public string Text => OutputText;

        public void Accept(ReadOnlySpan<float> samples16k)
        {
            if (TriggerEndpointOnFirstZeroTail && !samples16k.IsEmpty && MathF.Abs(samples16k[^1]) < 1e-6f)
            {
                TriggerEndpointOnFirstZeroTail = false;
                TriggerEndpointOnNextDecode = true;
            }
            lock (owner.Gate) owner.Events.Add($"accept:{Id}");
            Interlocked.Add(ref TotalAcceptedSamples, samples16k.Length);
            Interlocked.Add(ref PendingChunks, ReadyStepsPerAccept);
        }

        public void Decode()
        {
            if (BlockFirstDecodeEntered is not null && Interlocked.Exchange(ref _blockedOnce, 1) == 0)
            {
                BlockFirstDecodeEntered.Set();
                BlockFirstDecodeRelease?.Wait(TimeSpan.FromSeconds(5));
            }
            Interlocked.Decrement(ref PendingChunks);
            int call = Interlocked.Increment(ref DecodeCalls);
            lock (owner.Gate) owner.Events.Add($"decode:{Id}");
            OutputText = $"track{Id}-msg{call}";
        }

        public void Reset()
        {
            Interlocked.Increment(ref ResetCalls);
            lock (owner.Gate) owner.Events.Add($"reset:{Id}");
            OutputText = "";
        }

        public void FinishInput()
        {
            Interlocked.Increment(ref FinishCalls);
        }

        public void Dispose()
        {
            lock (owner.Gate)
            {
                if (DisposedAtSeq >= 0) return;
                DisposedAtSeq = ++owner.Seq;
                owner.Events.Add($"stream{Id}:dispose");
            }
        }
    }

    [Fact]
    public async Task SharedOnlineInferenceScheduler_FairlyInterleavesTwoStreams_IsolatesResets_AndDisposesStreamsBeforeEngine()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var engine = new FakeSharedOnlineEngine();
        var identity = new OnlineModelIdentity("fake-online", "00", "", "", "", "", "00");
        var hotwords = new HotwordSelection("", [], 0);
        var scheduler = new SharedOnlineInferenceScheduler(identity, engine, hotwords, numThreads: 1);

        ILiveTranscriptionSession sys = await scheduler.CreateTrackSessionAsync("system", new LiveTranscriptionOptions(), cancellationToken: ct);
        ILiveTranscriptionSession mic = await scheduler.CreateTrackSessionAsync("microphone", new LiveTranscriptionOptions(), cancellationToken: ct);

        // Wait briefly for worker thread to materialize both streams via single-threaded registration.
        FakeOnlineStream s0 = engine.Streams[0];
        FakeOnlineStream s1 = engine.Streams[1];
        s0.TriggerEndpointOnNextDecode = true; // Endpoint on stream 0 must NOT reset stream 1

        // Feed 4 bursts of stereo 48k audio into both tracks simultaneously.
        float[] pcm48 = new float[960 * 2];
        for (int i = 0; i < 4; i++)
        {
            long pos = i * 960;
            sys.OnSamples(pcm48, pos);
            mic.OnSamples(pcm48, pos);
        }
        sys.OnCompleted(4 * 960, null);
        mic.OnCompleted(4 * 960, null);

        LiveTranscriptionResult rSys = await sys.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
        LiveTranscriptionResult rMic = await mic.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Null(rSys.Error);
        Assert.Null(rMic.Error);
        Assert.True(s0.DecodeCalls >= 1);
        Assert.True(s1.DecodeCalls >= 1);
        Assert.Equal(1, s0.ResetCalls);
        Assert.Equal(0, s1.ResetCalls); // Stream 1 untouched by stream 0 endpoint!

        SharedOnlineSchedulerMetrics metrics = scheduler.GetMetrics();
        Assert.Equal(s0.DecodeCalls + s1.DecodeCalls, metrics.DecodeSteps);
        Assert.Equal(0, metrics.DroppedFrames48k);

        scheduler.Dispose();

        // All streams must be disposed strictly before the shared recognizer engine.
        Assert.True(s0.DisposedAtSeq > 0);
        Assert.True(s1.DisposedAtSeq > 0);
        Assert.True(engine.EngineDisposedAtSeq > s0.DisposedAtSeq);
        Assert.True(engine.EngineDisposedAtSeq > s1.DisposedAtSeq);
    }

    [Fact]
    public async Task SharedOnlineInferenceScheduler_DisposeWhileNativeDecodeBlocked_NeverDisposesEarly()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);

        var engine = new FakeSharedOnlineEngine();
        var identity = new OnlineModelIdentity("fake-online", "00", "", "", "", "", "00");
        var hotwords = new HotwordSelection("", [], 0);
        var scheduler = new SharedOnlineInferenceScheduler(identity, engine, hotwords, numThreads: 1);

        ILiveTranscriptionSession sys = await scheduler.CreateTrackSessionAsync("system", new LiveTranscriptionOptions(), cancellationToken: ct);
        FakeOnlineStream s0 = engine.Streams[0];
        s0.BlockFirstDecodeEntered = entered;
        s0.BlockFirstDecodeRelease = release;

        // Large enough block to guarantee swr_convert produces >= 1 output sample immediately.
        float[] pcm48 = new float[2048 * 2];
        sys.OnSamples(pcm48, 0);

        Assert.True(entered.Wait(TimeSpan.FromSeconds(5), ct), "Worker must enter blocked Decode().");

        // Trigger Dispose() concurrently while Decode() is blocked on the worker thread.
        Task disposeTask = Task.Run(() => scheduler.Dispose(), ct);
        await Task.Delay(150, ct);

        // Neither the stream nor the engine may be disposed while Decode() is still executing!
        Assert.Equal(-1, s0.DisposedAtSeq);
        Assert.Equal(-1, engine.EngineDisposedAtSeq);
        Assert.False(disposeTask.IsCompleted);

        release.Set();
        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.True(s0.DisposedAtSeq > 0);
        Assert.True(engine.EngineDisposedAtSeq > s0.DisposedAtSeq);
    }

    private sealed class SynchronousProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    [Fact]
    public async Task SharedOnlineInferenceScheduler_MultipleReadyChunksDrainBeforeNextAccept_AndPreserveEndpoint()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var engine = new FakeSharedOnlineEngine();
        var identity = new OnlineModelIdentity("fake-online", "00", "", "", "", "", "00");
        var hotwords = new HotwordSelection("", [], 0);
        var scheduler = new SharedOnlineInferenceScheduler(identity, engine, hotwords, numThreads: 1);

        ILiveTranscriptionSession sys = await scheduler.CreateTrackSessionAsync("system", new LiveTranscriptionOptions(), cancellationToken: ct);
        FakeOnlineStream s0 = engine.Streams[0];
        s0.ReadyStepsPerAccept = 3; // Each Accept produces 3 ready chunks; endpoint fires on decode step 2.
        s0.TriggerEndpointAtCall = 2;

        float[] pcm48 = new float[2048 * 2];
        sys.OnSamples(pcm48, 0);
        sys.OnSamples(pcm48, 2048);
        sys.OnCompleted(4096, null);

        LiveTranscriptionResult result = await sys.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Null(result.Error);
        Assert.True(s0.DecodeCalls >= 6, $"Expected at least 6 decode steps across 2 accepts, got {s0.DecodeCalls}.");
        Assert.Equal(1, s0.ResetCalls);
        Assert.Equal(0, s0.PendingChunks);

        // Strictly verify all 3 ready steps from the first Accept drained BEFORE the second Accept ran.
        List<string> events;
        lock (engine.Gate) events = [.. engine.Events];
        int firstAccept = events.IndexOf("accept:0");
        int secondAccept = events.IndexOf("accept:0", firstAccept + 1);
        Assert.True(firstAccept >= 0 && secondAccept > firstAccept, "Expected at least two Accept calls.");
        int decodesBetween = events.Skip(firstAccept + 1).Take(secondAccept - firstAccept - 1).Count(e => e == "decode:0");
        Assert.Equal(3, decodesBetween);

        scheduler.Dispose();
    }

    [Fact]
    public async Task SharedOnlineInferenceScheduler_GapPaddingEndpointUsesAdvancedSampleClock()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var engine = new FakeSharedOnlineEngine();
        var identity = new OnlineModelIdentity("fake-online", "00", "", "", "", "", "00");
        var hotwords = new HotwordSelection("", [], 0);
        var scheduler = new SharedOnlineInferenceScheduler(identity, engine, hotwords, numThreads: 1);

        var updates = new List<LiveTranscriptionUpdate>();
        var progress = new SynchronousProgress<LiveTranscriptionUpdate>(u =>
        {
            lock (updates) updates.Add(u);
        });
        ILiveTranscriptionSession sys = await scheduler.CreateTrackSessionAsync("system", new LiveTranscriptionOptions(), progress, ct);
        FakeOnlineStream s0 = engine.Streams[0];
        s0.TriggerEndpointOnFirstZeroTail = true;

        // Send 6 consecutive 4096-frame active blocks (24,576 frames @ 48kHz, above 19,200 lookahead trim).
        const int blockFrames = OpenCap.Media.BoundedPlanarAudioQueue.MaximumFramesPerBlock;
        float[] active = new float[blockFrames * 2];
        Array.Fill(active, 0.25f);
        for (int i = 0; i < 6; i++)
            sys.OnSamples(active, i * blockFrames);

        // Introduce a single full-chunk silence gap [24,576, 28,672), then resume at 28,672.
        // When silence padding triggers Endpoint, _expected MUST already be 28,672 (so EndSample = 28,672 - 19,200 = 9,472),
        // rather than stale pre-padding 24,576 (which would yield 5,376).
        long gapStart = 6L * blockFrames;
        long postGapStart = gapStart + blockFrames;
        sys.OnSamples(active, postGapStart);
        sys.OnCompleted(postGapStart + blockFrames, null);

        LiveTranscriptionResult result = await sys.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Null(result.Error);
        Assert.Equal(1, s0.ResetCalls);

        LiveTranscriptionUpdate endpointUpdate;
        lock (updates)
            endpointUpdate = Assert.Single(updates, u => u.Finalized && u.State == "实时定稿，未经过会后复核" && u.Id == 1);

        Assert.Equal(postGapStart - 19_200L, endpointUpdate.EndSample);
        scheduler.Dispose();
    }

    [Fact]
    public async Task SharedOnlineInferenceScheduler_Mono16kDirectIngest_SkipsResamplerAndPreservesClock()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        var engine = new FakeSharedOnlineEngine();
        var identity = new OnlineModelIdentity("fake-online", "00", "", "", "", "", "00");
        var hotwords = new HotwordSelection("", [], 0);
        var scheduler = new SharedOnlineInferenceScheduler(identity, engine, hotwords, numThreads: 1);

        var updates = new List<LiveTranscriptionUpdate>();
        var progress = new SynchronousProgress<LiveTranscriptionUpdate>(u =>
        {
            lock (updates) updates.Add(u);
        });
        ILiveTranscriptionSession sys = await scheduler.CreateTrackSessionAsync("system", new LiveTranscriptionOptions(), progress, ct);
        OpenCap.Core.Recording.IMono16kAudioObserver mono = Assert.IsAssignableFrom<OpenCap.Core.Recording.IMono16kAudioObserver>(sys);
        FakeOnlineStream s0 = engine.Streams[0];
        s0.TriggerEndpointOnFirstZeroTail = true;

        // Feed 6 consecutive 1600-sample active mono-16k chunks (9600 samples = 28,800 frames @ 48k).
        const int chunk16 = 1600;
        float[] active16 = new float[chunk16];
        Array.Fill(active16, 0.2f);
        for (int i = 0; i < 6; i++)
            mono.OnMono16kSamples(active16, i * chunk16);

        // Insert a 1600-sample silence gap [9600, 11200) at 16k (= [28800, 33600) at 48k), then resume at 11200.
        long postGap16 = 7L * chunk16;
        mono.OnMono16kSamples(active16, postGap16);
        sys.OnCompleted((postGap16 + chunk16) * 3L, null);

        LiveTranscriptionResult result = await sys.Completion.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Null(result.Error);
        // Exact 16k sample count submitted: 7 active chunks + 1 gap chunk = 12,800 (zero resampler delay or rounding loss!).
        Assert.Equal(8 * chunk16, s0.TotalAcceptedSamples);
        LiveTranscriptionUpdate endpointUpdate;
        lock (updates)
            endpointUpdate = Assert.Single(updates, u => u.Finalized && u.State == "实时定稿，未经过会后复核" && u.Id == 1);
        Assert.Equal(postGap16 * 3L - 19_200L, endpointUpdate.EndSample);
        scheduler.Dispose();
    }

    private sealed class BlockingFakeSpeakerExtractor : ISpeakerEmbeddingExtractor
    {
        public readonly ManualResetEventSlim EnteredExtract = new(false);
        public readonly ManualResetEventSlim AllowExtractExit = new(false);
        public int ExtractCalls;

        public float[]? Extract(ReadOnlySpan<float> samples)
        {
            Interlocked.Increment(ref ExtractCalls);
            EnteredExtract.Set();
            AllowExtractExit.Wait(TimeSpan.FromSeconds(5));
            return [1f, 0f, 0f, 0f];
        }

        public void Dispose()
        {
            EnteredExtract.Dispose();
            AllowExtractExit.Dispose();
        }
    }

    [Fact]
    public async Task LiveVoiceprintSpeakerTagger_SkipsEvictedHistoricalAudio_AndDoesNotBlockRingWritesDuringExtract()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        using var extractor = new BlockingFakeSpeakerExtractor();
        using var tagger = new LiveVoiceprintSpeakerTagger(extractor, threshold: 0.5f, prefix: "S", maxSpeakers: 4);

        // Push 25 seconds of active 16 kHz audio (ring only keeps latest 20s: [80_000, 400_000)).
        float[] tone = new float[16_000];
        for (int i = 0; i < tone.Length; i++) tone[i] = 0.25f;
        for (int sec = 0; sec < 25; sec++)
            tagger.PushMono16k(tone, sec * 16_000L);

        // Historical utterance [0, 32_000) was evicted -> MUST return null, NEVER fall back to ring tail!
        string? evicted = tagger.IdentifyUtterance16k(0, 32_000);
        Assert.Null(evicted);
        Assert.Equal(1, tagger.EvictedSkipCount);
        Assert.Equal(0, tagger.InferenceCount);

        // Recent utterance [368_000, 392_000) IS inside ring -> Extract runs without holding _ringGate.
        Task<string?> identifyTask = Task.Run(() => tagger.IdentifyUtterance16k(368_000, 392_000), ct);
        Assert.True(extractor.EnteredExtract.Wait(TimeSpan.FromSeconds(3), ct));

        // While Extract() is blocked inside _modelGate, PushMono16k MUST complete immediately on _ringGate!
        Task pushTask = Task.Run(() => tagger.PushMono16k(tone, 25 * 16_000L), ct);
        await pushTask.WaitAsync(TimeSpan.FromSeconds(1), ct);

        extractor.AllowExtractExit.Set();
        string? assigned = await identifyTask.WaitAsync(TimeSpan.FromSeconds(3), ct);
        Assert.Equal("S1", assigned);
        Assert.Equal(1, tagger.InferenceCount);
    }

    #endregion

    #region Helpers

    private static void AssertValidSha256(string sha256, string context = "SHA-256")
    {
        Assert.False(string.IsNullOrWhiteSpace(sha256), $"{context} must not be empty.");
        Assert.Equal(64, sha256.Length);
        byte[] decoded = Convert.FromHexString(sha256);
        Assert.Equal(32, decoded.Length);
    }

    private static void CreateFakeModelDir(string root, string dirName, params string[] files)
    {
        string dir = Path.Combine(root, dirName);
        Directory.CreateDirectory(dir);
        foreach (string f in files)
            File.WriteAllBytes(Path.Combine(dir, f), [0x00]);
    }

    #endregion
}
