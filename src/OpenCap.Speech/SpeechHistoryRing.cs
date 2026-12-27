namespace OpenCap.Speech;

/// <summary>
/// Bounded 18-second 16 kHz mono ring buffer providing 250ms VAD pre-roll and 150ms post-roll.
/// Tracks <c>_first</c>, <c>_next</c>, and <c>_emittedEnd</c> so adjacent VAD utterances never
/// chop off opening syllables and never repeat or overlap previously emitted audio.
/// </summary>
public sealed class SpeechHistoryRing
{
    public const int SampleRate = 16_000;
    public const int PreRollSamples = 4_000;          // 250 ms at 16 kHz
    public const int PostRollSamples = 2_400;         // 150 ms at 16 kHz
    public const int DefaultCapacitySamples = 18 * SampleRate; // 18 s (~1.15 MB)

    private readonly float[] _buffer;
    private long _first;
    private long _next;
    private long _emittedEnd;

    public SpeechHistoryRing(int capacitySamples = DefaultCapacitySamples)
    {
        if (capacitySamples < PreRollSamples + PostRollSamples)
            throw new ArgumentOutOfRangeException(nameof(capacitySamples), "环形缓冲容量必须大于前卷与后卷之和。");
        _buffer = new float[capacitySamples];
    }

    public int Capacity => _buffer.Length;
    public long FirstSample => _first;
    public long NextSample => _next;
    public long EmittedEndSample => _emittedEnd;

    /// <summary>Appends 16 kHz mono samples in timeline order into the ring buffer.</summary>
    public void Push(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return;

        int cap = _buffer.Length;
        if (samples.Length >= cap)
        {
            long startPos = checked(_next + samples.Length - cap);
            ReadOnlySpan<float> tail = samples[^cap..];
            int writeIdx = (int)(startPos % cap);
            int firstPart = Math.Min(cap - writeIdx, cap);
            tail[..firstPart].CopyTo(_buffer.AsSpan(writeIdx, firstPart));
            if (firstPart < cap)
                tail[firstPart..].CopyTo(_buffer.AsSpan(0, cap - firstPart));
            _next = checked(_next + samples.Length);
            _first = _next - cap;
            return;
        }

        int offset = 0;
        while (offset < samples.Length)
        {
            int writeIdx = (int)((_next + offset) % cap);
            int chunk = Math.Min(samples.Length - offset, cap - writeIdx);
            samples.Slice(offset, chunk).CopyTo(_buffer.AsSpan(writeIdx, chunk));
            offset += chunk;
        }

        _next = checked(_next + samples.Length);
        if (_next - _first > cap)
            _first = _next - cap;
    }

    /// <summary>
    /// Extracts a non-overlapping utterance combining up to 250ms pre-roll from the ring,
    /// the VAD speech payload, and up to 150ms post-roll from the ring.
    /// </summary>
    public float[] ExtractPaddedSegment(
        long vadStartSample,
        ReadOnlySpan<float> vadSamples,
        out long actualStartSample,
        out long actualEndSample)
    {
        if (vadStartSample < 0)
            throw new ArgumentOutOfRangeException(nameof(vadStartSample));

        if (vadSamples.IsEmpty)
        {
            actualStartSample = _emittedEnd;
            actualEndSample = _emittedEnd;
            return [];
        }

        long vadEnd = checked(vadStartSample + vadSamples.Length);
        long desiredStart = Math.Max(0, vadStartSample - PreRollSamples);
        long clampedStart = Math.Max(desiredStart, _emittedEnd);
        long desiredEnd = _next >= vadEnd
            ? Math.Min(_next, checked(vadEnd + PostRollSamples))
            : vadEnd;

        if (desiredEnd <= clampedStart)
        {
            actualStartSample = _emittedEnd;
            actualEndSample = _emittedEnd;
            return [];
        }

        // 1. Pre-roll [preStart, vadStartSample) sourced from ring buffer (bounded by _first).
        long preStart = Math.Max(clampedStart, _first);
        int preLen = preStart < vadStartSample && preStart < _next
            ? checked((int)(Math.Min(vadStartSample, _next) - preStart))
            : 0;

        // 2. Core VAD segment [coreStart, vadEnd) sourced directly from VAD payload (survives >18s utterances).
        long coreStart = Math.Max(clampedStart, vadStartSample);
        int coreOffset = coreStart < vadEnd ? checked((int)(coreStart - vadStartSample)) : 0;
        int coreLen = coreStart < vadEnd ? checked((int)(vadEnd - coreStart)) : 0;

        // 3. Post-roll [postStart, postEnd) sourced from ring buffer.
        long postStart = Math.Max(clampedStart, vadEnd);
        long postRingStart = Math.Max(postStart, _first);
        long postRingEnd = Math.Min(desiredEnd, _next);
        int postLen = postRingEnd > postRingStart ? checked((int)(postRingEnd - postRingStart)) : 0;

        int totalLen = checked(preLen + coreLen + postLen);
        if (totalLen <= 0)
        {
            actualStartSample = _emittedEnd;
            actualEndSample = _emittedEnd;
            return [];
        }

        float[] result = new float[totalLen];
        int dst = 0;
        if (preLen > 0)
        {
            CopyFromRing(preStart, result.AsSpan(dst, preLen));
            dst += preLen;
        }
        if (coreLen > 0)
        {
            vadSamples.Slice(coreOffset, coreLen).CopyTo(result.AsSpan(dst, coreLen));
            dst += coreLen;
        }
        if (postLen > 0)
        {
            CopyFromRing(postRingStart, result.AsSpan(dst, postLen));
        }

        actualStartSample = preLen > 0 ? preStart : coreLen > 0 ? coreStart : postRingStart;
        actualEndSample = checked(actualStartSample + totalLen);
        _emittedEnd = Math.Max(_emittedEnd, actualEndSample);
        return result;
    }

    /// <summary>Resets timeline markers and zeros buffered audio (call on VAD epoch resets).</summary>
    public void Reset()
    {
        Array.Clear(_buffer);
        _first = 0;
        _next = 0;
        _emittedEnd = 0;
    }

    /// <summary>Zeros the backing audio buffer without altering public metadata.</summary>
    public void Clear() => Array.Clear(_buffer);

    private void CopyFromRing(long startSample, Span<float> destination)
    {
        int cap = _buffer.Length;
        int copied = 0;
        while (copied < destination.Length)
        {
            int readIdx = (int)((startSample + copied) % cap);
            int chunk = Math.Min(destination.Length - copied, cap - readIdx);
            _buffer.AsSpan(readIdx, chunk).CopyTo(destination.Slice(copied, chunk));
            copied += chunk;
        }
    }
}
