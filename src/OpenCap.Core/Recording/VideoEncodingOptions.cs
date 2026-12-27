using System.Text.Json.Serialization;

namespace OpenCap.Core.Recording;

[JsonConverter(typeof(JsonStringEnumConverter<VideoCodecPreference>))]
public enum VideoCodecPreference { H264, Hevc, Av1, Automatic }

/// <summary>Video settings captured at the beginning of an individual recording segment.</summary>
public sealed record VideoEncodingOptions
{
    public static VideoEncodingOptions Default { get; } = new();
    public int? Quality { get; }
    public int? MaxBitRateKbps { get; }
    public int? GopSeconds { get; }
    public bool FastSoftware { get; }
    public bool Adaptive { get; }
    public VideoCodecPreference Codec { get; }
    public bool PreferH264 { get; }
    public string? EncoderName { get; }
    public int? MaxWidth { get; }
    public int? MaxHeight { get; }

    public VideoEncodingOptions(int? quality = null, int? maxBitRateKbps = null, int? gopSeconds = null,
        bool fastSoftware = false, bool adaptive = true, VideoCodecPreference codec = VideoCodecPreference.H264,
        bool preferH264 = false, string? encoderName = null, int? maxWidth = null, int? maxHeight = null)
    {
        if (!Enum.IsDefined(codec)) throw new ArgumentOutOfRangeException(nameof(codec));
        if (encoderName is not null && (!IsKnownEncoder(encoderName) || codec != VideoCodecPreference.Automatic && EncoderCodec(encoderName) != codec))
            throw new ArgumentException("指定的视频编码器不受支持，或与视频格式不一致。", nameof(encoderName));
        if (quality is < 1 or > 51) throw new ArgumentOutOfRangeException(nameof(quality));
        if (maxBitRateKbps is < 100 or > 100_000) throw new ArgumentOutOfRangeException(nameof(maxBitRateKbps));
        if (gopSeconds is < 1 or > 30) throw new ArgumentOutOfRangeException(nameof(gopSeconds));
        if (maxWidth is < 64 or > 8192) throw new ArgumentOutOfRangeException(nameof(maxWidth));
        if (maxHeight is < 64 or > 8192) throw new ArgumentOutOfRangeException(nameof(maxHeight));
        (Quality, MaxBitRateKbps, GopSeconds, FastSoftware, Adaptive, Codec, PreferH264, EncoderName, MaxWidth, MaxHeight) =
            (quality, maxBitRateKbps, gopSeconds, fastSoftware, adaptive, codec, preferH264, encoderName, maxWidth, maxHeight);
    }

    /// <summary>
    /// Computes an aspect-preserving, even-dimension output size capped at <paramref name="maxWidth"/> × <paramref name="maxHeight"/>.
    /// Never upscales sources already smaller than the requested cap.
    /// </summary>
    public static (int Width, int Height) FitWithin(int sourceWidth, int sourceHeight, int? maxWidth, int? maxHeight)
    {
        int w = Math.Max(2, sourceWidth & ~1);
        int h = Math.Max(2, sourceHeight & ~1);
        if (maxWidth is null && maxHeight is null) return (w, h);
        double scale = 1.0;
        if (maxWidth is int mw && w > mw) scale = Math.Min(scale, mw / (double)w);
        if (maxHeight is int mh && h > mh) scale = Math.Min(scale, mh / (double)h);
        if (scale >= 0.999) return (w, h);
        int outW = Math.Max(2, ((int)Math.Round(w * scale, MidpointRounding.AwayFromZero)) & ~1);
        int outH = Math.Max(2, ((int)Math.Round(h * scale, MidpointRounding.AwayFromZero)) & ~1);
        return (outW, outH);
    }

    public static bool IsKnownEncoder(string name) => name is "libx264" or "libx265" or "libsvtav1"
        or "h264_videotoolbox" or "hevc_videotoolbox" or "h264_qsv" or "hevc_qsv" or "av1_qsv"
        or "h264_nvenc" or "hevc_nvenc" or "av1_nvenc" or "h264_amf" or "hevc_amf" or "av1_amf";

    private static VideoCodecPreference EncoderCodec(string name) => name.StartsWith("hevc_", StringComparison.Ordinal) || name == "libx265"
        ? VideoCodecPreference.Hevc : name.StartsWith("av1_", StringComparison.Ordinal) || name == "libsvtav1"
            ? VideoCodecPreference.Av1 : VideoCodecPreference.H264;
}

/// <summary>Controls subsequent screen segments; an active encoder retains its original snapshot.</summary>
public interface IVideoEncodingControl { VideoEncodingOptions VideoEncoding { get; set; } }

public sealed class VideoEncodingState
{
    private VideoEncodingOptions _value = VideoEncodingOptions.Default;
    public VideoEncodingOptions Value
    {
        get => Volatile.Read(ref _value);
        set { ArgumentNullException.ThrowIfNull(value); Volatile.Write(ref _value, value); }
    }
}

/// <summary>Encoder context values reported after opening; quality and bitrate remain encoder-dependent.</summary>
public sealed record VideoEncodingEvidence(string EncoderName, bool Hardware, bool FellBack,
    int Width, int Height, int NominalFramesPerSecond, VideoEncodingOptions Requested,
    long ReportedMaxBitRate, int ReportedGopSize);

public interface IVideoEncodingSession { VideoEncodingEvidence? EncodingEvidence { get; } }
