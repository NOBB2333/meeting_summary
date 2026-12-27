using SherpaOnnx;
using OpenCap.Storage.Meetings;

namespace OpenCap.Speech;

/// <summary>Single builder for all Sherpa-ONNX offline recognizers so model variants stay uniform.</summary>
internal static class OfflineModelRuntime
{
    internal static bool HasNativePunctuation(OfflineModelKind kind)
        => kind is OfflineModelKind.SenseVoice or OfflineModelKind.SenseVoiceFp32
            or OfflineModelKind.FunAsrNano or OfflineModelKind.Qwen3Asr or OfflineModelKind.WhisperTurbo;

    internal static bool SupportsLanguageHint(OfflineModelKind kind)
        => kind is OfflineModelKind.SenseVoice or OfflineModelKind.SenseVoiceFp32
            or OfflineModelKind.FunAsrNano or OfflineModelKind.WhisperTurbo;

    internal static string PrimaryWeightPath(string directory, OfflineModelKind kind) => kind switch
    {
        OfflineModelKind.SenseVoice or OfflineModelKind.ParaformerSmall or OfflineModelKind.ParaformerLarge
            or OfflineModelKind.FireRedAsr2Ctc
            => Path.Combine(directory, "model.int8.onnx"),
        OfflineModelKind.SenseVoiceFp32 or OfflineModelKind.ParaformerLargeFp32
            => Path.Combine(directory, "model.onnx"),
        OfflineModelKind.FireRedAsrLarge or OfflineModelKind.FireRedAsr2 or OfflineModelKind.Qwen3Asr
            => Path.Combine(directory, "encoder.int8.onnx"),
        OfflineModelKind.FunAsrNano
            => Path.Combine(directory, "encoder_adaptor.int8.onnx"),
        OfflineModelKind.WhisperTurbo
            => ResolveWhisperFile(directory, "turbo-encoder.int8.onnx", "turbo-encoder.onnx"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static string? TokensPath(string directory, OfflineModelKind kind) => kind switch
    {
        OfflineModelKind.FunAsrNano => ResolveFunAsrTokenizer(directory),
        OfflineModelKind.Qwen3Asr => ResolveQwen3Tokenizer(directory),
        OfflineModelKind.WhisperTurbo => ResolveWhisperFile(directory, "turbo-tokens.txt", "tokens.txt"),
        _ => Path.Combine(directory, "tokens.txt")
    };

    internal static int ResolveThreads(OfflineModelKind kind, int? requestedThreads, bool strictSingleThread)
    {
        if (strictSingleThread) return 1;
        if (requestedThreads is > 0 and <= 16) return requestedThreads.Value;
        return kind switch
        {
            OfflineModelKind.SenseVoiceFp32 or OfflineModelKind.ParaformerLargeFp32
                or OfflineModelKind.FireRedAsrLarge or OfflineModelKind.FireRedAsr2
                or OfflineModelKind.FireRedAsr2Ctc or OfflineModelKind.FunAsrNano
                or OfflineModelKind.Qwen3Asr or OfflineModelKind.WhisperTurbo
                => Math.Clamp(Environment.ProcessorCount / 2, 2, 8),
            _ => Math.Clamp(Environment.ProcessorCount / 2, 1, 4)
        };
    }

    internal static OfflineRecognizerConfig CreateConfig(string directory, OfflineModelKind kind, string language,
        int threads, string hotwords = "")
    {
        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = 16_000;
        config.FeatConfig.FeatureDim = 80;
        config.ModelConfig.NumThreads = threads;
        config.ModelConfig.Provider = "cpu";
        string primary = PrimaryWeightPath(directory, kind);
        switch (kind)
        {
            case OfflineModelKind.SenseVoice:
            case OfflineModelKind.SenseVoiceFp32:
                config.ModelConfig.Tokens = Path.Combine(directory, "tokens.txt");
                config.ModelConfig.SenseVoice.Model = primary;
                config.ModelConfig.SenseVoice.Language = language;
                config.ModelConfig.SenseVoice.UseInverseTextNormalization = 1;
                break;
            case OfflineModelKind.ParaformerSmall:
            case OfflineModelKind.ParaformerLarge:
            case OfflineModelKind.ParaformerLargeFp32:
                config.ModelConfig.Tokens = Path.Combine(directory, "tokens.txt");
                config.ModelConfig.Paraformer.Model = primary;
                break;
            case OfflineModelKind.FireRedAsrLarge:
            case OfflineModelKind.FireRedAsr2:
                config.ModelConfig.Tokens = Path.Combine(directory, "tokens.txt");
                config.ModelConfig.FireRedAsr.Encoder = primary;
                config.ModelConfig.FireRedAsr.Decoder = Path.Combine(directory, "decoder.int8.onnx");
                break;
            case OfflineModelKind.FireRedAsr2Ctc:
                config.ModelConfig.Tokens = Path.Combine(directory, "tokens.txt");
                config.ModelConfig.FireRedAsrCtc.Model = primary;
                break;
            case OfflineModelKind.FunAsrNano:
                config.ModelConfig.FunAsrNano.EncoderAdaptor = primary;
                config.ModelConfig.FunAsrNano.LLM = Path.Combine(directory, "llm.int8.onnx");
                config.ModelConfig.FunAsrNano.Embedding = Path.Combine(directory, "embedding.int8.onnx");
                config.ModelConfig.FunAsrNano.Tokenizer = ResolveFunAsrTokenizer(directory);
                config.ModelConfig.FunAsrNano.Language = language == "auto" ? "" : language == "zh" ? "中文" : "英文";
                config.ModelConfig.FunAsrNano.Itn = 1;
                if (!string.IsNullOrWhiteSpace(hotwords)) config.ModelConfig.FunAsrNano.Hotwords = hotwords.Trim();
                break;
            case OfflineModelKind.Qwen3Asr:
                config.ModelConfig.Qwen3Asr.ConvFrontend = Path.Combine(directory, "conv_frontend.onnx");
                config.ModelConfig.Qwen3Asr.Encoder = primary;
                config.ModelConfig.Qwen3Asr.Decoder = File.Exists(Path.Combine(directory, "decoder.int8.onnx"))
                    ? Path.Combine(directory, "decoder.int8.onnx")
                    : Path.Combine(directory, "decoder.onnx");
                config.ModelConfig.Qwen3Asr.Tokenizer = ResolveQwen3Tokenizer(directory);
                if (!string.IsNullOrWhiteSpace(hotwords)) config.ModelConfig.Qwen3Asr.Hotwords = hotwords.Trim();
                break;
            case OfflineModelKind.WhisperTurbo:
                config.ModelConfig.Tokens = ResolveWhisperFile(directory, "turbo-tokens.txt", "tokens.txt");
                config.ModelConfig.Whisper.Encoder = primary;
                config.ModelConfig.Whisper.Decoder = ResolveWhisperFile(directory, "turbo-decoder.int8.onnx", "turbo-decoder.onnx");
                config.ModelConfig.Whisper.Language = language == "auto" ? "" : language;
                config.ModelConfig.Whisper.Task = "transcribe";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
        return config;
    }

    internal static (ReadOnlyMediaSession Primary, ReadOnlyMediaSession? Tokens) OpenTrackedFiles(string directory, OfflineModelKind kind)
    {
        var primary = ReadOnlyMediaFile.OpenSession(PrimaryWeightPath(directory, kind));
        try
        {
            string? tokensPath = kind is OfflineModelKind.FunAsrNano or OfflineModelKind.Qwen3Asr
                ? null
                : TokensPath(directory, kind);
            ReadOnlyMediaSession? tokenSession = !string.IsNullOrEmpty(tokensPath) && File.Exists(tokensPath)
                ? ReadOnlyMediaFile.OpenSession(tokensPath) : null;
            return (primary, tokenSession);
        }
        catch { primary.Dispose(); throw; }
    }

    private static string ResolveFunAsrTokenizer(string directory)
    {
        string nested = Path.Combine(directory, "Qwen3-0.6B");
        if (Directory.Exists(nested)) return nested;
        string tokenizer = Path.Combine(directory, "tokenizer");
        return Directory.Exists(tokenizer) ? tokenizer : directory;
    }

    private static string ResolveQwen3Tokenizer(string directory)
    {
        string tokenizer = Path.Combine(directory, "tokenizer");
        return Directory.Exists(tokenizer) ? tokenizer : directory;
    }

    private static string ResolveWhisperFile(string directory, string preferred, string fallback)
    {
        string first = Path.Combine(directory, preferred);
        return File.Exists(first) ? first : Path.Combine(directory, fallback);
    }
}
