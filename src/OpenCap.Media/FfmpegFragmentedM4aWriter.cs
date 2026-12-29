using FFmpeg.AutoGen.Abstractions;

namespace OpenCap.Media;

/// <summary>
/// Encodes contiguous 48 kHz floating-point PCM as fragmented AAC/M4A. Timestamps are sample
/// positions on one media clock; callers must explicitly supply silence for any known gap.
/// </summary>
public sealed unsafe class FfmpegFragmentedM4aWriter : IInterleavedAudioSink, IDisposable
{
    public const int SampleRate = 48_000;
    public const int FlushIntervalSeconds = 5;
    private const long FlushIntervalSamples = SampleRate * FlushIntervalSeconds;
    private readonly Stream _destination;
    private readonly int _channels;
    private readonly int _bitRate;
    private FfmpegOutput? _output;
    private AVFormatContext* _format;
    private AVStream* _stream;
    private AVCodecContext* _encoder;
    private AVFrame* _frame;
    private AVPacket* _packet;
    private int _frameSize;
    private int _pendingFrames;
    private long _acceptedFrames;
    private long _submittedFrames;
    private long _nextFlushSample;
    private bool _completed;
    private bool _faulted;
    private bool _disposed;

    public FfmpegFragmentedM4aWriter(Stream destination, int channels = 2, int bitRate = 96_000)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("输出流不可写入。", nameof(destination));
        if (channels is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(channels));
        if (bitRate is < 16_000 or > 320_000) throw new ArgumentOutOfRangeException(nameof(bitRate));
        _destination = destination;
        _channels = channels;
        _bitRate = bitRate;
        try { Initialize(); }
        catch { Dispose(); throw; }
    }

    public long AcceptedFrames => _acceptedFrames;
    public long EncodedPackets { get; private set; }

    /// <summary>Copies interleaved PCM before returning. startSample must follow the previous block exactly.</summary>
    public void AppendSamples(ReadOnlySpan<float> interleaved, long startSample)
    {
        ThrowIfUnavailable();
        if (startSample != _acceptedFrames) throw new ArgumentOutOfRangeException(nameof(startSample), "音频块必须按连续采样时间提交。");
        if (interleaved.Length % _channels != 0) throw new ArgumentException("音频采样数与声道数不匹配。", nameof(interleaved));
        foreach (float sample in interleaved)
            if (!float.IsFinite(sample)) throw new ArgumentException("音频包含无效采样。", nameof(interleaved));
        try
        {
            int frames = interleaved.Length / _channels;
            int offset = 0;
            while (offset < frames)
            {
                PrepareFrame();
                int count = Math.Min(frames - offset, _frameSize - _pendingFrames);
                float* left = (float*)_frame->extended_data[0];
                float* right = _channels == 2 ? (float*)_frame->extended_data[1] : null;
                for (int index = 0; index < count; index++)
                {
                    left[_pendingFrames + index] = interleaved[(offset + index) * _channels];
                    if (right is not null) right[_pendingFrames + index] = interleaved[(offset + index) * _channels + 1];
                }
                _pendingFrames += count;
                _acceptedFrames = checked(_acceptedFrames + count);
                offset += count;
                if (_pendingFrames == _frameSize) EncodePending();
            }
        }
        catch { _faulted = true; throw; }
    }

    /// <summary>Writes explicitly identified silence; it does not infer or conceal missing audio.</summary>
    public void AppendSilence(int frames, long startSample)
    {
        ThrowIfUnavailable();
        if (startSample != _acceptedFrames) throw new ArgumentOutOfRangeException(nameof(startSample));
        if (frames < 0) throw new ArgumentOutOfRangeException(nameof(frames));
        try
        {
            while (frames > 0)
            {
                PrepareFrame();
                int count = Math.Min(frames, _frameSize - _pendingFrames);
                for (int channel = 0; channel < _channels; channel++)
                    new Span<float>((float*)_frame->extended_data[channel] + _pendingFrames, count).Clear();
                _pendingFrames += count;
                _acceptedFrames = checked(_acceptedFrames + count);
                frames -= count;
                if (_pendingFrames == _frameSize) EncodePending();
            }
        }
        catch { _faulted = true; throw; }
    }

    public void Complete()
    {
        ThrowIfUnavailable();
        if (_acceptedFrames == 0) throw new InvalidOperationException("没有可保存的音频采样。");
        try
        {
            if (_pendingFrames > 0) EncodePending();
            int result = ffmpeg.avcodec_send_frame(_encoder, null);
            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN)) { DrainPackets(); result = ffmpeg.avcodec_send_frame(_encoder, null); }
            if (result != ffmpeg.AVERROR_EOF) FfmpegVideoProbe.Check(result, "结束音频编码");
            DrainPackets();
            _output!.Check(ffmpeg.av_write_trailer(_format), "结束 M4A");
            FlushOutput();
            _completed = true;
        }
        catch { _faulted = true; throw; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!_faulted && !_completed) _output?.FlushWithoutThrowing();
        if (_format is not null) { ffmpeg.avformat_free_context(_format); _format = null; _stream = null; }
        if (_packet is not null) { AVPacket* packet = _packet; ffmpeg.av_packet_free(&packet); _packet = null; }
        if (_frame is not null) { AVFrame* frame = _frame; ffmpeg.av_frame_free(&frame); _frame = null; }
        if (_encoder is not null) { AVCodecContext* encoder = _encoder; ffmpeg.avcodec_free_context(&encoder); _encoder = null; }
        _output?.Dispose();
        _output = null;
    }

    private void Initialize()
    {
        FfmpegVideoProbe.Initialize();
        AVCodec* codec = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_AAC);
        if (codec is null) throw new InvalidOperationException("当前 FFmpeg 不包含 AAC 编码器。");
        AVFormatContext* format = null;
        FfmpegVideoProbe.Check(ffmpeg.avformat_alloc_output_context2(&format, null, "mp4", null!), "创建 M4A 输出");
        _format = format is null ? throw new OutOfMemoryException() : format;
        _stream = ffmpeg.avformat_new_stream(_format, null);
        _encoder = ffmpeg.avcodec_alloc_context3(codec);
        _frame = ffmpeg.av_frame_alloc();
        _packet = ffmpeg.av_packet_alloc();
        if (_stream is null || _encoder is null || _frame is null || _packet is null) throw new OutOfMemoryException();
        _encoder->sample_rate = SampleRate;
        _encoder->sample_fmt = AVSampleFormat.AV_SAMPLE_FMT_FLTP;
        _encoder->bit_rate = _bitRate;
        _encoder->time_base = new AVRational { num = 1, den = SampleRate };
        ffmpeg.av_channel_layout_default(&_encoder->ch_layout, _channels);
        if ((_format->oformat->flags & ffmpeg.AVFMT_GLOBALHEADER) != 0) _encoder->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
        FfmpegVideoProbe.Check(ffmpeg.avcodec_open2(_encoder, codec, null), "打开 AAC 编码器");
        _frameSize = _encoder->frame_size;
        if (_frameSize is < 1 or > 8192) throw new InvalidOperationException("AAC 编码器返回了不受支持的帧大小。");
        FfmpegVideoProbe.Check(ffmpeg.avcodec_parameters_from_context(_stream->codecpar, _encoder), "设置音频流参数");
        _stream->time_base = _encoder->time_base;
        _frame->format = (int)_encoder->sample_fmt;
        _frame->sample_rate = SampleRate;
        _frame->nb_samples = _frameSize;
        FfmpegVideoProbe.Check(ffmpeg.av_channel_layout_copy(&_frame->ch_layout, &_encoder->ch_layout), "设置音频声道");
        FfmpegVideoProbe.Check(ffmpeg.av_frame_get_buffer(_frame, 0), "分配音频帧");
        _output = new FfmpegOutput(_destination);
        _format->pb = _output.Context;
        _format->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
        AVDictionary* options = null;
        try
        {
            // Delaying moov allows MP4 to represent the AAC encoder's priming samples as an edit.
            FfmpegVideoProbe.Check(ffmpeg.av_dict_set(&options, "movflags", "frag_keyframe+delay_moov+default_base_moof", 0), "设置分片 M4A");
            FfmpegVideoProbe.Check(ffmpeg.av_dict_set(&options, "frag_duration", "5000000", 0), "设置音频分片间隔");
            _output.Check(ffmpeg.avformat_write_header(_format, &options), "写入 M4A 头");
            FlushOutput();
        }
        finally { ffmpeg.av_dict_free(&options); }
    }

    private void PrepareFrame()
    {
        if (_pendingFrames != 0) return;
        _frame->nb_samples = _frameSize;
        FfmpegVideoProbe.Check(ffmpeg.av_frame_make_writable(_frame), "准备音频帧");
    }

    private void EncodePending()
    {
        _frame->nb_samples = _pendingFrames;
        _frame->pts = _submittedFrames;
        _frame->duration = _pendingFrames;
        int result = ffmpeg.avcodec_send_frame(_encoder, _frame);
        if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN)) { DrainPackets(); result = ffmpeg.avcodec_send_frame(_encoder, _frame); }
        FfmpegVideoProbe.Check(result, "提交音频帧");
        _submittedFrames = checked(_submittedFrames + _pendingFrames);
        _pendingFrames = 0;
        DrainPackets();
    }

    private void DrainPackets()
    {
        while (true)
        {
            int result = ffmpeg.avcodec_receive_packet(_encoder, _packet);
            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_EOF) return;
            FfmpegVideoProbe.Check(result, "读取 AAC 编码包");
            try
            {
                long timestamp = _packet->pts;
                _packet->stream_index = _stream->index;
                ffmpeg.av_packet_rescale_ts(_packet, _encoder->time_base, _stream->time_base);
                _output!.Check(ffmpeg.av_write_frame(_format, _packet), "写入 AAC 编码包");
                EncodedPackets++;
                if (timestamp >= _nextFlushSample)
                {
                    FlushOutput();
                    _nextFlushSample = timestamp > long.MaxValue - FlushIntervalSamples ? long.MaxValue : timestamp + FlushIntervalSamples;
                }
            }
            finally { ffmpeg.av_packet_unref(_packet); }
        }
    }

    private void FlushOutput()
    {
        _output!.Flush();
        // Flush buffered bytes through to durable storage on the ~1s fragment boundary and Complete()
        // so sudden power loss loses at most ~1s of audio.
        if (_destination is FileStream fs)
            fs.Flush(flushToDisk: true);
        else
            _destination.Flush();
    }

    private void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_faulted) throw new InvalidOperationException("音频输出已失败，不能继续写入。");
        if (_completed) throw new InvalidOperationException("音频输出已经结束。");
    }
}
