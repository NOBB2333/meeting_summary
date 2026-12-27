using System.Diagnostics;
using System.Security.Cryptography;
using OpenCap.Core.Simple;
using OpenCap.Storage.Meetings;

namespace OpenCap.Speech;

public enum AuxiliaryModelKind
{
    TenVad,
    GtcrnDenoiser,
    DpdfnetDenoiser
}

public sealed record AuxiliaryModelDescriptor(
    AuxiliaryModelKind Kind,
    string DisplayName,
    string FileName,
    string SubDirectory,
    long SizeBytes,
    string Sha256,
    string Url,
    string Description);

public sealed record InstalledAuxiliaryModel(
    AuxiliaryModelKind Kind,
    string DisplayName,
    string FilePath,
    long SizeBytes,
    string Sha256);

/// <summary>
/// Discovery and SHA-256 verified installation for lightweight auxiliary models:
/// TEN-VAD (0.3 MB), GTCRN real-time neural speech denoiser (0.5 MB), and DPDFNet neural denoiser (9.8 MB).
/// </summary>
public static class AuxiliaryModelCatalog
{
    public const string TenVadFileName = "ten-vad.onnx";
    public const string TenVadInt8FileName = "ten-vad.int8.onnx";
    public const string TenVadSha256 = "718cb7eef47e3cf5ddbe7e967a7503f46b8b469c0706872f494dfa921b486206";
    public const long TenVadSizeBytes = 332_211;

    public const string GtcrnFileName = "gtcrn_simple.onnx";
    public const string GtcrnSha256 = "e77603ac0c23dac3227dd2d7135b3a585cbee2679048aecfa886657d3ae1b534";
    public const long GtcrnSizeBytes = 535_638;

    public const string DpdfnetFileName = "dpdfnet2.onnx";
    public const string DpdfnetSha256 = "ce35d6025fc71df0ef10d1540e1b7916837bbfe5f6896deb744508d2cad487a9";
    public const long DpdfnetSizeBytes = 10_249_356;

    private static readonly AuxiliaryModelDescriptor[] Descriptors =
    [
        new(
            AuxiliaryModelKind.TenVad,
            "TEN-VAD 会议语音检测 (0.3 MB)",
            TenVadFileName,
            "vad",
            TenVadSizeBytes,
            TenVadSha256,
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/ten-vad.onnx",
            "16 ms 低延迟抗噪语音活动检测，比 Silero VAD 更准确捕捉句首与会议短停顿。"),
        new(
            AuxiliaryModelKind.GtcrnDenoiser,
            "GTCRN 实时神经降噪 (0.5 MB)",
            GtcrnFileName,
            "denoiser",
            GtcrnSizeBytes,
            GtcrnSha256,
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/speech-enhancement-models/gtcrn_simple.onnx",
            "超轻量级 16 kHz 流式神经降噪，适合录制期间 CPU 实时消除键盘与环境稳态噪声。"),
        new(
            AuxiliaryModelKind.DpdfnetDenoiser,
            "DPDFNet 高质量神经降噪 (9.8 MB)",
            DpdfnetFileName,
            "denoiser",
            DpdfnetSizeBytes,
            DpdfnetSha256,
            "https://github.com/k2-fsa/sherpa-onnx/releases/download/speech-enhancement-models/dpdfnet2.onnx",
            "高精度双路径神经语音增强模型（带衰减上限控制），适合复杂噪声会议与离线精转。")
    ];

    public static IReadOnlyList<AuxiliaryModelDescriptor> GetAllDescriptors() => Descriptors;

    public static AuxiliaryModelDescriptor Describe(AuxiliaryModelKind kind)
        => Descriptors.FirstOrDefault(d => d.Kind == kind)
            ?? throw new ArgumentOutOfRangeException(nameof(kind));

    public static IReadOnlyList<InstalledAuxiliaryModel> FindKnownLocations(string? extraRoot = null)
    {
        var roots = BuildSearchRoots(extraRoot);
        var found = new List<InstalledAuxiliaryModel>();
        var seen = new HashSet<AuxiliaryModelKind>();

        foreach (AuxiliaryModelDescriptor desc in Descriptors)
        {
            if (seen.Contains(desc.Kind)) continue;
            string? path = FindAuxiliaryFile(desc, roots);
            if (path is null) continue;
            seen.Add(desc.Kind);
            var info = new FileInfo(path);
            found.Add(new InstalledAuxiliaryModel(desc.Kind, desc.DisplayName, path, info.Length, desc.Sha256));
        }

        return found;
    }

    public static string? FindTenVadPath(string? hintDirectory = null)
    {
        var roots = BuildSearchRoots(hintDirectory);
        string[] names = [TenVadFileName, TenVadInt8FileName];
        foreach (string root in roots)
        {
            foreach (string name in names)
            {
                string direct = Path.Combine(root, name);
                if (File.Exists(direct)) return Path.GetFullPath(direct);
                string sub = Path.Combine(root, "vad", name);
                if (File.Exists(sub)) return Path.GetFullPath(sub);
            }
        }
        return null;
    }

    public static string? FindSileroVadPath(string? hintDirectory = null)
    {
        var roots = BuildSearchRoots(hintDirectory);
        string[] names = ["silero_vad.onnx", "silero_vad_v5.onnx"];
        foreach (string root in roots)
        {
            foreach (string name in names)
            {
                string direct = Path.Combine(root, name);
                if (File.Exists(direct)) return Path.GetFullPath(direct);
                string sub = Path.Combine(root, "vad", name);
                if (File.Exists(sub)) return Path.GetFullPath(sub);
            }
        }
        return null;
    }

    public static string? FindDenoiserPath(AuxiliaryModelKind kind, string? hintDirectory = null)
    {
        if (kind is not (AuxiliaryModelKind.GtcrnDenoiser or AuxiliaryModelKind.DpdfnetDenoiser))
            throw new ArgumentOutOfRangeException(nameof(kind));

        var roots = BuildSearchRoots(hintDirectory);
        string[] names = kind == AuxiliaryModelKind.GtcrnDenoiser
            ? [GtcrnFileName]
            : [DpdfnetFileName, "dpdfnet_baseline_int8.onnx", "dpdfnet_baseline.onnx"];

        foreach (string root in roots)
        {
            foreach (string name in names)
            {
                string sub = Path.Combine(root, "denoiser", name);
                if (File.Exists(sub)) return Path.GetFullPath(sub);
                string direct = Path.Combine(root, name);
                if (File.Exists(direct)) return Path.GetFullPath(direct);
            }
        }
        return null;
    }

    /// <summary>
    /// Downloads and SHA-256 verifies an auxiliary model atomically into <c>&lt;root&gt;/&lt;subdir&gt;/&lt;file&gt;</c>.
    /// Existing verified files are preserved without overwriting.
    /// </summary>
    public static async Task<(InstalledAuxiliaryModel Model, string? Warning)> InstallAsync(
        AuxiliaryModelKind kind,
        string root,
        IProgress<ModelInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        AuxiliaryModelDescriptor desc = Describe(kind);
        string fullRoot = Path.GetFullPath(root);
        string targetDir = Path.Combine(fullRoot, desc.SubDirectory);
        Directory.CreateDirectory(targetDir);
        string targetPath = Path.Combine(targetDir, desc.FileName);

        if (File.Exists(targetPath))
        {
            if ((File.GetAttributes(targetPath) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("已有模型文件是符号链接，不能自动使用。");
            await Task.Run(() => VerifyFile(targetPath, desc.SizeBytes, desc.Sha256, cancellationToken), cancellationToken)
                .ConfigureAwait(false);
            return (new InstalledAuxiliaryModel(desc.Kind, desc.DisplayName, targetPath, desc.SizeBytes, desc.Sha256),
                "已有辅助模型校验通过，未覆盖。");
        }

        string tempPath = Path.Combine(targetDir, $".{desc.FileName}.{Guid.NewGuid():N}.tmp");
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            using HttpResponseMessage response = await InstalledOnlineModelCatalog.GetWithHttpsRedirectsAsync(
                client, new Uri(desc.Url), cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new IOException($"辅助模型下载返回 HTTP {(int)response.StatusCode}。");
            if (response.Content.Headers.ContentLength is { } declared && declared != desc.SizeBytes)
                throw new InvalidDataException($"辅助模型 {desc.FileName} 的大小与固定版本不符。");

            await using (Stream input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                byte[] buffer = new byte[64 * 1024];
                long count = 0;
                var lastReport = Stopwatch.StartNew();
                int read;
                while ((read = await InstalledOnlineModelCatalog.ReadWithTimeoutAsync(input, buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    count = checked(count + read);
                    if (count > desc.SizeBytes)
                        throw new InvalidDataException($"辅助模型 {desc.FileName} 超过预期大小。");
                    hash.AppendData(buffer.AsSpan(0, read));
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    if (lastReport.ElapsedMilliseconds >= 150)
                    {
                        progress?.Report(new ModelInstallProgress(desc.FileName, count, desc.SizeBytes));
                        lastReport.Restart();
                    }
                }

                if (count != desc.SizeBytes
                    || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(desc.Sha256)))
                    throw new InvalidDataException($"辅助模型 {desc.FileName} 校验失败。");

                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
                progress?.Report(new ModelInstallProgress(desc.FileName, count, desc.SizeBytes));
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(tempPath, targetPath, overwrite: false);
            return (new InstalledAuxiliaryModel(desc.Kind, desc.DisplayName, targetPath, desc.SizeBytes, desc.Sha256), null);
        }
        catch (Exception error)
        {
            bool removed = TryDeleteFile(tempPath);
            throw new ModelInstallationInterruptedException(
                $"辅助模型 {desc.DisplayName} 安装未完成。",
                removed ? null : tempPath,
                error is OperationCanceledException,
                error);
        }
    }

    public static void VerifyKnownTenVadIfPinned(string path, CancellationToken cancellationToken = default)
    {
        string fileName = Path.GetFileName(path);
        if (string.Equals(fileName, TenVadFileName, StringComparison.OrdinalIgnoreCase))
            VerifyFile(path, TenVadSizeBytes, TenVadSha256, cancellationToken);
        else if (string.Equals(fileName, TenVadInt8FileName, StringComparison.OrdinalIgnoreCase))
            VerifyFile(path, 129_534, "880c072f188efa169ea028b2159d1b3a438e153d080b87eac31b74ecad511e61", cancellationToken);
    }

    /// <summary>
    /// Scans all installed ASR, speaker, punctuation, VAD, and neural denoiser models off the UI thread.
    /// </summary>
    public static ModelCatalogSnapshot BuildCatalogSnapshot(string? extraRoot = null)
    {
        IReadOnlyList<InstalledOfflineModel> offline = InstalledOfflineModelCatalog.FindKnownLocations(requireVad: false);
        IReadOnlyList<InstalledOnlineModel> online = InstalledOnlineModelCatalog.FindKnownLocations();
        IReadOnlyList<InstalledSpeakerModels> speakers = OfflineSpeakerAnalyzer.FindKnownLocations();
        IReadOnlyList<InstalledPunctuationModel> punct = OfflinePunctuation.FindKnownLocations();
        IReadOnlyList<InstalledAuxiliaryModel> aux = FindKnownLocations(extraRoot);

        int denoisers = aux.Count(a => a.Kind is AuxiliaryModelKind.GtcrnDenoiser or AuxiliaryModelKind.DpdfnetDenoiser);
        int vads = (FindTenVadPath(extraRoot) is not null ? 1 : 0) + (FindSileroVadPath(extraRoot) is not null ? 1 : 0);

        string recOffline = offline.FirstOrDefault()?.DisplayName.Split('·')[0].Trim() ?? "未安装";
        string recOnline = online.FirstOrDefault()?.DisplayName.Split('·')[0].Trim() ?? "未安装";

        return new ModelCatalogSnapshot(
            OfflineCount: offline.Count,
            OnlineCount: online.Count,
            SpeakerCount: speakers.Count,
            PunctuationCount: punct.Count,
            DenoiserCount: denoisers,
            VadCount: vads,
            RecommendedOfflineName: recOffline,
            RecommendedOnlineName: recOnline,
            RefreshedAt: DateTimeOffset.UtcNow);
    }

    private static string? FindAuxiliaryFile(AuxiliaryModelDescriptor desc, List<string> roots)
    {
        return desc.Kind switch
        {
            AuxiliaryModelKind.TenVad => FindFirstExisting(roots, desc.SubDirectory, [TenVadFileName, TenVadInt8FileName]),
            AuxiliaryModelKind.GtcrnDenoiser => FindFirstExisting(roots, desc.SubDirectory, [GtcrnFileName]),
            AuxiliaryModelKind.DpdfnetDenoiser => FindFirstExisting(roots, desc.SubDirectory, [DpdfnetFileName, "dpdfnet_baseline_int8.onnx", "dpdfnet_baseline.onnx"]),
            _ => null
        };
    }

    private static string? FindFirstExisting(List<string> roots, string subDir, string[] fileNames)
    {
        foreach (string root in roots)
        {
            foreach (string name in fileNames)
            {
                try
                {
                    string sub = Path.Combine(root, subDir, name);
                    if (File.Exists(sub)) return Path.GetFullPath(sub);
                    string direct = Path.Combine(root, name);
                    if (File.Exists(direct)) return Path.GetFullPath(direct);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
            }
        }
        return null;
    }

    private static List<string> BuildSearchRoots(string? hintDirectory)
    {
        var roots = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        void AddRoot(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            try
            {
                string full = Path.GetFullPath(candidate);
                if (seen.Add(full)) roots.Add(full);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }

        if (!string.IsNullOrWhiteSpace(hintDirectory))
        {
            AddRoot(hintDirectory);
            AddRoot(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(hintDirectory))));
        }

        var labeled = new List<(string Path, string Label)>();
        InstalledOnlineModelCatalog.AddCurrentAndDevelopmentRoots(labeled);
        foreach ((string path, _) in labeled) AddRoot(path);

        string? envDir = Environment.GetEnvironmentVariable("OPENCAP_MODEL_DIR");
        AddRoot(envDir);

        if (OperatingSystem.IsMacOS())
        {
            string support = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(support))
            {
                AddRoot(Path.Combine(support, "org.OpenCap.OpenCap-Dev", "models"));
                AddRoot(Path.Combine(support, "org.OpenCap.OpenCap", "models"));
            }
        }

        return roots;
    }

    private static void VerifyFile(string path, long expectedSize, string expectedSha256, CancellationToken cancellationToken)
    {
        using ReadOnlyMediaSession session = ReadOnlyMediaFile.OpenSession(path);
        OfflineModelValidation.VerifyOpened(session, Path.GetFileName(path), expectedSize, expectedSha256, cancellationToken);
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
        catch { return false; }
    }
}
