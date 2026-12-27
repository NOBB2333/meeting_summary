using OpenCap.Media;
using Xunit;

namespace OpenCap.Tests;

public sealed class AudioDspTests
{
    private const int Rate16k = 16_000;
    private const int Rate48k = 48_000;

    #region MicrophoneDenoiser

    [Fact]
    public void MicrophoneDenoiser_ClearBuffers_RefillsMinimumsWithPositiveInfinity_AndResetsNoiseFloor()
    {
        var fresh = new MicrophoneDenoiser(Rate48k);
        var reused = new MicrophoneDenoiser(Rate48k);

        // Drive reused denoiser with loud signal, silence, and malformed NaN/Inf spikes
        // so internal HPF, FFT ring, noise floor minimums, gate, compressor, and AGC all diverge.
        float[] warmupNoise = CreateStereoTone(frames: 4_096, sampleRate: Rate48k, frequencyHz: 800f, amplitude: 0.40f);
        warmupNoise[10] = float.NaN;
        warmupNoise[11] = float.PositiveInfinity;
        warmupNoise[12] = float.NegativeInfinity;
        warmupNoise[13] = 1e9f;
        reused.Process(warmupNoise);

        float[] quietSilence = new float[4_096 * 2];
        reused.Process(quietSilence);
        Assert.True(reused.FloorAmplitude > 0f);

        // ClearBuffers must restore initial state including refilling _minimums with +Infinity
        // (regression check: Array.Clear(_minimums) used to leave 0f entries that pinned _floor to 1e-7f for 1.5s).
        reused.ClearBuffers();
        Assert.Equal(0f, reused.FloorAmplitude);
        Assert.Equal(1f, reused.GateGain);

        // Feed ~3,200 frames (~67 ms, well under the 1.5s minimum window) of moderate stationary signal
        // into both a brand-new denoiser and the cleared denoiser.
        float[] probeFresh = CreateStereoNoise(frames: 3_200, amplitude: 0.08f, seed: 101);
        float[] probeReused = (float[])probeFresh.Clone();

        fresh.Process(probeFresh);
        reused.Process(probeReused);

        // If _minimums had been zero-cleared instead of filled with +Infinity, FloorAmplitude would be stuck at 1e-7f.
        Assert.True(reused.FloorAmplitude > 0.005f,
            $"Expected noise floor > 0.005 after ClearBuffers() + warmup, got {reused.FloorAmplitude:E3} (possible zero-filled _minimums regression).");
        Assert.Equal(fresh.FloorAmplitude, reused.FloorAmplitude, precision: 6);
        Assert.Equal(fresh.GateGain, reused.GateGain, precision: 6);

        for (int i = 0; i < probeReused.Length; i++)
        {
            Assert.True(float.IsFinite(probeReused[i]), $"Non-finite sample at index {i}.");
            Assert.InRange(probeReused[i], -1f, 1f);
            Assert.Equal(probeFresh[i], probeReused[i], precision: 5);
        }
    }

    [Fact]
    public void MicrophoneDenoiser_HandlesNonFiniteInputs_AndValidatesArguments()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new MicrophoneDenoiser(4_000));
        Assert.Throws<ArgumentOutOfRangeException>(() => new MicrophoneDenoiser(500_000));

        var denoiser = new MicrophoneDenoiser(Rate48k);
        Assert.Throws<ArgumentException>(() => denoiser.Process(new float[3]));

        float[] hostile = new float[2_048 * 2];
        for (int i = 0; i < hostile.Length; i++)
        {
            hostile[i] = (i % 5) switch
            {
                0 => float.NaN,
                1 => float.PositiveInfinity,
                2 => float.NegativeInfinity,
                3 => 50_000f,
                _ => -50_000f
            };
        }

        denoiser.Process(hostile);

        foreach (float s in hostile)
        {
            Assert.True(float.IsFinite(s));
            Assert.InRange(s, -1f, 1f);
        }
    }

    #endregion

    #region FallbackNlmsAec

    [Fact]
    public void FallbackNlmsAec_SyntheticDelayedEcho_AchievesErleAbove15Db()
    {
        var aec = new FallbackNlmsAec(filterLength: 512, stepSize: 0.30f);

        const int totalSamples = Rate16k * 3; // 3.0 s
        const int warmupSamples = Rate16k * 3 / 2; // 1.5 s convergence window
        const int chunk = 160;

        float[] far = CreateMonoNoise(totalSamples, amplitude: 0.35f, seed: 42);
        float[] echo = SynthesizeRoomEcho(far);
        float[] output = new float[totalSamples];

        for (int offset = 0; offset < totalSamples; offset += chunk)
        {
            int len = Math.Min(chunk, totalSamples - offset);
            aec.FeedReference(far.AsSpan(offset, len));
            aec.ProcessNearEnd(echo.AsSpan(offset, len), output.AsSpan(offset, len));
        }

        double echoPower = ComputePower(echo.AsSpan(warmupSamples));
        double residualPower = ComputePower(output.AsSpan(warmupSamples));
        double erleDb = 10.0 * Math.Log10(echoPower / Math.Max(residualPower, 1e-12));

        Assert.True(erleDb > 15.0, $"Expected NLMS ERLE > 15 dB on synthetic delayed echo, measured {erleDb:F2} dB.");
        foreach (float s in output)
        {
            Assert.True(float.IsFinite(s));
            Assert.InRange(s, -1f, 1f);
        }
    }

    [Fact]
    public void FallbackNlmsAec_DoubleTalk_PreservesNearEndSpeech_AndMaintainsConvergence()
    {
        var aec = new FallbackNlmsAec(filterLength: 512, stepSize: 0.28f);

        // Phase 1 (1.5 s): far-end echo only -> filter converges
        // Phase 2 (1.0 s): far-end echo + uncorrelated near-end speech (double-talk)
        // Phase 3 (1.0 s): far-end echo only -> verify weights stayed converged after double-talk
        const int p1Len = Rate16k * 3 / 2;
        const int p2Len = Rate16k;
        const int p3Len = Rate16k;
        const int total = p1Len + p2Len + p3Len;
        const int chunk = 160;

        float[] far = CreateMonoNoise(total, amplitude: 0.28f, seed: 77);
        float[] echo = SynthesizeRoomEcho(far);
        float[] nearSpeech = new float[total];
        float[] mic = new float[total];

        for (int i = 0; i < total; i++)
        {
            float speech = 0f;
            if (i >= p1Len && i < p1Len + p2Len)
            {
                double t = i / (double)Rate16k;
                speech = (float)(0.22 * Math.Sin(2.0 * Math.PI * 260.0 * t)
                    + 0.14 * Math.Sin(2.0 * Math.PI * 690.0 * t)
                    + 0.08 * Math.Sin(2.0 * Math.PI * 1380.0 * t));
            }
            nearSpeech[i] = speech;
            mic[i] = Math.Clamp(echo[i] + speech, -1f, 1f);
        }

        float[] output = new float[total];
        for (int offset = 0; offset < total; offset += chunk)
        {
            int len = Math.Min(chunk, total - offset);
            aec.FeedReference(far.AsSpan(offset, len));
            aec.ProcessNearEnd(mic.AsSpan(offset, len), output.AsSpan(offset, len));
        }

        // During double-talk (skip first 800 samples of onset transition), near-end speech must be preserved.
        ReadOnlySpan<float> speechSlice = nearSpeech.AsSpan(p1Len + 800, p2Len - 800);
        ReadOnlySpan<float> outDoubleTalk = output.AsSpan(p1Len + 800, p2Len - 800);

        double speechRms = Math.Sqrt(ComputePower(speechSlice));
        double outRms = Math.Sqrt(ComputePower(outDoubleTalk));
        double correlation = ComputeCorrelation(speechSlice, outDoubleTalk);

        Assert.True(outRms >= speechRms * 0.65,
            $"Double-talk speech was over-attenuated: output RMS {outRms:F4} vs speech RMS {speechRms:F4}.");
        Assert.True(correlation > 0.85,
            $"Double-talk output should correlate strongly with near-end speech; got r={correlation:F3}.");

        // After double-talk ends, echo cancellation must remain > 15 dB without divergence.
        ReadOnlySpan<float> postEcho = echo.AsSpan(p1Len + p2Len + 1_600);
        ReadOnlySpan<float> postOut = output.AsSpan(p1Len + p2Len + 1_600);
        double postErleDb = 10.0 * Math.Log10(ComputePower(postEcho) / Math.Max(ComputePower(postOut), 1e-12));
        Assert.True(postErleDb > 15.0, $"Expected post-double-talk ERLE > 15 dB, measured {postErleDb:F2} dB.");
    }

    [Fact]
    public void FallbackNlmsAec_Reset_RestoresExactFreshState()
    {
        var fresh = new FallbackNlmsAec(filterLength: 256, stepSize: 0.25f);
        var reused = new FallbackNlmsAec(filterLength: 256, stepSize: 0.25f);

        float[] trainFar = CreateMonoNoise(Rate16k, amplitude: 0.35f, seed: 7);
        float[] trainNear = SynthesizeRoomEcho(trainFar);
        float[] trainOut = new float[Rate16k];
        reused.FeedReference(trainFar);
        reused.ProcessNearEnd(trainNear, trainOut);

        reused.Reset();

        float[] probeFar = CreateMonoNoise(4_000, amplitude: 0.30f, seed: 99);
        float[] probeNear = SynthesizeRoomEcho(probeFar);
        float[] outFresh = new float[4_000];
        float[] outReused = new float[4_000];

        fresh.FeedReference(probeFar);
        fresh.ProcessNearEnd(probeNear, outFresh);

        reused.FeedReference(probeFar);
        reused.ProcessNearEnd(probeNear, outReused);

        Assert.Equal(outFresh, outReused);
    }

    #endregion

    #region DualTrackAecCoordinator

    [Fact]
    public void DualTrackAecCoordinator_ActivatesBackend_Processes48kStereoRef_AndArbitrary512FrameMicChunks()
    {
        using var aec = new DualTrackAecCoordinator(preferWebRtc: true);
        Assert.True(
            aec.ActiveBackendName is "WebRTC AEC3" or "NLMS AEC",
            $"Unexpected active AEC backend name: '{aec.ActiveBackendName}'.");

        // 512 samples @ 16 kHz = 32 ms = 1,536 stereo frames @ 48 kHz (3,072 interleaved floats)
        const int micChunk = 512;
        const int refStereoFrames = micChunk * 3;
        const int iterations = 20; // 20 * 512 = 10,240 samples (exact multiple of 160)

        float[] refBuf = new float[refStereoFrames * 2];
        float[] micBuf = new float[micChunk];
        float[] outBuf = new float[micChunk];
        int totalWritten = 0;

        for (int iter = 0; iter < iterations; iter++)
        {
            long baseUs = 1_000_000L + iter * 32_000L;
            for (int f = 0; f < refStereoFrames; f++)
            {
                float v = 0.25f * MathF.Sin(MathF.Tau * 440f * ((iter * refStereoFrames + f) / (float)Rate48k));
                refBuf[f * 2] = v;
                refBuf[f * 2 + 1] = v * 0.9f;
            }
            for (int i = 0; i < micChunk; i++)
            {
                micBuf[i] = 0.15f * MathF.Sin(MathF.Tau * 440f * ((iter * micChunk + i) / (float)Rate16k));
            }

            aec.FeedSystemReferenceStereo48k(refBuf, hostMicroseconds: baseUs);
            int written = aec.ProcessMicrophoneMono16k(micBuf, outBuf, hostMicroseconds: baseUs + 45_000L);
            Assert.InRange(written, 0, outBuf.Length);

            for (int i = 0; i < written; i++)
            {
                Assert.True(float.IsFinite(outBuf[i]), $"Non-finite sample at iter={iter}, i={i}");
                Assert.InRange(outBuf[i], -1f, 1f);
            }
            totalWritten += written;
        }

        int totalInput = micChunk * iterations;
        Assert.True(totalWritten >= totalInput - DualTrackAecCoordinator.FrameSamples,
            $"Expected at least {totalInput - DualTrackAecCoordinator.FrameSamples} output samples, got {totalWritten}.");
    }

    [Fact]
    public void DualTrackAecCoordinator_TracksStreamDelay_TogglesBypass_AndDisposesCleanly()
    {
        using var aec = new DualTrackAecCoordinator(preferWebRtc: false);
        Assert.Equal("NLMS AEC", aec.ActiveBackendName);
        Assert.Equal(40, aec.CurrentStreamDelayMs);

        // Feed consistent 120 ms host-clock delay between system reference and microphone capture.
        float[] ref16k = CreateMonoNoise(160, amplitude: 0.2f, seed: 11);
        float[] mic16k = CreateMonoNoise(160, amplitude: 0.1f, seed: 12);
        float[] clean = new float[160];

        for (int step = 0; step < 30; step++)
        {
            long refUs = 2_000_000L + step * 10_000L;
            aec.FeedSystemReferenceMono16k(ref16k, hostMicroseconds: refUs);
            int n = aec.ProcessMicrophoneMono16k(mic16k, clean, hostMicroseconds: refUs + 120_000L);
            Assert.Equal(160, n);
        }

        Assert.InRange(aec.CurrentStreamDelayMs, 105, 125);

        // Reset restores smoothed delay back to default 40 ms
        aec.Reset();
        Assert.Equal(40, aec.CurrentStreamDelayMs);

        // Bypass toggle returns exact sanitized passthrough without altering signal
        aec.Enabled = false;
        Assert.Equal("Bypass", aec.ActiveBackendName);
        float[] probe = [0.25f, -0.5f, float.NaN, 2.0f, -2.0f];
        float[] bypassOut = new float[probe.Length];
        int bypassWritten = aec.ProcessMicrophoneMono16k(probe, bypassOut);
        Assert.Equal(probe.Length, bypassWritten);
        Assert.Equal([0.25f, -0.5f, 0f, 1f, -1f], bypassOut);

        // Re-enable restores backend
        aec.Enabled = true;
        Assert.Equal("NLMS AEC", aec.ActiveBackendName);

        // Clean idempotent dispose + ObjectDisposedException guard
        Assert.Throws<ArgumentException>(() => aec.FeedSystemReferenceStereo48k(new float[3]));
        Assert.Throws<ArgumentException>(() => aec.ProcessMicrophoneMono16k(mic16k, new float[10]));
        aec.Dispose();
        aec.Dispose();
        Assert.Throws<ObjectDisposedException>(() => aec.FeedSystemReferenceMono16k(ref16k));
        Assert.Throws<ObjectDisposedException>(() => aec.ProcessMicrophoneMono16k(mic16k, clean));
    }

    #endregion

    #region FfmpegAudioFilterGraph & SpectralTiltAnalyzer

    [Fact]
    public void FfmpegAudioFilterGraph_ReportsAnlmdnAndLoudnormAvailable()
    {
        Assert.True(FfmpegAudioFilterGraph.IsFilterAvailable("anlmdn"));
        Assert.True(FfmpegAudioFilterGraph.IsFilterAvailable("loudnorm"));
        Assert.True(FfmpegAudioFilterGraph.IsFilterAvailable("highpass"));
        Assert.True(FfmpegAudioFilterGraph.IsFilterAvailable("equalizer"));
        Assert.False(FfmpegAudioFilterGraph.IsFilterAvailable("definitely_missing_filter_xyz"));
        Assert.False(FfmpegAudioFilterGraph.IsFilterAvailable(""));
    }

    [Fact]
    public void SpectralTiltAnalyzer_DetectsMuffledLowBandAudio_AndRejectsBrightWidebandAudio()
    {
        // Muffled 200 Hz low-band meeting audio (energy concentrated in 100-300 Hz, < 1% above 3.4 kHz)
        float[] muffled = new float[Rate16k];
        for (int i = 0; i < muffled.Length; i++)
            muffled[i] = 0.25f * MathF.Sin(MathF.Tau * 200f * (i / (float)Rate16k));

        SpectralTiltMetrics muffledMetrics = SpectralTiltAnalyzer.AnalyzeMono16k(muffled);
        Assert.True(muffledMetrics.IsMuffled);
        Assert.True(SpectralTiltAnalyzer.IsMuffledMeetingAudio(muffled));
        Assert.True(muffledMetrics.LowBandEnergyRatio > 0.60);
        Assert.True(muffledMetrics.HighBandEnergyRatio < 0.01);
        Assert.True(muffledMetrics.ActiveFrames > 0);

        // Bright wideband audio (full-spectrum white noise + high-frequency speech sibilance)
        float[] bright = CreateMonoNoise(Rate16k, amplitude: 0.25f, seed: 314);
        SpectralTiltMetrics brightMetrics = SpectralTiltAnalyzer.AnalyzeMono16k(bright);
        Assert.False(brightMetrics.IsMuffled);
        Assert.False(SpectralTiltAnalyzer.IsMuffledMeetingAudio(bright));
        Assert.True(brightMetrics.HighBandEnergyRatio > 0.10);

        // Silence / too short must never falsely trigger Clarity EQ
        Assert.False(SpectralTiltAnalyzer.IsMuffledMeetingAudio(new float[Rate16k]));
        Assert.False(SpectralTiltAnalyzer.IsMuffledMeetingAudio(new float[100]));
    }

    [Fact]
    public void FfmpegAudioFilterGraph_ProcessMono16k_ProducesFiniteOutput_AndAppliesAutoClarityEqOnlyWhenMuffled()
    {
        var autoOpts = new AudioFilterOptions(
            EnableAnlmdn: true,
            EnableClarityEq: false,
            EnableLoudnorm: true,
            EnableAutoClarityEq: true);

        // 1. Muffled 200 Hz audio (2.0 s) -> anlmdn + auto clarity EQ + loudnorm
        float[] muffled = new float[Rate16k * 2];
        for (int i = 0; i < muffled.Length; i++)
            muffled[i] = 0.22f * MathF.Sin(MathF.Tau * 200f * (i / (float)Rate16k));

        float[] muffledOut = FfmpegAudioFilterGraph.ProcessMono16k(muffled, autoOpts, out string muffledSpec);
        Assert.NotEmpty(muffledOut);
        Assert.Contains("anlmdn", muffledSpec, StringComparison.Ordinal);
        Assert.Contains("highpass=f=75", muffledSpec, StringComparison.Ordinal);
        Assert.Contains("loudnorm", muffledSpec, StringComparison.Ordinal);
        AssertAllFiniteClamped(muffledOut);

        // 2. Bright wideband audio (2.0 s) -> anlmdn + loudnorm (NO clarity EQ)
        float[] bright = CreateMonoNoise(Rate16k * 2, amplitude: 0.20f, seed: 271);
        float[] brightOut = FfmpegAudioFilterGraph.ProcessMono16k(bright, autoOpts, out string brightSpec);
        Assert.NotEmpty(brightOut);
        Assert.Contains("anlmdn", brightSpec, StringComparison.Ordinal);
        Assert.DoesNotContain("highpass=f=75", brightSpec, StringComparison.Ordinal);
        Assert.Contains("loudnorm", brightSpec, StringComparison.Ordinal);
        AssertAllFiniteClamped(brightOut);

        // 3. Bypass when all stages disabled
        float[] bypassOut = FfmpegAudioFilterGraph.ProcessMono16k(
            [0.2f, -0.3f, float.NaN, 1.5f],
            new AudioFilterOptions(false, false, false, false),
            out string bypassSpec);
        Assert.Equal("bypass", bypassSpec);
        Assert.Equal([0.2f, -0.3f, 0f, 1f], bypassOut);

        // 4. Empty input
        float[] emptyOut = FfmpegAudioFilterGraph.ProcessMono16k([], autoOpts, out string emptySpec);
        Assert.Empty(emptyOut);
        Assert.Equal("bypass", emptySpec);
    }

    [Fact]
    public void FfmpegAudioFilterGraph_StreamingPushAndFlush_ProducesFiniteOutput_AndGuardsDisposedAndFlushedState()
    {
        float[] input = CreateMonoNoise(Rate16k, amplitude: 0.20f, seed: 555);
        var collected = new List<float>(input.Length);

        using var graph = new FfmpegAudioFilterGraph("anlmdn", Rate16k);
        Assert.Equal("anlmdn", graph.FilterDescription);

        // Push in irregular chunks to exercise internal buffering
        int offset = 0;
        int[] chunkSizes = [1_000, 3_333, 5_000, 6_667];
        foreach (int size in chunkSizes)
        {
            graph.Push(input.AsSpan(offset, size), block =>
            {
                foreach (float s in block) collected.Add(s);
            });
            offset += size;
        }
        graph.Flush(block =>
        {
            foreach (float s in block) collected.Add(s);
        });

        Assert.NotEmpty(collected);
        AssertAllFiniteClamped(collected.ToArray());

        // Pushing after Flush throws InvalidOperationException
        Assert.Throws<InvalidOperationException>(() => graph.Push(input.AsSpan(0, 160), _ => { }));

        // Clean idempotent dispose + guard
        graph.Dispose();
        graph.Dispose();
        Assert.Throws<ObjectDisposedException>(() => graph.Push(input.AsSpan(0, 160), _ => { }));
    }

    #endregion

    #region Signal Helpers

    private static float[] CreateStereoTone(int frames, int sampleRate, float frequencyHz, float amplitude)
    {
        float[] buf = new float[frames * 2];
        for (int i = 0; i < frames; i++)
        {
            float v = amplitude * MathF.Sin(MathF.Tau * frequencyHz * (i / (float)sampleRate));
            buf[i * 2] = v;
            buf[i * 2 + 1] = v;
        }
        return buf;
    }

    private static float[] CreateStereoNoise(int frames, float amplitude, int seed)
    {
        var rng = new Random(seed);
        float[] buf = new float[frames * 2];
        for (int i = 0; i < buf.Length; i++)
            buf[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * amplitude);
        return buf;
    }

    private static float[] CreateMonoNoise(int samples, float amplitude, int seed)
    {
        var rng = new Random(seed);
        float[] buf = new float[samples];
        for (int i = 0; i < samples; i++)
            buf[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * amplitude);
        return buf;
    }

    private static float[] SynthesizeRoomEcho(ReadOnlySpan<float> far)
    {
        // Multi-tap room impulse response well within the 512-tap NLMS filter
        float[] echo = new float[far.Length];
        for (int n = 0; n < far.Length; n++)
        {
            float sum = 0f;
            if (n >= 80) sum += 0.60f * far[n - 80];
            if (n >= 112) sum -= 0.22f * far[n - 112];
            if (n >= 160) sum += 0.12f * far[n - 160];
            echo[n] = sum;
        }
        return echo;
    }

    private static double ComputePower(ReadOnlySpan<float> samples)
    {
        double sum = 0;
        foreach (float s in samples) sum += (double)s * s;
        return sum / Math.Max(1, samples.Length);
    }

    private static double ComputeCorrelation(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int n = Math.Min(a.Length, b.Length);
        double dot = 0, pa = 0, pb = 0;
        for (int i = 0; i < n; i++)
        {
            dot += (double)a[i] * b[i];
            pa += (double)a[i] * a[i];
            pb += (double)b[i] * b[i];
        }
        double denom = Math.Sqrt(pa * pb);
        return denom > 1e-12 ? dot / denom : 0;
    }

    private static void AssertAllFiniteClamped(ReadOnlySpan<float> samples)
    {
        for (int i = 0; i < samples.Length; i++)
        {
            Assert.True(float.IsFinite(samples[i]), $"Non-finite sample at index {i}.");
            Assert.InRange(samples[i], -1f, 1f);
        }
    }

    #endregion
}
