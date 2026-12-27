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

    public void DeleteMeeting(MeetingMeta meta)
    {
        if (!string.IsNullOrWhiteSpace(meta.FolderPath) && Directory.Exists(meta.FolderPath))
            Directory.Delete(meta.FolderPath, recursive: true);
    }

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
