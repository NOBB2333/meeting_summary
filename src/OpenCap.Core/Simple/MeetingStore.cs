using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenCap.Core.Simple;

public sealed class SimpleSegment
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public long StartMs { get; set; }
    public long EndMs { get; set; }
    public string Speaker { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>First-pass streaming/raw draft text preserved when second-pass offline review revises the segment.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string DraftText { get; set; } = "";
    /// <summary>Origin track tag (e.g. "系统声" / "麦克风") for dual-track transparency.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public string TrackLabel { get; set; } = "";
    /// <summary>When true, excluded from trimmed Capwise-style FFmpeg exports.</summary>
    public bool Deleted { get; set; }

    [JsonIgnore]
    public string TimeLabel => FormatTime(StartMs);

    public static string FormatTime(long ms)
    {
        if (ms < 0) ms = 0;
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }
}

public sealed class MeetingMeta
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];
    public string Title { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public double DurationSeconds { get; set; }
    public string MediaFileName { get; set; } = "";
    public string SourceKind { get; set; } = "recording"; // recording | imported
    public long FileSizeBytes { get; set; }
    public List<string> Tags { get; set; } = [];
    public string FolderPath { get; set; } = "";

    [JsonIgnore]
    public string MediaPath => string.IsNullOrWhiteSpace(MediaFileName) || string.IsNullOrWhiteSpace(FolderPath)
        ? ""
        : Path.Combine(FolderPath, MediaFileName);

    [JsonIgnore]
    public string DurationLabel => SimpleSegment.FormatTime((long)(DurationSeconds * 1000));

    [JsonIgnore]
    public string SizeLabel => FileSizeBytes >= 1_073_741_824
        ? $"{FileSizeBytes / 1_073_741_824.0:F2} GB"
        : FileSizeBytes >= 1_048_576
            ? $"{FileSizeBytes / 1_048_576.0:F1} MB"
            : FileSizeBytes >= 1024 ? $"{FileSizeBytes / 1024.0:F0} KB" : $"{FileSizeBytes} B";
}

public sealed class ActiveTrackFragment
{
    public string Track { get; set; } = ""; // video | system | microphone
    public string FragmentPath { get; set; } = "";
    public string FinalPath { get; set; } = "";
    public long OffsetMs { get; set; }
    public bool Finalized { get; set; }
}

public sealed class ActiveRecordingState
{
    public string MeetingId { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.Now;
    public long AnchorUnixMs { get; set; }
    public int OwnerPid { get; set; }
    public string Status { get; set; } = "recording"; // recording | finalizing | recovery_pending | recovered
    public bool HasVideo { get; set; }
    public bool HasSystemAudio { get; set; }
    public bool HasMicAudio { get; set; }
    public MicSpeakerMode MicSpeakerMode { get; set; } = MicSpeakerMode.SingleUserMe;
    public string LocalUserSpeakerName { get; set; } = "我";
    public long FirstSystemOffsetMs { get; set; }
    public long FirstMicOffsetMs { get; set; }
    public List<string> VideoChunks { get; set; } = [];
    public List<string> SysChunks { get; set; } = [];
    public List<string> MicChunks { get; set; } = [];
    public List<ActiveTrackFragment> ActiveFragments { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
}

public sealed record MeetingRecoveryCallbacks(
    Func<string, string, CancellationToken, Task<bool>> RecoverVideoFragment,
    Func<string, string, CancellationToken, Task<bool>> RecoverAudioFragment,
    Func<IReadOnlyList<string>, string, CancellationToken, Task<bool>> ConcatMedia,
    Func<string, string, string, CancellationToken, Task<bool>> MixAudio,
    Func<string, string, string, CancellationToken, Task<bool>> MuxVideoAudio,
    Func<string, CancellationToken, Task<double>> ProbeDuration,
    Func<int, bool> IsProcessAlive);

public sealed record RecoveredMeetingInfo(MeetingMeta Meta, int SegmentCount, bool HasMedia, bool HasDualTracks);

public sealed record MeetingDetail(
    MeetingMeta Meta,
    List<SimpleSegment> Segments,
    string SummaryMarkdown,
    string Notes);

/// <summary>
/// Dead-simple, reliable folder-per-meeting store:
///   &lt;LibraryDir&gt;/2026-12-22_23-30-00_Title/
///     meeting.json | recording.mp4/.m4a | transcript.json | summary.md | notes.txt
/// Zero lock files, zero POSIX rename journals, zero legacy recovery baggage.
/// </summary>
public sealed class MeetingStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string LibraryDir { get; set; }

    public MeetingStore(string libraryDir)
    {
        LibraryDir = libraryDir;
    }

    public List<MeetingMeta> ListMeetings()
    {
        if (string.IsNullOrWhiteSpace(LibraryDir) || !Directory.Exists(LibraryDir))
            return [];

        var list = new List<MeetingMeta>();
        foreach (string dir in Directory.EnumerateDirectories(LibraryDir))
        {
            string name = Path.GetFileName(dir);
            if (name.StartsWith('.')) continue;

            string metaPath = Path.Combine(dir, "meeting.json");
            if (File.Exists(metaPath))
            {
                try
                {
                    MeetingMeta? meta = JsonSerializer.Deserialize(File.ReadAllText(metaPath), SimpleJsonContext.Default.MeetingMeta);
                    if (meta is not null)
                    {
                        meta.FolderPath = dir;
                        if (string.IsNullOrWhiteSpace(meta.Title)) meta.Title = name;
                        if (!string.IsNullOrWhiteSpace(meta.MediaFileName) && File.Exists(meta.MediaPath))
                            meta.FileSizeBytes = new FileInfo(meta.MediaPath).Length;
                        // Skip empty in-progress recording folders until finalized or crash-recovered.
                        ActiveRecordingState? activeState = LoadRecordingState(dir);
                        if (activeState is not null && activeState.Status is "recording" or "finalizing"
                            && meta.FileSizeBytes == 0 && !File.Exists(Path.Combine(dir, "transcript.json")))
                            continue;
                        list.Add(meta);
                        continue;
                    }
                }
                catch { /* fall through to auto-detect */ }
            }

            // Auto-discover plain folders containing a media file or transcript.json
            string? media = FindPrimaryMedia(dir);
            if (media is not null || File.Exists(Path.Combine(dir, "transcript.json")))
            {
                var info = new DirectoryInfo(dir);
                list.Add(new MeetingMeta
                {
                    Id = name,
                    Title = name,
                    CreatedAt = info.CreationTime,
                    FolderPath = dir,
                    MediaFileName = media is null ? "" : Path.GetFileName(media),
                    FileSizeBytes = media is null ? 0 : new FileInfo(media).Length
                });
            }
        }

        return list.OrderByDescending(m => m.CreatedAt).ToList();
    }

    public MeetingMeta CreateMeeting(string title, string? sourceMediaPath = null, bool copyMedia = false, double durationSeconds = 0, string sourceKind = "recording")
    {
        Directory.CreateDirectory(LibraryDir);
        string id = Guid.NewGuid().ToString("N")[..12];
        string effectiveTitle = string.IsNullOrWhiteSpace(title) ? "未命名会议" : title.Trim();
        string slug = BuildAsciiFolderSlug(effectiveTitle, id);
        string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        string folder = EnsureUniqueDir(Path.Combine(LibraryDir, $"{stamp}_{slug}"));
        Directory.CreateDirectory(folder);

        string mediaFileName = "";
        long fileSize = 0;
        if (!string.IsNullOrWhiteSpace(sourceMediaPath) && File.Exists(sourceMediaPath))
        {
            string ext = Path.GetExtension(sourceMediaPath);
            mediaFileName = "recording" + (string.IsNullOrEmpty(ext) ? ".mp4" : ext);
            string dest = Path.Combine(folder, mediaFileName);
            if (copyMedia)
                File.Copy(sourceMediaPath, dest, overwrite: true);
            else if (!string.Equals(Path.GetFullPath(sourceMediaPath), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
                File.Move(sourceMediaPath, dest, overwrite: true);
            fileSize = new FileInfo(dest).Length;
        }

        var meta = new MeetingMeta
        {
            Id = id,
            Title = string.IsNullOrWhiteSpace(title) ? stamp : title.Trim(),
            CreatedAt = DateTimeOffset.Now,
            DurationSeconds = durationSeconds,
            MediaFileName = mediaFileName,
            SourceKind = sourceKind,
            FileSizeBytes = fileSize,
            FolderPath = folder
        };
        SaveMeta(meta);
        return meta;
    }

    public MeetingDetail LoadDetail(MeetingMeta meta)
    {
        var segments = new List<SimpleSegment>();
        string txPath = Path.Combine(meta.FolderPath, "transcript.json");
        if (File.Exists(txPath))
        {
            try
            {
                segments = JsonSerializer.Deserialize(File.ReadAllText(txPath), SimpleJsonContext.Default.ListSimpleSegment) ?? [];
            }
            catch { }
        }
        string summaryPath = Path.Combine(meta.FolderPath, "summary.md");
        string summary = File.Exists(summaryPath) ? File.ReadAllText(summaryPath) : "";
        string notesPath = Path.Combine(meta.FolderPath, "notes.txt");
        string notes = File.Exists(notesPath) ? File.ReadAllText(notesPath) : "";
        return new MeetingDetail(meta, segments, summary, notes);
    }

    public const string RecordingStateFileName = "recording.state.json";
    public const string TranscriptJournalFileName = "transcript.jsonl";

    public (MeetingMeta Meta, string FragmentsDir) BeginActiveRecording(
        string title,
        bool hasVideo,
        bool hasSystemAudio,
        bool hasMicAudio,
        MicSpeakerMode micSpeakerMode,
        string localUserSpeakerName,
        long anchorUnixMs,
        int ownerPid)
    {
        Directory.CreateDirectory(LibraryDir);
        string id = Guid.NewGuid().ToString("N")[..12];
        string effectiveTitle = string.IsNullOrWhiteSpace(title) ? "未命名会议" : title.Trim();
        string slug = BuildAsciiFolderSlug(effectiveTitle, id);
        string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        string folder = EnsureUniqueDir(Path.Combine(LibraryDir, $"{stamp}_{slug}"));
        string fragmentsDir = Path.Combine(folder, "fragments");
        string tracksDir = Path.Combine(folder, "tracks");
        Directory.CreateDirectory(fragmentsDir);
        Directory.CreateDirectory(tracksDir);

        var meta = new MeetingMeta
        {
            Id = id,
            Title = effectiveTitle,
            CreatedAt = DateTimeOffset.Now,
            DurationSeconds = 0,
            MediaFileName = "",
            SourceKind = "recording",
            FileSizeBytes = 0,
            FolderPath = folder
        };
        SaveMeta(meta);

        var state = new ActiveRecordingState
        {
            MeetingId = id,
            Title = effectiveTitle,
            StartedAt = meta.CreatedAt,
            AnchorUnixMs = anchorUnixMs,
            OwnerPid = ownerPid,
            Status = "recording",
            HasVideo = hasVideo,
            HasSystemAudio = hasSystemAudio,
            HasMicAudio = hasMicAudio,
            MicSpeakerMode = micSpeakerMode,
            LocalUserSpeakerName = string.IsNullOrWhiteSpace(localUserSpeakerName) ? "我" : localUserSpeakerName.Trim(),
            UpdatedAt = DateTimeOffset.Now
        };
        SaveRecordingState(meta, state);
        return (meta, fragmentsDir);
    }

    public void SaveRecordingState(MeetingMeta meta, ActiveRecordingState state)
    {
        if (string.IsNullOrWhiteSpace(meta.FolderPath)) return;
        state.UpdatedAt = DateTimeOffset.Now;
        Directory.CreateDirectory(meta.FolderPath);
        WriteAtomic(Path.Combine(meta.FolderPath, RecordingStateFileName),
            JsonSerializer.Serialize(state, SimpleJsonContext.Utf8.ActiveRecordingState));
    }

    public static ActiveRecordingState? LoadRecordingState(string folderPath)
    {
        string path = Path.Combine(folderPath, RecordingStateFileName);
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize(File.ReadAllText(path), SimpleJsonContext.Utf8.ActiveRecordingState); }
        catch { return null; }
    }

    public static void DeleteRecordingState(string folderPath)
    {
        string path = Path.Combine(folderPath, RecordingStateFileName);
        if (File.Exists(path)) try { File.Delete(path); } catch { }
    }

    public void AppendTranscriptLines(MeetingMeta meta, IReadOnlyList<SimpleSegment> deltas, bool flushToDisk = false)
    {
        if (string.IsNullOrWhiteSpace(meta.FolderPath) || deltas.Count == 0) return;
        Directory.CreateDirectory(meta.FolderPath);
        string path = Path.Combine(meta.FolderPath, TranscriptJournalFileName);
        var sb = new System.Text.StringBuilder(deltas.Count * 160);
        foreach (SimpleSegment seg in deltas)
        {
            sb.Append(JsonSerializer.Serialize(seg, SimpleJsonContext.Compact.SimpleSegment));
            sb.Append('\n');
        }
        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(sb.ToString());
        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        fs.Write(utf8);
        fs.Flush(flushToDisk);
    }

    public static void FlushTranscriptJournalToDisk(MeetingMeta meta)
    {
        if (string.IsNullOrWhiteSpace(meta.FolderPath)) return;
        string path = Path.Combine(meta.FolderPath, TranscriptJournalFileName);
        if (!File.Exists(path)) return;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            fs.Flush(flushToDisk: true);
        }
        catch { }
    }

    public static List<SimpleSegment> ReplayTranscriptJsonl(string folderPath)
    {
        string path = Path.Combine(folderPath, TranscriptJournalFileName);
        if (!File.Exists(path)) return [];
        var map = new Dictionary<string, SimpleSegment>(StringComparer.Ordinal);
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs, System.Text.Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                try
                {
                    SimpleSegment? seg = JsonSerializer.Deserialize(line, SimpleJsonContext.Compact.SimpleSegment);
                    if (seg is not null && !string.IsNullOrWhiteSpace(seg.Id))
                        map[seg.Id] = seg;
                }
                catch
                {
                    // Tolerate a partially-written trailing line from a hard process crash.
                }
            }
        }
        catch { }
        return map.Values.OrderBy(s => s.StartMs).ToList();
    }

    /// <summary>
    /// Scans LibraryDir for interrupted recordings (active recording.state.json whose owner PID is dead),
    /// non-destructively recovers valid media fragments and transcript.jsonl into playable files.
    /// </summary>
    public async Task<List<RecoveredMeetingInfo>> RecoverIncompleteRecordingsAsync(
        MeetingRecoveryCallbacks callbacks,
        CancellationToken cancellationToken = default)
    {
        var recovered = new List<RecoveredMeetingInfo>();
        if (string.IsNullOrWhiteSpace(LibraryDir) || !Directory.Exists(LibraryDir))
            return recovered;

        foreach (string dir in Directory.EnumerateDirectories(LibraryDir))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string name = Path.GetFileName(dir);
            if (name.StartsWith('.')) continue;

            ActiveRecordingState? state = LoadRecordingState(dir);
            if (state is null
                || string.Equals(state.Status, "recovered", StringComparison.OrdinalIgnoreCase)
                || string.Equals(state.Status, "preserved", StringComparison.OrdinalIgnoreCase))
                continue;
            if (state.OwnerPid > 0 && callbacks.IsProcessAlive(state.OwnerPid))
                continue;

            try
            {
                RecoveredMeetingInfo? info = await RecoverSingleFolderAsync(dir, state, callbacks, cancellationToken)
                    .ConfigureAwait(false);
                if (info is not null)
                    recovered.Add(info);
            }
            catch { /* Leave folder untouched so user/next boot can retry safely. */ }
        }
        return recovered;
    }

    private async Task<RecoveredMeetingInfo?> RecoverSingleFolderAsync(
        string dir,
        ActiveRecordingState state,
        MeetingRecoveryCallbacks callbacks,
        CancellationToken ct)
    {
        string lockPath = Path.Combine(dir, ".recovery.lock");
        FileStream lockStream;
        try
        {
            lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }

        try
        {
            MeetingMeta meta = LoadMetaOrDefault(dir, state);
            string fragmentsDir = Path.Combine(dir, "fragments");
            string tracksDir = Path.Combine(dir, "tracks");
            Directory.CreateDirectory(tracksDir);

            string existingPrimaryPath = !string.IsNullOrWhiteSpace(meta.MediaFileName) ? meta.MediaPath : "";
            double existingPrimaryDuration = 0;
            bool existingPrimaryValid = false;
            bool existingPrimaryUnprobedNonEmpty = false;
            // Probe explicit recording.mp4 / recording.m4a on disk even if SaveMeta() didn't run before crash!
            var primaryCandidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(existingPrimaryPath)) primaryCandidates.Add(existingPrimaryPath);
            primaryCandidates.Add(Path.Combine(dir, "recording.mp4"));
            primaryCandidates.Add(Path.Combine(dir, "recording.m4a"));
            foreach (string candidate in primaryCandidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!NonEmptyFile(candidate)) continue;
                try
                {
                    double dur = await callbacks.ProbeDuration(candidate, ct).ConfigureAwait(false);
                    if (dur > existingPrimaryDuration)
                    {
                        existingPrimaryPath = candidate;
                        existingPrimaryDuration = dur;
                        existingPrimaryValid = true;
                        meta.MediaFileName = Path.GetFileName(candidate);
                        meta.FileSizeBytes = new FileInfo(candidate).Length;
                        meta.DurationSeconds = dur;
                    }
                    else if (dur <= 0 && !existingPrimaryValid)
                    {
                        existingPrimaryUnprobedNonEmpty = true;
                    }
                }
                catch
                {
                    if (!existingPrimaryValid)
                        existingPrimaryUnprobedNonEmpty = true;
                }
            }

            string existingSysTrack = Path.Combine(tracksDir, "system.m4a");
            string existingMicTrack = Path.Combine(tracksDir, "microphone.m4a");
            bool existingHasSys = NonEmptyFile(existingSysTrack);
            bool existingHasMic = NonEmptyFile(existingMicTrack);

            List<string> rawVideos = CollectTrackChunks(dir, fragmentsDir, state, "video", state.VideoChunks, "v_*.mp4", ".opencap-tmp-*.mp4", "master_video.mp4");
            List<string> rawSys = CollectTrackChunks(dir, fragmentsDir, state, "system", state.SysChunks, "sys_*.m4a", null, "master_sys.m4a");
            List<string> rawMic = CollectTrackChunks(dir, fragmentsDir, state, "microphone", state.MicChunks, "mic_*.m4a", null, "master_mic.m4a");

            bool hasUnmappedTempAudio = false;
            if (Directory.Exists(fragmentsDir))
            {
                var mapped = new HashSet<string>(
                    state.ActiveFragments.SelectMany(f => new[] { ResolveFull(dir, f.FragmentPath), ResolveFull(dir, f.FinalPath) })
                        .Concat(rawSys)
                        .Concat(rawMic)
                        .Where(p => !string.IsNullOrEmpty(p)),
                    StringComparer.OrdinalIgnoreCase);

                foreach (string tmp in Directory.EnumerateFiles(fragmentsDir, ".opencap-tmp-*.m4a").OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    if (!NonEmptyFile(tmp) || mapped.Contains(tmp)) continue;
                    if (state.HasSystemAudio && !state.HasMicAudio) rawSys.Add(tmp);
                    else if (state.HasMicAudio && !state.HasSystemAudio) rawMic.Add(tmp);
                    else hasUnmappedTempAudio = true;
                }
            }

            string recWorkDir = Path.Combine(dir, $".recovered_tmp_{Guid.NewGuid():N}");
            Directory.CreateDirectory(recWorkDir);
            try
            {
                bool partialFailure = hasUnmappedTempAudio || (existingPrimaryUnprobedNonEmpty && !existingPrimaryValid);
                (List<string> okVideos, bool vidFail) = await RecoverChunkListStrictAsync(rawVideos, recWorkDir, "rv", ".mp4", callbacks.RecoverVideoFragment, ct).ConfigureAwait(false);
                (List<string> okSys, bool sysFail) = await RecoverChunkListStrictAsync(rawSys, recWorkDir, "rsys", ".m4a", callbacks.RecoverAudioFragment, ct).ConfigureAwait(false);
                (List<string> okMic, bool micFail) = await RecoverChunkListStrictAsync(rawMic, recWorkDir, "rmic", ".m4a", callbacks.RecoverAudioFragment, ct).ConfigureAwait(false);
                partialFailure |= vidFail || sysFail || micFail;

                (string? sysMaster, bool sysConcatFail) = await ConcatStrictAsync(okSys, Path.Combine(recWorkDir, "sys_master.m4a"), callbacks.ConcatMedia, ct).ConfigureAwait(false);
                (string? micMaster, bool micConcatFail) = await ConcatStrictAsync(okMic, Path.Combine(recWorkDir, "mic_master.m4a"), callbacks.ConcatMedia, ct).ConfigureAwait(false);
                partialFailure |= sysConcatFail || micConcatFail;

                bool hasSys = existingHasSys;
                bool hasMic = existingHasMic;
                if (!hasSys && sysMaster is not null && NonEmptyFile(sysMaster))
                {
                    string tmpSys = existingSysTrack + ".tmp";
                    File.Copy(sysMaster, tmpSys, overwrite: true);
                    File.Move(tmpSys, existingSysTrack, overwrite: true);
                    hasSys = true;
                }
                if (!hasMic && micMaster is not null && NonEmptyFile(micMaster))
                {
                    string tmpMic = existingMicTrack + ".tmp";
                    File.Copy(micMaster, tmpMic, overwrite: true);
                    File.Move(tmpMic, existingMicTrack, overwrite: true);
                    hasMic = true;
                }
                if ((hasSys || hasMic) && !File.Exists(Path.Combine(tracksDir, "tracks.json")))
                {
                    SaveDualTrackManifest(meta, new DualTrackManifest
                    {
                        AnchorUnixMs = state.AnchorUnixMs,
                        SystemOffsetMs = state.FirstSystemOffsetMs,
                        MicOffsetMs = state.FirstMicOffsetMs,
                        MicSpeakerMode = state.MicSpeakerMode,
                        HasSystemTrack = hasSys,
                        HasMicTrack = hasMic,
                        SystemTrackFile = "tracks/system.m4a",
                        MicTrackFile = "tracks/microphone.m4a",
                        AudioFilterApplied = "crash-recovered"
                    });
                }

                // NEVER overwrite an already-valid primary media file with a partial/degraded recovery output!
                bool hasMedia = existingPrimaryValid;
                if (!existingPrimaryValid)
                {
                    string? sysForMix = sysMaster ?? (hasSys ? existingSysTrack : null);
                    string? micForMix = micMaster ?? (hasMic ? existingMicTrack : null);
                    string? audioMaster = null;
                    if (sysForMix is not null && micForMix is not null)
                    {
                        string mixPath = Path.Combine(recWorkDir, "mix.m4a");
                        if (await callbacks.MixAudio(sysForMix, micForMix, mixPath, ct).ConfigureAwait(false) && NonEmptyFile(mixPath))
                            audioMaster = mixPath;
                        else
                            partialFailure = true;
                    }
                    else
                    {
                        audioMaster = sysForMix ?? micForMix;
                    }

                    (string? videoMaster, bool vidConcatFail) = await ConcatStrictAsync(okVideos, Path.Combine(recWorkDir, "vid_master.mp4"), callbacks.ConcatMedia, ct).ConfigureAwait(false);
                    partialFailure |= vidConcatFail;

                    string? finalTemp = null;
                    string finalName = "";
                    if (videoMaster is not null && audioMaster is not null)
                    {
                        string muxPath = Path.Combine(recWorkDir, "final.mp4");
                        if (await callbacks.MuxVideoAudio(videoMaster, audioMaster, muxPath, ct).ConfigureAwait(false) && NonEmptyFile(muxPath))
                        {
                            finalTemp = muxPath;
                            finalName = "recording.mp4";
                        }
                        else partialFailure = true;
                    }
                    else if (videoMaster is not null && (!state.HasSystemAudio && !state.HasMicAudio || !partialFailure))
                    {
                        finalTemp = videoMaster;
                        finalName = "recording.mp4";
                    }
                    else if (audioMaster is not null && (!state.HasVideo || !partialFailure))
                    {
                        finalTemp = audioMaster;
                        finalName = "recording.m4a";
                    }

                    if (finalTemp is not null && NonEmptyFile(finalTemp))
                    {
                        double candidateDur = 0;
                        try { candidateDur = await callbacks.ProbeDuration(finalTemp, ct).ConfigureAwait(false); } catch { }
                        string dest = Path.Combine(dir, finalName);
                        if ((existingPrimaryUnprobedNonEmpty && !existingPrimaryValid) || (NonEmptyFile(dest) && candidateDur <= existingPrimaryDuration))
                        {
                            // Preserve original non-empty file untouched when probe failed or candidate isn't demonstrably longer;
                            // save recovered candidate alongside it for manual review.
                            string sideName = Path.GetFileNameWithoutExtension(finalName) + ".recovered" + Path.GetExtension(finalName);
                            string sideDest = Path.Combine(dir, sideName);
                            string sideTmp = sideDest + ".recover_tmp";
                            File.Move(finalTemp, sideTmp, overwrite: true);
                            File.Move(sideTmp, sideDest, overwrite: true);
                            partialFailure = true;
                        }
                        else
                        {
                            string tmpDest = dest + ".recover_tmp";
                            File.Move(finalTemp, tmpDest, overwrite: true);
                            File.Move(tmpDest, dest, overwrite: true);
                            meta.MediaFileName = finalName;
                            meta.FileSizeBytes = new FileInfo(dest).Length;
                            if (candidateDur > 0) meta.DurationSeconds = candidateDur;
                            hasMedia = true;
                        }
                    }
                }

                List<SimpleSegment> replayed = ReplayTranscriptJsonl(dir);
                int existingCount = 0;
                string txPath = Path.Combine(dir, "transcript.json");
                if (File.Exists(txPath))
                {
                    try { existingCount = (JsonSerializer.Deserialize(File.ReadAllText(txPath), SimpleJsonContext.Default.ListSimpleSegment) ?? []).Count; }
                    catch { }
                }
                if (replayed.Count > existingCount)
                    SaveTranscript(meta, replayed);

                int finalSegCount = Math.Max(existingCount, replayed.Count);
                if (!hasMedia && finalSegCount == 0 && !partialFailure)
                {
                    state.Status = "recovered";
                    SaveRecordingState(meta, state);
                    return null;
                }

                SaveMeta(meta);
                state.Status = partialFailure ? "recovery_pending" : "recovered";
                SaveRecordingState(meta, state);
                return hasMedia || finalSegCount > 0
                    ? new RecoveredMeetingInfo(meta, finalSegCount, hasMedia, hasSys && hasMic)
                    : null;
            }
            finally
            {
                try { if (Directory.Exists(recWorkDir)) Directory.Delete(recWorkDir, recursive: true); } catch { }
            }
        }
        finally
        {
            lockStream.Dispose();
            try { File.Delete(lockPath); } catch { }
        }
    }

    private static MeetingMeta LoadMetaOrDefault(string dir, ActiveRecordingState state)
    {
        string metaPath = Path.Combine(dir, "meeting.json");
        if (File.Exists(metaPath))
        {
            try
            {
                MeetingMeta? meta = JsonSerializer.Deserialize(File.ReadAllText(metaPath), SimpleJsonContext.Default.MeetingMeta);
                if (meta is not null) { meta.FolderPath = dir; return meta; }
            }
            catch { }
        }
        return new MeetingMeta
        {
            Id = string.IsNullOrWhiteSpace(state.MeetingId) ? Path.GetFileName(dir) : state.MeetingId,
            Title = string.IsNullOrWhiteSpace(state.Title) ? Path.GetFileName(dir) : state.Title,
            CreatedAt = state.StartedAt,
            FolderPath = dir,
            SourceKind = "recording"
        };
    }

    private static string ResolveFull(string meetingDir, string? relOrAbs)
    {
        if (string.IsNullOrWhiteSpace(relOrAbs)) return "";
        return Path.IsPathRooted(relOrAbs) ? relOrAbs : Path.Combine(meetingDir, relOrAbs);
    }

    private static List<string> CollectTrackChunks(
        string meetingDir,
        string fragmentsDir,
        ActiveRecordingState state,
        string trackId,
        List<string> finalizedList,
        string rawPattern,
        string? tempPattern,
        string fallbackMaster)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>();
        foreach (string rel in finalizedList)
        {
            string full = ResolveFull(meetingDir, rel);
            if (!string.IsNullOrEmpty(full) && NonEmptyFile(full) && seen.Add(full)) result.Add(full);
        }
        foreach (ActiveTrackFragment frag in state.ActiveFragments.Where(f => string.Equals(f.Track, trackId, StringComparison.OrdinalIgnoreCase)))
        {
            string finalFull = ResolveFull(meetingDir, frag.FinalPath);
            string fragFull = ResolveFull(meetingDir, frag.FragmentPath);
            if (!string.IsNullOrEmpty(finalFull) && NonEmptyFile(finalFull)) { if (seen.Add(finalFull)) result.Add(finalFull); }
            else if (!string.IsNullOrEmpty(fragFull) && NonEmptyFile(fragFull)) { if (seen.Add(fragFull)) result.Add(fragFull); }
        }
        if (Directory.Exists(fragmentsDir))
        {
            foreach (string file in Directory.EnumerateFiles(fragmentsDir, rawPattern).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                if (NonEmptyFile(file) && seen.Add(file)) result.Add(file);
            if (!string.IsNullOrEmpty(tempPattern))
            {
                foreach (string file in Directory.EnumerateFiles(fragmentsDir, tempPattern).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                    if (NonEmptyFile(file) && seen.Add(file)) result.Add(file);
            }
            if (result.Count == 0)
            {
                string masterPath = Path.Combine(fragmentsDir, fallbackMaster);
                if (NonEmptyFile(masterPath)) result.Add(masterPath);
            }
        }
        return result;
    }

    private static async Task<(List<string> Output, bool HadFailure)> RecoverChunkListStrictAsync(
        List<string> rawChunks,
        string workDir,
        string prefix,
        string ext,
        Func<string, string, CancellationToken, Task<bool>> recoverFn,
        CancellationToken ct)
    {
        var output = new List<string>();
        bool failed = false;
        for (int i = 0; i < rawChunks.Count; i++)
        {
            string dst = Path.Combine(workDir, $"{prefix}_{i + 1:D3}{ext}");
            if (await recoverFn(rawChunks[i], dst, ct).ConfigureAwait(false) && NonEmptyFile(dst))
                output.Add(dst);
            else
                failed = true;
        }
        return (output, failed);
    }

    private static async Task<(string? Path, bool Failed)> ConcatStrictAsync(
        List<string> chunks,
        string destination,
        Func<IReadOnlyList<string>, string, CancellationToken, Task<bool>> concatFn,
        CancellationToken ct)
    {
        if (chunks.Count == 0) return (null, false);
        if (chunks.Count == 1) return (chunks[0], false);
        bool ok = await concatFn(chunks, destination, ct).ConfigureAwait(false) && NonEmptyFile(destination);
        return ok ? (destination, false) : (null, true);
    }

    private static bool NonEmptyFile(string path)
        => File.Exists(path) && new FileInfo(path).Length > 0;

    public void SaveMeta(MeetingMeta meta) => WriteAtomic(Path.Combine(meta.FolderPath, "meeting.json"), JsonSerializer.Serialize(meta, SimpleJsonContext.Utf8.MeetingMeta));
    public void SaveTranscript(MeetingMeta meta, IReadOnlyList<SimpleSegment> segments)
    {
        List<SimpleSegment> list = segments as List<SimpleSegment> ?? segments.ToList();
        WriteAtomic(Path.Combine(meta.FolderPath, "transcript.json"), JsonSerializer.Serialize(list, SimpleJsonContext.Utf8.ListSimpleSegment));
        SyncSidecarSrt(meta, list);
    }

    public static string GetSidecarSrtPath(MeetingMeta meta)
    {
        string srtName = !string.IsNullOrWhiteSpace(meta.MediaFileName)
            ? Path.ChangeExtension(meta.MediaFileName, ".srt")
            : "transcript.srt";
        return Path.Combine(meta.FolderPath, srtName);
    }

    public static bool EnsureSidecarSrt(MeetingMeta meta, IReadOnlyList<SimpleSegment> segments)
    {
        if (string.IsNullOrWhiteSpace(meta.FolderPath)) return false;
        string srtPath = GetSidecarSrtPath(meta);
        if (File.Exists(srtPath)) return true;
        return SyncSidecarSrt(meta, segments);
    }

    private static bool SyncSidecarSrt(MeetingMeta meta, IReadOnlyList<SimpleSegment> segments)
    {
        if (string.IsNullOrWhiteSpace(meta.FolderPath)) return false;
        string srtPath = GetSidecarSrtPath(meta);
        List<SimpleSegment> active = segments.Where(s => !s.Deleted && !string.IsNullOrWhiteSpace(s.Text)).ToList();
        if (active.Count == 0)
        {
            if (File.Exists(srtPath)) try { File.Delete(srtPath); } catch { }
            return false;
        }
        try
        {
            SimpleExporter.WriteAtomic(srtPath, SimpleExporter.BuildSrt(active));
            return true;
        }
        catch { return false; }
    }
    public void SaveSummary(MeetingMeta meta, string markdown) => WriteAtomic(Path.Combine(meta.FolderPath, "summary.md"), markdown);
    public void SaveNotes(MeetingMeta meta, string notes) => WriteAtomic(Path.Combine(meta.FolderPath, "notes.txt"), notes);

    public void SaveDualTrackManifest(MeetingMeta meta, DualTrackManifest manifest)
    {
        string dir = Path.Combine(meta.FolderPath, "tracks");
        Directory.CreateDirectory(dir);
        WriteAtomic(Path.Combine(dir, "tracks.json"), JsonSerializer.Serialize(manifest, SimpleJsonContext.Utf8.DualTrackManifest));
    }

    public DualTrackManifest? LoadDualTrackManifest(MeetingMeta meta)
    {
        string path = Path.Combine(meta.FolderPath, "tracks", "tracks.json");
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize(File.ReadAllText(path), SimpleJsonContext.Utf8.DualTrackManifest); }
        catch { return null; }
    }

    public void SaveCorrectionSnapshot(MeetingMeta meta, TranscriptCorrectionSnapshot snapshot)
        => WriteAtomic(Path.Combine(meta.FolderPath, "transcript_correction.json"), JsonSerializer.Serialize(snapshot, SimpleJsonContext.Utf8.TranscriptCorrectionSnapshot));

    public TranscriptCorrectionSnapshot? LoadCorrectionSnapshot(MeetingMeta meta)
    {
        string path = Path.Combine(meta.FolderPath, "transcript_correction.json");
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize(File.ReadAllText(path), SimpleJsonContext.Utf8.TranscriptCorrectionSnapshot); }
        catch { return null; }
    }

    public void ClearCorrectionSnapshot(MeetingMeta meta)
    {
        string path = Path.Combine(meta.FolderPath, "transcript_correction.json");
        if (File.Exists(path)) File.Delete(path);
    }

    public MeetingMeta RenameMeeting(MeetingMeta meta, string newTitle)
    {
        meta.Title = newTitle.Trim();
        SaveMeta(meta);
        return meta;
    }

    public void DeleteMeeting(MeetingMeta meta, bool moveToRecycleBin = false)
    {
        if (string.IsNullOrWhiteSpace(meta.FolderPath) || !Directory.Exists(meta.FolderPath))
            return;
        if (moveToRecycleBin)
            RecycleBin.MoveDirectoryToTrash(meta.FolderPath);
        else
            Directory.Delete(meta.FolderPath, recursive: true);
    }

    public Task<MeetingMeta> CreateMeetingAsync(
        string title,
        string sourceMediaPath,
        bool copyMedia = true,
        double durationSeconds = 0,
        string sourceKind = "recorded",
        CancellationToken cancellationToken = default)
        => Task.Run(() => CreateMeeting(title, sourceMediaPath, copyMedia, durationSeconds, sourceKind), cancellationToken);

    public Task DeleteMeetingAsync(MeetingMeta meta, bool moveToRecycleBin = false, CancellationToken cancellationToken = default)
        => Task.Run(() => DeleteMeeting(meta, moveToRecycleBin), cancellationToken);

    public Task SaveTranscriptAsync(MeetingMeta meta, List<SimpleSegment> segments)
    {
        List<SimpleSegment> snapshot = segments.Select(s => new SimpleSegment
        {
            Id = s.Id, StartMs = s.StartMs, EndMs = s.EndMs, Speaker = s.Speaker,
            TrackLabel = s.TrackLabel, DraftText = s.DraftText, Text = s.Text, Deleted = s.Deleted
        }).ToList();
        return Task.Run(() => SaveTranscript(meta, snapshot));
    }

    public Task SaveSummaryAsync(MeetingMeta meta, string markdown)
        => Task.Run(() => SaveSummary(meta, markdown));

    public Task SaveNotesAsync(MeetingMeta meta, string notes)
        => Task.Run(() => SaveNotes(meta, notes));

    public Task<MeetingMeta> RenameMeetingAsync(MeetingMeta meta, string newTitle)
        => Task.Run(() => RenameMeeting(meta, newTitle));

    private static string? FindPrimaryMedia(string dir)
    {
        foreach (string ext in new[] { "*.mp4", "*.m4a", "*.mkv", "*.mov", "*.wav", "*.mp3" })
        {
            string? found = Directory.EnumerateFiles(dir, ext).FirstOrDefault();
            if (found is not null) return found;
        }
        return null;
    }

    private static void WriteAtomic(string path, string content)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, content);
        File.Move(tmp, path, overwrite: true);
    }

    private static string EnsureUniqueDir(string basePath)
    {
        if (!Directory.Exists(basePath)) return basePath;
        for (int i = 2; i < 1000; i++)
        {
            string candidate = $"{basePath}_{i}";
            if (!Directory.Exists(candidate)) return candidate;
        }
        return basePath + "_" + Guid.NewGuid().ToString("N")[..4];
    }

    /// <summary>
    /// Builds a pure-ASCII folder slug so Windows Media Foundation / MFPlay never receives
    /// percent-encoded UTF-8 directory paths (which fail with 0x80070003). Full titles stay in meeting.json.
    /// </summary>
    private static string BuildAsciiFolderSlug(string name, string id)
    {
        var sb = new System.Text.StringBuilder(Math.Min(name.Length, 32));
        bool lastUnderscore = false;
        foreach (char c in name.Trim())
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '-')
            {
                sb.Append(c);
                lastUnderscore = false;
            }
            else if (!lastUnderscore && sb.Length > 0 && (c == ' ' || c == '_' || c == ':'))
            {
                sb.Append('_');
                lastUnderscore = true;
            }
            if (sb.Length >= 28) break;
        }
        string ascii = sb.ToString().Trim('_');
        return string.IsNullOrEmpty(ascii) ? id : $"{ascii}_{id[..6]}";
    }
}
