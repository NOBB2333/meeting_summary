namespace OpenCap.Speech;

/// <summary>Capabilities of the integration, not an assertion of model accuracy.</summary>
public sealed record SpeechModelCapabilities(string Mode, string Languages, string Punctuation, string Normalization,
    string Hotwords, string Timing, string RequiredComponents, string OptionalComponents, string Provider)
{
    public string Description => $"{Mode}；{Languages}\n标点：{Punctuation}；文本规范化：{Normalization}；热词：{Hotwords}\n"
        + $"时间：{Timing}；必需：{RequiredComponents}；可选：{OptionalComponents}；执行设备：{Provider}";
}

public static class ModelCapabilityRegistry
{
    public static SpeechModelCapabilities Offline(OfflineModelKind kind) => kind switch
    {
        OfflineModelKind.SenseVoice => new("VAD 分段离线识别", "可请求中文、英文或自动；其他语言效果未验收",
            "模型原生输出，无需 CT", "请求 ITN，效果未验收", "当前文件路径不支持", "VAD 句段时间，非逐词对齐",
            "识别模型、词表、Silero VAD", "会后说话人分析、逐句复核", "CPU 多核"),
        OfflineModelKind.SenseVoiceFp32 => new("VAD 分段离线识别 (FP32 全精度)", "可请求中文、英文或自动（无量化精度损失）",
            "模型原生输出，无需 CT", "启用 ITN", "当前模型不支持", "VAD 句段时间，非逐词对齐",
            "FP32 识别模型、词表、Silero VAD", "会后说话人分析、逐句复核", "CPU 多核"),
        OfflineModelKind.ParaformerSmall or OfflineModelKind.ParaformerLarge => new("VAD 分段离线识别",
            "以中文为主，部分英文效果未验收；不接收语言提示", "可选 CT 标点", "模型默认，效果未验收",
            "当前模型不支持", "VAD 句段时间，非逐词对齐", "识别模型、词表、Silero VAD",
            "CT 标点、会后说话人分析、逐句复核", "CPU 多核"),
        OfflineModelKind.ParaformerLargeFp32 => new("VAD 分段离线识别 (FunASR FP32 全精度)",
            "中文长会高精度全精度版（无 INT8 精度损失）；不接收语言提示", "建议配合 CT 标点", "模型默认",
            "当前模型不支持", "VAD 句段时间，非逐词对齐", "FP32 识别模型、词表、Silero VAD",
            "CT 标点、会后说话人分析、逐句复核", "CPU 多核"),
        OfflineModelKind.FireRedAsrLarge => new("VAD 分段离线识别 (FireRedASR-AED-L)",
            "中英高准确率大模型（Encoder + Decoder AED）", "建议配合 CT 标点", "模型默认",
            "不支持", "VAD 句段时间，非逐词对齐", "Encoder/Decoder 模型、词表、Silero VAD",
            "CT 标点、会后说话人分析", "CPU 多核"),
        OfflineModelKind.FireRedAsr2 => new("VAD 分段离线识别 (FireRedASR2 AED)",
            "新一代中文/方言/中英混说 AED 大模型", "建议配合 CT 标点", "模型默认",
            "不支持", "VAD 句段时间，非逐词对齐", "Encoder/Decoder 模型、词表、Silero VAD",
            "CT 标点、会后说话人分析", "CPU 多核"),
        OfflineModelKind.FireRedAsr2Ctc => new("VAD 分段离线识别 (FireRedASR2 CTC)",
            "新一代中文/方言高精高速 CTC 模型（比 AED 更快）", "建议配合 CT 标点", "模型默认",
            "不支持", "VAD 句段时间，非逐词对齐", "CTC 模型、词表、Silero VAD",
            "CT 标点、会后说话人分析", "CPU 多核"),
        OfflineModelKind.FunAsrNano => new("VAD 分段离线识别 (FunASR-Nano LLM)",
            "中文/方言/英/日多语大模型，支持原生标点与热词增强", "模型原生输出，无需 CT", "启用 ITN",
            "支持热词与背景提示", "VAD 句段时间，非逐词对齐", "EncoderAdaptor/LLM/Embedding、Tokenizer、VAD",
            "会后说话人分析", "CPU 多核"),
        OfflineModelKind.Qwen3Asr => new("VAD 分段离线识别 (Qwen3-ASR 0.6B)",
            "30+ 语言与中文方言大模型，支持原生标点、ITN 与热词", "模型原生输出，无需 CT", "模型原生 ITN",
            "支持热词与术语提示", "VAD 句段时间，非逐词对齐", "ConvFrontend/Encoder/Decoder、Tokenizer、VAD",
            "会后说话人分析、神经降噪", "CPU 多核"),
        OfflineModelKind.WhisperTurbo => new("VAD 分段离线识别 (Whisper Large-v3 Turbo)",
            "多语言高精度模型（英文及跨语会议强项），支持语言提示", "模型原生输出，无需 CT", "模型原生",
            "通过后处理术语表增强", "VAD 句段时间，非逐词对齐", "Encoder/Decoder、Tokens、VAD",
            "会后说话人分析、神经降噪", "CPU 多核"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public static SpeechModelCapabilities Online(OnlineModelKind kind) => kind switch
    {
        OnlineModelKind.Light or OnlineModelKind.Standard or OnlineModelKind.Enhanced => new("原生实时流式识别",
            "以中文为主，其他语言效果未验收", "可与句段复核共用已安装的 CT 标点模型；定稿时应用", "未确认", "按词表过滤后请求；不保证一定识别",
            "句段时间；可用的 token 起点不是逐词对齐", "编码器、解码器、连接器和词表", "共享 CT 标点、逐句复核、说话人分析", "CPU"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    /// <summary>Directory names are hints only; the files are verified before use.</summary>
    public static OfflineModelKind? OfflineKindFromDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        string name = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        return name switch
        {
            "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2024-07-17" => OfflineModelKind.SenseVoice,
            "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-fp32" => OfflineModelKind.SenseVoiceFp32,
            "sherpa-onnx-paraformer-zh-small-2024-03-09" => OfflineModelKind.ParaformerSmall,
            "sherpa-onnx-paraformer-zh-2024-03-09" => OfflineModelKind.ParaformerLarge,
            "sherpa-onnx-paraformer-zh-fp32" => OfflineModelKind.ParaformerLargeFp32,
            "sherpa-onnx-fire-red-asr-large-zh_en-2025-02-16" => OfflineModelKind.FireRedAsrLarge,
            "sherpa-onnx-fire-red-asr2-zh_en-int8-2026-02-26" => OfflineModelKind.FireRedAsr2,
            "sherpa-onnx-fire-red-asr2-ctc-zh_en-int8-2026-02-25" => OfflineModelKind.FireRedAsr2Ctc,
            "sherpa-onnx-funasr-nano-int8-2025-12-30" => OfflineModelKind.FunAsrNano,
            "sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25" => OfflineModelKind.Qwen3Asr,
            "sherpa-onnx-whisper-turbo" => OfflineModelKind.WhisperTurbo,
            _ => null
        };
    }
}
