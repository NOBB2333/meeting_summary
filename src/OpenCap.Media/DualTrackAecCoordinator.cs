using SoundFlow.Extensions.WebRtc.Apm;

namespace OpenCap.Media;

/// <summary>
/// Dual-track Acoustic Echo Cancellation (AEC3), High-Pass Filter, and AGC2 coordinator.
/// Uses native WebRTC APM (<see cref="AudioProcessingModule"/>) directly without instantiating
/// SoundFlow's MiniAudioEngine, and falls back gracefully to <see cref="FallbackNlmsAec"/> when
/// native <c>webrtc-apm</c> is unavailable (e.g., unsupported RIDs such as win-arm64).
/// </summary>
public sealed class DualTrackAecCoordinator : IDisposable
{
    public const int SampleRate = 16_000;
    public const int FrameSamples = 160; // 10 ms @ 16 kHz mono
    private const int DefaultDelayMs = 40;
    private const int MaxDelayMs = 250;
    private const int OutputRingCapacity = 4_096;

    private readonly Lock _gate = new();
    private readonly FallbackNlmsAec _fallback = new(filterLength: 512);

    private AudioProcessingModule? _apm;
    private StreamConfig? _streamConfig;
    private bool _webRtcAvailable;

    private readonly float[][] _reverseFrame = [new float[FrameSamples]];
    private readonly float[][] _captureInFrame = [new float[FrameSamples]];
    private readonly float[][] _captureOutFrame = [new float[FrameSamples]];

    private readonly float[] _refAccum = new float[FrameSamples];
    private int _refAccumCount;

    private readonly float[] _nearAccum = new float[FrameSamples];
    private int _nearAccumCount;

    private readonly float[] _outRing = new float[OutputRingCapacity];
    private int _outHead;
    private int _outCount;

    private StreamingPcmResampler? _resampler48kTo16k;
    private bool _resamplerInitFailed;
    private float[] _resampleInputScratch = new float[960 * 2];
    private float[] _resampleOutputScratch = new float[640];

    private long _lastRefHostUs;
    private double _smoothedDelayMs = DefaultDelayMs;
    private int _enabled = 1;
    private bool _disposed;

    public DualTrackAecCoordinator(bool preferWebRtc = true)
    {
        if (preferWebRtc)
            TryInitializeWebRtc();
    }

    public string ActiveBackendName
    {
        get
        {
            if (!Enabled) return "Bypass";
            return _webRtcAvailable ? "WebRTC AEC3" : "NLMS AEC";
        }
    }

    public bool Enabled
    {
        get => Volatile.Read(ref _enabled) != 0;
        set => Volatile.Write(ref _enabled, value ? 1 : 0);
    }

    public int CurrentStreamDelayMs
    {
        get
        {
            lock (_gate)
                return Math.Clamp((int)Math.Round(_smoothedDelayMs), 0, MaxDelayMs);
        }
    }

    /// <summary>Feeds far-end (system audio) 16 kHz mono samples into the echo canceller reference stream.</summary>
    public void FeedSystemReferenceMono16k(ReadOnlySpan<float> samples, long hostMicroseconds = 0)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (samples.IsEmpty) return;

            if (hostMicroseconds > 0)
                _lastRefHostUs = hostMicroseconds;

            if (!Enabled) return;

            if (!_webRtcAvailable)
            {
                _fallback.FeedReference(samples);
                return;
            }

            int offset = 0;
            while (offset < samples.Length)
            {
                int need = FrameSamples - _refAccumCount;
                int take = Math.Min(need, samples.Length - offset);
                for (int i = 0; i < take; i++)
                    _refAccum[_refAccumCount + i] = Sanitize(samples[offset + i]);
                _refAccumCount += take;
                offset += take;

                if (_refAccumCount == FrameSamples)
                {
                    _refAccum.AsSpan().CopyTo(_reverseFrame[0]);
                    _refAccumCount = 0;
                    try
                    {
                        ApmError err = _apm!.AnalyzeReverseStream(_reverseFrame, _streamConfig!);
                        if (err != ApmError.NoError)
                            DegradeToFallback(_reverseFrame[0]);
                    }
                    catch
                    {
                        DegradeToFallback(_reverseFrame[0]);
                    }
                }
            }
        }
    }

    /// <summary>Resamples 48 kHz interleaved stereo system audio to 16 kHz mono and feeds the reference stream.</summary>
    public void FeedSystemReferenceStereo48k(ReadOnlySpan<float> interleaved48k, long hostMicroseconds = 0)
    {
        if (interleaved48k.IsEmpty) return;
        if ((interleaved48k.Length & 1) != 0)
            throw new ArgumentException("48 kHz stereo reference buffer must contain an even number of samples.", nameof(interleaved48k));

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (hostMicroseconds > 0)
                _lastRefHostUs = hostMicroseconds;
            if (!Enabled) return;

            int stereoFrames = interleaved48k.Length / 2;
            int outCount = ResampleStereo48kToMono16kLocked(interleaved48k, stereoFrames);
            if (outCount > 0)
                FeedMonoReferenceLocked(_resampleOutputScratch.AsSpan(0, outCount));
        }
    }

    /// <summary>
    /// Processes near-end (microphone) 16 kHz mono samples through AEC3 / NLMS and writes cleaned samples
    /// into <paramref name="cleanOut"/>. Returns the number of cleaned samples written.
    /// </summary>
    public int ProcessMicrophoneMono16k(ReadOnlySpan<float> nearIn, Span<float> cleanOut, long hostMicroseconds = 0, bool forceProcessBufferedInput = false)
    {
        if (cleanOut.Length < nearIn.Length)
            throw new ArgumentException("Output span must be at least as large as the input span.", nameof(cleanOut));

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!Enabled && !forceProcessBufferedInput)
            {
                for (int i = 0; i < nearIn.Length; i++)
                    cleanOut[i] = Sanitize(nearIn[i]);
                return nearIn.Length;
            }

            if (hostMicroseconds > 0 && _lastRefHostUs > 0)
            {
                long deltaUs = hostMicroseconds - _lastRefHostUs;
                if (deltaUs is >= -50_000 and <= 500_000)
                {
                    int rawMs = Math.Clamp((int)(deltaUs / 1_000L), 0, MaxDelayMs);
                    _smoothedDelayMs = _smoothedDelayMs * 0.85 + rawMs * 0.15;
                }
            }

            if (!_webRtcAvailable)
            {
                int drained = DrainOutputRingLocked(cleanOut);
                // Strictly preserve FIFO order: drain pending _nearAccum (to cleanOut or back into _outRing)
                // even when _outRing already filled cleanOut completely.
                if (_nearAccumCount > 0)
                {
                    int validPending = _nearAccumCount;
                    _nearAccumCount = 0;
                    int take = Math.Min(validPending, cleanOut.Length - drained);
                    if (take > 0)
                    {
                        _fallback.ProcessNearEnd(_nearAccum.AsSpan(0, take), cleanOut.Slice(drained, take));
                        drained += take;
                    }
                    if (take < validPending)
                    {
                        int restPending = validPending - take;
                        EnsureOutputScratch(restPending);
                        _fallback.ProcessNearEnd(_nearAccum.AsSpan(take, restPending), _resampleOutputScratch.AsSpan(0, restPending));
                        EnqueueOutputRingLocked(_resampleOutputScratch.AsSpan(0, restPending));
                    }
                }
                int room = cleanOut.Length - drained;
                if (room > 0)
                {
                    int direct = Math.Min(room, nearIn.Length);
                    _fallback.ProcessNearEnd(nearIn[..direct], cleanOut.Slice(drained, direct));
                    drained += direct;
                    if (direct < nearIn.Length)
                    {
                        int rest = nearIn.Length - direct;
                        EnsureOutputScratch(rest);
                        _fallback.ProcessNearEnd(nearIn[direct..], _resampleOutputScratch.AsSpan(0, rest));
                        EnqueueOutputRingLocked(_resampleOutputScratch.AsSpan(0, rest));
                    }
                }
                else
                {
                    EnsureOutputScratch(nearIn.Length);
                    _fallback.ProcessNearEnd(nearIn, _resampleOutputScratch.AsSpan(0, nearIn.Length));
                    EnqueueOutputRingLocked(_resampleOutputScratch.AsSpan(0, nearIn.Length));
                }
                return drained;
            }

            int written = DrainOutputRingLocked(cleanOut);
            int delayMs = Math.Clamp((int)Math.Round(_smoothedDelayMs), 0, MaxDelayMs);

            int offset = 0;
            while (offset < nearIn.Length)
            {
                int need = FrameSamples - _nearAccumCount;
                int take = Math.Min(need, nearIn.Length - offset);
                for (int i = 0; i < take; i++)
                    _nearAccum[_nearAccumCount + i] = Sanitize(nearIn[offset + i]);
                _nearAccumCount += take;
                offset += take;

                if (_nearAccumCount == FrameSamples)
                {
                    _nearAccum.AsSpan().CopyTo(_captureInFrame[0]);
                    _nearAccumCount = 0;

                    ReadOnlySpan<float> processed;
                    try
                    {
                        _apm!.SetStreamDelayMs(delayMs);
                        ApmError err = _apm.ProcessStream(_captureInFrame, _streamConfig!, _streamConfig!, _captureOutFrame);
                        if (err == ApmError.NoError)
                        {
                            processed = _captureOutFrame[0];
                        }
                        else
                        {
                            DegradeToFallback([]);
                            _fallback.ProcessNearEnd(_captureInFrame[0], _captureOutFrame[0]);
                            processed = _captureOutFrame[0];
                        }
                    }
                    catch
                    {
                        DegradeToFallback([]);
                        _fallback.ProcessNearEnd(_captureInFrame[0], _captureOutFrame[0]);
                        processed = _captureOutFrame[0];
                    }

                    written += WriteOrQueueOutputLocked(processed, cleanOut[written..]);

                    // If we degraded to fallback mid-call, process remaining samples directly with NLMS.
                    if (!_webRtcAvailable && offset < nearIn.Length)
                    {
                        ReadOnlySpan<float> remaining = nearIn[offset..];
                        int directRoom = cleanOut.Length - written;
                        int directCount = Math.Min(directRoom, remaining.Length);
                        if (directCount > 0)
                        {
                            _fallback.ProcessNearEnd(remaining[..directCount], cleanOut.Slice(written, directCount));
                            written += directCount;
                        }
                        if (directCount < remaining.Length)
                        {
                            ReadOnlySpan<float> tail = remaining[directCount..];
                            EnsureOutputScratch(tail.Length);
                            _fallback.ProcessNearEnd(tail, _resampleOutputScratch.AsSpan(0, tail.Length));
                            EnqueueOutputRingLocked(_resampleOutputScratch.AsSpan(0, tail.Length));
                        }
                        break;
                    }
                }
            }

            return written;
        }
    }

    /// <summary>
    /// Drains any buffered AEC output ring samples and processes the final partial near-end frame
    /// (zero-padded internally, returning only the valid input sample count) before clearing mic state.
    /// </summary>
    public int FlushMicrophoneMono16k(Span<float> cleanOut)
    {
        lock (_gate)
        {
            if (_disposed || cleanOut.IsEmpty) return 0;
            // Always drain pending output ring samples even if AEC was toggled off or degraded to NLMS.
            int written = DrainOutputRingLocked(cleanOut);
            if (_nearAccumCount > 0 && written < cleanOut.Length)
            {
                int validTail = _nearAccumCount;
                _nearAccumCount = 0;

                ReadOnlySpan<float> processed;
                if (_webRtcAvailable && _apm is not null && _streamConfig is not null)
                {
                    _nearAccum.AsSpan(0, validTail).CopyTo(_captureInFrame[0]);
                    _captureInFrame[0].AsSpan(validTail).Clear();
                    try
                    {
                        int delayMs = Math.Clamp((int)Math.Round(_smoothedDelayMs), 0, MaxDelayMs);
                        _apm.SetStreamDelayMs(delayMs);
                        ApmError err = _apm.ProcessStream(_captureInFrame, _streamConfig, _streamConfig, _captureOutFrame);
                        if (err == ApmError.NoError)
                        {
                            processed = _captureOutFrame[0];
                        }
                        else
                        {
                            DegradeToFallback([]);
                            EnsureOutputScratch(validTail);
                            _fallback.ProcessNearEnd(_nearAccum.AsSpan(0, validTail), _resampleOutputScratch.AsSpan(0, validTail));
                            processed = _resampleOutputScratch;
                        }
                    }
                    catch
                    {
                        DegradeToFallback([]);
                        EnsureOutputScratch(validTail);
                        _fallback.ProcessNearEnd(_nearAccum.AsSpan(0, validTail), _resampleOutputScratch.AsSpan(0, validTail));
                        processed = _resampleOutputScratch;
                    }
                }
                else
                {
                    EnsureOutputScratch(validTail);
                    _fallback.ProcessNearEnd(_nearAccum.AsSpan(0, validTail), _resampleOutputScratch.AsSpan(0, validTail));
                    processed = _resampleOutputScratch;
                }

                written += WriteOrQueueOutputLocked(processed[..validTail], cleanOut[written..]);
            }
            return written;
        }
    }

    /// <summary>Clears only near-end microphone framing buffers at a mic gap boundary without disturbing system reference.</summary>
    public void ResetMicrophoneState()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Array.Clear(_nearAccum);
            Array.Clear(_outRing);
            _nearAccumCount = 0;
            _outHead = 0;
            _outCount = 0;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Array.Clear(_refAccum);
            Array.Clear(_nearAccum);
            Array.Clear(_outRing);
            _refAccumCount = 0;
            _nearAccumCount = 0;
            _outHead = 0;
            _outCount = 0;
            _lastRefHostUs = 0;
            _smoothedDelayMs = DefaultDelayMs;
            _fallback.Reset();

            _resampler48kTo16k?.Dispose();
            _resampler48kTo16k = null;

            if (_webRtcAvailable && _apm is not null)
            {
                try
                {
                    if (_apm.Initialize() != ApmError.NoError)
                        DegradeToFallback([]);
                }
                catch
                {
                    DegradeToFallback([]);
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _resampler48kTo16k?.Dispose();
            _resampler48kTo16k = null;
            ReleaseWebRtcLocked();
        }
    }

    private void TryInitializeWebRtc()
    {
        AudioProcessingModule? apm = null;
        StreamConfig? streamConfig = null;
        try
        {
            apm = new AudioProcessingModule();
            using var config = new ApmConfig();
            config.SetEchoCanceller(true, mobileMode: false);
            config.SetHighPassFilter(true);
            config.SetGainController2(true);
            config.SetNoiseSuppression(false, NoiseSuppressionLevel.Low);
            config.SetPipeline(SampleRate, multiChannelRender: false, multiChannelCapture: false, DownmixMethod.AverageChannels);

            if (apm.ApplyConfig(config) != ApmError.NoError || apm.Initialize() != ApmError.NoError)
            {
                apm.Dispose();
                return;
            }

            streamConfig = new StreamConfig(SampleRate, 1);
            _apm = apm;
            _streamConfig = streamConfig;
            _webRtcAvailable = true;
            apm = null;
            streamConfig = null;
        }
        catch
        {
            // Native webrtc-apm unavailable on this host/RID — fall back transparently to pure-C# NLMS.
            _webRtcAvailable = false;
        }
        finally
        {
            streamConfig?.Dispose();
            apm?.Dispose();
        }
    }

    private void FeedMonoReferenceLocked(ReadOnlySpan<float> samples)
    {
        if (!_webRtcAvailable)
        {
            _fallback.FeedReference(samples);
            return;
        }

        int offset = 0;
        while (offset < samples.Length)
        {
            int need = FrameSamples - _refAccumCount;
            int take = Math.Min(need, samples.Length - offset);
            for (int i = 0; i < take; i++)
                _refAccum[_refAccumCount + i] = Sanitize(samples[offset + i]);
            _refAccumCount += take;
            offset += take;

            if (_refAccumCount == FrameSamples)
            {
                _refAccum.AsSpan().CopyTo(_reverseFrame[0]);
                _refAccumCount = 0;
                try
                {
                    if (_apm!.AnalyzeReverseStream(_reverseFrame, _streamConfig!) != ApmError.NoError)
                        DegradeToFallback(_reverseFrame[0]);
                }
                catch
                {
                    DegradeToFallback(_reverseFrame[0]);
                }
            }
        }
    }

    private int ResampleStereo48kToMono16kLocked(ReadOnlySpan<float> interleaved48k, int stereoFrames)
    {
        if (_resampler48kTo16k is null && !_resamplerInitFailed)
        {
            try
            {
                _resampler48kTo16k = new StreamingPcmResampler(48_000, 2, SampleRate, 1);
            }
            catch
            {
                _resamplerInitFailed = true;
            }
        }

        if (_resampler48kTo16k is not null)
        {
            if (_resampleInputScratch.Length < interleaved48k.Length)
                _resampleInputScratch = new float[interleaved48k.Length];
            for (int i = 0; i < interleaved48k.Length; i++)
                _resampleInputScratch[i] = Sanitize(interleaved48k[i]);

            int capacity = _resampler48kTo16k.GetOutputCapacity(stereoFrames);
            EnsureOutputScratch(capacity);
            return _resampler48kTo16k.Convert(
                _resampleInputScratch.AsSpan(0, interleaved48k.Length),
                _resampleOutputScratch.AsSpan(0, capacity));
        }

        // Fallback 3:1 stereo-to-mono boxcar decimation (exact 48 kHz -> 16 kHz ratio) when FFmpeg native lib is unavailable.
        int outFrames = stereoFrames / 3;
        EnsureOutputScratch(outFrames);
        for (int i = 0; i < outFrames; i++)
        {
            int baseIdx = i * 6;
            float sum =
                Sanitize(interleaved48k[baseIdx]) + Sanitize(interleaved48k[baseIdx + 1]) +
                Sanitize(interleaved48k[baseIdx + 2]) + Sanitize(interleaved48k[baseIdx + 3]) +
                Sanitize(interleaved48k[baseIdx + 4]) + Sanitize(interleaved48k[baseIdx + 5]);
            _resampleOutputScratch[i] = sum * (1.0f / 6.0f);
        }
        return outFrames;
    }

    private void EnsureOutputScratch(int required)
    {
        if (_resampleOutputScratch.Length < required)
            _resampleOutputScratch = new float[Math.Max(required, _resampleOutputScratch.Length * 2)];
    }

    private int DrainOutputRingLocked(Span<float> destination)
    {
        if (_outCount == 0 || destination.IsEmpty) return 0;
        int take = Math.Min(_outCount, destination.Length);
        int first = Math.Min(take, OutputRingCapacity - _outHead);
        _outRing.AsSpan(_outHead, first).CopyTo(destination);
        if (take > first)
            _outRing.AsSpan(0, take - first).CopyTo(destination[first..]);
        _outHead = (_outHead + take) % OutputRingCapacity;
        _outCount -= take;
        return take;
    }

    private int WriteOrQueueOutputLocked(ReadOnlySpan<float> frame, Span<float> destination)
    {
        int direct = Math.Min(frame.Length, destination.Length);
        if (direct > 0)
            frame[..direct].CopyTo(destination);
        if (direct < frame.Length)
            EnqueueOutputRingLocked(frame[direct..]);
        return direct;
    }

    private void EnqueueOutputRingLocked(ReadOnlySpan<float> samples)
    {
        if (samples.IsEmpty) return;
        if (samples.Length >= OutputRingCapacity)
        {
            samples[^OutputRingCapacity..].CopyTo(_outRing);
            _outHead = 0;
            _outCount = OutputRingCapacity;
            return;
        }
        int overflow = (_outCount + samples.Length) - OutputRingCapacity;
        if (overflow > 0)
        {
            _outHead = (_outHead + overflow) % OutputRingCapacity;
            _outCount -= overflow;
        }
        int writePos = (_outHead + _outCount) % OutputRingCapacity;
        int first = Math.Min(samples.Length, OutputRingCapacity - writePos);
        samples[..first].CopyTo(_outRing.AsSpan(writePos, first));
        if (samples.Length > first)
            samples[first..].CopyTo(_outRing.AsSpan(0, samples.Length - first));
        _outCount += samples.Length;
    }

    private void DegradeToFallback(ReadOnlySpan<float> pendingReference)
    {
        ReleaseWebRtcLocked();
        if (!pendingReference.IsEmpty)
            _fallback.FeedReference(pendingReference);
    }

    private void ReleaseWebRtcLocked()
    {
        _webRtcAvailable = false;
        try { _streamConfig?.Dispose(); } catch { }
        try { _apm?.Dispose(); } catch { }
        _streamConfig = null;
        _apm = null;
    }

    private static float Sanitize(float value) => float.IsFinite(value) ? Math.Clamp(value, -1.0f, 1.0f) : 0f;
}
