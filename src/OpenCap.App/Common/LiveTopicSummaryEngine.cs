using System.Text;
using System.Text.Json;
using OpenCap.AI;
using OpenCap.Core.Simple;

namespace OpenCap.App.Shell;

/// <summary>One structured topic block in a commercial incremental live meeting summary.</summary>
public sealed record LiveTopicBlock(
    int Index,
    string Title,
    long StartMs,
    long EndMs,
    IReadOnlyList<string> KeyPoints,
    IReadOnlyList<string> ActionItems,
    bool IsFinalized)
{
    public string TimeRange => $"{SimpleSegment.FormatTime(StartMs)} – {SimpleSegment.FormatTime(EndMs)}";
}

/// <summary>
/// Commercial-grade Topic-Segmented Incremental Live AI Summarizer (Feishu Minutes / Tingwu / Otter pattern):
///   - Maintains an immutable cursor watermark over finalized transcript segments.
///   - NEVER resends the entire transcript from scratch and NEVER overwrites locked/archived topic blocks.
///   - Minimum evidence gate (>= 180 new chars &amp; >= 4 new sentences) + topic boundary detection
///     (>= 4s speech pause, Chinese/English topic transition cues, or >= 360 chars / >= 120s mature chunk)
///     so the LLM is NOT triggered after every 1–2 casual sentences!
///   - Sends ONLY [compact archived topic titles] + [active topic draft] + [new unsummarized delta],
///     receiving structured JSON: <c>continue_current</c> vs <c>close_and_start_new</c>.
/// </summary>
public sealed class LiveTopicSummaryEngine
{
    private const int MinAutoChars = 180;
    private const int MinAutoSentences = 4;
    private const int MatureAutoChars = 360;
    private const long TopicPauseGapMs = 4_000;
    private const long MatureSpanMs = 120_000;
    private static readonly TimeSpan AutoCooldown = TimeSpan.FromSeconds(25);

    private static readonly string[] TransitionCues =
    [
        "下一个话题", "下个话题", "下一个问题", "第二个问题", "第三个问题", "另外一个", "另一方面",
        "接下来", "那这块就这样", "先到这", "总结一下", "换个话题", "还有个问题", "最后一个问题",
        "next topic", "moving on", "second point", "let's wrap up"
    ];

    private const string SystemPrompt =
        "你是专业实时会议话题纪要引擎。每次只接收「已归档话题目录」「当前讨论中话题」和「最新增量字幕」，绝不重做已归档话题。\n" +
        "任务：判断最新增量字幕是否仍属于当前话题，还是已经切换到新话题。\n" +
        "严格只输出以下合法 JSON（不要 Markdown 代码围栏或额外说明）：\n" +
        "{\n" +
        "  \"action\": \"continue_current\" 或 \"close_and_start_new\",\n" +
        "  \"closed_topic\": { \"title\": \"归档话题标题(<=18字)\", \"key_points\": [\"核心结论1\", \"核心结论2\"], \"action_items\": [\"明确待办(无则空数组)\"] },\n" +
        "  \"current_topic\": { \"title\": \"当前话题标题(<=18字)\", \"key_points\": [\"要点1\", \"要点2\"], \"action_items\": [\"待办(无则空数组)\"] }\n" +
        "}\n" +
        "规则：\n" +
        "1. 若 action 为 continue_current，closed_topic 为 null，把增量要点合并进 current_topic（精炼去重，最多 5 条要点）。\n" +
        "2. 若检测到明显换话题（或旧话题已收尾），设 action 为 close_and_start_new，用 closed_topic 定稿旧话题，用 current_topic 开启新话题。\n" +
        "3. 只提炼事实、结论、分歧与明确待办，绝不编造未说内容。";

    private readonly List<LiveTopicBlock> _topics = [];
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _summarizedCount;
    private long _lastProcessedEndMs;
    private DateTimeOffset _lastAutoAttempt = DateTimeOffset.MinValue;

    public IReadOnlyList<LiveTopicBlock> Topics => _topics.ToArray();
    public int SummarizedSegmentCount => _summarizedCount;

    public void Reset()
    {
        _topics.Clear();
        _summarizedCount = 0;
        _lastProcessedEndMs = 0;
        _lastAutoAttempt = DateTimeOffset.MinValue;
    }

    public (int PendingSegments, int PendingChars, bool ShouldAutoTrigger, string TriggerReason) EvaluateDelta(
        IReadOnlyList<SimpleSegment> segments,
        IReadOnlyDictionary<string, string>? badges = null)
    {
        List<SimpleSegment> ready = ExtractEligibleSegments(segments, badges);
        if (ready.Count <= _summarizedCount)
            return (0, 0, false, "");

        List<SimpleSegment> delta = ready.Skip(_summarizedCount).ToList();
        int pendingChars = delta.Sum(s => s.Text.Length);
        long spanMs = delta.Count > 0 ? Math.Max(0, delta[^1].EndMs - delta[0].StartMs) : 0;

        if (DateTimeOffset.UtcNow - _lastAutoAttempt < AutoCooldown)
            return (delta.Count, pendingChars, false, "");

        if (delta.Count < MinAutoSentences || pendingChars < MinAutoChars)
            return (delta.Count, pendingChars, false, "");

        // 1) Explicit transition cue in new sentences?
        foreach (SimpleSegment s in delta)
        {
            foreach (string cue in TransitionCues)
            {
                if (s.Text.Contains(cue, StringComparison.OrdinalIgnoreCase))
                    return (delta.Count, pendingChars, true, $"检测到话题切换词「{cue}」");
            }
        }

        // 2) Clear silence pause >= 4s between two finalized sentences?
        for (int i = 1; i < delta.Count; i++)
        {
            if (delta[i].StartMs - delta[i - 1].EndMs >= TopicPauseGapMs)
                return (delta.Count, pendingChars, true, "检测到话题停顿边界");
        }

        // 3) Mature discussion chunk (>= 360 new chars or >= 2 min)?
        if (pendingChars >= MatureAutoChars || spanMs >= MatureSpanMs)
            return (delta.Count, pendingChars, true, "当前话题累积足够新内容");

        return (delta.Count, pendingChars, false, "");
    }

    public async Task<(bool Updated, string StatusMessage)> ProcessIncrementalAsync(
        AppSettings settings,
        SecretVault secrets,
        IReadOnlyList<SimpleSegment> allSegments,
        IReadOnlyDictionary<string, string>? badges,
        bool force = false,
        bool finalizeAll = false,
        CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false))
            return (false, "AI 话题提炼正在进行中…");

        try
        {
            List<SimpleSegment> ready = ExtractEligibleSegments(allSegments, badges);
            List<SimpleSegment> delta = ready.Count > _summarizedCount
                ? ready.Skip(_summarizedCount).ToList()
                : [];

            if (delta.Count == 0)
            {
                if (finalizeAll && _topics.Count > 0 && !_topics[^1].IsFinalized)
                {
                    _topics[^1] = _topics[^1] with { IsFinalized = true };
                    return (true, $"已归档全部 {_topics.Count} 个话题。");
                }
                return (false, force ? "暂无新增字幕可供提炼。" : "");
            }

            int deltaChars = delta.Sum(s => s.Text.Length);
            if (!force && !finalizeAll && (delta.Count < MinAutoSentences || deltaChars < MinAutoChars))
                return (false, $"已积累 {deltaChars} 字（满 {MinAutoChars} 字或换话题自动提炼）");

            AiProfile prof = settings.EnsureActiveAiProfile();
            string apiKey = await secrets.GetAiKeyAsync(prof, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(prof.BaseUrl))
                return (false, "请先在「设置 → 云端 ASR 与 AI」填写 API 地址与 Key 以启用实时话题纪要。");

            _lastAutoAttempt = DateTimeOffset.UtcNow;

            string userPrompt = BuildIncrementalPrompt(delta, finalizeAll);
            var client = new AiStreamClient();
            AiProtocol proto = prof.Protocol.Equals("OpenAI", StringComparison.OrdinalIgnoreCase)
                ? AiProtocol.Responses : AiProtocol.Anthropic;
            var conn = new AiConnection(proto, prof.BaseUrl, prof.Model);

            string reply = await client.GenerateAsync(conn, apiKey, SystemPrompt, userPrompt, cancellationToken: ct)
                .ConfigureAwait(false);

            ApplyModelReply(reply, delta, finalizeAll);
            _summarizedCount = ready.Count;
            _lastProcessedEndMs = Math.Max(_lastProcessedEndMs, delta[^1].EndMs);

            int archived = _topics.Count(t => t.IsFinalized);
            return (true, archived > 0
                ? $"已归档 {archived} 个话题 · 当前共 {_topics.Count} 个话题（增量 +{deltaChars} 字）"
                : $"已提炼当前话题（增量 +{deltaChars} 字）");
        }
        finally
        {
            _gate.Release();
        }
    }

    public string RenderMarkdown()
    {
        if (_topics.Count == 0) return "";
        var sb = new StringBuilder();
        sb.AppendLine("## 实时话题纪要");
        sb.AppendLine();
        foreach (LiveTopicBlock t in _topics)
        {
            string tag = t.IsFinalized ? "已归档 ✓" : "讨论中…";
            sb.AppendLine($"### 话题 {t.Index}：{t.Title}（{t.TimeRange} · {tag}）");
            foreach (string pt in t.KeyPoints)
                sb.AppendLine($"- {pt}");
            if (t.ActionItems.Count > 0)
            {
                sb.AppendLine("- **待办行动**：");
                foreach (string act in t.ActionItems)
                    sb.AppendLine($"  - [ ] {act}");
            }
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }

    private string BuildIncrementalPrompt(List<SimpleSegment> delta, bool finalizeAll)
    {
        var sb = new StringBuilder();
        var archived = _topics.Where(t => t.IsFinalized).ToList();
        if (archived.Count > 0)
        {
            sb.AppendLine("【已归档话题目录（仅供上下文参考，不要重新输出）】");
            foreach (LiveTopicBlock t in archived)
                sb.AppendLine($"- 话题 {t.Index}（{t.TimeRange}）{t.Title}：{string.Join("；", t.KeyPoints.Take(2))}");
            sb.AppendLine();
        }

        LiveTopicBlock? active = _topics.LastOrDefault(t => !t.IsFinalized);
        if (active is not null)
        {
            sb.AppendLine($"【当前进行中话题（话题 {active.Index}，起始 {SimpleSegment.FormatTime(active.StartMs)}）】");
            sb.AppendLine($"标题：{active.Title}");
            foreach (string pt in active.KeyPoints) sb.AppendLine($"- {pt}");
            foreach (string act in active.ActionItems) sb.AppendLine($"- 待办：{act}");
            sb.AppendLine();
        }
        else
        {
            sb.AppendLine("【当前进行中话题】无（这是首个话题或刚开启新话题，请用 continue_current 输出 current_topic）");
            sb.AppendLine();
        }

        sb.AppendLine(finalizeAll
            ? "【最后一批新增字幕（会议已结束，请将剩余内容整理完毕）】"
            : "【本次新增未总结字幕（仅增量片段）】");
        foreach (SimpleSegment s in delta)
        {
            string spk = string.IsNullOrWhiteSpace(s.Speaker) ? "" : s.Speaker + "：";
            sb.AppendLine($"[{s.TimeLabel}] {spk}{s.Text}");
        }
        return sb.ToString();
    }

    private void ApplyModelReply(string reply, List<SimpleSegment> delta, bool finalizeAll)
    {
        long deltaStart = delta[0].StartMs;
        long deltaEnd = delta[^1].EndMs;

        string trimmed = reply.Trim();
        int start = trimmed.IndexOf('{');
        int end = trimmed.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            UpsertFallbackActiveTopic(trimmed, deltaStart, deltaEnd, finalizeAll);
            return;
        }

        using JsonDocument doc = JsonDocument.Parse(trimmed[start..(end + 1)]);
        JsonElement root = doc.RootElement;
        string action = root.TryGetProperty("action", out JsonElement actEl) ? (actEl.GetString() ?? "continue_current") : "continue_current";

        LiveTopicBlock? active = _topics.LastOrDefault(t => !t.IsFinalized);

        if (action.Equals("close_and_start_new", StringComparison.OrdinalIgnoreCase) && active is not null)
        {
            if (root.TryGetProperty("closed_topic", out JsonElement closedEl) && closedEl.ValueKind == JsonValueKind.Object)
            {
                (string cTitle, List<string> cPts, List<string> cActs) = ParseTopicObject(closedEl, active.Title);
                _topics[^1] = active with
                {
                    Title = cTitle,
                    EndMs = Math.Max(active.EndMs, deltaStart),
                    KeyPoints = cPts.Count > 0 ? cPts : active.KeyPoints,
                    ActionItems = cActs.Count > 0 ? cActs : active.ActionItems,
                    IsFinalized = true
                };
            }
            else
            {
                _topics[^1] = active with { IsFinalized = true };
            }

            if (root.TryGetProperty("current_topic", out JsonElement nextEl) && nextEl.ValueKind == JsonValueKind.Object)
            {
                (string nTitle, List<string> nPts, List<string> nActs) = ParseTopicObject(nextEl, $"话题 {_topics.Count + 1}");
                if (nPts.Count > 0 || nActs.Count > 0)
                {
                    _topics.Add(new LiveTopicBlock(
                        _topics.Count + 1, nTitle, deltaStart, deltaEnd, nPts, nActs, finalizeAll));
                }
            }
            return;
        }

        if (root.TryGetProperty("current_topic", out JsonElement curEl) && curEl.ValueKind == JsonValueKind.Object)
        {
            (string title, List<string> pts, List<string> acts) = ParseTopicObject(curEl, active?.Title ?? $"话题 {_topics.Count + 1}");
            if (active is not null)
            {
                _topics[^1] = active with
                {
                    Title = title,
                    EndMs = Math.Max(active.EndMs, deltaEnd),
                    KeyPoints = pts.Count > 0 ? pts : active.KeyPoints,
                    ActionItems = acts,
                    IsFinalized = finalizeAll
                };
            }
            else
            {
                _topics.Add(new LiveTopicBlock(
                    _topics.Count + 1, title, deltaStart, deltaEnd, pts, acts, finalizeAll));
            }
        }
    }

    private void UpsertFallbackActiveTopic(string plainText, long deltaStart, long deltaEnd, bool finalizeAll)
    {
        List<string> lines = plainText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(l => l.TrimStart('-', '*', '•', ' '))
            .Where(l => l.Length > 2)
            .Take(5)
            .ToList();
        if (lines.Count == 0) return;

        LiveTopicBlock? active = _topics.LastOrDefault(t => !t.IsFinalized);
        if (active is not null)
            _topics[^1] = active with { EndMs = Math.Max(active.EndMs, deltaEnd), KeyPoints = lines, IsFinalized = finalizeAll };
        else
            _topics.Add(new LiveTopicBlock(_topics.Count + 1, $"话题 {_topics.Count + 1}", deltaStart, deltaEnd, lines, [], finalizeAll));
    }

    private static (string Title, List<string> KeyPoints, List<string> ActionItems) ParseTopicObject(JsonElement el, string fallbackTitle)
    {
        string title = el.TryGetProperty("title", out JsonElement tEl) && !string.IsNullOrWhiteSpace(tEl.GetString())
            ? tEl.GetString()!.Trim() : fallbackTitle;
        var pts = new List<string>();
        if (el.TryGetProperty("key_points", out JsonElement pEl) && pEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in pEl.EnumerateArray())
            {
                string? s = item.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s)) pts.Add(s);
            }
        }
        var acts = new List<string>();
        if (el.TryGetProperty("action_items", out JsonElement aEl) && aEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in aEl.EnumerateArray())
            {
                string? s = item.GetString()?.Trim();
                if (!string.IsNullOrEmpty(s)) acts.Add(s);
            }
        }
        return (title, pts, acts);
    }

    private static List<SimpleSegment> ExtractEligibleSegments(
        IReadOnlyList<SimpleSegment> segments,
        IReadOnlyDictionary<string, string>? badges)
    {
        var ready = new List<SimpleSegment>(segments.Count);
        foreach (SimpleSegment s in segments)
        {
            if (s.Deleted || string.IsNullOrWhiteSpace(s.Text)) continue;
            if (badges is not null && badges.TryGetValue(s.Id, out string? badge)
                && badge.Contains("草稿", StringComparison.Ordinal) && !badge.Contains("✓", StringComparison.Ordinal))
                continue;
            ready.Add(s);
        }
        return ready;
    }
}
