using OpenCap.Core;

namespace OpenCap.Speech;

/// <summary>A discovered path; actual model integrity is checked when transcription starts.</summary>
public sealed record InstalledOfflineModel(string DisplayName, string Directory, OfflineModelKind? Kind = null);

public static class InstalledOfflineModelCatalog
{
    private sealed record DownloadProfile(OfflineModelKind Kind, string Directory, string Label, VerifiedModelFile[] Files);
    private sealed record ArchiveProfile(OfflineModelKind Kind, string Directory, string Label, bool HasNativePunctuation, VerifiedModelArchive Archive);

    private static readonly VerifiedModelFile Vad = new("silero_vad.onnx", 643_854,
        "9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6",
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx");

    private static readonly DownloadProfile[] Downloads =
    [
        new(OfflineModelKind.SenseVoice, "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2024-07-17", "SenseVoice 多语言 (INT8)",
        [
            new("model.int8.onnx", 239_233_841, "c71f0ce00bec95b07744e116345e33d8cbbe08cef896382cf907bf4b51a2cd51",
                "https://huggingface.co/csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/resolve/8383e9e195c9159795370bcc46613f49aeb98134/model.int8.onnx"),
            new("tokens.txt", 315_894, "f449eb28dc567533d7fa59be34e2abca8784f771850c78a47fb731a31429a1dc",
                "https://huggingface.co/csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/resolve/8383e9e195c9159795370bcc46613f49aeb98134/tokens.txt")
        ]),
        new(OfflineModelKind.SenseVoiceFp32, "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-fp32", "SenseVoice 全精度 (FP32)",
        [
            new("model.onnx", 937_617_178, "977016bd9c79f9eb343430b5cc305e07ab64d5212dff41b0dcfa1694bee9a8cb",
                "https://huggingface.co/csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/resolve/2365baeacb507f821a0c8120fcee3d484dba7a07/model.onnx"),
            new("tokens.txt", 315_894, "f449eb28dc567533d7fa59be34e2abca8784f771850c78a47fb731a31429a1dc",
                "https://huggingface.co/csukuangfj/sherpa-onnx-sense-voice-zh-en-ja-ko-yue-2024-07-17/resolve/2365baeacb507f821a0c8120fcee3d484dba7a07/tokens.txt")
        ]),
        new(OfflineModelKind.ParaformerSmall, "sherpa-onnx-paraformer-zh-small-2024-03-09", "Paraformer 中文小型 (INT8)",
        [
            new("model.int8.onnx", 81_828_675, "3ef6c19369b912f7caf3cef8e545c5ccd1a33d9d7ec792a46668dc41c4b229ec",
                "https://huggingface.co/csukuangfj/sherpa-onnx-paraformer-zh-small-2024-03-09/resolve/63ddc3cd0f2810b68289a7b3876e62ef5d53d6df/model.int8.onnx"),
            new("tokens.txt", 75_352, "4b2d964e18b9cf139b473003b6698fb2ed9a2a5ec55b93daa677b28f578897aa",
                "https://huggingface.co/csukuangfj/sherpa-onnx-paraformer-zh-small-2024-03-09/resolve/63ddc3cd0f2810b68289a7b3876e62ef5d53d6df/tokens.txt")
        ]),
        new(OfflineModelKind.ParaformerLarge, "sherpa-onnx-paraformer-zh-2024-03-09", "Paraformer 中文标准 (INT8)",
        [
            new("model.int8.onnx", 227_330_205, "90bc03034ae1bef9575f8cc798cd1519c8be8aa9e8b458a033e32017ff4d584c",
                "https://huggingface.co/csukuangfj/sherpa-onnx-paraformer-zh-2024-03-09/resolve/906992d326ebf0c5171cde675aa0902be9e5bc6c/model.int8.onnx"),
            new("tokens.txt", 75_354, "6c0e3b35cece259829e6cb5b8d90d13db88f61ea3a2953d11898e4b2bfd7a2e2",
                "https://huggingface.co/csukuangfj/sherpa-onnx-paraformer-zh-2024-03-09/resolve/906992d326ebf0c5171cde675aa0902be9e5bc6c/tokens.txt")
        ]),
        new(OfflineModelKind.ParaformerLargeFp32, "sherpa-onnx-paraformer-zh-fp32", "FunASR Paraformer 全精度 (FP32)",
        [
            new("model.onnx", 822_641_426, "ed302fb061dcb65655b5240f5f8cd18d6d6c2f5c2b5cb63184d413d728bc1ec4",
                "https://huggingface.co/csukuangfj/sherpa-onnx-paraformer-zh-2024-03-09/resolve/906992d326ebf0c5171cde675aa0902be9e5bc6c/model.onnx"),
            new("tokens.txt", 75_354, "6c0e3b35cece259829e6cb5b8d90d13db88f61ea3a2953d11898e4b2bfd7a2e2",
                "https://huggingface.co/csukuangfj/sherpa-onnx-paraformer-zh-2024-03-09/resolve/906992d326ebf0c5171cde675aa0902be9e5bc6c/tokens.txt")
        ]),
        new(OfflineModelKind.FireRedAsrLarge, "sherpa-onnx-fire-red-asr-large-zh_en-2025-02-16", "FireRedASR-AED-L 中文大模型",
        [
            new("encoder.int8.onnx", 1_293_430_814, "e60cfef737a0ea324846a64eca8b9dae35898f353f4e34b62ad7e536e2d86add",
                "https://huggingface.co/csukuangfj/sherpa-onnx-fire-red-asr-large-zh_en-2025-02-16/resolve/a54a778dd577224f5c44b4c408b570d089d7f63a/encoder.int8.onnx"),
            new("decoder.int8.onnx", 445_469_383, "c08b9d0297ed17ad84087085e27a4adedcc4e8b3ef14770369f1665681cc507d",
                "https://huggingface.co/csukuangfj/sherpa-onnx-fire-red-asr-large-zh_en-2025-02-16/resolve/a54a778dd577224f5c44b4c408b570d089d7f63a/decoder.int8.onnx"),
            new("tokens.txt", 71_448, "6907215aeb034f6926b26bf8abfd650f756781622480a2342ec1f29b2072cafe",
                "https://huggingface.co/csukuangfj/sherpa-onnx-fire-red-asr-large-zh_en-2025-02-16/resolve/a54a778dd577224f5c44b4c408b570d089d7f63a/tokens.txt")
        ])
    ];

    private static readonly ArchiveProfile[] Archives =
    [
        new(OfflineModelKind.FireRedAsr2, "sherpa-onnx-fire-red-asr2-zh_en-int8-2026-02-26", "FireRedASR2 AED 高精中文", false,
            new("https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-fire-red-asr2-zh_en-int8-2026-02-26.tar.bz2",
                838_589_068, "43015b3f1643a5688b4821e8ed323473d38b798c4ec291471fe00df1bcfc4f1c", ["encoder.int8.onnx"], Vad)),
        new(OfflineModelKind.FireRedAsr2Ctc, "sherpa-onnx-fire-red-asr2-ctc-zh_en-int8-2026-02-25", "FireRedASR2 CTC 快速高精中文", false,
            new("https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-fire-red-asr2-ctc-zh_en-int8-2026-02-25.tar.bz2",
                520_516_278, "1da8b737ecc5e29f36759a4460c754863e7c919a4ba325aea187331fbfc83274", ["model.int8.onnx"], Vad)),
        new(OfflineModelKind.Qwen3Asr, "sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25", "Qwen3-ASR 0.6B 多语大模型 (原生标点/热词)", true,
            new("https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25.tar.bz2",
                878_702_423, "393f8a14e2f5fb96746aaab342997a40641001fbd5bf9592a080a8329178ee96", ["encoder.int8.onnx"], Vad)),
        new(OfflineModelKind.FunAsrNano, "sherpa-onnx-funasr-nano-int8-2025-12-30", "FunASR-Nano 大模型 (支持热词/方言)", true,
            new("https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-funasr-nano-int8-2025-12-30.tar.bz2",
                841_730_611, "eb43d7ccc2e86b243f6a03b7df361033dda66db9523d1a92bf6aca2b50c9476b", ["encoder_adaptor.int8.onnx"], Vad)),
        new(OfflineModelKind.WhisperTurbo, "sherpa-onnx-whisper-turbo", "Whisper Large-v3 Turbo (多语言/英文强项)", true,
            new("https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/sherpa-onnx-whisper-turbo.tar.bz2",
                563_790_207, "", ["turbo-encoder.int8.onnx", "turbo-encoder.onnx"], Vad))
    ];

    private static readonly (OfflineModelKind Kind, string Directory, string Name, string PrimaryFile)[] Models =
    [
        (OfflineModelKind.FireRedAsr2, "sherpa-onnx-fire-red-asr2-zh_en-int8-2026-02-26", "FireRedASR2 AED 高精中文", "encoder.int8.onnx"),
        (OfflineModelKind.Qwen3Asr, "sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25", "Qwen3-ASR 0.6B 多语大模型", "encoder.int8.onnx"),
        (OfflineModelKind.FireRedAsr2Ctc, "sherpa-onnx-fire-red-asr2-ctc-zh_en-int8-2026-02-25", "FireRedASR2 CTC 快速高精中文", "model.int8.onnx"),
        (OfflineModelKind.FireRedAsrLarge, "sherpa-onnx-fire-red-asr-large-zh_en-2025-02-16", "FireRedASR-AED-L 中文大模型", "encoder.int8.onnx"),
        (OfflineModelKind.FunAsrNano, "sherpa-onnx-funasr-nano-int8-2025-12-30", "FunASR-Nano 大模型", "encoder_adaptor.int8.onnx"),
        (OfflineModelKind.WhisperTurbo, "sherpa-onnx-whisper-turbo", "Whisper Large-v3 Turbo", "turbo-encoder.int8.onnx"),
        (OfflineModelKind.SenseVoiceFp32, "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-fp32", "SenseVoice 全精度 (FP32)", "model.onnx"),
        (OfflineModelKind.ParaformerLargeFp32, "sherpa-onnx-paraformer-zh-fp32", "FunASR Paraformer 全精度 (FP32)", "model.onnx"),
        (OfflineModelKind.SenseVoice, "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2024-07-17", "SenseVoice 多语言 (INT8)", "model.int8.onnx"),
        (OfflineModelKind.ParaformerLarge, "sherpa-onnx-paraformer-zh-2024-03-09", "Paraformer 中文标准 (INT8)", "model.int8.onnx"),
        (OfflineModelKind.ParaformerSmall, "sherpa-onnx-paraformer-zh-small-2024-03-09", "Paraformer 中文小型 (INT8)", "model.int8.onnx")
    ];

    public static OfflineModelIdentity Describe(OfflineModelKind kind) => OfflineModelValidation.Describe(kind);

    public static IReadOnlyList<InstalledOfflineModel> FindKnownLocations(bool requireVad = true)
    {
        var roots = new List<(string Path, string Label)>();
        InstalledOnlineModelCatalog.AddCurrentAndDevelopmentRoots(roots);
        string? configured = Environment.GetEnvironmentVariable("OPENCAP_MODEL_DIR");
        if (!string.IsNullOrWhiteSpace(configured)) roots.Add((configured, "自定义"));
        if (OperatingSystem.IsMacOS())
        {
            string support = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(support))
            {
                roots.Add((Path.Combine(support, "org.OpenCap.OpenCap-Dev", "models"), "旧版缓存"));
                roots.Add((Path.Combine(support, "org.OpenCap.OpenCap", "models"), "旧版"));
            }
        }
        return FindInRoots(roots, requireVad);
    }

    public static async Task<(InstalledOfflineModel Model, string? Warning)> InstallAsync(OfflineModelKind kind, string root,
        IProgress<ModelInstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        void Verify(string directory, CancellationToken token)
        {
            if (OfflineModelValidation.Verify(directory, includeVad: true, cancellationToken: token) != kind)
                throw new InvalidDataException("下载模型的类型与请求不一致。");
        }

        const string suffix = " · 本地";
        if (Archives.FirstOrDefault(item => item.Kind == kind) is { } archiveProfile)
        {
            string? archiveWarning = await VerifiedModelInstaller.InstallArchiveAsync(
                root, archiveProfile.Directory, kind, archiveProfile.Directory, archiveProfile.HasNativePunctuation,
                archiveProfile.Archive, Verify, progress, cancellationToken).ConfigureAwait(false);
            string archiveTarget = Path.Combine(Path.GetFullPath(root), archiveProfile.Directory);
            return (new InstalledOfflineModel(archiveProfile.Label + suffix, archiveTarget, kind), archiveWarning);
        }

        DownloadProfile profile = Downloads.FirstOrDefault(item => item.Kind == kind)
            ?? throw new ArgumentOutOfRangeException(nameof(kind), "当前模型不支持固定版本下载。");
        string target = Path.Combine(Path.GetFullPath(root), profile.Directory);
        var model = new InstalledOfflineModel(profile.Label + suffix, target, kind);
        VerifiedModelFile[] files = [.. profile.Files, Vad];
        string? warning = await VerifiedModelInstaller.InstallAsync(root, profile.Directory, files, Verify, progress, cancellationToken).ConfigureAwait(false);
        return (model, warning);
    }

    public static IReadOnlyList<InstalledOfflineModel> FindInRoots(IEnumerable<(string Path, string Label)> roots, bool requireVad = true)
    {
        ArgumentNullException.ThrowIfNull(roots);
        var found = new List<InstalledOfflineModel>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach ((string root, string label) in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            try
            {
                foreach ((OfflineModelKind kind, string directory, string name, string primary) in Models)
                {
                    string path = Path.GetFullPath(Path.Combine(root, directory));
                    bool hasPrimary = File.Exists(Path.Combine(path, primary))
                        || (kind == OfflineModelKind.WhisperTurbo && File.Exists(Path.Combine(path, "turbo-encoder.onnx")));
                    bool hasVad = File.Exists(Path.Combine(path, "silero_vad.onnx"))
                        || AuxiliaryModelCatalog.FindTenVadPath(path) is not null
                        || AuxiliaryModelCatalog.FindSileroVadPath(path) is not null;
                    bool hasTokens = kind switch
                    {
                        OfflineModelKind.FunAsrNano or OfflineModelKind.Qwen3Asr => true,
                        OfflineModelKind.WhisperTurbo => File.Exists(Path.Combine(path, "turbo-tokens.txt")) || File.Exists(Path.Combine(path, "tokens.txt")),
                        _ => File.Exists(Path.Combine(path, "tokens.txt"))
                    };
                    if (seen.Contains(path) || !hasPrimary || !hasTokens || (requireVad && !hasVad)) continue;
                    seen.Add(path);
                    found.Add(new InstalledOfflineModel($"{name} · {label}（启动时校验{(hasVad ? "" : "；缺少 VAD，仅可复核")}）", path, kind));
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        return found;
    }
}
