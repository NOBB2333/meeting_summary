using System.Diagnostics;
using System.IO.Compression;
using OpenCap.Core.Simple;
using OpenCap.Media;
using Xunit;

namespace OpenCap.Tests;

public sealed class OpenCapCoreTests : IDisposable
{
    private readonly string _tempDir;

    public OpenCapCoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "OpenCapTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void MeetingStore_RoundTrips_Metadata_Transcript_Summary_Notes_And_Delete()
    {
        var store = new MeetingStore(Path.Combine(_tempDir, "library"));
        MeetingMeta meta = store.CreateMeeting("周会讨论", sourceMediaPath: null, durationSeconds: 125.5);

        var segs = new List<SimpleSegment>
        {
            new() { StartMs = 0, EndMs = 3000, Speaker = "张三", Text = "今天确认 Q4 目标与排期。" },
            new() { StartMs = 3200, EndMs = 6000, Speaker = "李四", Text = "同意，我们先清理旧架构。", Deleted = true }
        };
        store.SaveTranscript(meta, segs);
        store.SaveSummary(meta, "# 会议纪要\n- 确认 Q4 目标");
        store.SaveNotes(meta, "会后联系设计同学");

        List<MeetingMeta> listed = store.ListMeetings();
        Assert.Single(listed);
        Assert.Equal("周会讨论", listed[0].Title);

        MeetingDetail detail = store.LoadDetail(listed[0]);
        Assert.Equal(2, detail.Segments.Count);
        Assert.True(detail.Segments[1].Deleted);
        Assert.Contains("Q4 目标", detail.SummaryMarkdown);
        Assert.Equal("会后联系设计同学", detail.Notes);

        store.RenameMeeting(listed[0], "季度产品周会");
        Assert.Equal("季度产品周会", store.ListMeetings()[0].Title);

        store.DeleteMeeting(listed[0]);
        Assert.Empty(store.ListMeetings());
    }

    [Fact]
    public void MeetingStore_AutoWrites_Sidecar_Srt_Excluding_Deleted_Segments()
    {
        var store = new MeetingStore(Path.Combine(_tempDir, "library_srt"));
        string tempMedia = Path.Combine(_tempDir, "clip.mp4");
        File.WriteAllBytes(tempMedia, [0, 1, 2, 3]);
        MeetingMeta meta = store.CreateMeeting("字幕测试", sourceMediaPath: tempMedia, copyMedia: true, durationSeconds: 12);

        store.SaveTranscript(meta,
        [
            new() { StartMs = 500, EndMs = 2800, Speaker = "张三", Text = "大家好，欢迎参加评审。" },
            new() { StartMs = 3000, EndMs = 4500, Speaker = "李四", Text = "这句已剪除。", Deleted = true },
            new() { StartMs = 5000, EndMs = 7400, Speaker = "", Text = "我们先看结论。" }
        ]);

        string expectedSrt = Path.Combine(meta.FolderPath, "recording.srt");
        Assert.Equal(expectedSrt, MeetingStore.GetSidecarSrtPath(meta));
        Assert.True(File.Exists(expectedSrt));
        string srt = File.ReadAllText(expectedSrt);
        Assert.Contains("00:00:00,500 --> 00:00:02,800", srt);
        Assert.Contains("张三: 大家好，欢迎参加评审。", srt);
        Assert.DoesNotContain("这句已剪除", srt);
        Assert.Contains("00:00:05,000 --> 00:00:07,400", srt);
        Assert.Contains("我们先看结论。", srt);

        // Meeting without media file falls back to transcript.srt
        MeetingMeta audioLess = store.CreateMeeting("纯文本测试");
        store.SaveTranscript(audioLess, [new() { StartMs = 0, EndMs = 1500, Text = "纯文字句段" }]);
        Assert.True(File.Exists(Path.Combine(audioLess.FolderPath, "transcript.srt")));
    }

    [Fact]
    public void MeetingStore_CreateMeeting_Uses_Ascii_Folder_Name_And_Preserves_Chinese_Title()
    {
        var store = new MeetingStore(Path.Combine(_tempDir, "library_ascii"));
        MeetingMeta meta = store.CreateMeeting("会议 12-27 12:40");
        string folderName = Path.GetFileName(meta.FolderPath);
        Assert.All(folderName, c => Assert.True(c <= 127, $"Expected ASCII folder char, got '{c}' in '{folderName}'"));
        Assert.Equal("会议 12-27 12:40", meta.Title);
        Assert.Equal(meta.Title, store.ListMeetings()[0].Title);

        MeetingMeta pureCjk = store.CreateMeeting("每周研发同步评审");
        string cjkFolderName = Path.GetFileName(pureCjk.FolderPath);
        Assert.All(cjkFolderName, c => Assert.True(c <= 127, $"Expected ASCII folder char, got '{c}' in '{cjkFolderName}'"));
        Assert.Equal("每周研发同步评审", pureCjk.Title);
    }

    [Fact]
    public void MeetingSearchIndex_Finds_Chinese_Substrings()
    {
        var store = new MeetingStore(Path.Combine(_tempDir, "lib_search"));
        MeetingMeta meta = store.CreateMeeting("架构重构评审");
        store.SaveTranscript(meta,
        [
            new() { StartMs = 1500, EndMs = 4000, Text = "我们决定保留本地离线识别模型。" },
            new() { StartMs = 5000, EndMs = 7000, Text = "这句已删除不应出现。", Deleted = true }
        ]);
        store.SaveSummary(meta, "结论：采用 FFmpeg 命令行做裁剪。");

        using var index = new MeetingSearchIndex(Path.Combine(_tempDir, "search.sqlite3"));
        index.Rebuild(store);

        Assert.NotEmpty(index.Search("离线识别"));
        Assert.NotEmpty(index.Search("FFmpeg"));
        Assert.Empty(index.Search("不应出现"));
    }

    [Fact]
    public void SimpleExporter_Writes_Txt_Md_Srt_Json_And_Valid_Docx()
    {
        var meta = new MeetingMeta { Title = "导出测试", FolderPath = _tempDir, DurationSeconds = 10 };
        var detail = new MeetingDetail(meta,
        [
            new() { StartMs = 0, EndMs = 2500, Speaker = "王五", Text = "第一句内容" },
            new() { StartMs = 3000, EndMs = 5000, Speaker = "王五", Text = "被删除句", Deleted = true }
        ], "## 摘要\n- 完成了测试", "");

        string txt = Path.Combine(_tempDir, "out.txt");
        string md = Path.Combine(_tempDir, "out.md");
        string srt = Path.Combine(_tempDir, "out.srt");
        string json = Path.Combine(_tempDir, "out.json");
        string docx = Path.Combine(_tempDir, "out.docx");

        SimpleExporter.ExportTranscript(txt, detail);
        SimpleExporter.ExportTranscript(md, detail);
        SimpleExporter.ExportTranscript(srt, detail);
        SimpleExporter.ExportTranscript(json, detail);
        SimpleExporter.ExportTranscript(docx, detail);

        Assert.Contains("第一句内容", File.ReadAllText(txt));
        Assert.DoesNotContain("被删除句", File.ReadAllText(txt));
        Assert.Contains("# 导出测试", File.ReadAllText(md));
        Assert.Contains("00:00:00,000 --> 00:00:02,500", File.ReadAllText(srt));
        Assert.Contains("第一句内容", File.ReadAllText(json));

        using ZipArchive zip = ZipFile.OpenRead(docx);
        Assert.Contains(zip.Entries, e => e.FullName == "word/document.xml");
    }

    [Fact]
    public async Task FfmpegCli_Probe_Waveform_SingleCut_And_MultiRangeTrim_Work()
    {
        string? ffmpeg = FfmpegCli.FindFfmpeg();
        if (ffmpeg is null) return;

        string sample = Path.Combine(_tempDir, "sample.mp4");
        using (var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = ffmpeg,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            }
        })
        {
            foreach (string a in new[]
            {
                "-y", "-f", "lavfi", "-i", "color=c=blue:s=320x240:r=15:d=4",
                "-f", "lavfi", "-i", "sine=frequency=440:duration=4",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-shortest", sample
            }) proc.StartInfo.ArgumentList.Add(a);
            proc.Start();
            await proc.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, proc.ExitCode);
        }

        MediaProbeInfo info = await FfmpegCli.ProbeAsync(sample, TestContext.Current.CancellationToken);
        Assert.True(info.HasVideo);
        Assert.True(info.HasAudio);
        Assert.InRange(info.DurationSeconds, 3.5, 4.5);

        float[] peaks = await FfmpegCli.ExtractWaveformAsync(sample, barCount: 40, TestContext.Current.CancellationToken);
        Assert.Equal(40, peaks.Length);
        Assert.Contains(peaks, p => p > 0.5f);

        string singleCut = Path.Combine(_tempDir, "cut_single.mp4");
        await FfmpegCli.TrimSingleRangeAsync(sample, singleCut, 500, 2500, fastCopy: false, TestContext.Current.CancellationToken);
        MediaProbeInfo cutInfo = await FfmpegCli.ProbeAsync(singleCut, TestContext.Current.CancellationToken);
        Assert.InRange(cutInfo.DurationSeconds, 1.5, 2.5);

        string multiCut = Path.Combine(_tempDir, "cut_multi.mp4");
        await FfmpegCli.TrimKeepRangesAsync(sample, multiCut,
        [
            new MediaTimeRange(0, 1000),
            new MediaTimeRange(2500, 3500)
        ], TestContext.Current.CancellationToken);
        MediaProbeInfo multiInfo = await FfmpegCli.ProbeAsync(multiCut, TestContext.Current.CancellationToken);
        Assert.InRange(multiInfo.DurationSeconds, 1.5, 2.5);

        // Also test multi-segment concat (simulating hot-switch video + audio-only splice!)
        string audioOnly = Path.Combine(_tempDir, "audio_only.m4a");
        await FfmpegCli.ExtractAudioAsync(singleCut, audioOnly, TestContext.Current.CancellationToken);
        string spliced = Path.Combine(_tempDir, "spliced.mp4");
        await FfmpegCli.ConcatMediaAsync([singleCut, audioOnly], spliced, TestContext.Current.CancellationToken);
        MediaProbeInfo splicedInfo = await FfmpegCli.ProbeAsync(spliced, TestContext.Current.CancellationToken);
        Assert.True(splicedInfo.HasVideo);
        Assert.True(splicedInfo.HasAudio);
        Assert.InRange(splicedInfo.DurationSeconds, 3.2, 4.8);

        // Verify homogeneous lossless stream-copy concat + AAC mux-copy keep codec/geometry/duration intact.
        string videoCopy = Path.Combine(_tempDir, "single_copy_a.mp4");
        File.Copy(singleCut, videoCopy, overwrite: true);
        string concatLossless = Path.Combine(_tempDir, "concat_lossless.mp4");
        await FfmpegCli.ConcatMediaAsync([singleCut, videoCopy], concatLossless, TestContext.Current.CancellationToken);
        MediaProbeInfo losslessInfo = await FfmpegCli.ProbeAsync(concatLossless, TestContext.Current.CancellationToken);
        Assert.Equal("h264", losslessInfo.VideoCodec);
        Assert.Equal("aac", losslessInfo.AudioCodec);
        Assert.Equal(cutInfo.Width, losslessInfo.Width);
        Assert.Equal(cutInfo.Height, losslessInfo.Height);
        Assert.InRange(losslessInfo.DurationSeconds, 3.5, 4.6);

        string muxedOut = Path.Combine(_tempDir, "muxed_copy.mp4");
        await FfmpegCli.MuxVideoAudioAsync(singleCut, audioOnly, muxedOut, TestContext.Current.CancellationToken);
        MediaProbeInfo muxedInfo = await FfmpegCli.ProbeAsync(muxedOut, TestContext.Current.CancellationToken);
        Assert.Equal("h264", muxedInfo.VideoCodec);
        Assert.Equal("aac", muxedInfo.AudioCodec);
        Assert.InRange(muxedInfo.DurationSeconds, 1.5, 2.5);

        // Regression test (P1-4): when videoPath carries an embedded silent audio track (e.g. anullsrc after concat),
        // MuxVideoAudioAsync MUST explicitly map 1:a:0 (the real audible audio track), never 0:a:0.
        string silentVideo = Path.Combine(_tempDir, "silent_video.mp4");
        using (var proc = new System.Diagnostics.Process
        {
            StartInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = FfmpegCli.FindFfmpeg()!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            }
        })
        {
            foreach (string a in new[]
            {
                "-y", "-f", "lavfi", "-i", "color=c=black:s=320x240:r=15:d=2",
                "-f", "lavfi", "-i", "anullsrc=r=48000:cl=stereo",
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-c:a", "aac", "-shortest", silentVideo
            }) proc.StartInfo.ArgumentList.Add(a);
            proc.Start();
            await proc.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, proc.ExitCode);
        }
        string muxedOverSilent = Path.Combine(_tempDir, "muxed_over_silent.mp4");
        await FfmpegCli.MuxVideoAudioAsync(silentVideo, audioOnly, muxedOverSilent, TestContext.Current.CancellationToken);
        float[] muxedPeaks = await FfmpegCli.ExtractWaveformAsync(muxedOverSilent, barCount: 32, TestContext.Current.CancellationToken);
        Assert.Contains(muxedPeaks, p => p > 0.5f);

        // Regression test (P1-D): ConcatMediaAsync must reject output path colliding with any input without deleting the input.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            FfmpegCli.ConcatMediaAsync([singleCut, videoCopy], singleCut, TestContext.Current.CancellationToken));
        Assert.True(File.Exists(singleCut));
    }

    [Fact]
    public void AppSettings_Migrates_And_Switches_Multiple_AiProfiles()
    {
        string path = Path.Combine(_tempDir, "settings.json");
        var cfg = new AppSettings
        {
            AiProtocol = "OpenAI",
            AiBaseUrl = "https://api.openai.com/v1",
            AiModel = "gpt-4o-mini",
            AiApiKey = "sk-test"
        };
        AiProfile first = cfg.EnsureActiveAiProfile();
        Assert.Equal("OpenAI", first.Name);
        Assert.Single(cfg.AiProfiles);

        var second = new AiProfile { Name = "DeepSeek", Protocol = "Anthropic", BaseUrl = "https://api.deepseek.com/anthropic/v1", Model = "deepseek-chat", CachedModels = ["deepseek-chat", "deepseek-reasoner"] };
        cfg.AiProfiles.Add(second);
        cfg.SyncLegacyAiFields(second);
        cfg.Save(path);

        AppSettings reloaded = AppSettings.Load(path);
        Assert.Equal(2, reloaded.AiProfiles.Count);
        Assert.Equal("deepseek-chat", reloaded.EnsureActiveAiProfile().Model);
        Assert.Equal(2, reloaded.EnsureActiveAiProfile().CachedModels.Count);
    }

    [Fact]
    public void VideoEncodingOptions_FitWithin_Caps4KAndRetinaEvenly()
    {
        // 4K 16:9 -> 1080p exact
        Assert.Equal((1920, 1080), OpenCap.Core.Recording.VideoEncodingOptions.FitWithin(3840, 2160, 1920, 1080));
        // MacBook Retina 16:10 (3360x2100) -> 1728x1080 (aspect preserved, even)
        Assert.Equal((1728, 1080), OpenCap.Core.Recording.VideoEncodingOptions.FitWithin(3360, 2100, 1920, 1080));
        // 4K -> 720p exact
        Assert.Equal((1280, 720), OpenCap.Core.Recording.VideoEncodingOptions.FitWithin(3840, 2160, 1280, 720));
        // Smaller window never upscaled
        Assert.Equal((800, 600), OpenCap.Core.Recording.VideoEncodingOptions.FitWithin(800, 600, 1920, 1080));
        // Native (null cap) preserves original dimensions
        Assert.Equal((3840, 2160), OpenCap.Core.Recording.VideoEncodingOptions.FitWithin(3840, 2160, null, null));
    }

    [Fact]
    public void SharedRecordingClock_SnapshotCurrentBoundary_DoesNotStopClock()
    {
        long nowUs = 1_000_000;
        var clock = new OpenCap.Core.Recording.SharedRecordingClock("test-clock", () => nowUs);
        Assert.True(clock.TryMap(1_000_000, out long firstAdj));
        Assert.Equal(1_000_000, firstAdj);

        // Hot-switching video segment snapshots boundary WITHOUT stopping the shared clock
        nowUs = 5_000_000;
        (long host, long adj) = clock.SnapshotCurrentBoundary();
        Assert.Equal(5_000_000, host);
        Assert.Equal(5_000_000, adj);
        Assert.Null(clock.StopHostMicroseconds);

        // New video & existing audio tracks MUST keep mapping timestamps cleanly after segment switch!
        Assert.True(clock.TryMap(6_000_000, out long nextAdj));
        Assert.Equal(6_000_000, nextAdj);

        var runs = new List<OpenCap.Core.Recording.SharedAudioRun>();
        clock.MapAudio(OpenCap.Core.Recording.SharedRecordingClock.ToSamples(6_000_000), 960, 48_000, runs);
        Assert.Single(runs);
        Assert.Equal(960, runs[0].Frames);
    }

    [Fact]
    public void SimpleSegment_DraftText_And_TrackLabel_RoundTrip_And_BackwardCompat()
    {
        var store = new MeetingStore(_tempDir);
        MeetingMeta meta = store.CreateMeeting("TwoPass RoundTrip");
        var segments = new List<SimpleSegment>
        {
            new()
            {
                Id = "mic1:1",
                StartMs = 0,
                EndMs = 3500,
                Speaker = "我",
                TrackLabel = "麦克风",
                DraftText = "十字字幕能不能不要每次录制开始才加载",
                Text = "实时字幕能不能不要每次录制开始才加载？"
            }
        };
        store.SaveTranscript(meta, segments);
        List<SimpleSegment> reloaded = store.LoadDetail(meta).Segments;
        Assert.Single(reloaded);
        Assert.Equal("麦克风", reloaded[0].TrackLabel);
        Assert.Equal("十字字幕能不能不要每次录制开始才加载", reloaded[0].DraftText);
        Assert.Equal("实时字幕能不能不要每次录制开始才加载？", reloaded[0].Text);

        // Legacy transcript.json without DraftText / TrackLabel must load cleanly with empty defaults
        string txPath = Path.Combine(meta.FolderPath, "transcript.json");
        File.WriteAllText(txPath, """[{"id":"old1","startMs":0,"endMs":1200,"speaker":"对方","text":"旧版字幕"}]""");
        List<SimpleSegment> legacy = store.LoadDetail(meta).Segments;
        Assert.Single(legacy);
        Assert.Equal("旧版字幕", legacy[0].Text);
        Assert.Equal("", legacy[0].DraftText);
        Assert.Equal("", legacy[0].TrackLabel);
    }

    [Fact]
    public void VoiceprintLibrary_Enroll_Average_Match_Rename_Persist_Works()
    {
        string vpPath = Path.Combine(_tempDir, "voiceprints.json");
        var lib = new VoiceprintLibrary(vpPath);

        float[] aliceVec = new float[64];
        aliceVec[0] = 1f; aliceVec[1] = 0.2f;
        float[] bobVec = new float[64];
        bobVec[10] = 1f; bobVec[11] = -0.3f;

        VoiceprintProfile p1 = lib.EnrollOrUpdate("老张", aliceVec, "campplus.onnx", "测试录入");
        Assert.Equal(1, p1.SampleCount);
        lib.EnrollOrUpdate("李虎", bobVec, "campplus.onnx", "测试录入");

        // Second sample for 老张 averages cleanly and increases SampleCount
        float[] aliceVec2 = new float[64];
        aliceVec2[0] = 0.95f; aliceVec2[1] = 0.25f;
        VoiceprintProfile p1Updated = lib.EnrollOrUpdate("老张", aliceVec2);
        Assert.Equal(2, p1Updated.SampleCount);

        // Reload from disk and verify cosine matching
        var reloaded = new VoiceprintLibrary(vpPath);
        Assert.Equal(2, reloaded.GetSnapshot().Count);

        float[] queryAlice = new float[64];
        queryAlice[0] = 0.98f; queryAlice[1] = 0.22f;
        VoiceprintLibrary.Normalize(queryAlice);
        (VoiceprintProfile? hit, float sim) = reloaded.Match(queryAlice, threshold: 0.50f, modelId: "campplus.onnx");
        Assert.NotNull(hit);
        Assert.Equal("老张", hit!.Name);
        Assert.True(sim > 0.95f);

        // Unrelated vector must not falsely match
        float[] stranger = new float[64];
        stranger[40] = 1f;
        (VoiceprintProfile? miss, _) = reloaded.Match(stranger, threshold: 0.50f, modelId: "campplus.onnx");
        Assert.Null(miss);

        // Rename & delete
        Assert.True(reloaded.Rename(hit.Id, "张经理"));
        Assert.Contains(reloaded.GetSnapshot(), x => x.Name == "张经理");
        Assert.True(reloaded.Delete(hit.Id));
        Assert.Single(reloaded.GetSnapshot());
    }

    [Fact]
    public void AppSemVer_And_UpdateManifest_RoundTrip_Work()
    {
        Assert.True(AppSemVer.TryParse("v3.0.0", out AppSemVer v300));
        Assert.True(AppSemVer.TryParse("3.0.1", out AppSemVer v301));
        Assert.True(AppSemVer.TryParse("3.1.0-beta.1", out AppSemVer v310Beta));
        Assert.True(AppSemVer.TryParse("3.1.0", out AppSemVer v310));
        Assert.True(v301 > v300);
        Assert.True(v310Beta > v301);
        Assert.True(v310 > v310Beta);
        Assert.Equal("3.0.0", v300.ToString());
        Assert.True(v310Beta.IsPrerelease);

        string json = """
        {
          "schema": 1,
          "version": "3.1.0",
          "channel": "stable",
          "notesUrl": "https://github.com/NOBB2333/meeting_summary/releases/tag/v3.1.0",
          "assets": {
            "osx-arm64": {
              "name": "OpenCap-3.1.0-osx-arm64.dmg",
              "url": "https://github.com/NOBB2333/meeting_summary/releases/download/v3.1.0/OpenCap-3.1.0-osx-arm64.dmg",
              "size": 99614720,
              "sha256": "deadbeef"
            }
          }
        }
        """;
        UpdateManifest? manifest = System.Text.Json.JsonSerializer.Deserialize(json, SimpleJsonContext.Default.UpdateManifest);
        Assert.NotNull(manifest);
        Assert.Equal("3.1.0", manifest!.Version);
        UpdateAsset? asset = manifest.FindAsset("OSX-ARM64");
        Assert.NotNull(asset);
        Assert.Equal("OpenCap-3.1.0-osx-arm64.dmg", asset!.Name);
        Assert.Equal("deadbeef", asset.Sha256);
    }

    [Fact]
    public void VoiceprintLibrary_MergeSpeakerLabels_Folds_Multiple_Clusters_Into_One_Name()
    {
        var segments = new List<SimpleSegment>
        {
            new() { Id = "1", Speaker = "说话人 15", Text = "你好" },
            new() { Id = "2", Speaker = "说话人 16", Text = "继续说" },
            new() { Id = "3", Speaker = "说话人 17", Text = "好的" },
            new() { Id = "4", Speaker = "说话人 2", Text = "我是另一位" },
            new() { Id = "5", Speaker = "张三", Text = "本来就是我" }
        };

        int changed = VoiceprintLibrary.MergeSpeakerLabels(segments, ["说话人 15", "说话人 16", "说话人 17"], "张三");

        Assert.Equal(3, changed);
        Assert.Equal(4, segments.Count(s => s.Speaker == "张三"));
        Assert.Equal(1, segments.Count(s => s.Speaker == "说话人 2"));
    }
}
