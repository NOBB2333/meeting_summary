using System.Text;

namespace OpenCap.Speech;

/// <summary>
/// Post-ASR residual echo-bleed deduplicator for dual-track (System + Microphone) recording.
/// Suppresses microphone utterances that mirror a recent system utterance within +/-1500 ms
/// with normalized character overlap ratio >= 0.72 and shorter-or-equal length.
/// </summary>
public sealed class DualTrackEchoGuard
{
    public const long DefaultWindowMs = 1_500;
    public const double DefaultOverlapThreshold = 0.72;
    private const int MaxRetainedUtterances = 256;
    private const long MaxRetentionAgeMs = 120_000;

    private readonly record struct SystemUtterance(long StartMs, long EndMs, string NormalizedText);

    private readonly object _gate = new();
    private readonly List<SystemUtterance> _recentSystem = [];
    private readonly long _windowMs;
    private readonly double _overlapThreshold;

    public DualTrackEchoGuard(long windowMs = DefaultWindowMs, double overlapThreshold = DefaultOverlapThreshold)
    {
        if (windowMs < 0) throw new ArgumentOutOfRangeException(nameof(windowMs));
        if (!double.IsFinite(overlapThreshold) || overlapThreshold is <= 0 or > 1)
            throw new ArgumentOutOfRangeException(nameof(overlapThreshold));
        _windowMs = windowMs;
        _overlapThreshold = overlapThreshold;
    }

    public void RecordSystemUtterance(long startMs, long endMs, string text)
    {
        string normalized = NormalizeForComparison(text);
        if (normalized.Length == 0) return;

        long safeStart = Math.Max(0, startMs);
        long safeEnd = Math.Max(safeStart, endMs);

        lock (_gate)
        {
            _recentSystem.Add(new SystemUtterance(safeStart, safeEnd, normalized));
            PruneLocked(safeEnd);
        }
    }

    /// <summary>
    /// Returns <c>true</c> if the microphone utterance is very likely acoustic echo bleed from a
    /// recent system utterance within +/- windowMs.
    /// </summary>
    public bool IsEchoFromSystem(long micStartMs, long micEndMs, string micText)
    {
        string micNorm = NormalizeForComparison(micText);
        if (micNorm.Length == 0) return false;

        long safeStart = Math.Max(0, micStartMs);
        long safeEnd = Math.Max(safeStart, micEndMs);
        long windowStart = safeStart - _windowMs;
        long windowEnd = safeEnd + _windowMs;

        lock (_gate)
        {
            for (int i = _recentSystem.Count - 1; i >= 0; i--)
            {
                SystemUtterance sys = _recentSystem[i];
                if (sys.EndMs < windowStart || sys.StartMs > windowEnd)
                    continue;
                if (micNorm.Length > sys.NormalizedText.Length)
                    continue;

                if (micNorm.Length <= 2)
                {
                    if (sys.NormalizedText.Contains(micNorm, StringComparison.Ordinal))
                        return true;
                    continue;
                }

                double ratio = ComputeNormalizedOverlapRatioCore(micNorm, sys.NormalizedText);
                if (ratio >= _overlapThreshold)
                    return true;
            }
        }

        return false;
    }

    public void Reset()
    {
        lock (_gate) _recentSystem.Clear();
    }

    public static double ComputeNormalizedOverlapRatio(string micText, string systemText)
    {
        string micNorm = NormalizeForComparison(micText);
        string sysNorm = NormalizeForComparison(systemText);
        if (micNorm.Length == 0 || sysNorm.Length == 0) return 0;
        return ComputeNormalizedOverlapRatioCore(micNorm, sysNorm);
    }

    internal static string NormalizeForComparison(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c))
                sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    private static double ComputeNormalizedOverlapRatioCore(string micNorm, string sysNorm)
    {
        if (sysNorm.Contains(micNorm, StringComparison.Ordinal))
            return 1.0;

        int m = Math.Min(micNorm.Length, 512);
        int n = Math.Min(sysNorm.Length, 512);
        int lcs = ComputeLcsLength(micNorm.AsSpan(0, m), sysNorm.AsSpan(0, n));
        return (double)lcs / m;
    }

    private static int ComputeLcsLength(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        int m = a.Length;
        int n = b.Length;
        int[] prev = new int[n + 1];
        int[] curr = new int[n + 1];

        for (int i = 1; i <= m; i++)
        {
            char ca = a[i - 1];
            curr[0] = 0;
            for (int j = 1; j <= n; j++)
            {
                curr[j] = ca == b[j - 1]
                    ? prev[j - 1] + 1
                    : Math.Max(prev[j], curr[j - 1]);
            }
            (prev, curr) = (curr, prev);
        }

        return prev[n];
    }

    private void PruneLocked(long latestMs)
    {
        long cutoff = latestMs - MaxRetentionAgeMs;
        int removeCount = 0;
        while (removeCount < _recentSystem.Count
            && (_recentSystem.Count - removeCount > MaxRetainedUtterances || _recentSystem[removeCount].EndMs < cutoff))
        {
            removeCount++;
        }
        if (removeCount > 0)
            _recentSystem.RemoveRange(0, removeCount);
    }
}
