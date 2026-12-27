using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using OpenCap.Storage.Meetings;

namespace OpenCap.Speech;

internal sealed record VerifiedModelFile(string Name, long Size, string Hash, string Url);
internal sealed record VerifiedModelArchive(string Url, long Size, string Hash, string[] PrimaryCandidates, VerifiedModelFile? Vad = null);

/// <summary>Downloads pinned files or verified archives to an isolated directory and never replaces an installation.</summary>
internal static class VerifiedModelInstaller
{
    public static async Task<string?> InstallAsync(string root, string name, IReadOnlyList<VerifiedModelFile> files,
        Action<string, CancellationToken> verify, IProgress<ModelInstallProgress>? progress, CancellationToken cancellationToken)
    {
        string target = Path.Combine(Path.GetFullPath(root), name);
        if (Directory.Exists(target))
        {
            if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0) throw new IOException("已有模型目录是符号链接，不能自动使用。");
            await Task.Run(() => verify(target, cancellationToken), cancellationToken).ConfigureAwait(false);
            return "已有模型校验通过，未覆盖。";
        }
        using ModelInstallTransaction transaction = ModelInstallTransaction.Create(root, name);
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            long total = files.Sum(file => file.Size), downloaded = 0;
            foreach (VerifiedModelFile file in files)
            {
                await DownloadVerifiedFileAsync(client, transaction, file, downloaded, total, progress, cancellationToken).ConfigureAwait(false);
                downloaded += file.Size;
            }
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Run(() => verify(transaction.StagingPath, cancellationToken), cancellationToken).ConfigureAwait(false);
            return transaction.Publish();
        }
        catch (Exception error)
        {
            bool removed = transaction.TryCleanup();
            throw new ModelInstallationInterruptedException("模型安装未完成。", removed ? null : transaction.StagingPath,
                error is OperationCanceledException, error);
        }
    }

    public static async Task<string?> InstallArchiveAsync(string root, string name, OfflineModelKind kind, string modelId,
        bool hasNativePunctuation, VerifiedModelArchive archive, Action<string, CancellationToken> verify,
        IProgress<ModelInstallProgress>? progress, CancellationToken cancellationToken)
    {
        string target = Path.Combine(Path.GetFullPath(root), name);
        if (Directory.Exists(target))
        {
            if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0) throw new IOException("已有模型目录是符号链接，不能自动使用。");
            await Task.Run(() => verify(target, cancellationToken), cancellationToken).ConfigureAwait(false);
            return "已有模型校验通过，未覆盖。";
        }
        using ModelInstallTransaction transaction = ModelInstallTransaction.Create(root, name);
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            long total = archive.Size + (archive.Vad?.Size ?? 0);
            const string archiveFileName = ".archive.tar.bz2";
            string actualArchiveSha256 = await DownloadVerifiedFileAsync(client, transaction,
                new VerifiedModelFile(archiveFileName, archive.Size, archive.Hash, archive.Url),
                0, total, progress, cancellationToken).ConfigureAwait(false);
            if (archive.Vad is { } vad)
            {
                _ = await DownloadVerifiedFileAsync(client, transaction, vad, archive.Size, total, progress, cancellationToken).ConfigureAwait(false);
            }

            string archivePath = Path.Combine(transaction.StagingPath, archiveFileName);
            await ExtractTarBz2Async(archivePath, transaction.StagingPath, cancellationToken).ConfigureAwait(false);
            File.Delete(archivePath);
            FlattenSingleWrapperDirectory(transaction.StagingPath, archive.PrimaryCandidates);
            await WriteArchiveReceiptAsync(transaction.StagingPath, kind, modelId, hasNativePunctuation, actualArchiveSha256, archive.PrimaryCandidates, cancellationToken).ConfigureAwait(false);
            await Task.Run(() => verify(transaction.StagingPath, cancellationToken), cancellationToken).ConfigureAwait(false);
            return transaction.Publish();
        }
        catch (Exception error)
        {
            bool removed = transaction.TryCleanup();
            throw new ModelInstallationInterruptedException("模型安装未完成。", removed ? null : transaction.StagingPath,
                error is OperationCanceledException, error);
        }
    }

    private static async Task<string> DownloadVerifiedFileAsync(HttpClient client, ModelInstallTransaction transaction, VerifiedModelFile file,
        long downloadedOffset, long totalBytes, IProgress<ModelInstallProgress>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[]? expectedHash = null;
        if (!string.IsNullOrEmpty(file.Hash))
        {
            if (file.Hash.Length != 64)
                throw new InvalidDataException($"模型文件 {file.Name} 的预期 SHA-256 长度无效（{file.Hash.Length} 字符）。");
            expectedHash = Convert.FromHexString(file.Hash);
        }

        using HttpResponseMessage response = await InstalledOnlineModelCatalog.GetWithHttpsRedirectsAsync(client,
            new Uri(file.Url), cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new IOException($"模型下载返回 HTTP {(int)response.StatusCode}。");
        if (response.Content.Headers.ContentLength is { } declared && declared != file.Size)
            throw new InvalidDataException($"模型文件 {file.Name} 的大小与固定版本不符。");
        await using Stream input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using FileStream output = transaction.CreateFile(file.Name);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[128 * 1024];
        long count = 0;
        var lastReport = Stopwatch.StartNew();
        int read;
        while ((read = await InstalledOnlineModelCatalog.ReadWithTimeoutAsync(input, buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            count = checked(count + read);
            if (count > file.Size) throw new InvalidDataException($"模型文件 {file.Name} 超过预期大小。");
            hash.AppendData(buffer.AsSpan(0, read));
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            if (lastReport.ElapsedMilliseconds >= 200)
            {
                progress?.Report(new ModelInstallProgress(file.Name, downloadedOffset + count, totalBytes));
                lastReport.Restart();
            }
        }
        byte[] actualHash = hash.GetHashAndReset();
        if (count != file.Size || (expectedHash is not null && !CryptographicOperations.FixedTimeEquals(actualHash, expectedHash)))
            throw new InvalidDataException($"模型文件 {file.Name} 校验失败。");
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        output.Flush(flushToDisk: true);
        progress?.Report(new ModelInstallProgress(file.Name, downloadedOffset + count, totalBytes));
        return Convert.ToHexStringLower(actualHash);
    }

    private static async Task ExtractTarBz2Async(string archivePath, string destination, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo("tar")
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-xjf");
        psi.ArgumentList.Add(archivePath);
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(destination);
        using var process = Process.Start(psi) ?? throw new IOException("无法启动系统 tar 工具解压模型包。");
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            string err = await process.StandardError.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            throw new IOException("解压模型压缩包失败：" + err.Trim());
        }
    }

    private static void FlattenSingleWrapperDirectory(string root, string[] primaryCandidates)
    {
        if (primaryCandidates.Any(c => File.Exists(Path.Combine(root, c)))) return;
        string[] subdirs = Directory.GetDirectories(root);
        if (subdirs.Length != 1) return;
        string inner = subdirs[0];
        if ((File.GetAttributes(inner) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("压缩包包含不允许的符号链接目录。");
        foreach (string entry in Directory.EnumerateFileSystemEntries(inner))
        {
            if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("压缩包包含不允许的符号链接文件。");
            string dest = Path.Combine(root, Path.GetFileName(entry));
            if (Directory.Exists(entry)) Directory.Move(entry, dest);
            else File.Move(entry, dest);
        }
        Directory.Delete(inner, false);
    }

    private static async Task WriteArchiveReceiptAsync(string root, OfflineModelKind kind, string modelId, bool hasNativePunctuation,
        string archiveSha256, string[] primaryCandidates, CancellationToken cancellationToken)
    {
        string primary = primaryCandidates.FirstOrDefault(c => File.Exists(Path.Combine(root, c)))
            ?? throw new InvalidDataException("解压后的模型缺少主权重文件。");
        var extras = new List<VerifiedArchiveExtraFile>();
        string tokensFile = File.Exists(Path.Combine(root, "tokens.txt"))
            ? "tokens.txt"
            : File.Exists(Path.Combine(root, "turbo-tokens.txt")) ? "turbo-tokens.txt" : "";
        (long primarySize, string primarySha) = await HashFileAsync(Path.Combine(root, primary), cancellationToken).ConfigureAwait(false);
        (long tokensSize, string tokensSha) = tokensFile.Length > 0
            ? await HashFileAsync(Path.Combine(root, tokensFile), cancellationToken).ConfigureAwait(false)
            : (0L, "");

        foreach (string full in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("模型包含符号链接：" + full);
            string rel = Path.GetRelativePath(root, full).Replace('\\', '/');
            if (rel == primary || rel == tokensFile || rel == "silero_vad.onnx" || rel == OfflineModelValidation.ReceiptFileName)
                continue;
            if (rel.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
                || rel.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
            {
                (long size, string sha) = await HashFileAsync(full, cancellationToken).ConfigureAwait(false);
                extras.Add(new VerifiedArchiveExtraFile(rel, size, sha));
            }
        }

        var receipt = new VerifiedArchiveReceipt(kind, modelId, hasNativePunctuation, archiveSha256,
            primary, primarySha, primarySize, tokensFile, tokensSha, tokensSize, extras.ToArray());
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(receipt, VerifiedArchiveJsonContext.Default.VerifiedArchiveReceipt);
        await File.WriteAllBytesAsync(Path.Combine(root, OfflineModelValidation.ReceiptFileName), json, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<(long Size, string Sha256)> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[128 * 1024];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            hash.AppendData(buffer.AsSpan(0, read));
        return (stream.Length, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }
}
