using System.Text.Json;
using OpenCap.Core.Simple;
using OpenCap.Speech;
using OpenCap.Speech.Channels;
using Xunit;

namespace OpenCap.Tests;

public sealed class HardeningAndDiarizationTests : IDisposable
{
    private readonly string _tempDir;

    public HardeningAndDiarizationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "OpenCapHardeningTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void MeetingStore_TranscriptJsonl_AppendAndReplay_ToleratesTornLastLine_AndDeduplicatesById()
    {
        var store = new MeetingStore(_tempDir);
        (MeetingMeta meta, _) = store.BeginActiveRecording(
            "测试会议", hasVideo: false, hasSystemAudio: true, hasMicAudio: true,
            MicSpeakerMode.SingleUserMe, "我", anchorUnixMs: 123456, ownerPid: 999999);

        store.AppendTranscriptLines(meta,
        [
            new SimpleSegment { Id = "sys1:1", StartMs = 1000, EndMs = 2000, Speaker = "对方", TrackLabel = "系统声", Text = "初稿" },
            new SimpleSegment { Id = "mic1:1", StartMs = 2500, EndMs = 4000, Speaker = "我", TrackLabel = "麦克风", Text = "收到" }
        ]);
        store.AppendTranscriptLines(meta,
        [
            new SimpleSegment { Id = "sys1:1", StartMs = 1000, EndMs = 2100, Speaker = "张三", TrackLabel = "系统声", Text = "精校终稿" }
        ]);
        // Simulate abrupt power loss mid-line
        File.AppendAllText(Path.Combine(meta.FolderPath, MeetingStore.TranscriptJournalFileName), "{\"id\":\"sys1:9\",\"text\":\"torn");

        List<SimpleSegment> replayed = MeetingStore.ReplayTranscriptJsonl(meta.FolderPath);
        Assert.Equal(2, replayed.Count);
        Assert.Equal("sys1:1", replayed[0].Id);
        Assert.Equal("张三", replayed[0].Speaker);
        Assert.Equal("精校终稿", replayed[0].Text);
        Assert.Equal("mic1:1", replayed[1].Id);
        Assert.Equal("收到", replayed[1].Text);
    }

    [Fact]
    public async Task MeetingStore_RecoverIncompleteRecordings_SkipsLivePid_AndRecoversOrphanWithoutDeletingOriginals()
    {
        var store = new MeetingStore(_tempDir);
        (MeetingMeta liveMeta, string liveFrags) = store.BeginActiveRecording(
            "进行中会议", hasVideo: false, hasSystemAudio: true, hasMicAudio: false,
            MicSpeakerMode.SingleUserMe, "我", anchorUnixMs: 1, ownerPid: 11111);
        File.WriteAllBytes(Path.Combine(liveFrags, "sys_001.m4a"), [1, 2, 3, 4]);

        (MeetingMeta orphanMeta, string orphanFrags) = store.BeginActiveRecording(
            "崩溃会议", hasVideo: false, hasSystemAudio: true, hasMicAudio: true,
            MicSpeakerMode.MultiPersonRoom, "我", anchorUnixMs: 2, ownerPid: 22222);
        // Simulate REAL runtime fragment names (.opencap-tmp-{GUID}.m4a) mapped via ActiveFragments!
        string sysFrag = Path.Combine(orphanFrags, ".opencap-tmp-1111aaaa.m4a");
        string micFrag = Path.Combine(orphanFrags, ".opencap-tmp-2222bbbb.m4a");
        File.WriteAllBytes(sysFrag, [10, 20, 30, 40]);
        File.WriteAllBytes(micFrag, [50, 60, 70, 80]);
        ActiveRecordingState orphanState = MeetingStore.LoadRecordingState(orphanMeta.FolderPath)!;
        orphanState.ActiveFragments.Add(new ActiveTrackFragment { Track = "system", FragmentPath = Path.GetRelativePath(orphanMeta.FolderPath, sysFrag), FinalPath = "fragments/sys_001.m4a", OffsetMs = 0 });
        orphanState.ActiveFragments.Add(new ActiveTrackFragment { Track = "microphone", FragmentPath = Path.GetRelativePath(orphanMeta.FolderPath, micFrag), FinalPath = "fragments/mic_001.m4a", OffsetMs = 0 });
        store.SaveRecordingState(orphanMeta, orphanState);
        store.AppendTranscriptLines(orphanMeta,
        [
            new SimpleSegment { Id = "sys1:1", StartMs = 500, EndMs = 1500, Speaker = "对方", TrackLabel = "系统声", Text = "恢复字幕" }
        ]);

        var callbacks = new MeetingRecoveryCallbacks(
            RecoverVideoFragment: static (_, _, _) => Task.FromResult(false),
            RecoverAudioFragment: static (src, dst, _) =>
            {
                File.Copy(src, dst, overwrite: true);
                return Task.FromResult(true);
            },
            ConcatMedia: static (_, _, _) => Task.FromResult(false),
            MixAudio: static (sys, _, dst, _) =>
            {
                File.Copy(sys, dst, overwrite: true);
                return Task.FromResult(true);
            },
            MuxVideoAudio: static (_, _, _, _) => Task.FromResult(false),
            ProbeDuration: static (_, _) => Task.FromResult(12.5),
            IsProcessAlive: static pid => pid == 11111);

        List<RecoveredMeetingInfo> recovered = await store.RecoverIncompleteRecordingsAsync(callbacks, TestContext.Current.CancellationToken);

        Assert.Single(recovered);
        Assert.Equal(orphanMeta.Id, recovered[0].Meta.Id);
        Assert.True(recovered[0].HasMedia);
        Assert.True(recovered[0].HasDualTracks);
        Assert.Equal(1, recovered[0].SegmentCount);

        // Live PID folder untouched
        Assert.Equal("recording", MeetingStore.LoadRecordingState(liveMeta.FolderPath)?.Status);
        // Orphan folder keeps original fragments and gains finalized media + tracks + transcript.json
        Assert.True(File.Exists(sysFrag));
        Assert.True(File.Exists(micFrag));
        Assert.True(File.Exists(Path.Combine(orphanMeta.FolderPath, "recording.m4a")));
        Assert.True(File.Exists(Path.Combine(orphanMeta.FolderPath, "tracks", "system.m4a")));
        Assert.True(File.Exists(Path.Combine(orphanMeta.FolderPath, "tracks", "microphone.m4a")));
        Assert.True(File.Exists(Path.Combine(orphanMeta.FolderPath, "transcript.json")));
        Assert.Equal("recovered", MeetingStore.LoadRecordingState(orphanMeta.FolderPath)?.Status);
    }

    [Fact]
    public async Task MeetingStore_RecoverIncompleteRecordings_NeverOverwritesValidExistingMedia()
    {
        var store = new MeetingStore(_tempDir);
        (MeetingMeta meta, string frags) = store.BeginActiveRecording(
            "已封装待清理", hasVideo: true, hasSystemAudio: true, hasMicAudio: false,
            MicSpeakerMode.SingleUserMe, "我", anchorUnixMs: 3, ownerPid: 33333);
        // Simulate crash AFTER recording.mp4 was moved into place, BEFORE SaveMeta() updated MediaFileName!
        string existingMp4 = Path.Combine(meta.FolderPath, "recording.mp4");
        byte[] originalBytes = [9, 8, 7, 6, 5, 4, 3, 2, 1];
        File.WriteAllBytes(existingMp4, originalBytes);
        File.WriteAllBytes(Path.Combine(frags, "v_001.mp4"), [1, 2, 3]);

        var callbacks = new MeetingRecoveryCallbacks(
            RecoverVideoFragment: static (src, dst, _) => { File.Copy(src, dst, true); return Task.FromResult(true); },
            RecoverAudioFragment: static (_, _, _) => Task.FromResult(false),
            ConcatMedia: static (_, _, _) => Task.FromResult(false),
            MixAudio: static (_, _, _, _) => Task.FromResult(false),
            MuxVideoAudio: static (_, _, _, _) => Task.FromResult(false),
            ProbeDuration: static (path, _) => Task.FromResult(path.EndsWith("recording.mp4", StringComparison.OrdinalIgnoreCase) ? 60.0 : 5.0),
            IsProcessAlive: static _ => false);

        await store.RecoverIncompleteRecordingsAsync(callbacks, TestContext.Current.CancellationToken);
        Assert.Equal(originalBytes, File.ReadAllBytes(existingMp4));
    }

    [Fact]
    public async Task MeetingStore_RecoverIncompleteRecordings_WhenExistingMediaProbeThrows_SavesSidecarAndPreservesOriginal()
    {
        var store = new MeetingStore(_tempDir);
        (MeetingMeta meta, string frags) = store.BeginActiveRecording(
            "探测失败保护", hasVideo: true, hasSystemAudio: false, hasMicAudio: false,
            MicSpeakerMode.SingleUserMe, "我", anchorUnixMs: 4, ownerPid: 44444);
        string existingMp4 = Path.Combine(meta.FolderPath, "recording.mp4");
        byte[] originalBytes = [42, 43, 44, 45, 46];
        File.WriteAllBytes(existingMp4, originalBytes);
        File.WriteAllBytes(Path.Combine(frags, "v_001.mp4"), [1, 2, 3]);

        var callbacks = new MeetingRecoveryCallbacks(
            RecoverVideoFragment: static (src, dst, _) => { File.Copy(src, dst, true); return Task.FromResult(true); },
            RecoverAudioFragment: static (_, _, _) => Task.FromResult(false),
            ConcatMedia: static (_, _, _) => Task.FromResult(false),
            MixAudio: static (_, _, _, _) => Task.FromResult(false),
            MuxVideoAudio: static (_, _, _, _) => Task.FromResult(false),
            ProbeDuration: static (path, _) =>
            {
                if (path.EndsWith("recording.mp4", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("ffprobe temporary failure");
                return Task.FromResult(5.0);
            },
            IsProcessAlive: static _ => false);

        await store.RecoverIncompleteRecordingsAsync(callbacks, TestContext.Current.CancellationToken);
        Assert.Equal(originalBytes, File.ReadAllBytes(existingMp4));
        Assert.True(File.Exists(Path.Combine(meta.FolderPath, "recording.recovered.mp4")));
        Assert.Equal("recovery_pending", MeetingStore.LoadRecordingState(meta.FolderPath)?.Status);
    }

    [Fact]
    public void AppSettings_TermProfiles_AreStrictlyIsolatedAcrossScenes()
    {
        var settings = new AppSettings { Hotwords = "全局热词" };
        TermProfile sceneA = new()
        {
            Id = "scene-a",
            Name = "客户A",
            Hotwords = "机密A",
            Entries = AppSettings.ParseGlossaryEntries("甲词 => 客户A专词\nctx: 模糊A => 客户A上下文\n")
        };
        TermProfile sceneB = new()
        {
            Id = "scene-b",
            Name = "客户B",
            Hotwords = "公开B",
            Entries = AppSettings.ParseGlossaryEntries("乙词 => 客户B专词\n")
        };
        settings.TermProfiles = [sceneA, sceneB];
        settings.ActiveTermProfileId = "scene-a";
        settings.ParseGlossaryText("甲词 => 客户A专词\nctx: 模糊A => 客户A上下文\n");

        settings.ActiveTermProfileId = "scene-b";
        string bHotwords = settings.GetEffectiveHotwords();
        IReadOnlyList<(string Wrong, string Correct)> bPairs = settings.GetGlossaryPairs();
        string bCtx = settings.FormatContextualHintsText();

        Assert.DoesNotContain("机密A", bHotwords);
        Assert.DoesNotContain("客户A专词", bHotwords);
        Assert.DoesNotContain(bPairs, p => p.Wrong == "甲词");
        Assert.DoesNotContain("模糊A", bCtx);
        Assert.Contains("客户B专词", bHotwords);
        Assert.Contains(("乙词", "客户B专词"), bPairs);
    }

    [Fact]
    public void VoiceprintLibrary_ModelSha256_PreventsSameFilenameDifferentWeightMatch()
    {
        float[] vec = MakeNormalizedBasis(64, 3, 1.0f);
        var profile = new VoiceprintProfile
        {
            Id = "p1", Name = "张三", Embedding = vec,
            ModelId = "camplusplus.onnx", ModelSha256 = "aaaa1111"
        };
        (VoiceprintProfile? mismatch, _, _) = VoiceprintLibrary.MatchAgainstWithMargin(
            [profile], vec, threshold: 0.50f, minMargin: 0.08f, modelId: "camplusplus.onnx", modelSha256: "bbbb2222");
        Assert.Null(mismatch);

        (VoiceprintProfile? exact, _, _) = VoiceprintLibrary.MatchAgainstWithMargin(
            [profile], vec, threshold: 0.50f, minMargin: 0.08f, modelId: "camplusplus.onnx", modelSha256: "aaaa1111");
        Assert.NotNull(exact);
    }

    [Fact]
    public void VoiceprintLibrary_EnforcesModelIdIsolation_AndMarginGating()
    {
        string path = Path.Combine(_tempDir, "vp.json");
        var lib = new VoiceprintLibrary(path);
        float[] vecA = MakeNormalizedBasis(64, 0, 1.0f);
        float[] vecB = MakeNormalizedPair(64, 0, 1, 0.90f); // cos ~ 0.90 with A

        VoiceprintProfile enrolled = lib.EnrollOrUpdate("张三", vecA, modelId: "camplusplus.onnx", note: "init");
        Assert.Equal(1, enrolled.SampleCount);

        // Different model ID with same dimension MUST replace rather than mix centroids!
        float[] otherModelVec = MakeNormalizedBasis(64, 5, 1.0f);
        VoiceprintProfile replaced = lib.EnrollOrUpdate("张三", otherModelVec, modelId: "eres2net.onnx", note: "new-model");
        Assert.Equal(1, replaced.SampleCount);
        Assert.Equal("eres2net.onnx", replaced.ModelId);

        // Matching with wrong modelId MUST return null
        (VoiceprintProfile? wrongModel, _, _) = VoiceprintLibrary.MatchAgainstWithMargin(
            [replaced], otherModelVec, threshold: 0.50f, minMargin: 0.08f, modelId: "camplusplus.onnx");
        Assert.Null(wrongModel);

        // Margin check: ambiguous top-2 profiles (< 0.08 margin) must reject
        var p1 = new VoiceprintProfile { Id = "1", Name = "甲", Embedding = MakeNormalizedPair(64, 0, 1, 0.85f), ModelId = "m1" };
        var p2 = new VoiceprintProfile { Id = "2", Name = "乙", Embedding = MakeNormalizedPair(64, 0, 2, 0.81f), ModelId = "m1" };
        float[] query = MakeNormalizedBasis(64, 0, 1.0f);

        (VoiceprintProfile? ambiguous, _, float margin) = VoiceprintLibrary.MatchAgainstWithMargin(
            [p1, p2], query, threshold: 0.58f, minMargin: 0.08f, modelId: "m1");
        Assert.Null(ambiguous);
        Assert.True(margin < 0.08f);

        // Distinct winner (>= 0.08 margin) passes
        var p3 = new VoiceprintProfile { Id = "3", Name = "丙", Embedding = MakeNormalizedPair(64, 0, 2, 0.65f), ModelId = "m1" };
        (VoiceprintProfile? clearWinner, float sim, float winMargin) = VoiceprintLibrary.MatchAgainstWithMargin(
            [p1, p3], query, threshold: 0.58f, minMargin: 0.08f, modelId: "m1");
        Assert.NotNull(clearWinner);
        Assert.Equal("甲", clearWinner!.Name);
        Assert.True(sim >= 0.84f);
        Assert.True(winMargin >= 0.08f);
    }

    [Fact]
    public void AppSettings_TermProfiles_SupportHintExactAndContextualModes_AndRoundTripJson()
    {
        var settings = new AppSettings { Hotwords = "OpenCap" };
        TermProfile scene = new()
        {
            Id = "proj-a",
            Name = "客户A项目",
            Hotwords = "张三,Q4交付",
            Entries = AppSettings.ParseGlossaryEntries(
                "阿瓦UI|啊瓦UI => AwAUI\nhint: Nemotron\nctx: 开普|开帽 => OpenCap\n")
        };
        settings.TermProfiles = [scene];
        settings.ActiveTermProfileId = "proj-a";

        string json = JsonSerializer.Serialize(settings, SimpleJsonContext.Utf8.AppSettings);
        AppSettings? loaded = JsonSerializer.Deserialize(json, SimpleJsonContext.Utf8.AppSettings);
        Assert.NotNull(loaded);
        loaded!.EnsureActiveTermProfile();

        string effectiveHotwords = loaded.GetEffectiveHotwords();
        Assert.Contains("张三", effectiveHotwords);
        Assert.Contains("Nemotron", effectiveHotwords);
        Assert.Contains("AwAUI", effectiveHotwords);
        Assert.Contains("OpenCap", effectiveHotwords);

        // Only Exact entries (plus aliases) participate in deterministic replacement
        IReadOnlyList<(string Wrong, string Correct)> pairs = loaded.GetGlossaryPairs();
        Assert.Contains(("阿瓦UI", "AwAUI"), pairs);
        Assert.Contains(("啊瓦UI", "AwAUI"), pairs);
        Assert.DoesNotContain(pairs, p => p.Wrong == "开普");

        string ctxHints = loaded.FormatContextualHintsText();
        Assert.Contains("OpenCap", ctxHints);
        Assert.Contains("开普", ctxHints);
    }

    [Fact]
    public void SimpleSpeakerRunner_ApplyDualTrackSegments_IsolatesSystemAndMicTurns()
    {
        var segments = new List<SimpleSegment>
        {
            new() { Id = "s1", StartMs = 0, EndMs = 2000, TrackLabel = "系统声", Text = "远端甲" },
            new() { Id = "s2", StartMs = 1000, EndMs = 3000, TrackLabel = "麦克风", Text = "本地乙" }
        };
        var sysTurns = new List<SimpleSpeakerRunner.SpeakerSegmentTurn>
        {
            new(0, 2500, 1, "王经理")
        };
        var micTurns = new List<SimpleSpeakerRunner.SpeakerSegmentTurn>
        {
            new(500, 3500, 1, "李工")
        };

        SimpleSpeakerRunner.ApplyDualTrackSegments(segments, sysTurns, micTurns, localUserName: "我");
        Assert.Equal("王经理", segments[0].Speaker);
        Assert.Equal("李工", segments[1].Speaker);
    }

    [Fact]
    public void AlibabaDashScopeAsrProvider_ParsesAsyncTranscriptionJson_AndMapsRealtimeModels()
    {
        Assert.Equal("paraformer-v2", AlibabaDashScopeAsrProvider.ResolveAsyncFileModel("paraformer-realtime-v2"));
        Assert.Equal("fun-asr", AlibabaDashScopeAsrProvider.ResolveAsyncFileModel("fun-asr-realtime"));
        Assert.Equal("custom-model", AlibabaDashScopeAsrProvider.ResolveAsyncFileModel("custom-model"));
        Assert.Equal("https://dashscope.aliyuncs.com", AlibabaDashScopeAsrProvider.ResolveHttpBase("wss://dashscope.aliyuncs.com/api-ws/v1/inference"));

        const string sample = """
        {
          "transcripts": [
            {
              "channel_id": 0,
              "sentences": [
                {
                  "sentence_id": 1,
                  "begin_time": 120,
                  "end_time": 2400,
                  "text": "你好，这是 阿瓦UI 测试",
                  "speaker_id": 0,
                  "words": [
                    { "begin_time": 120, "end_time": 400, "text": "你好", "punctuation": "，" }
                  ]
                }
              ]
            }
          ]
        }
        """;

        var glossary = new GlossaryPostProcessor([("阿瓦UI", "AwAUI")]);
        List<AsrTranscriptSegment> segs = AlibabaDashScopeAsrProvider.ParseAsyncTranscriptionJson(sample, "file", glossary);

        Assert.Single(segs);
        Assert.True(segs[0].IsFinal);
        Assert.Equal("说话人 1", segs[0].Speaker);
        Assert.Equal(120, segs[0].StartMs);
        Assert.Equal(2400, segs[0].EndMs);
        Assert.Contains("AwAUI", segs[0].Text);
        Assert.NotNull(segs[0].Words);
        Assert.Single(segs[0].Words!);
    }

    [Fact]
    public void LiveNemotronSession_ResolveSegmentSpeakerLabel_HandlesSingleOverlapAndOffsets()
    {
        IReadOnlyList<OpenCap.Core.Recording.OnlineSpeakerInterval> intervals =
        [
            new(0, 2000, 1, true),
            new(1100, 2400, 2, true),
            new(3000, 5000, 3, true),
            new(3100, 3300, 4, true) // 200 ms brief crosstalk: ignored
        ];

        Assert.Equal("对方·说话人 1+2", LiveNemotronSession.ResolveSegmentSpeakerLabel(
            segStartMs: 1000, segEndMs: 3000, baseOffsetMs: 1000, intervals, prefix: "对方·"));
        Assert.Equal("说话人 3", LiveNemotronSession.ResolveSegmentSpeakerLabel(
            segStartMs: 4000, segEndMs: 6000, baseOffsetMs: 1000, intervals, prefix: ""));
        Assert.Null(LiveNemotronSession.ResolveSegmentSpeakerLabel(
            segStartMs: 9000, segEndMs: 10000, baseOffsetMs: 0, intervals, prefix: ""));

        var defaults = new AppSettings();
        Assert.Equal("auto", defaults.LiveSpeakerEngine);
        Assert.True(defaults.MoveDeletedToRecycleBin);
    }

    [Fact]
    public void VoxLockOverlapSeparator_FindsCleanReferencesAndOverlapWindows()
    {
        IReadOnlyList<OpenCap.Core.Recording.OnlineSpeakerInterval> intervals =
        [
            new(0, 5000, 1, true),       // clean 1: 0..3350 ms (after overlap trim)
            new(3500, 4800, 2, true),    // overlaps with 1 on 3500..4800 (1300 ms)
            new(5000, 10000, 2, true),   // clean 2: 5150..9850 ms
            new(11000, 11200, 1, true),  // short 200ms blip: ignored
            new(11000, 11200, 2, true)
        ];

        Dictionary<uint, (long StartMs, long EndMs)> refs = VoxLockOverlapSeparator.PickCleanReferenceWindows(intervals);
        Assert.True(refs.ContainsKey(1));
        Assert.True(refs.ContainsKey(2));
        Assert.True(refs[1].EndMs <= 3350);
        Assert.True(refs[2].StartMs >= 5150);

        List<OverlapWindow> windows = VoxLockOverlapSeparator.FindOverlapWindows(intervals, minOverlapMs: 400, padMs: 250, totalAudioMs: 12000);
        Assert.Single(windows);
        Assert.Equal(3250, windows[0].StartMs);
        Assert.Equal(5050, windows[0].EndMs);
        Assert.Equal(new uint[] { 1, 2 }, windows[0].Slots);
    }

    [Fact]
    public void LiveNemotronSession_SilenceGateAndTimelineRemap_SkipSilenceWithoutDrift()
    {
        float[] zeros = new float[16_000];
        Assert.False(LiveNemotronSession.HasSpeechEnergy(zeros));

        float[] quiet = new float[16_000];
        for (int i = 0; i < quiet.Length; i++) quiet[i] = 0.001f * MathF.Sin(i * 0.1f);
        Assert.False(LiveNemotronSession.HasSpeechEnergy(quiet));

        float[] voice = new float[16_000];
        for (int i = 0; i < voice.Length; i++) voice[i] = 0.08f * MathF.Sin(i * 0.1f);
        Assert.True(LiveNemotronSession.HasSpeechEnergy(voice));

        // 0..3000ms backend = 0..3000ms wall-clock; 3000..6000ms backend = 13000..16000ms wall-clock (10s silence skipped!)
        IReadOnlyList<LiveNemotronSession.TimelineRun> map =
        [
            new(0, 3000, 0),
            new(3000, 6000, 13_000)
        ];
        IReadOnlyList<OpenCap.Core.Recording.OnlineSpeakerInterval> raw =
        [
            new(500, 2500, 1, true),
            new(2000, 4500, 2, true) // spans skipped silence boundary: must split cleanly!
        ];

        IReadOnlyList<OpenCap.Core.Recording.OnlineSpeakerInterval> mapped = LiveNemotronSession.RemapIntervals(raw, map);
        Assert.Equal(3, mapped.Count);
        Assert.Equal(500UL, mapped[0].StartMs);
        Assert.Equal(2500UL, mapped[0].EndMs);
        Assert.Equal(2000UL, mapped[1].StartMs);
        Assert.Equal(3000UL, mapped[1].EndMs);
        Assert.Equal(13_000UL, mapped[2].StartMs);
        Assert.Equal(14_500UL, mapped[2].EndMs);
    }

    [Fact]
    public void AsrDefaults_UseZhLanguage_AndSkipOnlyPureDigitalSilence()
    {
        var defaults = new AppSettings();
        Assert.Equal("zh", defaults.AsrLanguage);
        Assert.Equal("zh", defaults.GetEffectiveAsrLanguage());
        defaults.AsrLanguage = "auto";
        Assert.Equal("auto", defaults.GetEffectiveAsrLanguage());
        defaults.AsrLanguage = "invalid";
        Assert.Equal("zh", defaults.GetEffectiveAsrLanguage());

        float[] dead = new float[1600];
        Array.Fill(dead, 0.0001f); // -80 dBFS
        Assert.True(SharedOfflineInferenceScheduler.IsDigitalSilence(dead));

        float[] whisper = new float[1600];
        for (int i = 0; i < whisper.Length; i++) whisper[i] = 0.012f * MathF.Sin(i * 0.1f); // -38 dB peak
        Assert.False(SharedOfflineInferenceScheduler.IsDigitalSilence(whisper));
    }

    [Fact]
    public void AppSettings_ParseGlossaryEntries_ParsesStandaloneTerms_Slashes_AndCtxHints_PreservingAcronyms()
    {
        const string raw = """
            # comment line
            甲部门、乙公司、张三
            品牌A/品牌B/品牌C
            hint: CI/CD、采购平台
            ctx: 专有缩写X、定制品
            错词一|错词二 => 正词
            """;

        List<GlossaryEntry> entries = AppSettings.ParseGlossaryEntries(raw);
        Assert.Contains(entries, e => e.Mode == TermMode.HintOnly && e.Wrong == "" && e.Correct == "甲部门");
        Assert.Contains(entries, e => e.Mode == TermMode.HintOnly && e.Wrong == "" && e.Correct == "乙公司");
        Assert.Contains(entries, e => e.Mode == TermMode.HintOnly && e.Wrong == "" && e.Correct == "品牌A");
        Assert.Contains(entries, e => e.Mode == TermMode.HintOnly && e.Wrong == "" && e.Correct == "品牌C");
        Assert.Contains(entries, e => e.Mode == TermMode.HintOnly && e.Wrong == "" && e.Correct == "CI/CD");
        Assert.Contains(entries, e => e.Mode == TermMode.HintOnly && e.Wrong == "" && e.Correct == "采购平台");
        Assert.Contains(entries, e => e.Mode == TermMode.Contextual && e.Wrong == "" && e.Correct == "专有缩写X");
        Assert.Contains(entries, e => e.Mode == TermMode.Contextual && e.Wrong == "" && e.Correct == "定制品");
        Assert.Contains(entries, e => e.Mode == TermMode.Exact && e.Wrong == "错词一" && e.Correct == "正词" && e.Aliases.Contains("错词二"));

        string formatted = AppSettings.FormatGlossaryEntries(entries);
        Assert.Contains("hint: 甲部门", formatted);
        Assert.Contains("hint: CI/CD", formatted);
        Assert.Contains("ctx: 专有缩写X", formatted);
        Assert.Contains("错词一|错词二 => 正词", formatted);

        var settings = new AppSettings { Hotwords = "A/B、示例热词" };
        settings.EnsureActiveTermProfile().Entries = entries;
        settings.EnsureActiveTermProfile().Hotwords = "平台甲/平台乙、供应链";
        string hotwords = settings.GetEffectiveHotwords();
        Assert.Contains("A/B", hotwords);
        Assert.Contains("示例热词", hotwords);
        Assert.Contains("平台甲", hotwords);
        Assert.Contains("平台乙", hotwords);
        Assert.Contains("定制品", hotwords);
        Assert.Contains("正词", hotwords);

        string ctxText = settings.FormatContextualHintsText();
        Assert.Contains("专有缩写X", ctxText);
        Assert.Contains("定制品", ctxText);
    }

    private static float[] MakeNormalizedBasis(int dim, int index, float val)
    {
        var v = new float[dim];
        v[index] = val;
        VoiceprintLibrary.Normalize(v);
        return v;
    }

    private static float[] MakeNormalizedPair(int dim, int i0, int i1, float targetCosWithI0)
    {
        var v = new float[dim];
        v[i0] = targetCosWithI0;
        v[i1] = MathF.Sqrt(Math.Max(0f, 1f - targetCosWithI0 * targetCosWithI0));
        VoiceprintLibrary.Normalize(v);
        return v;
    }
}
