using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using AwA.Arc;
using AwAUI.UI;
using OpenCap.Core.Simple;

namespace OpenCap.App.Shell;

public enum AppUpdateStatus
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    Downloaded,
    Failed
}

/// <summary>
/// Cross-platform NativeAOT-safe version update checker backed by GitHub Release <c>update.json</c>
/// (primary, zero API rate limit) with GitHub Releases API fallback for release notes &amp; preview tags.
/// Downloads packages directly to <c>~/Downloads</c> and verifies SHA-256 before opening.
/// </summary>
public sealed class AppUpdateService : IDisposable
{
    private readonly AppSettings _settings;
    private readonly HttpClient _http;
    private readonly CancellationTokenSource _life = new();
    private CancellationTokenSource? _downloadCts;
    private int _disposed;

    public AppSemVer CurrentVersion { get; }
    public string CurrentVersionLabel => $"v{CurrentVersion}";
    public string PlatformTarget { get; } = UpdateCheckEndpoints.CurrentPlatformTarget();

    public State<AppUpdateStatus> Status { get; } = new(AppUpdateStatus.Idle);
    public State<string> StatusMessage { get; } = new("点击「检查更新」获取最新版本信息");
    public State<string> LatestVersion { get; } = new("");
    public State<string> PublishedDateText { get; } = new("");
    public State<string> ReleaseNotes { get; } = new("");
    public State<string> ReleasePageUrl { get; } = new(UpdateCheckEndpoints.ReleasesPageUrl);
    public State<UpdateAsset?> MatchedAsset { get; } = new((UpdateAsset?)null);
    public State<double> DownloadProgress { get; } = new(0);
    public State<string> DownloadedPath { get; } = new("");
    public State<string> LastCheckedText { get; } = new("");
    public State<bool> HasUpdateBadge { get; } = new(false);

    public AppUpdateService(AppSettings settings)
    {
        _settings = settings;
        CurrentVersion = ResolveCurrentVersion();
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("OpenCap", CurrentVersion.ToString()));
    }

    public void ScheduleStartupCheck()
    {
        if (!_settings.AutoCheckUpdates) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(4), _life.Token).ConfigureAwait(false);
                await CheckAsync(manual: false).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch { }
        });
    }

    public async Task CheckAsync(bool manual)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (Status.Peek() is AppUpdateStatus.Checking or AppUpdateStatus.Downloading) return;

        UiDispatcher.Post(() =>
        {
            Status.Value = AppUpdateStatus.Checking;
            StatusMessage.Value = "正在连接 GitHub Releases 检查更新…";
        });

        bool includePreview = string.Equals(_settings.UpdateChannel, "preview", StringComparison.OrdinalIgnoreCase);

        try
        {
            (UpdateManifest? manifest, string? notes, string? releaseUrl) = await FetchLatestAsync(includePreview, _life.Token)
                .ConfigureAwait(false);

            string checkedAt = DateTime.Now.ToString("HH:mm:ss");
            if (manifest is null || !AppSemVer.TryParse(manifest.Version, out AppSemVer remoteVersion))
            {
                UiDispatcher.Post(() =>
                {
                    LastCheckedText.Value = checkedAt;
                    Status.Value = AppUpdateStatus.UpToDate;
                    StatusMessage.Value = $"当前已是最新版本 {CurrentVersionLabel}";
                    HasUpdateBadge.Value = false;
                });
                if (manual)
                    AppHost.Toast("检查更新", $"当前 {CurrentVersionLabel} 已是最新版本。", ToastTone.Success);
                return;
            }

            if (remoteVersion <= CurrentVersion)
            {
                UiDispatcher.Post(() =>
                {
                    LastCheckedText.Value = checkedAt;
                    LatestVersion.Value = remoteVersion.ToString();
                    ReleasePageUrl.Value = releaseUrl ?? UpdateCheckEndpoints.ReleaseTagUrl(remoteVersion.ToString());
                    Status.Value = AppUpdateStatus.UpToDate;
                    StatusMessage.Value = $"当前已是最新版本 {CurrentVersionLabel}（线上最新 v{remoteVersion}）";
                    HasUpdateBadge.Value = false;
                });
                if (manual)
                    AppHost.Toast("已是最新版本", $"当前版本 {CurrentVersionLabel} 无需更新。", ToastTone.Success);
                return;
            }

            bool isSkipped = !manual
                && !string.IsNullOrWhiteSpace(_settings.SkippedUpdateVersion)
                && string.Equals(_settings.SkippedUpdateVersion, remoteVersion.ToString(), StringComparison.OrdinalIgnoreCase);

            UpdateAsset? asset = manifest.FindAsset(PlatformTarget);
            string targetUrl = releaseUrl ?? manifest.NotesUrl ?? UpdateCheckEndpoints.ReleaseTagUrl(remoteVersion.ToString());
            string pubText = manifest.PublishedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "";
            string finalNotes = !string.IsNullOrWhiteSpace(notes) ? notes : (manifest.Notes ?? "");

            UiDispatcher.Post(() =>
            {
                LastCheckedText.Value = checkedAt;
                LatestVersion.Value = remoteVersion.ToString();
                PublishedDateText.Value = pubText;
                ReleaseNotes.Value = finalNotes;
                ReleasePageUrl.Value = targetUrl;
                MatchedAsset.Value = asset;
                DownloadedPath.Value = "";
                DownloadProgress.Value = 0;

                if (isSkipped)
                {
                    Status.Value = AppUpdateStatus.Idle;
                    StatusMessage.Value = $"已跳过 v{remoteVersion}（点击「检查更新」可重新查看）";
                    HasUpdateBadge.Value = false;
                }
                else
                {
                    Status.Value = AppUpdateStatus.Available;
                    StatusMessage.Value = asset is not null
                        ? $"发现新版本 v{remoteVersion}（{asset.Name} · {FormatBytes(asset.Size)}）"
                        : $"发现新版本 v{remoteVersion}（请打开发布页选择安装包）";
                    HasUpdateBadge.Value = true;
                }
            });

            if (!isSkipped)
            {
                AppHost.Toast(
                    $"发现 OpenCap 新版本 v{remoteVersion}",
                    "前往「设置与模型 → 关于与更新」查看更新说明并下载。",
                    ToastTone.Info);
            }
        }
        catch (Exception ex)
        {
            UiDispatcher.Post(() =>
            {
                LastCheckedText.Value = DateTime.Now.ToString("HH:mm:ss");
                if (manual)
                {
                    Status.Value = AppUpdateStatus.Failed;
                    StatusMessage.Value = "检查更新失败：" + ex.Message;
                }
                else
                {
                    Status.Value = AppUpdateStatus.Idle;
                    StatusMessage.Value = "后台检查更新未完成（可随时手动检查）";
                }
            });
            if (manual)
                AppHost.Toast("检查更新失败", ex.Message, ToastTone.Warning);
        }
    }

    public async Task DownloadMatchedAssetAsync()
    {
        UpdateAsset? asset = MatchedAsset.Peek();
        if (asset is null || string.IsNullOrWhiteSpace(asset.Url))
        {
            await AppHost.OpenPathAsync(ReleasePageUrl.Peek());
            return;
        }
        if (Status.Peek() == AppUpdateStatus.Downloading) return;

        _downloadCts?.Cancel();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        _downloadCts = cts;

        string downloadsDir = ResolveDownloadsDirectory();
        Directory.CreateDirectory(downloadsDir);
        string safeName = Path.GetFileName(asset.Name);
        if (string.IsNullOrWhiteSpace(safeName)) safeName = $"OpenCap-{LatestVersion.Peek()}-{PlatformTarget}";
        string destPath = Path.Combine(downloadsDir, safeName);
        string tempPath = destPath + ".part";

        UiDispatcher.Post(() =>
        {
            Status.Value = AppUpdateStatus.Downloading;
            DownloadProgress.Value = 0;
            StatusMessage.Value = $"正在下载 {safeName}…";
        });

        try
        {
            using HttpResponseMessage resp = await _http.GetAsync(asset.Url, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            long totalBytes = resp.Content.Headers.ContentLength ?? asset.Size;

            await using Stream src = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                byte[] buf = new byte[81920];
                long received = 0;
                int read;
                long lastUiTick = 0;
                while ((read = await src.ReadAsync(buf, cts.Token).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buf.AsMemory(0, read), cts.Token).ConfigureAwait(false);
                    hasher.AppendData(buf.AsSpan(0, read));
                    received += read;
                    long now = Environment.TickCount64;
                    if (now - lastUiTick >= 150)
                    {
                        lastUiTick = now;
                        double pct = totalBytes > 0 ? Math.Clamp(received * 100.0 / totalBytes, 0, 99.5) : 0;
                        string msg = totalBytes > 0
                            ? $"正在下载 {safeName}（{FormatBytes(received)} / {FormatBytes(totalBytes)}）…"
                            : $"正在下载 {safeName}（{FormatBytes(received)}）…";
                        UiDispatcher.Post(() =>
                        {
                            DownloadProgress.Value = pct;
                            StatusMessage.Value = msg;
                        });
                    }
                }
            }

            string actualSha = Convert.ToHexStringLower(hasher.GetHashAndReset());
            if (!string.IsNullOrWhiteSpace(asset.Sha256)
                && !string.Equals(actualSha, asset.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                try { File.Delete(tempPath); } catch { }
                throw new InvalidDataException($"安装包 SHA-256 校验失败（期望 {asset.Sha256[..8]}…，实际 {actualSha[..8]}…），已删除损坏文件。");
            }

            if (File.Exists(destPath)) File.Delete(destPath);
            File.Move(tempPath, destPath);

            UiDispatcher.Post(() =>
            {
                DownloadedPath.Value = destPath;
                DownloadProgress.Value = 100;
                Status.Value = AppUpdateStatus.Downloaded;
                StatusMessage.Value = !string.IsNullOrWhiteSpace(asset.Sha256)
                    ? $"已下载并通过 SHA-256 校验：{destPath}"
                    : $"下载完成：{destPath}";
            });
            AppHost.Toast("新版本下载完成", $"已保存至 {safeName}，点击打开安装。", ToastTone.Success);
            await AppHost.OpenPathAsync(destPath, revealInFileManager: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            UiDispatcher.Post(() =>
            {
                Status.Value = AppUpdateStatus.Available;
                DownloadProgress.Value = 0;
                StatusMessage.Value = "已取消下载，可随时重新下载。";
            });
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            UiDispatcher.Post(() =>
            {
                Status.Value = AppUpdateStatus.Failed;
                StatusMessage.Value = "下载失败：" + ex.Message;
            });
            AppHost.Toast("下载失败", ex.Message, ToastTone.Danger);
        }
        finally
        {
            if (ReferenceEquals(_downloadCts, cts)) _downloadCts = null;
            cts.Dispose();
        }
    }

    public void CancelDownload() => _downloadCts?.Cancel();

    public void SkipLatestVersion()
    {
        string ver = LatestVersion.Peek();
        if (string.IsNullOrWhiteSpace(ver)) return;
        _settings.SkippedUpdateVersion = ver;
        _ = _settings.SaveAsync();
        HasUpdateBadge.Value = false;
        Status.Value = AppUpdateStatus.Idle;
        StatusMessage.Value = $"已跳过 v{ver}（不再启动提醒，点「检查更新」仍可下载）";
    }

    private async Task<(UpdateManifest? Manifest, string? Notes, string? ReleaseUrl)> FetchLatestAsync(
        bool includePreview,
        CancellationToken ct)
    {
        // Fast path for stable channel: direct update.json CDN download (zero GitHub API rate limit!)
        if (!includePreview)
        {
            try
            {
                using HttpResponseMessage resp = await _http.GetAsync(UpdateCheckEndpoints.LatestUpdateManifestUrl, ct)
                    .ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    UpdateManifest? manifest = JsonSerializer.Deserialize(json, SimpleJsonContext.Default.UpdateManifest);
                    if (manifest is not null && AppSemVer.TryParse(manifest.Version, out AppSemVer ver))
                    {
                        string? notes = manifest.Notes;
                        string? url = manifest.NotesUrl ?? UpdateCheckEndpoints.ReleaseTagUrl(ver.ToString());
                        // Best-effort fetch of release notes from GitHub Releases API when newer version is found
                        if (ver > CurrentVersion && string.IsNullOrWhiteSpace(notes))
                        {
                            try
                            {
                                (string? apiNotes, string? apiUrl) = await TryFetchNotesFromApiAsync(ver, ct).ConfigureAwait(false);
                                if (!string.IsNullOrWhiteSpace(apiNotes)) notes = apiNotes;
                                if (!string.IsNullOrWhiteSpace(apiUrl)) url = apiUrl;
                            }
                            catch { }
                        }
                        return (manifest, notes, url);
                    }
                }
            }
            catch { /* Fall back to GitHub Releases API below */ }
        }

        // Fallback / preview channel: GitHub Releases API
        using var req = new HttpRequestMessage(HttpMethod.Get, UpdateCheckEndpoints.ReleasesApiUrl);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        using HttpResponseMessage apiResp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        apiResp.EnsureSuccessStatusCode();

        string body = await apiResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        List<GitHubReleaseDto> releases = JsonSerializer.Deserialize(body, SimpleJsonContext.Default.ListGitHubReleaseDto) ?? [];

        var best = releases
            .Where(r => !r.Draft && (includePreview || !r.Prerelease))
            .Select(r => (Release: r, Parsed: AppSemVer.TryParse(r.TagName, out AppSemVer v) ? v : (AppSemVer?)null))
            .Where(x => x.Parsed.HasValue && (includePreview || !x.Parsed.Value.IsPrerelease))
            .OrderByDescending(x => x.Parsed!.Value)
            .FirstOrDefault();

        if (best.Release is null || best.Parsed is null)
            return (null, null, null);

        UpdateManifest? foundManifest = null;
        GitHubReleaseAssetDto? jsonAsset = best.Release.Assets
            .FirstOrDefault(a => string.Equals(a.Name, "update.json", StringComparison.OrdinalIgnoreCase));
        if (jsonAsset is not null)
        {
            try
            {
                string mJson = await _http.GetStringAsync(jsonAsset.BrowserDownloadUrl, ct).ConfigureAwait(false);
                foundManifest = JsonSerializer.Deserialize(mJson, SimpleJsonContext.Default.UpdateManifest);
            }
            catch { }
        }

        if (foundManifest is null)
        {
            foundManifest = new UpdateManifest
            {
                Schema = 1,
                Version = best.Parsed.Value.ToString(),
                Channel = best.Release.Prerelease ? "preview" : "stable",
                PublishedAt = best.Release.PublishedAt,
                NotesUrl = best.Release.HtmlUrl,
                Assets = BuildFallbackAssets(best.Release.Assets)
            };
        }

        return (foundManifest, best.Release.Body, best.Release.HtmlUrl ?? foundManifest.NotesUrl);
    }

    private async Task<(string? Notes, string? HtmlUrl)> TryFetchNotesFromApiAsync(AppSemVer target, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{UpdateCheckEndpoints.ReleasesApiUrl}");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        using HttpResponseMessage resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return (null, null);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        List<GitHubReleaseDto> releases = JsonSerializer.Deserialize(body, SimpleJsonContext.Default.ListGitHubReleaseDto) ?? [];
        GitHubReleaseDto? hit = releases.FirstOrDefault(r => AppSemVer.TryParse(r.TagName, out AppSemVer v) && v == target);
        return (hit?.Body, hit?.HtmlUrl);
    }

    private static Dictionary<string, UpdateAsset> BuildFallbackAssets(List<GitHubReleaseAssetDto> assets)
    {
        var map = new Dictionary<string, UpdateAsset>(StringComparer.OrdinalIgnoreCase);
        foreach (string rid in new[] { "osx-arm64", "osx-x64", "win-x64", "win-arm64" })
        {
            GitHubReleaseAssetDto? preferred = assets.FirstOrDefault(a =>
                a.Name.Contains(rid, StringComparison.OrdinalIgnoreCase) && a.Name.EndsWith(".dmg", StringComparison.OrdinalIgnoreCase))
                ?? assets.FirstOrDefault(a =>
                    a.Name.Contains(rid, StringComparison.OrdinalIgnoreCase) && a.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
            if (preferred is not null)
            {
                map[rid] = new UpdateAsset
                {
                    Name = preferred.Name,
                    Url = preferred.BrowserDownloadUrl,
                    Size = preferred.Size
                };
            }
        }
        return map;
    }

    private static AppSemVer ResolveCurrentVersion()
    {
        Assembly? entry = Assembly.GetEntryAssembly() ?? typeof(AppUpdateService).Assembly;
        string? info = entry.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (AppSemVer.TryParse(info, out AppSemVer parsedInfo)) return parsedInfo;
        Version? v = entry.GetName().Version;
        if (v is not null && v.Major >= 1) return new AppSemVer(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build));
        return new AppSemVer(3, 0, 0);
    }

    private static string ResolveDownloadsDirectory()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string dl = Path.Combine(home, "Downloads");
        return Directory.Exists(dl) ? dl : home;
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "未知大小";
        if (bytes >= 1024 * 1024) return $"{bytes / 1_048_576.0:F1} MB";
        return $"{bytes / 1024.0:F0} KB";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _downloadCts?.Cancel();
        _life.Cancel();
        _http.Dispose();
        _life.Dispose();
    }
}
