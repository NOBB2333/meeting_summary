namespace OpenCap.Media;

/// <summary>
/// Stateful, allocation-free stereo microphone conditioning. The 512-frame spectral
/// delay must be compensated by the caller; it is not echo cancellation.
/// </summary>
public sealed class MicrophoneDenoiser
{
    private const float FloorMinimum = 1e-7f;
    private const float FloorMaximum = .25f;
    private const int FftSize = 512;
    private const int Hop = FftSize / 2;
    private const int Bins = FftSize / 2 + 1;
    public const int LatencyFrames = FftSize;

    private readonly SpectralSuppressor _spectral;
    private readonly Section[] _highPass = new Section[2];
    private readonly float _highPassA, _release, _gateAttack, _gateRelease, _compAttack, _compRelease;
    private readonly float _gateClose = Db(3.5f), _gateOpen = Db(9), _minGain = Db(-15);
    private readonly float _compThreshold = Db(-18), _makeup = Db(3), _agcMin = Db(-18), _agcMax = Db(18), _agcTarget = Db(-17);
    private readonly float _agcAttack, _agcRelease;
    private readonly int _gateHoldFrames, _blockLength;
    private readonly float[] _minimums;
    private int _gateHoldRemaining, _warmupRemaining = FftSize * 3, _blockCount, _minimumIndex;
    private double _blockSum;
    private float _envelope, _floor, _gateGain = 1, _compGain = 1, _agcGain = 1;

    public MicrophoneDenoiser(int sampleRate = 48_000)
    {
        if (sampleRate is < 8_000 or > 384_000) throw new ArgumentOutOfRangeException(nameof(sampleRate));
        float fs = sampleRate;
        _spectral = new SpectralSuppressor(fs);
        _highPassA = 1 / (1 + MathF.Tau * 100 / fs);
        _release = Pole(.060f, fs);
        _gateAttack = Pole(.004f, fs);
        _gateRelease = Pole(.450f, fs);
        _gateHoldFrames = (int)(fs * .20f);
        _compAttack = Pole(.005f, fs);
        _compRelease = Pole(.200f, fs);
        _agcAttack = Pole(.10f, fs);
        _agcRelease = Pole(2, fs);
        _blockLength = Math.Max((int)(fs * .005f), 1);
        _minimums = new float[Math.Max((int)(fs * 1.5f / _blockLength), 1)];
        Array.Fill(_minimums, float.PositiveInfinity);
    }

    public float FloorAmplitude => _floor;
    public float GateGain => _gateGain;

    public void Process(Span<float> stereo)
    {
        if ((stereo.Length & 1) != 0) throw new ArgumentException("麦克风缓冲必须包含完整的立体声帧。", nameof(stereo));
        for (int i = 0; i < stereo.Length; i += 2)
        {
            // Device PCM is nominally normalised. Bound malformed finite samples too: an
            // extreme value can otherwise overflow the filter state and poison later audio.
            stereo[i] = _highPass[0].Process(SafeSample(stereo[i]), _highPassA);
            stereo[i + 1] = _highPass[1].Process(SafeSample(stereo[i + 1]), _highPassA);
        }
        _spectral.Process(stereo);
        for (int i = 0; i < stereo.Length; i += 2)
        {
            float left = float.IsFinite(stereo[i]) ? stereo[i] : 0;
            float right = float.IsFinite(stereo[i + 1]) ? stereo[i + 1] : 0;
            float input = MathF.Max(MathF.Abs(left), MathF.Abs(right));
            _envelope = input > _envelope ? input : _envelope + (input - _envelope) * _release;
            if (_warmupRemaining > 0) _warmupRemaining--;
            else { _blockSum += _envelope; _blockCount++; }
            if (_blockCount >= _blockLength)
            {
                _minimums[_minimumIndex] = (float)(_blockSum / _blockCount);
                _minimumIndex = (_minimumIndex + 1) % _minimums.Length;
                _blockSum = 0;
                _blockCount = 0;
                float minimum = float.PositiveInfinity;
                foreach (float value in _minimums) minimum = MathF.Min(minimum, value);
                _floor = Math.Clamp(minimum, FloorMinimum, FloorMaximum);
            }
            float close = _floor * _gateClose, open = _floor * _gateOpen;
            bool speech = _envelope >= open && _floor > 0;
            if (speech) _gateHoldRemaining = _gateHoldFrames;
            else if (_gateHoldRemaining > 0) _gateHoldRemaining--;
            float target;
            if (speech || _gateHoldRemaining > 0) target = 1;
            else if (_envelope <= close) target = _minGain;
            else
            {
                float t = Math.Clamp((_envelope - close) / MathF.Max(open - close, 1e-9f), 0, 1);
                float smooth = t * t * (3 - 2 * t);
                target = _minGain + (1 - _minGain) * smooth;
            }
            _gateGain += (target - _gateGain) * (target > _gateGain ? _gateAttack : _gateRelease);
            float level = _envelope * _gateGain;
            float compression = level > _compThreshold ? MathF.Pow(_compThreshold / level, 1 - 1f / 3) : 1;
            _compGain += (compression - _compGain) * (compression < _compGain ? _compAttack : _compRelease);
            if (speech)
            {
                float desired = Math.Clamp(_agcTarget / MathF.Max(level, 1e-6f), _agcMin, _agcMax);
                _agcGain += (desired - _agcGain) * (desired < _agcGain ? _agcAttack : _agcRelease);
            }
            float gain = _gateGain * _compGain * _makeup * _agcGain;
            stereo[i] = Math.Clamp(left * gain, -1, 1);
            stereo[i + 1] = Math.Clamp(right * gain, -1, 1);
        }
    }

    public void ClearBuffers()
    {
        Array.Clear(_highPass);
        Array.Fill(_minimums, float.PositiveInfinity);
        _warmupRemaining = FftSize * 3;
        _blockCount = 0;
        _blockSum = 0;
        _minimumIndex = 0;
        _floor = 0;
        _envelope = 0;
        _gateHoldRemaining = 0;
        _gateGain = 1;
        _compGain = 1;
        _agcGain = 1;
        _spectral.ClearBuffers();
    }

    private static float SafeSample(float value) => float.IsFinite(value) ? Math.Clamp(value, -1f, 1f) : 0;
    private static float Db(float value) => MathF.Pow(10, value / 20);
    private static float Pole(float seconds, float rate) => 1 - MathF.Exp(-1 / (seconds * rate));

    private struct Section
    {
        private float _x1, _y1;
        public float Process(float input, float coefficient)
        {
            float output = coefficient * (_y1 + input - _x1);
            _x1 = input;
            _y1 = output;
            return output;
        }
    }

    private struct Complex
    {
        public float Real, Imaginary;
        public Complex(float real, float imaginary) { Real = real; Imaginary = imaginary; }
    }

    private sealed class SpectralChannel
    {
        public readonly float[] Input = new float[Hop], Output = new float[Hop], Ring = new float[FftSize];
        public readonly float[] Minimum = new float[Bins], Gain = new float[Bins], Overlap = new float[Hop];
        public readonly Complex[] Spectrum = new Complex[FftSize];
        public long Frames;
        public SpectralChannel() => Array.Fill(Gain, 1);
    }

    private sealed class SpectralSuppressor
    {
        private readonly float[] _window = new float[FftSize];
        private readonly SpectralChannel[] _channels = [new(), new()];
        private readonly float _minRise, _minFall, _gainRise, _gainFall, _floorGain = Db(-14);
        private int _position;

        public SpectralSuppressor(float sampleRate)
        {
            float hopSeconds = Hop / sampleRate;
            _minRise = 1 - MathF.Exp(-hopSeconds / 5);
            _minFall = 1 - MathF.Exp(-hopSeconds / .02f);
            _gainRise = 1 - MathF.Exp(-hopSeconds / .01f);
            _gainFall = 1 - MathF.Exp(-hopSeconds / .08f);
            for (int i = 0; i < _window.Length; i++) _window[i] = MathF.Sqrt(.5f - .5f * MathF.Cos(MathF.Tau * i / FftSize));
        }

        public void Process(Span<float> stereo)
        {
            for (int i = 0; i < stereo.Length; i += 2)
            {
                for (int channel = 0; channel < 2; channel++)
                {
                    SpectralChannel data = _channels[channel];
                    float sample = stereo[i + channel];
                    data.Input[_position] = float.IsFinite(sample) ? sample : 0;
                    stereo[i + channel] = data.Output[_position];
                }
                if (++_position == Hop) { Transform(); _position = 0; }
            }
        }

        public void ClearBuffers()
        {
            _position = 0;
            foreach (SpectralChannel data in _channels)
            {
                Array.Clear(data.Input);
                Array.Clear(data.Output);
                Array.Clear(data.Ring);
                Array.Clear(data.Minimum);
                Array.Fill(data.Gain, 1);
                Array.Clear(data.Overlap);
                Array.Clear(data.Spectrum);
                data.Frames = 0;
            }
        }

        private void Transform()
        {
            foreach (SpectralChannel data in _channels)
            {
                Array.Copy(data.Ring, Hop, data.Ring, 0, Hop);
                Array.Copy(data.Input, 0, data.Ring, Hop, Hop);
                for (int i = 0; i < FftSize; i++) data.Spectrum[i] = new Complex(data.Ring[i] * _window[i], 0);
                Fft(data.Spectrum, false);
                for (int k = 0; k < Bins; k++)
                {
                    Complex bin = data.Spectrum[k];
                    float measured = MathF.Sqrt(bin.Real * bin.Real + bin.Imaginary * bin.Imaginary);
                    float magnitude = float.IsFinite(measured) ? measured : 0;
                    if (data.Frames == 0) data.Minimum[k] = magnitude * .25f;
                    else data.Minimum[k] += (magnitude - data.Minimum[k]) * (magnitude < data.Minimum[k] ? _minFall : _minRise);
                    data.Minimum[k] = MathF.Max(data.Minimum[k], FloorMinimum);
                    float signal = magnitude * magnitude, noise = 2 * data.Minimum[k] * data.Minimum[k];
                    float value = signal <= 1e-14f || !float.IsFinite(signal) ? _floorGain : (signal - noise) / signal;
                    float wiener = float.IsFinite(value) ? Math.Clamp(value, _floorGain, 1) : _floorGain;
                    data.Gain[k] += (wiener - data.Gain[k]) * (wiener > data.Gain[k] ? _gainRise : _gainFall);
                    float gain = data.Gain[k];
                    data.Spectrum[k].Real *= gain;
                    data.Spectrum[k].Imaginary *= gain;
                    if (k > 0 && k < FftSize - k)
                    {
                        data.Spectrum[FftSize - k].Real *= gain;
                        data.Spectrum[FftSize - k].Imaginary *= gain;
                    }
                }
                Fft(data.Spectrum, true);
                for (int i = 0; i < Hop; i++)
                {
                    data.Output[i] = data.Overlap[i] + data.Spectrum[i].Real * _window[i];
                    data.Overlap[i] = data.Spectrum[Hop + i].Real * _window[Hop + i];
                }
                data.Frames++;
            }
        }
    }

    private static void Fft(Complex[] values, bool inverse)
    {
        if (inverse) for (int i = 0; i < values.Length; i++) values[i].Imaginary = -values[i].Imaginary;
        int n = values.Length, j = 0;
        for (int i = 1; i < n; i++)
        {
            int bit = n >> 1;
            while ((j & bit) != 0) { j ^= bit; bit >>= 1; }
            j |= bit;
            if (i < j) (values[i], values[j]) = (values[j], values[i]);
        }
        for (int length = 2; length <= n; length <<= 1)
        {
            float angle = -MathF.Tau / length, stepReal = MathF.Cos(angle), stepImaginary = MathF.Sin(angle);
            for (int start = 0; start < n; start += length)
            {
                float wr = 1, wi = 0;
                for (int k = 0; k < length / 2; k++)
                {
                    Complex a = values[start + k], b = values[start + k + length / 2];
                    float tr = wr * b.Real - wi * b.Imaginary, ti = wr * b.Imaginary + wi * b.Real;
                    values[start + k] = new Complex(a.Real + tr, a.Imaginary + ti);
                    values[start + k + length / 2] = new Complex(a.Real - tr, a.Imaginary - ti);
                    float next = wr * stepReal - wi * stepImaginary;
                    wi = wr * stepImaginary + wi * stepReal;
                    wr = next;
                }
            }
        }
        if (inverse)
            for (int i = 0; i < n; i++) { values[i].Real /= n; values[i].Imaginary = -values[i].Imaginary / n; }
    }
}
