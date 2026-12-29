using FFmpeg.AutoGen.Abstractions;
using OpenCap.Core.Recording;

namespace OpenCap.Media;

/// <summary>
/// Encodes BGRA frames to a fragmented MP4 on a caller-owned stream. Frame timestamps
/// and the final end time are microseconds on the same pause-adjusted media clock.
/// This is the video muxer, not a screen or audio capture service.
/// </summary>
public sealed unsafe class FfmpegFragmentedMp4Writer : IDisposable
{
    private const int TimeScale = 1_000_000;
    private const long FlushIntervalUs = TimeScale * 5L;
    private readonly int _width;
    private readonly int _height;
    private readonly int _outputWidth;
    private readonly int _outputHeight;
    private readonly Stream _destination;
    private readonly byte*[] _sourcePlanes = new byte*[4];
    private readonly int[] _sourceStrides = new int[4];
    private readonly byte*[] _destinationPlanes = new byte*[4];
    private readonly int[] _destinationStrides = new int[4];
    private readonly Queue<(long Pts, long Duration)> _pendingFrames = [];
    private FfmpegOutput? _output;
    private AVFormatContext* _format;
    private AVStream* _stream;
    private AVCodecContext* _encoder;
    private AVFrame* _frame;
    private AVPacket* _packet;
    private SwsContext* _conversion;
    private long _pendingTimestamp = -1;
    private long _nextFlushTimestamp;
    private long _lastWrittenEnd;
    private long _fragmentConfirmedThrough;
    private long _lastPacketPts = -1, _lastPacketDts = long.MinValue;
    private bool _completed;
    private bool _faulted;
    private bool _disposed;

    public long EncodedFrames { get; private set; }
    public int OutputWidth => _outputWidth;
    public int OutputHeight => _outputHeight;
    public string EncoderName { get; private set; } = "";
    public bool UsesHardwareEncoder { get; private set; }
    public string? EncoderFallbackNotice { get; private set; }
    public VideoEncodingOptions RequestedEncoding { get; private set; } = VideoEncodingOptions.Default;
    public long EncoderMaxBitRate { get; private set; }
    public int EncoderGopSize { get; private set; }
    /// <summary>End of the last explicitly flushed fragment, relative to the first frame; not an fsync guarantee.</summary>
    public long FragmentConfirmedThroughMicroseconds => Interlocked.Read(ref _fragmentConfirmedThrough);

    /// <param name="destination">Already-open writable destination. Its ownership stays with the caller.</param>
    public FfmpegFragmentedMp4Writer(Stream destination, int width, int height, int nominalFramesPerSecond = 15,
        VideoEncoderPreference encoderPreference = VideoEncoderPreference.Automatic, CancellationToken cancellationToken = default,
        VideoEncodingOptions? encoding = null)
        : this(destination, width, height, nominalFramesPerSecond, encoderPreference, cancellationToken, null, encoding) { }

    internal FfmpegFragmentedMp4Writer(Stream destination, int width, int height, int nominalFramesPerSecond,
        VideoEncoderPreference encoderPreference, CancellationToken cancellationToken, IReadOnlyList<string>? candidates,
        VideoEncodingOptions? encoding = null)
    {
        ArgumentNullException.ThrowIfNull(destination);
        if (!destination.CanWrite) throw new ArgumentException("输出流不可写入。", nameof(destination));
        if (width is < 2 or > 8192 || height is < 2 or > 8192 || width % 2 != 0 || height % 2 != 0)
            throw new ArgumentOutOfRangeException(nameof(width), "画面宽高必须是 2 至 8192 的偶数。");
        if (nominalFramesPerSecond is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(nominalFramesPerSecond));
        _width = width;
        _height = height;
        _destination = destination;
        RequestedEncoding = encoding ?? VideoEncodingOptions.Default;
        (_outputWidth, _outputHeight) = VideoEncodingOptions.FitWithin(width, height, RequestedEncoding.MaxWidth, RequestedEncoding.MaxHeight);
        try { Initialize(nominalFramesPerSecond, encoderPreference, cancellationToken, candidates); }
        catch { Dispose(); throw; }
    }

    /// <summary>Copies and converts the supplied frame before returning; the source remains caller-owned.</summary>
    public void AppendFrame(ReadOnlySpan<byte> bgra, int stride, long timestampMicroseconds)
    {
        ThrowIfUnavailable();
        if (stride < checked(_width * 4) || (long)stride * _height > bgra.Length)
            throw new ArgumentException("BGRA 画面步长或缓冲区长度无效。", nameof(bgra));
        if (timestampMicroseconds < 0 || (_pendingTimestamp < 0 && timestampMicroseconds != 0)
            || (_pendingTimestamp >= 0 && timestampMicroseconds <= _pendingTimestamp))
            throw new ArgumentOutOfRangeException(nameof(timestampMicroseconds), "首帧必须从零开始，后续时间戳必须严格递增。 ");
        try
        {
            if (_pendingTimestamp >= 0) EncodePending(timestampMicroseconds - _pendingTimestamp);
            FfmpegVideoProbe.Check(ffmpeg.av_frame_make_writable(_frame), "准备编码画面");
            fixed (byte* source = bgra)
            {
                _sourcePlanes[0] = source;
                _sourceStrides[0] = stride;
                for (int index = 0; index < 4; index++)
                {
                    _destinationPlanes[index] = _frame->data[(uint)index];
                    _destinationStrides[index] = _frame->linesize[(uint)index];
                }
                int rows = ffmpeg.sws_scale(_conversion, _sourcePlanes, _sourceStrides, 0, _height,
                    _destinationPlanes, _destinationStrides);
                _sourcePlanes[0] = null;
                if (rows != _outputHeight) throw new InvalidDataException("画面颜色转换未完成。");
            }
            _pendingTimestamp = timestampMicroseconds;
        }
        catch { _faulted = true; throw; }
    }

    /// <summary>Finishes the last frame at the supplied media-clock time and writes the MP4 trailer.</summary>
    public void Complete(long endMicroseconds)
    {
        ThrowIfUnavailable();
        if (_pendingTimestamp < 0) throw new InvalidOperationException("没有可保存的画面。");
        if (endMicroseconds <= _pendingTimestamp) throw new ArgumentOutOfRangeException(nameof(endMicroseconds));
        try
        {
            EncodePending(endMicroseconds - _pendingTimestamp);
            int result = ffmpeg.avcodec_send_frame(_encoder, null);
            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN)) { DrainPackets(); result = ffmpeg.avcodec_send_frame(_encoder, null); }
            if (result != ffmpeg.AVERROR_EOF) FfmpegVideoProbe.Check(result, "结束视频编码");
            DrainPackets();
            if (_pendingFrames.Count != 0) throw new InvalidDataException("编码器没有输出所有已提交的画面。");
            CheckOutput(ffmpeg.av_write_trailer(_format), "结束 MP4");
            FlushOutput();
            Interlocked.Exchange(ref _fragmentConfirmedThrough, _lastWrittenEnd);
            _completed = true;
        }
        catch { _faulted = true; throw; }
    }

    /// <summary>Drains any packets the encoder makes available between input frames.</summary>
    public void Poll()
    {
        ThrowIfUnavailable();
        if (_pendingFrames.Count == 0) return;
        try { DrainPackets(); }
        catch { _faulted = true; throw; }
    }

    /// <summary>
    /// Extends the pending picture only to a timestamp independently proven unchanged by
    /// the capture source. Callers must order this watermark with all captured frames.
    /// </summary>
    public bool ConfirmUnchangedThrough(long timestampMicroseconds)
    {
        ThrowIfUnavailable();
        if (_pendingTimestamp < 0 || timestampMicroseconds <= _pendingTimestamp) return false;
        try
        {
            EncodePending(timestampMicroseconds - _pendingTimestamp);
            _pendingTimestamp = timestampMicroseconds;
            return true;
        }
        catch { _faulted = true; throw; }
    }

    /// <summary>Releases native resources without finalizing an incomplete file or closing the destination.</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // Preserve packets already submitted before an orderly interruption. An actual
        // process crash is covered by periodic Poll calls on the encoding worker.
        if (!_faulted && !_completed && _encoder is not null && _pendingFrames.Count > 0 && _output is not null)
        {
            try
            {
                int result = ffmpeg.avcodec_send_frame(_encoder, null);
                if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN)) { DrainPackets(); result = ffmpeg.avcodec_send_frame(_encoder, null); }
                if (result != ffmpeg.AVERROR_EOF) FfmpegVideoProbe.Check(result, "结束中断的编码器");
                DrainPackets();
            }
            catch (Exception) { _faulted = true; }
        }
        if (!_faulted && !_completed) _output?.FlushWithoutThrowing();
        if (_format is not null) { ffmpeg.avformat_free_context(_format); _format = null; _stream = null; }
        if (_conversion is not null) { ffmpeg.sws_freeContext(_conversion); _conversion = null; }
        if (_packet is not null) { AVPacket* packet = _packet; ffmpeg.av_packet_free(&packet); _packet = null; }
        if (_frame is not null) { AVFrame* frame = _frame; ffmpeg.av_frame_free(&frame); _frame = null; }
        if (_encoder is not null) { AVCodecContext* encoder = _encoder; ffmpeg.avcodec_free_context(&encoder); _encoder = null; }
        _output?.Dispose();
        _output = null;
    }

    private void Initialize(int fps, VideoEncoderPreference preference, CancellationToken cancellationToken, IReadOnlyList<string>? candidates)
    {
        FfmpegVideoProbe.Initialize();
        if (ffmpeg.swscale_version() >> 16 != 10) throw new InvalidOperationException("FFmpeg swscale ABI 与 9.x 不一致。");
        AVFormatContext* format = null;
        FfmpegVideoProbe.Check(ffmpeg.avformat_alloc_output_context2(&format, null, "mp4", null!), "创建 MP4 输出");
        _format = format is null ? throw new OutOfMemoryException() : format;
        _stream = ffmpeg.avformat_new_stream(_format, null);
        _encoder = FfmpegVideoEncoderSelector.Select(_outputWidth, _outputHeight, fps, preference, cancellationToken, candidates, RequestedEncoding,
            out string encoderName, out bool hardware, out string? fallbackNotice);
        EncoderMaxBitRate = _encoder->rc_max_rate;
        EncoderGopSize = _encoder->gop_size;
        EncoderName = encoderName;
        UsesHardwareEncoder = hardware;
        EncoderFallbackNotice = fallbackNotice;
        _frame = ffmpeg.av_frame_alloc();
        _packet = ffmpeg.av_packet_alloc();
        if (_stream is null || _encoder is null || _frame is null || _packet is null) throw new OutOfMemoryException();
        AVDictionary* containerOptions = null;
        try
        {
            FfmpegVideoProbe.Check(ffmpeg.avcodec_parameters_from_context(_stream->codecpar, _encoder), "设置视频流参数");
            _stream->time_base = _encoder->time_base;
            _frame->format = (int)_encoder->pix_fmt;
            _frame->width = _outputWidth;
            _frame->height = _outputHeight;
            _frame->color_primaries = _encoder->color_primaries;
            _frame->color_trc = _encoder->color_trc;
            _frame->colorspace = _encoder->colorspace;
            _frame->color_range = _encoder->color_range;
            FfmpegVideoProbe.Check(ffmpeg.av_frame_get_buffer(_frame, 32), "分配编码画面");
            int swsFlags = (_outputWidth != _width || _outputHeight != _height)
                ? (int)SwsFlags.SWS_BILINEAR
                : (int)SwsFlags.SWS_BICUBIC;
            _conversion = ffmpeg.sws_getContext(_width, _height, AVPixelFormat.AV_PIX_FMT_BGRA, _outputWidth, _outputHeight,
                _encoder->pix_fmt, swsFlags, null, null, null);
            if (_conversion is null) throw new InvalidOperationException("无法创建画面颜色转换器。");
            int* coefficients = ffmpeg.sws_getCoefficients(ffmpeg.SWS_CS_ITU709);
            if (coefficients is null) throw new InvalidOperationException("无法读取 BT.709 颜色转换参数。");
            FfmpegVideoProbe.Check(ffmpeg.sws_setColorspaceDetails(_conversion, in *(int4*)coefficients, 1,
                in *(int4*)coefficients, 0, 0, 1 << 16, 1 << 16), "设置 BT.709 颜色转换");
            _output = new FfmpegOutput(_destination);
            _format->pb = _output.Context;
            _format->flags |= ffmpeg.AVFMT_FLAG_CUSTOM_IO;
            FfmpegVideoProbe.Check(ffmpeg.av_dict_set(&containerOptions, "movflags", "frag_keyframe+frag_custom+empty_moov+default_base_moof", 0), "设置分片 MP4");
            FfmpegVideoProbe.Check(ffmpeg.av_dict_set(&containerOptions, "frag_duration", "5000000", 0), "设置分片间隔");
            FfmpegVideoProbe.Check(ffmpeg.av_dict_set(&containerOptions, "video_track_timescale", "1000000", 0), "设置媒体时钟");
            CheckOutput(ffmpeg.avformat_write_header(_format, &containerOptions), "写入 MP4 头");
            FlushOutput();
        }
        finally
        {
            ffmpeg.av_dict_free(&containerOptions);
        }
    }

    private void EncodePending(long duration)
    {
        _frame->pts = _pendingTimestamp;
        _frame->duration = duration;
        _pendingFrames.Enqueue((_pendingTimestamp, duration));
        if (_pendingFrames.Count > 128) throw new InvalidDataException("视频编码器积压过多画面。");
        int result = ffmpeg.avcodec_send_frame(_encoder, _frame);
        if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN)) { DrainPackets(); result = ffmpeg.avcodec_send_frame(_encoder, _frame); }
        FfmpegVideoProbe.Check(result, "提交视频画面");
        DrainPackets();
    }

    private void DrainPackets()
    {
        while (true)
        {
            int result = ffmpeg.avcodec_receive_packet(_encoder, _packet);
            if (result == ffmpeg.AVERROR(ffmpeg.EAGAIN) || result == ffmpeg.AVERROR_EOF) return;
            FfmpegVideoProbe.Check(result, "读取视频编码包");
            try
            {
                if (!_pendingFrames.TryDequeue(out (long ExpectedPts, long Duration) pending))
                    throw new InvalidDataException("编码包没有对应的画面时间。");
                long rawPts = _packet->pts;
                if (rawPts == ffmpeg.AV_NOPTS_VALUE || Math.Abs(rawPts - pending.ExpectedPts) > 20 || _packet->dts == ffmpeg.AV_NOPTS_VALUE)
                    throw new InvalidDataException("编码包没有对应的画面时间。");
                long dts = _packet->dts <= rawPts && rawPts - _packet->dts <= 20
                    ? pending.ExpectedPts - (rawPts - _packet->dts)
                    : _packet->dts;
                if (pending.ExpectedPts <= _lastPacketPts || dts <= _lastPacketDts || dts > pending.ExpectedPts)
                    throw new InvalidDataException("视频编码包时间戳倒退，无法安全发布分片。");
                _packet->pts = pending.ExpectedPts;
                _packet->dts = dts;
                _packet->duration = pending.Duration;
                _packet->stream_index = _stream->index;
                long timestamp = pending.ExpectedPts;
                _lastPacketPts = timestamp;
                _lastPacketDts = dts;
                ffmpeg.av_packet_rescale_ts(_packet, _encoder->time_base, _stream->time_base);
                CheckOutput(ffmpeg.av_write_frame(_format, _packet), "写入视频编码包");
                _lastWrittenEnd = checked(timestamp + pending.Duration);
                EncodedFrames++;
                if (timestamp >= _nextFlushTimestamp)
                {
                    // Only packets whose duration was established by a later captured
                    // frame (or the shared stop boundary) can enter this fragment.
                    CheckOutput(ffmpeg.av_write_frame(_format, null), "写入已确认的视频分片");
                    FlushOutput();
                    Interlocked.Exchange(ref _fragmentConfirmedThrough, _lastWrittenEnd);
                    _nextFlushTimestamp = timestamp > long.MaxValue - FlushIntervalUs ? long.MaxValue : timestamp + FlushIntervalUs;
                }
            }
            finally { ffmpeg.av_packet_unref(_packet); }
        }
    }

    private void CheckOutput(int result, string operation)
    {
        _output!.Check(result, operation);
    }

    private void FlushOutput()
    {
        _output!.Flush();
        // Flush buffered bytes through to durable storage every ~5s fragment boundary so crash/power loss
        // loses at most ~5s of video without spamming disk fsync every second.
        if (_destination is FileStream fs)
            fs.Flush(flushToDisk: true);
        else
            _destination.Flush();
    }

    private void ThrowIfUnavailable()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_faulted) throw new InvalidOperationException("录制输出已失败，不能继续写入。");
        if (_completed) throw new InvalidOperationException("录制输出已经结束。");
    }

}
