using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;

namespace OpenCap.Core.Simple;

/// <summary>Exports meeting transcripts and summaries to TXT, Markdown, SRT, JSON, or minimal valid DOCX.</summary>
public static class SimpleExporter
{
    public static Task ExportTranscriptAsync(string outputPath, MeetingDetail detail, bool includeDeleted = false)
    {
        MeetingDetail snapshot = detail with
        {
            Segments = detail.Segments.Select(s => new SimpleSegment
            {
                Id = s.Id, StartMs = s.StartMs, EndMs = s.EndMs, Speaker = s.Speaker,
                TrackLabel = s.TrackLabel, DraftText = s.DraftText, Text = s.Text, Deleted = s.Deleted
            }).ToList()
        };
        return Task.Run(() => ExportTranscript(outputPath, snapshot, includeDeleted));
    }

    public static Task ExportMarkdownOrWordAsync(string outputPath, string title, string markdown)
        => Task.Run(() => ExportMarkdownOrWord(outputPath, title, markdown));

    public static void ExportTranscript(string outputPath, MeetingDetail detail, bool includeDeleted = false)
    {
        string ext = Path.GetExtension(outputPath).ToLowerInvariant();
        IEnumerable<SimpleSegment> segs = includeDeleted ? detail.Segments : detail.Segments.Where(s => !s.Deleted);
        List<SimpleSegment> list = segs.ToList();

        switch (ext)
        {
            case ".srt":
                WriteAtomic(outputPath, BuildSrt(list));
                break;
            case ".json":
                WriteAtomic(outputPath, JsonSerializer.Serialize(list, SimpleJsonContext.Utf8.ListSimpleSegment));
                break;
            case ".md":
                WriteAtomic(outputPath, BuildMarkdown(detail.Meta.Title, list));
                break;
            case ".docx":
                WriteDocx(outputPath, detail.Meta.Title, list.Select(s => $"[{s.TimeLabel}] {(string.IsNullOrWhiteSpace(s.Speaker) ? "" : s.Speaker + "：")}{s.Text}"));
                break;
            default:
                WriteAtomic(outputPath, BuildText(list));
                break;
        }
    }

    public static void ExportMarkdownOrWord(string outputPath, string title, string markdown)
    {
        if (outputPath.EndsWith(".docx", StringComparison.OrdinalIgnoreCase))
            WriteDocx(outputPath, title, markdown.Split('\n').Select(l => l.TrimEnd('\r')));
        else
            WriteAtomic(outputPath, markdown);
    }

    private static string BuildText(List<SimpleSegment> segs)
        => string.Join(Environment.NewLine, segs.Select(s =>
            $"[{s.TimeLabel}] {(string.IsNullOrWhiteSpace(s.Speaker) ? "" : s.Speaker + "：")}{s.Text}"));

    private static string BuildMarkdown(string title, List<SimpleSegment> segs)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {title}");
        sb.AppendLine();
        foreach (SimpleSegment s in segs)
        {
            string spk = string.IsNullOrWhiteSpace(s.Speaker) ? "" : $"**{s.Speaker}** ";
            sb.AppendLine($"- `{s.TimeLabel}` {spk}{s.Text}");
        }
        return sb.ToString();
    }

    public static string BuildSrt(IReadOnlyList<SimpleSegment> segs)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < segs.Count; i++)
        {
            SimpleSegment s = segs[i];
            long end = s.EndMs > s.StartMs ? s.EndMs : s.StartMs + 2500;
            sb.AppendLine((i + 1).ToString());
            sb.AppendLine($"{FormatSrtTime(s.StartMs)} --> {FormatSrtTime(end)}");
            sb.AppendLine(string.IsNullOrWhiteSpace(s.Speaker) ? s.Text : $"{s.Speaker}: {s.Text}");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static string FormatSrtTime(long ms)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2},{ts.Milliseconds:D3}";
    }

    internal static void WriteAtomic(string path, string text)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, text, Encoding.UTF8);
        File.Move(tmp, path, overwrite: true);
    }

    private static void WriteDocx(string path, string title, IEnumerable<string> lines)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = path + ".tmp";
        if (File.Exists(tmp)) File.Delete(tmp);

        using (ZipArchive zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
        {
            WriteZipText(zip, "[Content_Types].xml", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>
                </Types>
                """);
            WriteZipText(zip, "_rels/.rels", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                  <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/>
                </Relationships>
                """);

            ZipArchiveEntry docEntry = zip.CreateEntry("word/document.xml");
            using Stream s = docEntry.Open();
            using var w = XmlWriter.Create(s, new XmlWriterSettings { Encoding = Encoding.UTF8 });
            const string ns = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
            w.WriteStartDocument(true);
            w.WriteStartElement("w", "document", ns);
            w.WriteStartElement("w", "body", ns);
            WriteParagraph(w, ns, title, bold: true);
            foreach (string line in lines) WriteParagraph(w, ns, line, bold: false);
            w.WriteEndElement();
            w.WriteEndElement();
            w.WriteEndDocument();
        }
        File.Move(tmp, path, overwrite: true);
    }

    private static void WriteParagraph(XmlWriter w, string ns, string text, bool bold)
    {
        w.WriteStartElement("w", "p", ns);
        w.WriteStartElement("w", "r", ns);
        if (bold)
        {
            w.WriteStartElement("w", "rPr", ns);
            w.WriteElementString("w", "b", ns, "");
            w.WriteEndElement();
        }
        w.WriteStartElement("w", "t", ns);
        w.WriteAttributeString("xml", "space", null, "preserve");
        w.WriteString(text);
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();
    }

    private static void WriteZipText(ZipArchive zip, string entryName, string content)
    {
        ZipArchiveEntry entry = zip.CreateEntry(entryName);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(content);
    }
}
