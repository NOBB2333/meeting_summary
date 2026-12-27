using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace OpenCap.App.Shell;

/// <summary>
/// Works around AwAUI.Media.Win32 0.3.25 passing percent-encoded <c>file://</c> URIs
/// (e.g., <c>%E4%BC%9A%E8%AE%AE</c>) to Windows <c>IMFPMediaPlayer::CreateMediaItemFromURL</c>,
/// which fails with <c>0x80070003</c>/<c>0x80070002</c> for non-ASCII paths.
/// Creates a zero-copy NTFS hardlink (same volume) or fallback copy under an ASCII cache directory.
/// </summary>
public static partial class WindowsMediaPathResolver
{
    private const string CacheFolderName = ".opencap_playcache";

    public static string ResolvePlayablePath(string mediaPath, string? preferredLibraryDir = null)
    {
        if (string.IsNullOrWhiteSpace(mediaPath) || !OperatingSystem.IsWindows() || IsAscii(mediaPath))
            return mediaPath;

        string fullPath = Path.GetFullPath(mediaPath);
        if (!File.Exists(fullPath))
            return fullPath;

        try
        {
            var info = new FileInfo(fullPath);
            string ext = Path.GetExtension(fullPath);
            if (string.IsNullOrWhiteSpace(ext) || !IsAscii(ext))
                ext = ".mp4";

            string key = ComputeCacheKey(fullPath, info.Length, info.LastWriteTimeUtc.Ticks);
            string? cacheDir = PickAsciiCacheDir(fullPath, preferredLibraryDir);
            if (string.IsNullOrWhiteSpace(cacheDir))
                return fullPath;

            Directory.CreateDirectory(cacheDir);
            string linkPath = Path.Combine(cacheDir, key + ext.ToLowerInvariant());
            if (File.Exists(linkPath))
            {
                var existing = new FileInfo(linkPath);
                if (existing.Length == info.Length)
                    return linkPath;
                TryDeleteFile(linkPath);
            }

            if (IsSameVolume(fullPath, cacheDir) && TryCreateHardLink(linkPath, fullPath))
                return linkPath;

            // Cross-volume fallback: atomic copy into ASCII temp cache.
            PruneOldCacheFiles(cacheDir, maxAgeDays: 14, maxFiles: 24);
            string tmpPath = linkPath + ".tmp";
            File.Copy(fullPath, tmpPath, overwrite: true);
            File.Move(tmpPath, linkPath, overwrite: true);
            return linkPath;
        }
        catch
        {
            return fullPath;
        }
    }

    public static void RemoveCachedLinks(string mediaPath, string? preferredLibraryDir = null)
    {
        if (string.IsNullOrWhiteSpace(mediaPath) || !OperatingSystem.IsWindows() || IsAscii(mediaPath))
            return;

        try
        {
            string fullPath = Path.GetFullPath(mediaPath);
            string? cacheDir = PickAsciiCacheDir(fullPath, preferredLibraryDir);
            if (string.IsNullOrWhiteSpace(cacheDir) || !Directory.Exists(cacheDir))
                return;

            long len = 0;
            long ticks = 0;
            if (File.Exists(fullPath))
            {
                var info = new FileInfo(fullPath);
                len = info.Length;
                ticks = info.LastWriteTimeUtc.Ticks;
                string key = ComputeCacheKey(fullPath, len, ticks);
                string ext = Path.GetExtension(fullPath);
                if (string.IsNullOrWhiteSpace(ext) || !IsAscii(ext)) ext = ".mp4";
                TryDeleteFile(Path.Combine(cacheDir, key + ext.ToLowerInvariant()));
            }
        }
        catch { }
    }

    public static bool IsAscii(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            if (value[i] > 127) return false;
        }
        return true;
    }

    private static string ComputeCacheKey(string fullPath, long length, long lastWriteTicks)
    {
        string fingerprint = $"{fullPath.ToUpperInvariant()}|{length}|{lastWriteTicks}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint));
        return Convert.ToHexStringLower(hash.AsSpan(0, 10));
    }

    private static string? PickAsciiCacheDir(string fullPath, string? preferredLibraryDir)
    {
        // 1) Prefer hidden ASCII folder inside LibraryDir (same volume -> instant NTFS hardlink)
        if (!string.IsNullOrWhiteSpace(preferredLibraryDir) && IsAscii(preferredLibraryDir))
            return Path.Combine(Path.GetFullPath(preferredLibraryDir), CacheFolderName);

        // 2) Try user TEMP when ASCII (also usually same C:\ volume)
        string temp = Path.GetTempPath();
        if (!string.IsNullOrWhiteSpace(temp) && IsAscii(temp))
            return Path.Combine(temp, "OpenCapPlayCache");

        // 3) Fallback to CommonApplicationData (typically C:\ProgramData, always ASCII)
        string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrWhiteSpace(common) && IsAscii(common))
            return Path.Combine(common, "OpenCap", "playcache");

        return null;
    }

    private static bool IsSameVolume(string pathA, string pathB)
    {
        string? rootA = Path.GetPathRoot(pathA);
        string? rootB = Path.GetPathRoot(pathB);
        return !string.IsNullOrWhiteSpace(rootA)
            && string.Equals(rootA, rootB, StringComparison.OrdinalIgnoreCase);
    }

    private static void PruneOldCacheFiles(string cacheDir, int maxAgeDays, int maxFiles)
    {
        try
        {
            var files = new DirectoryInfo(cacheDir)
                .GetFiles()
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .ToList();
            DateTime cutoff = DateTime.UtcNow.AddDays(-maxAgeDays);
            for (int i = 0; i < files.Count; i++)
            {
                if (i >= maxFiles || files[i].LastWriteTimeUtc < cutoff)
                    TryDeleteFile(files[i].FullName);
            }
        }
        catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static bool TryCreateHardLink(string linkPath, string targetPath)
    {
        try { return CreateHardLinkW(linkPath, targetPath, 0); }
        catch { return false; }
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateHardLinkW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateHardLinkW(string lpFileName, string lpExistingFileName, nint lpSecurityAttributes);
}
