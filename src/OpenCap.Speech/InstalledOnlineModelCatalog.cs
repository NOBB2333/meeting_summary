using System.Security.Cryptography;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using OpenCap.Core;
using OpenCap.Core.Meetings;
using OpenCap.Core.Simple;
using OpenCap.Storage.Meetings;

namespace OpenCap.Speech;

public enum OnlineModelKind { Light, Standard, Enhanced }
public sealed record InstalledOnlineModel(string DisplayName, string Directory, OnlineModelKind Kind);
public sealed record OnlineModelIdentity(string ModelId, string EncoderSha256, string Encoder, string Decoder, string Joiner, string Tokens,
    string TokensSha256, string DecoderSha256 = "", string JoinerSha256 = "");
public sealed record ModelInstallProgress(string FileName, long DownloadedBytes, long TotalBytes);
public sealed record ModelInstallResult(InstalledOnlineModel Model, string? Warning);
public sealed class ModelInstallationInterruptedException(string message, string? stagingPath, bool cancelled, Exception innerException)
    : IOException(message, innerException)
{
    public string? StagingPath { get; } = stagingPath;
    public bool Cancelled { get; } = cancelled;
}

/// <summary>Finds existing 3.x streaming models; exact files are verified before use.</summary>
public static class InstalledOnlineModelCatalog
{
    public static string DefaultInstallRoot
    {
        get
        {
            return Path.Combine(AppIdentity.DataDirectory, "models");
        }
    }

    private readonly record struct ModelFile(string Name, long Size, string Hash);
    private sealed record Profile(OnlineModelKind Kind, string Id, string Label, string Repository, string Revision,
        ModelFile Encoder, ModelFile Decoder, ModelFile Joiner, ModelFile Tokens);
    private static readonly Profile[] Profiles =
    [
        new(OnlineModelKind.Light, "sherpa-onnx-streaming-zipformer-zh-14M-2023-02-23", "实时中文轻量",
            "csukuangfj/sherpa-onnx-streaming-zipformer-zh-14M-2023-02-23", "204ad334e2e683fd295359930cc16fc0432a23ac",
            new("encoder-epoch-99-avg-1.int8.onnx", 21621684, "1c556ea57cec304e55ec4b72e52c1cc098bb01476ed7d90f3de939fe126487b1"),
            new("decoder-epoch-99-avg-1.onnx", 7509745, "5ee0f03a2768ff1d5c83ef3a493243c7935d316cd41280037b14783a3467cc78"),
            new("joiner-epoch-99-avg-1.int8.onnx", 1795562, "a7cf9d82757bdcf786059454495a9ca95e4bd7347f72473fc08d794475c36169"),
            new("tokens.txt", 48697, "8b294db9045d6e5f94647f4c1eec1af4da143a75053c399611444b378ff966ac")),
        new(OnlineModelKind.Standard, "sherpa-onnx-streaming-zipformer-multi-zh-hans-2023-12-12", "实时中文标准",
            "k2-fsa/sherpa-onnx-streaming-zipformer-multi-zh-hans-2023-12-12", "ac54a23c9d106dfbd178be831329fabe261bac58",
            new("encoder-epoch-20-avg-1-chunk-16-left-128.int8.onnx", 70109350, "1870fad66d2d7b0d9ea8045859ddd32621d505d363b3242a9de13183809751cb"),
            new("decoder-epoch-20-avg-1-chunk-16-left-128.onnx", 5165083, "67d37eedeb20aca87ea41682849649c174601b45e3dbdf16c2170de7f3b4b89d"),
            new("joiner-epoch-20-avg-1-chunk-16-left-128.int8.onnx", 1033416, "7c00afc5450290d0e0df2bda461a20c6891110b9f111291396ed57559db8b4e9"),
            new("tokens.txt", 18626, "6722bd1585f46f84456b29c3550a343a3cc375b971645773c02ed8e0b4e2405c")),
        new(OnlineModelKind.Enhanced, "sherpa-onnx-streaming-zipformer-zh-int8-2025-06-30", "实时中文增强",
            "csukuangfj/sherpa-onnx-streaming-zipformer-zh-int8-2025-06-30", "ad658fa0201659a09ea3c176129a191c77ecae8f",
            new("encoder.int8.onnx", 161141793, "5ac51e27981bb4dab01bb9be4958453ba50c3b61c063ddda0eab23fd3671aa4f"),
            new("decoder.onnx", 5165083, "06522ad63cec0fdf6809f4e1db9bb4f7d710c34582e3b35db62ac60eccafac7e"),
            new("joiner.int8.onnx", 1033416, "b34584dc6f561089e1d747fedebb3765f2caa72c927ef54d7ca55e5ae40a814b"),
            new("tokens.txt", 20628, "6193c7ea1c96d0d9a1e9652789b40d13a8a913b434a5451e93158f5a09fd6652"))
    ];

    public static IReadOnlyList<InstalledOnlineModel> FindKnownLocations()
    {
        var roots = new List<(string Path, string Label)>();
        AddCurrentAndDevelopmentRoots(roots);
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
        var found = new List<InstalledOnlineModel>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach ((string root, string label) in roots)
            foreach (Profile profile in Profiles)
            {
                try
                {
                    string directory = Path.GetFullPath(Path.Combine(root, profile.Id));
                    if (!seen.Add(directory) || !File.Exists(Path.Combine(directory, profile.Encoder.Name))
                        || !File.Exists(Path.Combine(directory, profile.Decoder.Name))
                        || !File.Exists(Path.Combine(directory, profile.Joiner.Name))
                        || !File.Exists(Path.Combine(directory, profile.Tokens.Name))) continue;
                    found.Add(new InstalledOnlineModel($"{profile.Label} · {label}（启动时校验）", directory, profile.Kind));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
            }
        return found;
    }

    internal static void AddCurrentAndDevelopmentRoots(List<(string Path, string Label)> roots)
    {
        string portableModels = Path.Combine(AppContext.BaseDirectory, "models");
        if (Directory.Exists(portableModels)) roots.Add((portableModels, "随包本地"));
        string primaryAppModels = AppSettings.DefaultModelDir;
        if (!string.IsNullOrWhiteSpace(primaryAppModels)) roots.Add((primaryAppModels, "本机模型"));
        if (!string.Equals(DefaultInstallRoot, primaryAppModels, StringComparison.OrdinalIgnoreCase))
            roots.Add((DefaultInstallRoot, "数据目录"));
        // Production can discover an already installed development model without moving or deleting it.
        if (!AppIdentity.IsDevelopment)
        {
            string sharedModels = Path.Combine(AppIdentity.DevelopmentDataDirectory, "models");
            if (Directory.Exists(sharedModels)) roots.Add((sharedModels, "共享缓存"));
        }
        // Discover models downloaded by earlier Windows OpenCap releases without moving or modifying them.
        if (OperatingSystem.IsWindows())
        {
            string legacyModels = Path.Combine(AppSettings.SettingsDirectory, "OpenCap", "config", "models");
            if (Directory.Exists(legacyModels)
                && !string.Equals(legacyModels, primaryAppModels, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(legacyModels, DefaultInstallRoot, StringComparison.OrdinalIgnoreCase))
            {
                roots.Add((legacyModels, "旧版缓存"));
            }
        }
    }

    public static string ModelId(OnlineModelKind kind)
        => Profiles.FirstOrDefault(profile => profile.Kind == kind)?.Id
            ?? throw new ArgumentOutOfRangeException(nameof(kind));

    public static OnlineModelIdentity Verify(InstalledOnlineModel model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        Profile profile = Profiles.FirstOrDefault(item => item.Kind == model.Kind)
            ?? throw new InvalidDataException("不支持此实时模型。");
        string directory = Path.GetFullPath(model.Directory);
        foreach (ModelFile file in new[] { profile.Encoder, profile.Decoder, profile.Joiner, profile.Tokens })
        {
            cancellationToken.ThrowIfCancellationRequested();
            using ReadOnlyMediaSession source = ReadOnlyMediaFile.OpenSession(Path.Combine(directory, file.Name));
            if (source.Stream.Length != file.Size) throw new InvalidDataException($"实时模型文件 {file.Name} 大小不符。");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[128 * 1024];
            int count;
            while ((count = source.Stream.Read(buffer)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hash.AppendData(buffer.AsSpan(0, count));
            }
            source.VerifyUnchanged();
            if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(file.Hash)))
                throw new InvalidDataException($"实时模型文件 {file.Name} 校验失败。");
        }
        OnlineModelFileHashes known = OnlineModelFileRegistry.For(profile.Id)
            ?? throw new InvalidDataException("实时模型身份未在共享目录中注册。");
        if (known.Encoder != profile.Encoder.Hash || known.Decoder != profile.Decoder.Hash
            || known.Joiner != profile.Joiner.Hash || known.Tokens != profile.Tokens.Hash)
            throw new InvalidDataException("实时模型身份与共享文件指纹不一致。");
        return new OnlineModelIdentity(profile.Id, profile.Encoder.Hash, Path.Combine(directory, profile.Encoder.Name), Path.Combine(directory, profile.Decoder.Name),
            Path.Combine(directory, profile.Joiner.Name), Path.Combine(directory, profile.Tokens.Name), profile.Tokens.Hash,
            profile.Decoder.Hash, profile.Joiner.Hash);
    }

    public static async Task<ModelInstallResult> InstallAsync(OnlineModelKind kind, string root,
        IProgress<ModelInstallProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Profile profile = Profiles.FirstOrDefault(item => item.Kind == kind) ?? throw new ArgumentOutOfRangeException(nameof(kind));
        string target = Path.Combine(Path.GetFullPath(root), profile.Id);
        var model = new InstalledOnlineModel(profile.Label + " · 已安装", target, kind);
        if (Directory.Exists(target))
        {
            if ((File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0) throw new IOException("已有模型目录是符号链接，不能自动使用。");
            await Task.Run(() => Verify(model, cancellationToken), cancellationToken).ConfigureAwait(false);
            return new ModelInstallResult(model, "已有模型校验通过，未覆盖。");
        }
        using ModelInstallTransaction transaction = ModelInstallTransaction.Create(root, profile.Id);
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            ModelFile[] files = [profile.Encoder, profile.Decoder, profile.Joiner, profile.Tokens];
            long total = files.Sum(file => file.Size), downloaded = 0;
            foreach (ModelFile file in files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var uri = new Uri($"https://huggingface.co/{profile.Repository}/resolve/{profile.Revision}/{Uri.EscapeDataString(file.Name)}");
                using HttpResponseMessage response = await GetWithHttpsRedirectsAsync(client, uri, cancellationToken).ConfigureAwait(false);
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
                while ((read = await ReadWithTimeoutAsync(input, buffer, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    count = checked(count + read);
                    if (count > file.Size) throw new InvalidDataException($"模型文件 {file.Name} 超过预期大小。");
                    hash.AppendData(buffer.AsSpan(0, read));
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                    if (lastReport.ElapsedMilliseconds >= 200)
                    {
                        progress?.Report(new ModelInstallProgress(file.Name, downloaded + count, total));
                        lastReport.Restart();
                    }
                }
                if (count != file.Size || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(file.Hash)))
                    throw new InvalidDataException($"模型文件 {file.Name} 校验失败。");
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
                downloaded += count;
                progress?.Report(new ModelInstallProgress(file.Name, downloaded, total));
            }
            cancellationToken.ThrowIfCancellationRequested();
            var staged = new InstalledOnlineModel(profile.Label, transaction.StagingPath, kind);
            await Task.Run(() => Verify(staged, cancellationToken), cancellationToken).ConfigureAwait(false);
            string? warning = transaction.Publish();
            return new ModelInstallResult(model, warning);
        }
        catch (Exception error)
        {
            bool removed = transaction.TryCleanup();
            throw new ModelInstallationInterruptedException("模型安装未完成。", removed ? null : transaction.StagingPath,
                error is OperationCanceledException, error);
        }
    }

    internal static async Task<HttpResponseMessage> GetWithHttpsRedirectsAsync(HttpClient client, Uri uri, CancellationToken cancellationToken)
    {
        for (int redirect = 0; redirect <= 5; redirect++)
        {
            if (uri.Scheme != Uri.UriSchemeHttps) throw new InvalidDataException("模型下载重定向到了非 HTTPS 地址。");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            HttpResponseMessage response;
            try { response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
            { throw new IOException("连接模型下载服务超时。", error); }
            if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)) return response;
            Uri? location = response.Headers.Location;
            response.Dispose();
            if (location is null) throw new InvalidDataException("模型下载重定向缺少目标。");
            uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
        }
        throw new IOException("模型下载重定向次数过多。");
    }

    internal static async ValueTask<int> ReadWithTimeoutAsync(Stream input, Memory<byte> buffer, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try { return await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        { throw new IOException("模型下载长时间没有数据。", error); }
    }
}
