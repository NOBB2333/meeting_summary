using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenCap.Storage.Meetings;

namespace OpenCap.Speech;

public enum OfflineModelKind
{
    SenseVoice,
    ParaformerSmall,
    ParaformerLarge,
    SenseVoiceFp32,
    ParaformerLargeFp32,
    FireRedAsrLarge,
    FireRedAsr2,
    FireRedAsr2Ctc,
    FunAsrNano,
    Qwen3Asr,
    WhisperTurbo
}

public sealed record OfflineModelIdentity(string ModelId, string Sha256, bool HasNativePunctuation, string TokensSha256 = "");

internal sealed record VerifiedArchiveReceipt(
    OfflineModelKind Kind,
    string ModelId,
    bool HasNativePunctuation,
    string ArchiveSha256,
    string PrimaryWeightFile,
    string PrimaryWeightSha256,
    long PrimaryWeightSize,
    string TokensFile,
    string TokensSha256,
    long TokensSize,
    VerifiedArchiveExtraFile[] ExtraFiles);

internal sealed record VerifiedArchiveExtraFile(string RelativePath, long Size, string Sha256);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower, WriteIndented = true)]
[JsonSerializable(typeof(VerifiedArchiveReceipt))]
internal partial class VerifiedArchiveJsonContext : JsonSerializerContext;

/// <summary>Accepts only known pinned file profiles or verified archive receipts.</summary>
internal static class OfflineModelValidation
{
    internal const string ReceiptFileName = ".opencap-verified.json";
    private readonly record struct ModelFile(string Name, long Size, string Sha256);
    private readonly record struct ModelProfile(
        OfflineModelKind Kind,
        string ModelId,
        bool HasNativePunctuation,
        ModelFile Primary,
        ModelFile Tokens,
        ModelFile? Secondary = null);

    private static readonly ModelProfile[] Profiles =
    [
        new(OfflineModelKind.SenseVoice, "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-int8-2024-07-17", true,
            new("model.int8.onnx", 239_233_841, "c71f0ce00bec95b07744e116345e33d8cbbe08cef896382cf907bf4b51a2cd51"),
            new("tokens.txt", 315_894, "f449eb28dc567533d7fa59be34e2abca8784f771850c78a47fb731a31429a1dc")),
        new(OfflineModelKind.ParaformerSmall, "sherpa-onnx-paraformer-zh-small-2024-03-09", false,
            new("model.int8.onnx", 81_828_675, "3ef6c19369b912f7caf3cef8e545c5ccd1a33d9d7ec792a46668dc41c4b229ec"),
            new("tokens.txt", 75_352, "4b2d964e18b9cf139b473003b6698fb2ed9a2a5ec55b93daa677b28f578897aa")),
        new(OfflineModelKind.ParaformerLarge, "sherpa-onnx-paraformer-zh-2024-03-09", false,
            new("model.int8.onnx", 227_330_205, "90bc03034ae1bef9575f8cc798cd1519c8be8aa9e8b458a033e32017ff4d584c"),
            new("tokens.txt", 75_354, "6c0e3b35cece259829e6cb5b8d90d13db88f61ea3a2953d11898e4b2bfd7a2e2")),
        new(OfflineModelKind.SenseVoiceFp32, "sherpa-onnx-sense-voice-zh-en-ja-ko-yue-fp32", true,
            new("model.onnx", 937_617_178, "977016bd9c79f9eb343430b5cc305e07ab64d5212dff41b0dcfa1694bee9a8cb"),
            new("tokens.txt", 315_894, "f449eb28dc567533d7fa59be34e2abca8784f771850c78a47fb731a31429a1dc")),
        new(OfflineModelKind.ParaformerLargeFp32, "sherpa-onnx-paraformer-zh-fp32", false,
            new("model.onnx", 822_641_426, "ed302fb061dcb65655b5240f5f8cd18d6d6c2f5c2b5cb63184d413d728bc1ec4"),
            new("tokens.txt", 75_354, "6c0e3b35cece259829e6cb5b8d90d13db88f61ea3a2953d11898e4b2bfd7a2e2")),
        new(OfflineModelKind.FireRedAsrLarge, "sherpa-onnx-fire-red-asr-large-zh_en-2025-02-16", false,
            new("encoder.int8.onnx", 1_293_430_814, "e60cfef737a0ea324846a64eca8b9dae35898f353f4e34b62ad7e536e2d86add"),
            new("tokens.txt", 71_448, "6907215aeb034f6926b26bf8abfd650f756781622480a2342ec1f29b2072cafe"),
            new("decoder.int8.onnx", 445_469_383, "c08b9d0297ed17ad84087085e27a4adedcc4e8b3ef14770369f1665681cc507d"))
    ];

    private static readonly ModelFile Vad = new("silero_vad.onnx", 643_854, "9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6");
    public static string VadSha256 => Vad.Sha256;

    public static OfflineModelIdentity Describe(OfflineModelKind kind)
    {
        foreach (ModelProfile profile in Profiles)
            if (profile.Kind == kind) return new(profile.ModelId, profile.Primary.Sha256, profile.HasNativePunctuation, profile.Tokens.Sha256);
        return kind switch
        {
            OfflineModelKind.FireRedAsr2 => new("sherpa-onnx-fire-red-asr2-zh_en-int8-2026-02-26", "", false, ""),
            OfflineModelKind.FireRedAsr2Ctc => new("sherpa-onnx-fire-red-asr2-ctc-zh_en-int8-2026-02-25", "", false, ""),
            OfflineModelKind.FunAsrNano => new("sherpa-onnx-funasr-nano-int8-2025-12-30", "", true, ""),
            OfflineModelKind.Qwen3Asr => new("sherpa-onnx-qwen3-asr-0.6B-int8-2026-03-25", "", true, ""),
            OfflineModelKind.WhisperTurbo => new("sherpa-onnx-whisper-turbo", "", true, ""),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
    }

    public static OfflineModelIdentity Inspect(string directory, OfflineModelKind kind, CancellationToken cancellationToken = default)
    {
        if (TryReadReceipt(directory, cancellationToken) is { } receipt && receipt.Kind == kind)
            return new(receipt.ModelId, receipt.PrimaryWeightSha256, receipt.HasNativePunctuation, receipt.TokensSha256);
        return Describe(kind);
    }

    public static OfflineModelKind Verify(string directory, bool includeVad, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        cancellationToken.ThrowIfCancellationRequested();
        if (TryReadReceipt(directory, cancellationToken) is { } receipt)
        {
            VerifyArchiveReceipt(directory, receipt, cancellationToken);
            if (includeVad) VerifyAnyVad(directory, cancellationToken);
            return receipt.Kind;
        }

        ModelProfile? profile = MatchPinnedProfile(directory);
        if (profile is null) throw InvalidModel("model.int8.onnx");
        VerifyFile(directory, profile.Value.Primary, cancellationToken);
        if (profile.Value.Secondary is { } secondary) VerifyFile(directory, secondary, cancellationToken);
        VerifyFile(directory, profile.Value.Tokens, cancellationToken);
        if (includeVad) VerifyAnyVad(directory, cancellationToken);
        return profile.Value.Kind;
    }

    private static void VerifyAnyVad(string directory, CancellationToken cancellationToken)
    {
        string localSilero = Path.Combine(directory, Vad.Name);
        if (File.Exists(localSilero))
        {
            VerifyFile(directory, Vad, cancellationToken);
            return;
        }

        string? tenVad = AuxiliaryModelCatalog.FindTenVadPath(directory);
        if (!string.IsNullOrEmpty(tenVad) && File.Exists(tenVad))
        {
            AuxiliaryModelCatalog.VerifyKnownTenVadIfPinned(tenVad, cancellationToken);
            return;
        }

        string? sharedSilero = AuxiliaryModelCatalog.FindSileroVadPath(directory);
        if (!string.IsNullOrEmpty(sharedSilero) && File.Exists(sharedSilero))
        {
            if (string.Equals(Path.GetFileName(sharedSilero), Vad.Name, StringComparison.OrdinalIgnoreCase))
            {
                using ReadOnlyMediaSession session = ReadOnlyMediaFile.OpenSession(sharedSilero);
                VerifyOpened(session, Vad, cancellationToken);
            }
            return;
        }

        throw InvalidModel(Vad.Name);
    }

    private static ModelProfile? MatchPinnedProfile(string directory)
    {
        foreach (string candidateFile in new[] { "encoder.int8.onnx", "model.onnx", "model.int8.onnx" })
        {
            string full = Path.Combine(directory, candidateFile);
            if (!File.Exists(full)) continue;
            using ReadOnlyMediaSession session = ReadOnlyMediaFile.OpenSession(full);
            foreach (ModelProfile candidate in Profiles)
            {
                if (string.Equals(candidate.Primary.Name, candidateFile, StringComparison.OrdinalIgnoreCase)
                    && session.Stream.Length == candidate.Primary.Size)
                    return candidate;
            }
        }
        return null;
    }

    internal static VerifiedArchiveReceipt? TryReadReceipt(string directory, CancellationToken cancellationToken)
    {
        string receiptPath = Path.Combine(directory, ReceiptFileName);
        if (!File.Exists(receiptPath)) return null;
        using ReadOnlyMediaSession session = ReadOnlyMediaFile.OpenSession(receiptPath);
        if (session.Stream.Length is <= 0 or > 4 * 1024 * 1024) throw InvalidModel(ReceiptFileName);
        byte[] bytes = new byte[checked((int)session.Stream.Length)];
        session.Stream.ReadExactly(bytes);
        cancellationToken.ThrowIfCancellationRequested();
        session.VerifyUnchanged();
        return JsonSerializer.Deserialize(bytes, VerifiedArchiveJsonContext.Default.VerifiedArchiveReceipt)
            ?? throw InvalidModel(ReceiptFileName);
    }

    private static void VerifyArchiveReceipt(string directory, VerifiedArchiveReceipt receipt, CancellationToken cancellationToken)
    {
        VerifyFile(directory, new ModelFile(receipt.PrimaryWeightFile, receipt.PrimaryWeightSize, receipt.PrimaryWeightSha256), cancellationToken);
        if (!string.IsNullOrEmpty(receipt.TokensFile))
            VerifyFile(directory, new ModelFile(receipt.TokensFile, receipt.TokensSize, receipt.TokensSha256), cancellationToken);
        foreach (VerifiedArchiveExtraFile extra in receipt.ExtraFiles)
        {
            string safe = extra.RelativePath.Replace('/', Path.DirectorySeparatorChar);
            if (Path.IsPathRooted(safe) || safe.Contains("..", StringComparison.Ordinal))
                throw InvalidModel(extra.RelativePath);
            VerifyFile(directory, new ModelFile(safe, extra.Size, extra.Sha256), cancellationToken);
        }
    }

    private static void VerifyFile(string directory, ModelFile expected, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string path = Path.Combine(directory, expected.Name);
        using ReadOnlyMediaSession source = ReadOnlyMediaFile.OpenSession(path);
        VerifyOpened(source, expected, cancellationToken);
    }

    internal static void VerifyOpened(ReadOnlyMediaSession source, string expectedName, long expectedSize, string expectedSha256, CancellationToken cancellationToken)
        => VerifyOpened(source, new ModelFile(expectedName, expectedSize, expectedSha256), cancellationToken);

    private static void VerifyOpened(ReadOnlyMediaSession source, ModelFile expected, CancellationToken cancellationToken)
    {
        if (source.Stream.Length != expected.Size) throw InvalidModel(expected.Name);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[128 * 1024];
        int read;
        while ((read = source.Stream.Read(buffer)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(buffer.AsSpan(0, read));
        }
        cancellationToken.ThrowIfCancellationRequested();
        source.VerifyUnchanged();
        if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(expected.Sha256)))
            throw InvalidModel(expected.Name);
    }

    private static InvalidDataException InvalidModel(string name)
        => new($"模型文件 {name} 与当前支持的离线模型不一致或已损坏。");
}
