using System.Numerics;

namespace OpenCap.Media;

/// <summary>
/// Allocation-free, NativeAOT-safe pure-C# 16 kHz Normalized LMS (NLMS) acoustic echo canceller
/// with a coherence-based double-talk detector and gentle residual echo attenuation.
/// Used as an automatic fallback whenever native WebRTC AEC3 is unavailable.
/// </summary>
public sealed class FallbackNlmsAec
{
    private const int ReferenceFifoCapacity = 64_000; // 4.0 s @ 16 kHz
    private const float Regularization = 1e-4f;
    private const float Leakage = 0.99998f;
    private const float WeightLimit = 2.0f;
    private const float MinResidualGain = 0.22f; // -13.1 dB gentle floor to avoid chopping speech
    private const float PowerAlpha = 0.015f;     // ~4 ms smoothing @ 16 kHz
    private const float GainAttack = 0.08f;
    private const float GainRelease = 0.01f;
    private const int DtdHangoverSamples = 400;  // 25 ms @ 16 kHz

    private readonly int _filterLength;
    private readonly float _stepSize;
    private readonly float[] _weights;
    private readonly float[] _delayLine; // Mirrored [2 * _filterLength] for contiguous SIMD dot-products
    private readonly float[] _refFifo;

    private int _delayPos;
    private int _fifoHead;
    private int _fifoCount;
    private int _energySyncCounter;
    private int _dtdHangover;

    private float _delayEnergy;
    private float _farPower;
    private float _nearPower;
    private float _echoEstPower;
    private float _errPower;
    private float _crossCorr;
    private float _nlpGain = 1.0f;

    public FallbackNlmsAec(int filterLength = 512, float stepSize = 0.28f)
    {
        if (filterLength is < 64 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(filterLength), "NLMS filter length must be between 64 and 4096 samples.");
        if (!float.IsFinite(stepSize) || stepSize is <= 0f or > 1.0f)
            throw new ArgumentOutOfRangeException(nameof(stepSize), "NLMS step size must be in (0, 1].");

        _filterLength = filterLength;
        _stepSize = stepSize;
        _weights = new float[filterLength];
        _delayLine = new float[filterLength * 2];
        _refFifo = new float[ReferenceFifoCapacity];
    }

    public int FilterLength => _filterLength;

    /// <summary>Queues far-end (system playback) 16 kHz mono samples into the reference FIFO.</summary>
    public void FeedReference(ReadOnlySpan<float> far16k)
    {
        if (far16k.IsEmpty) return;

        // If incoming burst exceeds FIFO capacity, keep only the newest samples.
        if (far16k.Length >= ReferenceFifoCapacity)
        {
            ReadOnlySpan<float> tail = far16k[^ReferenceFifoCapacity..];
            for (int i = 0; i < tail.Length; i++)
                _refFifo[i] = Sanitize(tail[i]);
            _fifoHead = 0;
            _fifoCount = ReferenceFifoCapacity;
            return;
        }

        int overflow = (_fifoCount + far16k.Length) - ReferenceFifoCapacity;
        if (overflow > 0)
        {
            _fifoHead = (_fifoHead + overflow) % ReferenceFifoCapacity;
            _fifoCount -= overflow;
        }

        int writePos = (_fifoHead + _fifoCount) % ReferenceFifoCapacity;
        for (int i = 0; i < far16k.Length; i++)
        {
            _refFifo[writePos] = Sanitize(far16k[i]);
            if (++writePos == ReferenceFifoCapacity) writePos = 0;
        }
        _fifoCount += far16k.Length;
    }

    /// <summary>Processes near-end (microphone) 16 kHz mono audio and writes echo-cancelled output.</summary>
    public void ProcessNearEnd(ReadOnlySpan<float> near16k, Span<float> output16k)
    {
        if (output16k.Length < near16k.Length)
            throw new ArgumentException("Output span is smaller than near-end input span.", nameof(output16k));

        int len = _filterLength;
        Span<float> weights = _weights;
        Span<float> delay = _delayLine;

        for (int n = 0; n < near16k.Length; n++)
        {
            float d = Sanitize(near16k[n]);
            float x = DequeueReference();

            // Advance circular delay line backwards so delay[_delayPos .. _delayPos + len]
            // is contiguous [x[n], x[n-1], ..., x[n-len+1]].
            int nextPos = _delayPos == 0 ? len - 1 : _delayPos - 1;
            float oldest = delay[nextPos];
            delay[nextPos] = x;
            delay[nextPos + len] = x;
            _delayPos = nextPos;

            _delayEnergy += x * x - oldest * oldest;
            if (_delayEnergy < 0f || (++_energySyncCounter & 1023) == 0)
                _delayEnergy = ComputeEnergy(delay.Slice(_delayPos, len));

            ReadOnlySpan<float> xWindow = delay.Slice(_delayPos, len);
            float y = DotProduct(weights, xWindow);
            if (!float.IsFinite(y)) y = 0f;

            float e = d - y;

            // Update smoothed power and cross-correlation envelopes.
            _farPower += (x * x - _farPower) * PowerAlpha;
            _nearPower += (d * d - _nearPower) * PowerAlpha;
            _echoEstPower += (y * y - _echoEstPower) * PowerAlpha;
            _errPower += (e * e - _errPower) * PowerAlpha;
            _crossCorr += (d * y - _crossCorr) * PowerAlpha;

            bool farActive = _delayEnergy > 1e-5f && _farPower > 1e-7f;

            // Coherence-based double-talk detector (DTD):
            // Measures how strongly near-end correlates with the estimated echo.
            float denom = MathF.Max(_nearPower * _echoEstPower, 1e-12f);
            float coherence = (_crossCorr * _crossCorr) / denom;
            bool filterConverged = _echoEstPower > 1e-6f;
            bool nearDominates = filterConverged
                ? (_nearPower > 1.8f * _echoEstPower && coherence < 0.25f)
                : (_nearPower > 4.0f * (_delayEnergy / len) + 1e-4f);

            if (nearDominates)
                _dtdHangover = DtdHangoverSamples;
            else if (_dtdHangover > 0)
                _dtdHangover--;

            bool doubleTalk = _dtdHangover > 0;

            if (farActive)
            {
                float effStep = doubleTalk ? _stepSize * 0.04f : _stepSize;
                float mu = effStep / (_delayEnergy + Regularization);
                float scaledError = Math.Clamp(mu * e, -0.25f, 0.25f);
                UpdateWeights(weights, xWindow, scaledError);
            }

            // Gentle residual echo attenuation (Wiener-style NLP) only when far-end is active
            // and the linear stage has a confident echo estimate without strong double-talk.
            float targetGain = 1.0f;
            if (farActive && filterConverged && !doubleTalk && _errPower > 1e-9f)
            {
                float residualEchoEstimate = Math.Clamp(coherence, 0f, 1f) * 0.35f * _echoEstPower;
                float wiener = (_errPower - residualEchoEstimate) / _errPower;
                targetGain = Math.Clamp(wiener, MinResidualGain, 1.0f);
            }

            float smooth = targetGain < _nlpGain ? GainAttack : GainRelease;
            _nlpGain += (targetGain - _nlpGain) * smooth;

            float clean = e * _nlpGain;
            output16k[n] = float.IsFinite(clean) ? Math.Clamp(clean, -1.0f, 1.0f) : 0f;
        }
    }

    public void Reset()
    {
        Array.Clear(_weights);
        Array.Clear(_delayLine);
        Array.Clear(_refFifo);
        _delayPos = 0;
        _fifoHead = 0;
        _fifoCount = 0;
        _energySyncCounter = 0;
        _dtdHangover = 0;
        _delayEnergy = 0f;
        _farPower = 0f;
        _nearPower = 0f;
        _echoEstPower = 0f;
        _errPower = 0f;
        _crossCorr = 0f;
        _nlpGain = 1.0f;
    }

    private float DequeueReference()
    {
        if (_fifoCount == 0) return 0f;
        float sample = _refFifo[_fifoHead];
        if (++_fifoHead == ReferenceFifoCapacity) _fifoHead = 0;
        _fifoCount--;
        return sample;
    }

    private static float Sanitize(float value) => float.IsFinite(value) ? Math.Clamp(value, -1.0f, 1.0f) : 0f;

    private static float ComputeEnergy(ReadOnlySpan<float> values)
    {
        int i = 0;
        float sum = 0f;
        if (Vector.IsHardwareAccelerated && values.Length >= Vector<float>.Count)
        {
            int width = Vector<float>.Count;
            Vector<float> acc = Vector<float>.Zero;
            for (; i <= values.Length - width; i += width)
            {
                var v = new Vector<float>(values.Slice(i, width));
                acc += v * v;
            }
            sum = Vector.Sum(acc);
        }
        for (; i < values.Length; i++)
            sum += values[i] * values[i];
        return sum;
    }

    private static float DotProduct(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int i = 0;
        float sum = 0f;
        if (Vector.IsHardwareAccelerated && a.Length >= Vector<float>.Count)
        {
            int width = Vector<float>.Count;
            Vector<float> acc = Vector<float>.Zero;
            for (; i <= a.Length - width; i += width)
            {
                var va = new Vector<float>(a.Slice(i, width));
                var vb = new Vector<float>(b.Slice(i, width));
                acc += va * vb;
            }
            sum = Vector.Sum(acc);
        }
        for (; i < a.Length; i++)
            sum += a[i] * b[i];
        return sum;
    }

    private static void UpdateWeights(Span<float> weights, ReadOnlySpan<float> xWindow, float scaledError)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated && weights.Length >= Vector<float>.Count)
        {
            int width = Vector<float>.Count;
            var vLeak = new Vector<float>(Leakage);
            var vErr = new Vector<float>(scaledError);
            var vMin = new Vector<float>(-WeightLimit);
            var vMax = new Vector<float>(WeightLimit);
            for (; i <= weights.Length - width; i += width)
            {
                var vw = new Vector<float>(weights.Slice(i, width));
                var vx = new Vector<float>(xWindow.Slice(i, width));
                vw = Vector.Min(vMax, Vector.Max(vMin, vw * vLeak + vx * vErr));
                vw.CopyTo(weights.Slice(i, width));
            }
        }
        for (; i < weights.Length; i++)
            weights[i] = Math.Clamp(weights[i] * Leakage + xWindow[i] * scaledError, -WeightLimit, WeightLimit);
    }
}
