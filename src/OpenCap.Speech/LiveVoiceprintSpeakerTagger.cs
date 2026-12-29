using OpenCap.Core.Simple;
using OpenCap.Media;

namespace OpenCap.Speech;

/// <summary>
/// Lightweight real-time speaker identification using the installed Sherpa-ONNX CAM++ / ERes2Net model.
/// Uses an anti-aliased <see cref="StreamingPcmResampler"/> (48 kHz stereo -> 16 kHz mono) or direct
/// 16 kHz mono conditioned audio indexed by exact sample clock (zero cumulative frame-modulo drift).
/// </summary>
public sealed class LiveVoiceprintSpeakerTagger : IDisposable
{
    private const int SampleRate16k = 16_000;
    private const int RingCapacity = SampleRate16k * 20; // 20 s (~1.28 MB)
    private const int MaxSpeakers = 12;

    private readonly object _ringGate = new();
    private readonly object _modelGate = new();
    private readonly float[] _ring = new float[RingCapacity];
    private long _ringFirstSample16k;
    private long _ringNextSample16k;
    private bool _clockInitialized;
    private StreamingPcmResampler? _resampler;
    private float[] _resampleBuffer = new float[4096];
    private readonly List<SpeakerCentroid> _speakers = [];
    private readonly HashSet<string> _matchedKnownNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly IReadOnlyList<VoiceprintProfile> _knownProfiles;
    private readonly float _knownThreshold;
    private readonly float _knownMinMargin;
    private readonly string? _modelId;
    private readonly string? _modelSha256;
    private readonly int _maxSpeakers;
    private readonly ISpeakerEmbeddingExtractor _extractor;
    private readonly bool _ownsExtractor;
    private readonly float _threshold;
    private readonly string _prefix;
    private long _requestCount;
    private long _inferenceCount;
    private long _evictedSkipCount;
    private int _disposed;

    public long RequestCount => Interlocked.Read(ref _requestCount);
    public long InferenceCount => Interlocked.Read(ref _inferenceCount);
    public long EvictedSkipCount => Interlocked.Read(ref _evictedSkipCount);

    private sealed class SpeakerCentroid(int id, float[] vector)
    {
        public int Id { get; } = id;
        public float[] Vector { get; } = vector;
        public int Count { get; set; } = 1;
    }

    public LiveVoiceprintSpeakerTagger(
        InstalledSpeakerModels model,
        float threshold = 0.56f,
        string prefix = "说话人 ",
        IReadOnlyList<VoiceprintProfile>? knownProfiles = null,
        float knownThreshold = 0.58f,
        int maxSpeakers = MaxSpeakers,
        int numThreads = 1,
        float knownMinMargin = 0.08f)
    {
        ArgumentNullException.ThrowIfNull(model);
        string embPath = Path.Combine(model.Directory, model.EmbeddingFileName);
        if (!File.Exists(embPath))
            throw new FileNotFoundException("找不到声纹嵌入模型：" + model.EmbeddingFileName, embPath);
        _extractor = new ManagedSpeakerEmbeddingExtractor(embPath, Math.Clamp(numThreads, 1, 2));
        _ownsExtractor = true;
        _threshold = Math.Clamp(threshold, 0.3f, 0.9f);
        _knownThreshold = Math.Clamp(knownThreshold, 0.40f, 0.95f);
        _knownMinMargin = Math.Clamp(knownMinMargin, 0f, 0.3f);
        _modelId = model.EmbeddingFileName;
        _modelSha256 = VoiceprintLibrary.ComputeFileSha256Cached(embPath);
        _maxSpeakers = Math.Clamp(maxSpeakers <= 0 ? MaxSpeakers : maxSpeakers, 1, 20);
        _prefix = prefix;
        _knownProfiles = knownProfiles ?? [];
    }

    public LiveVoiceprintSpeakerTagger(
        ManagedSpeakerEmbeddingExtractor sharedExtractor,
        float threshold = 0.56f,
        string prefix = "说话人 ",
        IReadOnlyList<VoiceprintProfile>? knownProfiles = null,
        float knownThreshold = 0.58f,
        int maxSpeakers = MaxSpeakers,
        string? modelId = null,
        float knownMinMargin = 0.08f,
        string? modelSha256 = null)
        : this((ISpeakerEmbeddingExtractor)sharedExtractor, threshold, prefix, knownProfiles, knownThreshold, maxSpeakers, modelId, knownMinMargin, modelSha256)
    {
    }

    internal LiveVoiceprintSpeakerTagger(
        ISpeakerEmbeddingExtractor sharedExtractor,
        float threshold = 0.56f,
        string prefix = "说话人 ",
        IReadOnlyList<VoiceprintProfile>? knownProfiles = null,
        float knownThreshold = 0.58f,
        int maxSpeakers = MaxSpeakers,
        string? modelId = null,
        float knownMinMargin = 0.08f,
        string? modelSha256 = null)
    {
        ArgumentNullException.ThrowIfNull(sharedExtractor);
        _extractor = sharedExtractor;
        _ownsExtractor = false;
        _threshold = Math.Clamp(threshold, 0.3f, 0.9f);
        _knownThreshold = Math.Clamp(knownThreshold, 0.40f, 0.95f);
        _knownMinMargin = Math.Clamp(knownMinMargin, 0f, 0.3f);
        _modelId = modelId;
        _modelSha256 = modelSha256;
        _maxSpeakers = Math.Clamp(maxSpeakers <= 0 ? MaxSpeakers : maxSpeakers, 1, 20);
        _prefix = prefix;
        _knownProfiles = knownProfiles ?? [];
    }

    /// <summary>
    /// Feeds 48 kHz interleaved stereo PCM through an anti-aliased <see cref="StreamingPcmResampler"/>
    /// into the sample-clock-indexed 16 kHz ring buffer.
    /// </summary>
    public void PushStereo48k(ReadOnlySpan<float> interleaved)
        => PushStereo48kCore(interleaved, startSample48k: null);

    /// <summary>
    /// Feeds 48 kHz interleaved stereo PCM anchored at <paramref name="startSample48k"/> through an
    /// anti-aliased <see cref="StreamingPcmResampler"/> with zero cumulative drift.
    /// </summary>
    public void PushStereo48k(ReadOnlySpan<float> interleaved, long startSample48k)
        => PushStereo48kCore(interleaved, startSample48k);

    /// <summary>
    /// Feeds already-conditioned 16 kHz mono PCM directly at <paramref name="startSample16k"/>
    /// without redundant resampling.
    /// </summary>
    public void PushMono16k(ReadOnlySpan<float> mono16k, long startSample16k)
    {
        if (Volatile.Read(ref _disposed) != 0 || mono16k.IsEmpty) return;
        if (startSample16k < 0) startSample16k = 0;

        lock (_ringGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            WriteMono16kLocked(mono16k, startSample16k);
        }
    }

    /// <summary>Extracts voiceprint for the utterance [startSample48k, endSample48k] and assigns speaker label.</summary>
    public string? IdentifyUtterance(long startSample48k, long endSample48k)
        => IdentifyUtterance16k(Math.Max(0, startSample48k / 3), Math.Max(0, endSample48k / 3));

    /// <summary>Extracts voiceprint for the utterance [startSample16k, endSample16k] at 16 kHz and assigns speaker label.</summary>
    public string? IdentifyUtterance16k(long startSample16k, long endSample16k)
    {
        if (Volatile.Read(ref _disposed) != 0) return null;
        Interlocked.Increment(ref _requestCount);

        long start16 = Math.Max(0, startSample16k);
        long end16 = Math.Max(start16, endSample16k);
        int desiredLen = (int)Math.Clamp(end16 - start16, 0, SampleRate16k * 6);
        if (desiredLen < SampleRate16k * 8 / 10) return null; // need >= 0.8 s speech for stable voiceprint

        float[] slice;
        lock (_ringGate)
        {
            if (!_clockInitialized || _ringNextSample16k <= _ringFirstSample16k)
            {
                Interlocked.Increment(ref _evictedSkipCount);
                return null;
            }
            long availableEnd = _ringNextSample16k;
            long availableStart = _ringFirstSample16k;
            long s = Math.Clamp(start16, availableStart, availableEnd);
            long e = Math.Clamp(end16, s, availableEnd);
            int len = (int)Math.Min(e - s, SampleRate16k * 6);
            // NEVER substitute the tail of the ring buffer when historical audio has already been evicted:
            // doing so misattributes old sentences to the most recent speaker and pollutes speaker centroids.
            if (len < SampleRate16k * 8 / 10)
            {
                Interlocked.Increment(ref _evictedSkipCount);
                return null;
            }

            slice = new float[len];
            int copied = 0;
            while (copied < len)
            {
                int readIdx = (int)((s + copied) % RingCapacity);
                int chunk = Math.Min(len - copied, RingCapacity - readIdx);
                _ring.AsSpan(readIdx, chunk).CopyTo(slice.AsSpan(copied, chunk));
                copied += chunk;
            }
        }

        try
        {
            double energy = 0;
            foreach (float v in slice)
            {
                if (!float.IsFinite(v)) return null;
                energy += (double)v * v;
            }
            if (energy / slice.Length < 0.000015) return null;

            // Inference holds ONLY _modelGate, NEVER _ringGate, so audio ingestion stays non-blocking.
            float[]? vec;
            lock (_modelGate)
            {
                if (Volatile.Read(ref _disposed) != 0) return null;
                Interlocked.Increment(ref _inferenceCount);
                vec = _extractor.Extract(slice);
            }
            if (vec is null || !Normalize(vec)) return null;

            // 1) Match against persistent Voiceprint Library (音色库) with strict model compatibility & margin gating.
            //    Never fall back to loose 0.42f soft matches that cause wrong-person attribution.
            if (_knownProfiles.Count > 0)
            {
                (VoiceprintProfile? matched, _, _) = VoiceprintLibrary.MatchAgainstWithMargin(
                    _knownProfiles, vec, _knownThreshold, _knownMinMargin, _modelId, _modelSha256);
                if (matched is not null && !string.IsNullOrWhiteSpace(matched.Name))
                {
                    lock (_modelGate) { _matchedKnownNames.Add(matched.Name); }
                    return matched.Name;
                }
            }

            // 2) Fallback: online session clustering for unknown speakers, respecting preset attendee count cap.
            lock (_modelGate)
            {
                if (Volatile.Read(ref _disposed) != 0) return null;
                SpeakerCentroid? best = null;
                float bestSim = -1f;
                float secondSim = -1f;
                foreach (SpeakerCentroid c in _speakers)
                {
                    float sim = CosineNormalized(vec, c.Vector);
                    if (sim > bestSim)
                    {
                        secondSim = bestSim;
                        bestSim = sim;
                        best = c;
                    }
                    else if (sim > secondSim)
                    {
                        secondSim = sim;
                    }
                }

                if (best is not null && bestSim >= _threshold)
                {
                    // Update centroids ONLY from clean, longer (>= 1.5s), high-confidence, well-separated utterances
                    // so borderline or overlapped speech never drifts speaker prototypes together.
                    bool highConfidence = slice.Length >= SampleRate16k * 3 / 2
                        && bestSim >= _threshold + 0.05f
                        && (secondSim <= -0.5f || bestSim - secondSim >= 0.06f);
                    if (highConfidence)
                    {
                        float weight = Math.Min(0.18f, 1f / (best.Count + 1));
                        for (int i = 0; i < best.Vector.Length; i++)
                            best.Vector[i] = best.Vector[i] * (1f - weight) + vec[i] * weight;
                        Normalize(best.Vector);
                        best.Count++;
                    }
                    return $"{_prefix}{best.Id}";
                }

                int remainingUnknownBudget = Math.Max(0, _maxSpeakers - _matchedKnownNames.Count);
                if (_speakers.Count < remainingUnknownBudget)
                {
                    var created = new SpeakerCentroid(_speakers.Count + 1, vec);
                    _speakers.Add(created);
                    return $"{_prefix}{created.Id}";
                }

                return best is not null ? $"{_prefix}{best.Id}" : null;
            }
        }
        finally
        {
            Array.Clear(slice);
        }
    }

    private void PushStereo48kCore(ReadOnlySpan<float> interleaved, long? startSample48k)
    {
        if (Volatile.Read(ref _disposed) != 0 || interleaved.Length < 2) return;
        int frames = interleaved.Length / 2;
        if (frames == 0) return;

        lock (_ringGate)
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _resampler ??= new StreamingPcmResampler(48_000, 2, SampleRate16k, 1);

            int needed = _resampler.GetOutputCapacity(frames);
            if (needed > _resampleBuffer.Length)
                _resampleBuffer = new float[Math.Max(needed, _resampleBuffer.Length * 2)];

            int produced = _resampler.Convert(interleaved[..(frames * 2)], _resampleBuffer);
            if (produced <= 0) return;

            long targetStart16k;
            if (startSample48k.HasValue)
            {
                long anchored16k = Math.Max(0, startSample48k.Value / 3);
                // Keep continuous sample clock across small filter group-delay jitter (< 50 ms),
                // and resync cleanly across larger recording gaps or initial offset.
                targetStart16k = !_clockInitialized || Math.Abs(anchored16k - _ringNextSample16k) > 800
                    ? anchored16k
                    : _ringNextSample16k;
            }
            else
            {
                targetStart16k = _ringNextSample16k;
            }

            WriteMono16kLocked(_resampleBuffer.AsSpan(0, produced), targetStart16k);
            Array.Clear(_resampleBuffer, 0, produced);
        }
    }

    private void WriteMono16kLocked(ReadOnlySpan<float> samples, long startSample16k)
    {
        if (samples.IsEmpty) return;

        if (!_clockInitialized)
        {
            _clockInitialized = true;
            _ringFirstSample16k = startSample16k;
            _ringNextSample16k = startSample16k;
        }
        else if (startSample16k > _ringNextSample16k)
        {
            long gap = startSample16k - _ringNextSample16k;
            if (gap >= RingCapacity)
            {
                Array.Clear(_ring);
                _ringFirstSample16k = startSample16k;
                _ringNextSample16k = startSample16k;
            }
            else
            {
                ZeroFillRingLocked(_ringNextSample16k, (int)gap);
                _ringNextSample16k = startSample16k;
                if (_ringNextSample16k - _ringFirstSample16k > RingCapacity)
                    _ringFirstSample16k = _ringNextSample16k - RingCapacity;
            }
        }
        else if (startSample16k < _ringNextSample16k)
        {
            long overlap = _ringNextSample16k - startSample16k;
            if (overlap >= samples.Length) return;
            samples = samples[(int)overlap..];
            startSample16k = _ringNextSample16k;
        }

        if (samples.Length >= RingCapacity)
        {
            long writeStart = checked(startSample16k + samples.Length - RingCapacity);
            ReadOnlySpan<float> tail = samples[^RingCapacity..];
            CopyToRingLocked(writeStart, tail);
            _ringNextSample16k = checked(startSample16k + samples.Length);
            _ringFirstSample16k = _ringNextSample16k - RingCapacity;
            return;
        }

        CopyToRingLocked(startSample16k, samples);
        _ringNextSample16k = checked(startSample16k + samples.Length);
        if (_ringNextSample16k - _ringFirstSample16k > RingCapacity)
            _ringFirstSample16k = _ringNextSample16k - RingCapacity;
    }

    private void CopyToRingLocked(long startSample16k, ReadOnlySpan<float> source)
    {
        int offset = 0;
        while (offset < source.Length)
        {
            int writeIdx = (int)((startSample16k + offset) % RingCapacity);
            int chunk = Math.Min(source.Length - offset, RingCapacity - writeIdx);
            source.Slice(offset, chunk).CopyTo(_ring.AsSpan(writeIdx, chunk));
            offset += chunk;
        }
    }

    private void ZeroFillRingLocked(long startSample16k, int count)
    {
        int offset = 0;
        while (offset < count)
        {
            int writeIdx = (int)((startSample16k + offset) % RingCapacity);
            int chunk = Math.Min(count - offset, RingCapacity - writeIdx);
            _ring.AsSpan(writeIdx, chunk).Clear();
            offset += chunk;
        }
    }

    private static bool Normalize(float[] v)
    {
        float sum = 0;
        foreach (float x in v) { if (!float.IsFinite(x)) return false; sum += x * x; }
        if (sum <= 1e-10f) return false;
        float inv = 1f / MathF.Sqrt(sum);
        for (int i = 0; i < v.Length; i++) v[i] *= inv;
        return true;
    }

    private static float CosineNormalized(float[] a, float[] b)
    {
        int n = Math.Min(a.Length, b.Length);
        float dot = 0;
        for (int i = 0; i < n; i++) dot += a[i] * b[i];
        return dot;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        lock (_ringGate)
        {
            _resampler?.Dispose();
            _resampler = null;
            Array.Clear(_ring);
            Array.Clear(_resampleBuffer);
        }
        if (_ownsExtractor)
        {
            lock (_modelGate)
            {
                _extractor.Dispose();
            }
        }
    }
}
