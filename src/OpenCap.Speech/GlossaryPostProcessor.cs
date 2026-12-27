using System.Text;
using OpenCap.Core.Simple;

namespace OpenCap.Speech;

/// <summary>
/// Fast, deterministic, NativeAOT-safe glossary/homophone replacement and CJK punctuation spacing normalizer.
/// Applies universally across all local (FireRedASR2, SenseVoice, Paraformer, Qwen3, Whisper, Zipformer)
/// and cloud ASR channels.
/// </summary>
public sealed class GlossaryPostProcessor
{
    private readonly Rule[] _rules;

    private readonly record struct Rule(string Wrong, string Correct, bool IsAsciiWord);

    public GlossaryPostProcessor(IReadOnlyList<(string Wrong, string Correct)>? entries)
    {
        _rules = BuildRules(entries);
    }

    public GlossaryPostProcessor(IEnumerable<GlossaryEntry>? entries)
        : this(entries?.Select(e => (e.Wrong, e.Correct)).ToArray())
    {
    }

    public bool HasRules => _rules.Length > 0;

    public string Process(string text, bool normalizeCjkPunctuation = true)
    {
        if (string.IsNullOrEmpty(text)) return text;

        string current = text;
        if (_rules.Length > 0)
            current = ApplyRules(current, _rules);

        if (normalizeCjkPunctuation)
            current = NormalizeCjkPunctuationSpacing(current);

        return current;
    }

    public static string Apply(
        string text,
        IReadOnlyList<(string Wrong, string Correct)>? entries,
        bool normalizeCjkPunctuation = true)
    {
        if (string.IsNullOrEmpty(text)) return text;
        string current = entries is { Count: > 0 }
            ? ApplyRules(text, BuildRules(entries))
            : text;
        return normalizeCjkPunctuation ? NormalizeCjkPunctuationSpacing(current) : current;
    }

    /// <summary>
    /// Removes spurious ASR whitespace between CJK characters and around CJK punctuation
    /// while preserving English word spacing, decimals, and code tokens.
    /// </summary>
    public static string NormalizeCjkPunctuationSpacing(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text.Trim();

        var sb = new StringBuilder(text.Length);
        int i = 0;
        int len = text.Length;

        while (i < len && char.IsWhiteSpace(text[i])) i++;
        int end = len;
        while (end > i && char.IsWhiteSpace(text[end - 1])) end--;

        while (i < end)
        {
            char c = text[i];
            if (char.IsWhiteSpace(c))
            {
                int spaceEnd = i + 1;
                while (spaceEnd < end && char.IsWhiteSpace(text[spaceEnd])) spaceEnd++;

                char prev = sb.Length > 0 ? sb[^1] : '\0';
                char next = spaceEnd < end ? text[spaceEnd] : '\0';

                bool dropSpace =
                    (IsCjk(prev) && IsCjk(next))
                    || IsCjkClosingOrMidPunctuation(next)
                    || IsCjkOpeningPunctuation(prev)
                    || (IsCjkPunctuation(prev) && IsCjk(next))
                    || (IsCjk(prev) && IsCjkPunctuation(next));

                if (!dropSpace && prev != '\0' && next != '\0')
                    sb.Append(' ');

                i = spaceEnd;
                continue;
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static Rule[] BuildRules(IReadOnlyList<(string Wrong, string Correct)>? entries)
    {
        if (entries is null || entries.Count == 0) return [];

        var dedup = new Dictionary<string, Rule>(StringComparer.OrdinalIgnoreCase);
        foreach ((string rawWrong, string rawCorrect) in entries)
        {
            string wrong = (rawWrong ?? "").Trim();
            string correct = (rawCorrect ?? "").Trim();
            if (wrong.Length == 0 || string.Equals(wrong, correct, StringComparison.Ordinal))
                continue;

            bool isAscii = IsPureAsciiAlnumPhrase(wrong);
            dedup[wrong] = new Rule(wrong, correct, isAscii);
        }

        return dedup.Values
            .OrderByDescending(r => r.Wrong.Length)
            .ThenBy(r => r.Wrong, StringComparer.Ordinal)
            .ToArray();
    }

    private static string ApplyRules(string text, Rule[] rules)
    {
        var sb = new StringBuilder(text.Length + 16);
        int i = 0;
        int len = text.Length;

        while (i < len)
        {
            bool matched = false;
            for (int r = 0; r < rules.Length; r++)
            {
                Rule rule = rules[r];
                int wLen = rule.Wrong.Length;
                if (i + wLen > len) continue;

                StringComparison cmp = rule.IsAsciiWord
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;

                if (!text.AsSpan(i, wLen).Equals(rule.Wrong.AsSpan(), cmp))
                    continue;

                if (rule.IsAsciiWord)
                {
                    bool leftOk = i == 0 || !IsAsciiIdentifierChar(text[i - 1]);
                    bool rightOk = i + wLen == len || !IsAsciiIdentifierChar(text[i + wLen]);
                    if (!leftOk || !rightOk) continue;
                }

                sb.Append(rule.Correct);
                i += wLen;
                matched = true;
                break;
            }

            if (!matched)
            {
                sb.Append(text[i]);
                i++;
            }
        }

        return sb.ToString();
    }

    private static bool IsPureAsciiAlnumPhrase(string value)
    {
        bool hasAsciiLetterOrDigit = false;
        foreach (char c in value)
        {
            if (c > 0x7F) return false;
            if (char.IsAsciiLetterOrDigit(c)) hasAsciiLetterOrDigit = true;
        }
        return hasAsciiLetterOrDigit;
    }

    private static bool IsAsciiIdentifierChar(char c)
        => char.IsAsciiLetterOrDigit(c) || c == '_';

    private static bool IsCjk(char c)
        => (c >= '\u4E00' && c <= '\u9FFF')
        || (c >= '\u3400' && c <= '\u4DBF')
        || (c >= '\uF900' && c <= '\uFAFF')
        || (c >= '\u3040' && c <= '\u30FF')
        || (c >= '\uAC00' && c <= '\uD7AF');

    private static bool IsCjkOpeningPunctuation(char c)
        => c is '（' or '【' or '《' or '「' or '『' or '“' or '‘' or '〈' or '〔';

    private static bool IsCjkClosingOrMidPunctuation(char c)
        => c is '，' or '。' or '！' or '？' or '；' or '：' or '、' or '）' or '】' or '》' or '」' or '』' or '”' or '’' or '〉' or '〕' or '…';

    private static bool IsCjkPunctuation(char c)
        => IsCjkOpeningPunctuation(c) || IsCjkClosingOrMidPunctuation(c);
}
