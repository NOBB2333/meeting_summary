using System.Globalization;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen.Abstractions;

namespace OpenCap.Media;

/// <summary>
/// Controls in-process FFmpeg <c>libavfilter</c> conditioning applied to 16 kHz mono audio
/// prior to offline/review ASR.
/// </summary>
public sealed record AudioFilterOptions(
    bool EnableAnlmdn = true,
    bool EnableClarityEq = false,
    bool EnableLoudnorm = true,
    bool EnableAutoClarityEq = false);

public readonly record struct SpectralTiltMetrics(
    double LowBandEnergyRatio,
    double HighBandEnergyRatio,
    int ActiveFrames,
    bool IsMuffled);

/// <summary>
/// Fast radix-2 FFT spectral-tilt analyzer for detecting muffled / low-passed meeting recordings.
/// Triggers Clarity EQ only when low-frequency energy (100–300 Hz) dominates (&gt; 60%)
/// and high-frequency presence (&gt; 3.4 kHz) is severely attenuated (&lt; 1%).
/// </summary>
public static class SpectralTiltAnalyzer
{
    private const int SampleRate = 16_000;
    private const int FftSize = 512;
    private const int MaxSampledFrames = 128;
    private const float ActiveFrameRmsThreshold = 0.005f; // -46 dBFS

    // Bin resolution = 16000 / 512 = 31.25 Hz
    private const int LowStartBin = 3;   // 93.75 Hz (~100 Hz)
    private const int LowEndBin = 10;    // 312.50 Hz (~300 Hz)
    private const int HighStartBin = 109; // 3406.25 Hz (> 3.4 kHz)
    private const int NyquistBin = FftSize / 2;

    private static readonly float[] HannWindow = BuildHannWindow();

    public static bool IsMuffledMeetingAudio(ReadOnlySpan<float> mono16k)
        => AnalyzeMono16k(mono16k).IsMuffled;

    public static SpectralTiltMetrics AnalyzeMono16k(ReadOnlySpan<float> mono16k)
    {
        if (mono16k.Length < FftSize)
            return new SpectralTiltMetrics(0, 0, 0, false);

        int totalFrames = (mono16k.Length - FftSize) / FftSize + 1;
        int strideFrames = Math.Max(1, totalFrames / MaxSampledFrames);
        int hopSamples = strideFrames * FftSize;

        var real = new float[FftSize];
        var imag = new float[FftSize];

        double totalEnergy = 0;
        double lowEnergy = 0;
        double highEnergy = 0;
        int activeFrames = 0;

        for (int offset = 0; offset + FftSize <= mono16k.Length && activeFrames < MaxSampledFrames; offset += hopSamples)
        {
            double frameEnergy = 0;
            for (int i = 0; i < FftSize; i++)
            {
                float s = mono16k[offset + i];
                if (!float.IsFinite(s)) s = 0f;
                frameEnergy += s * s;
                real[i] = s * HannWindow[i];
                imag[i] = 0f;
            }

            if (Math.Sqrt(frameEnergy / FftSize) < ActiveFrameRmsThreshold)
                continue;

            FftInPlace(real, imag);
            activeFrames++;

            // Skip DC (bin 0) and sub-31 Hz rumble (bin 1).
            for (int k = 2; k <= NyquistBin; k++)
            {
                double magSq = (double)real[k] * real[k] + (double)imag[k] * imag[k];
                totalEnergy += magSq;
                if (k is >= LowStartBin and <= LowEndBin)
                    lowEnergy += magSq;
                else if (k >= HighStartBin)
                    highEnergy += magSq;
            }
        }

        if (activeFrames == 0 || totalEnergy <= 1e-12)
            return new SpectralTiltMetrics(0, 0, activeFrames, false);

        double lowRatio = lowEnergy / totalEnergy;
        double highRatio = highEnergy / totalEnergy;
        bool muffled = lowRatio > 0.60 && highRatio < 0.01;
        return new SpectralTiltMetrics(lowRatio, highRatio, activeFrames, muffled);
    }

    private static float[] BuildHannWindow()
    {
        var window = new float[FftSize];
        for (int i = 0; i < FftSize; i++)
            window[i] = 0.5f - 0.5f * MathF.Cos(MathF.Tau * i / FftSize);
        return window;
    }

    private static void FftInPlace(float[] real, float[] imag)
    {
        int n = real.Length;
        int j = 0;
        for (int i = 1; i < n; i++)
        {
            int bit = n >> 1;
            while ((j & bit) != 0) { j ^= bit; bit >>= 1; }
            j |= bit;
            if (i < j)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imag[i], imag[j]) = (imag[j], imag[i]);
            }
        }

        for (int len = 2; len <= n; len <<= 1)
        {
            float angle = -MathF.Tau / len;
            float stepRe = MathF.Cos(angle);
            float stepIm = MathF.Sin(angle);
            int half = len >> 1;
            for (int start = 0; start < n; start += len)
            {
                float wr = 1f, wi = 0f;
                for (int k = 0; k < half; k++)
                {
                    int idxA = start + k;
                    int idxB = idxA + half;
                    float tr = wr * real[idxB] - wi * imag[idxB];
                    float ti = wr * imag[idxB] + wi * real[idxB];
                    real[idxB] = real[idxA] - tr;
                    imag[idxB] = imag[idxA] - ti;
                    real[idxA] += tr;
                    imag[idxA] += ti;

                    float nextWr = wr * stepRe - wi * stepIm;
                    wi = wr * stepIm + wi * stepRe;
                    wr = nextWr;
                }
            }
        }
    }
}

/// <summary>
/// In-process FFmpeg 9 <c>libavfilter</c> audio processing graph (zero external CLI subprocess,
/// zero temporary WAV files, works identically across all 6 desktop RIDs).
/// </summary>
public sealed unsafe class FfmpegAudioFilterGraph : IDisposable
{
    public const int DefaultSampleRate = 16_000;
    private const int ChunkSamples = 4_096;
    private const string ClarityEqSpec = "highpass=f=75,equalizer=f=220:t=q:w=1.2:g=-3.0,equalizer=f=2400:t=q:w=1.0:g=+3.5";
    private const string LoudnormSpec = "loudnorm=I=-16:TP=-1.5:LRA=11";

    private readonly int _sampleRate;
    private AVFilterGraph* _graph;
    private AVFilterContext* _srcCtx;
    private AVFilterContext* _sinkCtx;
    private AVFrame* _inFrame;
    private AVFrame* _outFrame;
    private long _pts;
    private bool _flushed;
    private bool _disposed;

    public string FilterDescription { get; }

    public FfmpegAudioFilterGraph(string filterDescription, int sampleRate = DefaultSampleRate)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filterDescription);
        if (sampleRate is < 8_000 or > 192_000)
            throw new ArgumentOutOfRangeException(nameof(sampleRate));

        _sampleRate = sampleRate;
        FilterDescription = filterDescription;

        FfmpegVideoProbe.Initialize();
        if (ffmpeg.avfilter_version() >> 16 != 12)
            throw new InvalidOperationException("FFmpeg libavfilter ABI 与 9.x 绑定不一致。");

        AVFilterGraph* graph = null;
        AVFilterInOut* inputs = null;
        AVFilterInOut* outputs = null;
        AVFrame* inFrame = null;
        AVFrame* outFrame = null;
        try
        {
            graph = ffmpeg.avfilter_graph_alloc();
            if (graph is null) throw new OutOfMemoryException("无法分配 FFmpeg 音频滤镜图。");

            AVFilter* abuffer = ffmpeg.avfilter_get_by_name("abuffer");
            AVFilter* abuffersink = ffmpeg.avfilter_get_by_name("abuffersink");
            if (abuffer is null || abuffersink is null)
                throw new InvalidOperationException("当前 FFmpeg 运行时缺少 abuffer 或 abuffersink 滤镜。");

            string srcArgs = string.Create(CultureInfo.InvariantCulture,
                $"time_base=1/{sampleRate}:sample_rate={sampleRate}:sample_fmt=fltp:channel_layout=mono");
            AVFilterContext* srcCtx = null;
            AVFilterContext* sinkCtx = null;

            FfmpegVideoProbe.Check(
                ffmpeg.avfilter_graph_create_filter(&srcCtx, abuffer, "in", srcArgs, null, graph),
                "创建音频滤镜输入节点");
            FfmpegVideoProbe.Check(
                ffmpeg.avfilter_graph_create_filter(&sinkCtx, abuffersink, "out", null, null, graph),
                "创建音频滤镜输出节点");

            outputs = ffmpeg.avfilter_inout_alloc();
            inputs = ffmpeg.avfilter_inout_alloc();
            if (outputs is null || inputs is null)
                throw new OutOfMemoryException("无法分配 FFmpeg 滤镜端描述符。");

            outputs->name = ffmpeg.av_strdup("in");
            outputs->filter_ctx = srcCtx;
            outputs->pad_idx = 0;
            outputs->next = null;

            inputs->name = ffmpeg.av_strdup("out");
            inputs->filter_ctx = sinkCtx;
            inputs->pad_idx = 0;
            inputs->next = null;

            string safeSpec = GuardAnlmdnTailAlignment(filterDescription, sampleRate);
            string fullSpec = string.Create(CultureInfo.InvariantCulture,
                $"{safeSpec},aresample={sampleRate},aformat=sample_fmts=fltp:sample_rates={sampleRate}:channel_layouts=mono");

            FfmpegVideoProbe.Check(
                ffmpeg.avfilter_graph_parse_ptr(graph, fullSpec, &inputs, &outputs, null),
                "解析音频滤镜链");
            FfmpegVideoProbe.Check(
                ffmpeg.avfilter_graph_config(graph, null),
                "配置音频滤镜图");

            inFrame = ffmpeg.av_frame_alloc();
            outFrame = ffmpeg.av_frame_alloc();
            if (inFrame is null || outFrame is null)
                throw new OutOfMemoryException("无法分配 FFmpeg 滤镜帧。");

            _graph = graph;
            _srcCtx = srcCtx;
            _sinkCtx = sinkCtx;
            _inFrame = inFrame;
            _outFrame = outFrame;
            graph = null;
            inFrame = null;
            outFrame = null;
        }
        finally
        {
            if (inputs is not null) ffmpeg.avfilter_inout_free(&inputs);
            if (outputs is not null) ffmpeg.avfilter_inout_free(&outputs);
            if (inFrame is not null) ffmpeg.av_frame_free(&inFrame);
            if (outFrame is not null) ffmpeg.av_frame_free(&outFrame);
            if (graph is not null) ffmpeg.avfilter_graph_free(&graph);
        }
    }

    /// <summary>Returns whether a named <c>libavfilter</c> filter (e.g. <c>anlmdn</c>, <c>loudnorm</c>) is compiled in.</summary>
    public static bool IsFilterAvailable(string filterName)
    {
        if (string.IsNullOrWhiteSpace(filterName)) return false;
        try
        {
            FfmpegVideoProbe.Initialize();
            return ffmpeg.avfilter_get_by_name(filterName) is not null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Runs an in-process <c>libavfilter</c> chain on 16 kHz mono float samples and returns the conditioned waveform.
    /// </summary>
    public static float[] ProcessMono16k(
        ReadOnlySpan<float> input,
        AudioFilterOptions options,
        out string appliedFilterDescription)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (input.IsEmpty)
        {
            appliedFilterDescription = "bypass";
            return [];
        }

        string? spec = BuildFilterDescription(input, options);
        if (spec is null)
        {
            appliedFilterDescription = "bypass";
            float[] passthrough = new float[input.Length];
            for (int i = 0; i < input.Length; i++)
                passthrough[i] = float.IsFinite(input[i]) ? Math.Clamp(input[i], -1f, 1f) : 0f;
            return passthrough;
        }

        appliedFilterDescription = spec;
        var output = new List<float>(input.Length + 1024);

        using var graph = new FfmpegAudioFilterGraph(spec, DefaultSampleRate);
        graph.Push(input, chunk =>
        {
            foreach (float sample in chunk)
                output.Add(float.IsFinite(sample) ? Math.Clamp(sample, -1f, 1f) : 0f);
        });
        graph.Flush(chunk =>
        {
            foreach (float sample in chunk)
                output.Add(float.IsFinite(sample) ? Math.Clamp(sample, -1f, 1f) : 0f);
        });

        return CollectionsMarshal.AsSpan(output).ToArray();
    }

    /// <summary>Pushes mono float samples into the streaming filter graph and emits available filtered blocks.</summary>
    public void Push(ReadOnlySpan<float> monoSamples, Action<ReadOnlySpan<float>> onOutput)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(onOutput);
        if (_flushed)
            throw new InvalidOperationException("音频滤镜图已结束，无法继续写入采样。");
        if (monoSamples.IsEmpty) return;

        int offset = 0;
        while (offset < monoSamples.Length)
        {
            int count = Math.Min(ChunkSamples, monoSamples.Length - offset);
            ffmpeg.av_frame_unref(_inFrame);
            _inFrame->sample_rate = _sampleRate;
            _inFrame->format = (int)AVSampleFormat.AV_SAMPLE_FMT_FLTP;
            ffmpeg.av_channel_layout_default(&_inFrame->ch_layout, 1);
            _inFrame->nb_samples = count;
            _inFrame->pts = _pts;

            FfmpegVideoProbe.Check(ffmpeg.av_frame_get_buffer(_inFrame, 0), "分配滤镜输入缓冲");
            float* dst = (float*)_inFrame->extended_data[0];
            for (int i = 0; i < count; i++)
            {
                float s = monoSamples[offset + i];
                dst[i] = float.IsFinite(s) ? Math.Clamp(s, -1f, 1f) : 0f;
            }

            FfmpegVideoProbe.Check(
                ffmpeg.av_buffersrc_add_frame_flags(_srcCtx, _inFrame, (int)AvBuffersrcFlag.AV_BUFFERSRC_FLAG_PUSH),
                "提交滤镜输入帧");
            ffmpeg.av_frame_unref(_inFrame);

            _pts = checked(_pts + count);
            offset += count;
            DrainSink(onOutput);
        }
    }

    /// <summary>Signals EOF to the filter graph and drains all buffered output samples.</summary>
    public void Flush(Action<ReadOnlySpan<float>> onOutput)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(onOutput);
        if (_flushed) return;
        _flushed = true;

        FfmpegVideoProbe.Check(ffmpeg.av_buffersrc_add_frame_flags(_srcCtx, null, 0), "排空音频滤镜图");
        DrainSink(onOutput);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_inFrame is not null) { AVFrame* f = _inFrame; ffmpeg.av_frame_free(&f); _inFrame = null; }
        if (_outFrame is not null) { AVFrame* f = _outFrame; ffmpeg.av_frame_free(&f); _outFrame = null; }
        if (_graph is not null) { AVFilterGraph* g = _graph; ffmpeg.avfilter_graph_free(&g); _graph = null; }
        _srcCtx = null;
        _sinkCtx = null;
    }

    private void DrainSink(Action<ReadOnlySpan<float>> onOutput)
    {
        while (true)
        {
            int ret = ffmpeg.av_buffersink_get_frame(_sinkCtx, _outFrame);
            if (ret == ffmpeg.AVERROR(ffmpeg.EAGAIN) || ret == ffmpeg.AVERROR_EOF)
                return;
            FfmpegVideoProbe.Check(ret, "读取音频滤镜输出帧");
            try
            {
                if (_outFrame->nb_samples > 0 && _outFrame->extended_data is not null && _outFrame->extended_data[0] is not null)
                {
                    var span = new ReadOnlySpan<float>(_outFrame->extended_data[0], _outFrame->nb_samples);
                    onOutput(span);
                }
            }
            finally
            {
                ffmpeg.av_frame_unref(_outFrame);
            }
        }
    }

    private static string? BuildFilterDescription(ReadOnlySpan<float> input, AudioFilterOptions options)
    {
        var stages = new List<string>(3);
        if (options.EnableAnlmdn && IsFilterAvailable("anlmdn"))
            stages.Add("anlmdn");

        bool useClarityEq = options.EnableClarityEq
            || (options.EnableAutoClarityEq && SpectralTiltAnalyzer.IsMuffledMeetingAudio(input));
        if (useClarityEq && IsFilterAvailable("highpass") && IsFilterAvailable("equalizer"))
            stages.Add(ClarityEqSpec);

        if (options.EnableLoudnorm && IsFilterAvailable("loudnorm"))
            stages.Add(LoudnormSpec);

        return stages.Count == 0 ? null : string.Join(',', stages);
    }

    /// <summary>
    /// Guards against an upstream FFmpeg 9 <c>af_anlmdn</c> native heap buffer overflow on short EOF tail frames
    /// (<c>nb_samples &lt; S</c>, where <c>S = 2 * round(0.002 * sampleRate) + 1</c>, i.e. 65 at 16 kHz)
    /// by zero-padding frames to exact multiples of <c>S</c> via <c>asetnsamples=n=S:p=1</c>.
    /// </summary>
    private static string GuardAnlmdnTailAlignment(string filterDescription, int sampleRate)
    {
        if (!filterDescription.Contains("anlmdn", StringComparison.OrdinalIgnoreCase)
            || filterDescription.Contains("asetnsamples", StringComparison.OrdinalIgnoreCase)
            || ffmpeg.avfilter_get_by_name("asetnsamples") is null)
        {
            return filterDescription;
        }

        int blockSamples = 2 * (int)Math.Round(0.002 * sampleRate, MidpointRounding.AwayFromZero) + 1;
        return string.Create(CultureInfo.InvariantCulture, $"asetnsamples=n={blockSamples}:p=1,{filterDescription}");
    }
}
