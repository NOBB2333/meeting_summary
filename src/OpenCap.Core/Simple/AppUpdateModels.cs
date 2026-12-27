using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace OpenCap.Core.Simple;

/// <summary>Canonical GitHub coordinates and update manifest endpoints for OpenCap.</summary>
public static class UpdateCheckEndpoints
{
    public const string RepositoryOwner = "NOBB2333";
    public const string RepositoryName = "meeting_summary";
    public const string RepositorySlug = $"{RepositoryOwner}/{RepositoryName}";
    public const string RepositoryUrl = $"https://github.com/{RepositorySlug}";
    public const string ReleasesPageUrl = $"{RepositoryUrl}/releases";
    public const string IssuesUrl = $"{RepositoryUrl}/issues";
    public const string RustBranchUrl = $"{RepositoryUrl}/tree/rust";
    public const string LatestUpdateManifestUrl = $"{RepositoryUrl}/releases/latest/download/update.json";
    public const string ReleasesApiUrl = $"https://api.github.com/repos/{RepositorySlug}/releases?per_page=15";

    public static string ReleaseTagUrl(string versionOrTag)
    {
        string v = (versionOrTag ?? "").Trim().TrimStart('v', 'V');
        return string.IsNullOrEmpty(v) ? ReleasesPageUrl : $"{ReleasesPageUrl}/tag/v{v}";
    }

    public static string CurrentPlatformTarget()
    {
        if (OperatingSystem.IsMacOS())
            return RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "osx-arm64" : "osx-x64";
        if (OperatingSystem.IsWindows())
            return RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "win-arm64" : "win-x64";
        return RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";
    }
}

/// <summary>Lightweight NativeAOT-safe SemVer parser &amp; comparator (supports optional leading 'v' and prerelease tags).</summary>
public readonly record struct AppSemVer(int Major, int Minor, int Patch, string? Prerelease = null) : IComparable<AppSemVer>
{
    public bool IsPrerelease => !string.IsNullOrEmpty(Prerelease);

    public static bool TryParse(string? raw, out AppSemVer version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string text = raw.Trim();
        if (text.StartsWith('v') || text.StartsWith('V'))
            text = text[1..];
        int plus = text.IndexOf('+');
        if (plus >= 0) text = text[..plus];

        string? pre = null;
        int dash = text.IndexOf('-');
        if (dash >= 0)
        {
            pre = text[(dash + 1)..];
            if (string.IsNullOrWhiteSpace(pre)) pre = null;
            text = text[..dash];
        }

        string[] parts = text.Split('.');
        if (parts.Length is < 2 or > 4) return false;
        if (!int.TryParse(parts[0], out int major) || major < 0) return false;
        if (!int.TryParse(parts[1], out int minor) || minor < 0) return false;
        int patch = 0;
        if (parts.Length >= 3 && (!int.TryParse(parts[2], out patch) || patch < 0)) return false;

        version = new AppSemVer(major, minor, patch, pre);
        return true;
    }

    public int CompareTo(AppSemVer other)
    {
        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;

        // Release (no prerelease) > prerelease per SemVer 2.0.0
        if (IsPrerelease == other.IsPrerelease)
        {
            if (!IsPrerelease) return 0;
            string[] a = Prerelease!.Split('.');
            string[] b = other.Prerelease!.Split('.');
            int count = Math.Min(a.Length, b.Length);
            for (int i = 0; i < count; i++)
            {
                bool aNum = int.TryParse(a[i], out int ai);
                bool bNum = int.TryParse(b[i], out int bi);
                if (aNum && bNum)
                {
                    int nc = ai.CompareTo(bi);
                    if (nc != 0) return nc;
                }
                else if (aNum != bNum)
                {
                    return aNum ? -1 : 1;
                }
                else
                {
                    int sc = string.Compare(a[i], b[i], StringComparison.Ordinal);
                    if (sc != 0) return sc;
                }
            }
            return a.Length.CompareTo(b.Length);
        }
        return IsPrerelease ? -1 : 1;
    }

    public static bool operator >(AppSemVer left, AppSemVer right) => left.CompareTo(right) > 0;
    public static bool operator <(AppSemVer left, AppSemVer right) => left.CompareTo(right) < 0;
    public static bool operator >=(AppSemVer left, AppSemVer right) => left.CompareTo(right) >= 0;
    public static bool operator <=(AppSemVer left, AppSemVer right) => left.CompareTo(right) <= 0;

    public override string ToString()
        => IsPrerelease ? $"{Major}.{Minor}.{Patch}-{Prerelease}" : $"{Major}.{Minor}.{Patch}";
}

/// <summary>
/// <c>update.json</c> published alongside every GitHub Release (mirrors Octopus's clean schema).
/// </summary>
public sealed class UpdateManifest
{
    public int Schema { get; set; } = 1;
    public string Version { get; set; } = "";
    public string Channel { get; set; } = "stable";
    public DateTimeOffset? PublishedAt { get; set; }
    public string? NotesUrl { get; set; }
    public string? Notes { get; set; }
    public Dictionary<string, UpdateAsset> Assets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public UpdateAsset? FindAsset(string target)
    {
        if (string.IsNullOrWhiteSpace(target) || Assets.Count == 0) return null;
        if (Assets.TryGetValue(target, out UpdateAsset? direct)) return direct;
        foreach ((string k, UpdateAsset v) in Assets)
        {
            if (string.Equals(k, target, StringComparison.OrdinalIgnoreCase))
                return v;
        }
        return null;
    }
}

public sealed class UpdateAsset
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
}

public sealed class GitHubReleaseDto
{
    [JsonPropertyName("tag_name")] public string TagName { get; set; } = "";
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("draft")] public bool Draft { get; set; }
    [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
    [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
    [JsonPropertyName("body")] public string? Body { get; set; }
    [JsonPropertyName("published_at")] public DateTimeOffset? PublishedAt { get; set; }
    [JsonPropertyName("assets")] public List<GitHubReleaseAssetDto> Assets { get; set; } = [];
}

public sealed class GitHubReleaseAssetDto
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("browser_download_url")] public string BrowserDownloadUrl { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
}
