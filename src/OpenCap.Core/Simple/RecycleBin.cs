using System.Diagnostics;
using System.Runtime.InteropServices;

namespace OpenCap.Core.Simple;

/// <summary>
/// Cross-platform, NativeAOT-safe helper to move deleted meeting folders to the OS Recycle Bin / Trash.
/// Never falls back silently to permanent deletion.
/// </summary>
public static class RecycleBin
{
    public static void MoveDirectoryToTrash(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("路径不能为空。", nameof(path));
        string fullPath = Path.GetFullPath(path);
        if (!Directory.Exists(fullPath) && !File.Exists(fullPath))
            return;

        if (OperatingSystem.IsWindows())
        {
            MoveToWindowsRecycleBin(fullPath);
            return;
        }
        if (OperatingSystem.IsMacOS())
        {
            MoveToMacTrash(fullPath);
            return;
        }
        MoveToLinuxTrash(fullPath);
    }

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    [StructLayout(LayoutKind.Sequential)]
    private struct ShFileOpStructW
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
    }

    [DllImport("shell32.dll", EntryPoint = "SHFileOperationW", ExactSpelling = true)]
    private static extern int SHFileOperationW(ref ShFileOpStructW lpFileOp);

    private static void MoveToWindowsRecycleBin(string fullPath)
    {
        string trimmed = fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(trimmed) || Path.GetPathRoot(trimmed) == trimmed)
            throw new InvalidOperationException($"拒绝删除磁盘根目录：{fullPath}");

        string doubleNull = trimmed + "\0\0";
        IntPtr pFrom = Marshal.StringToHGlobalUni(doubleNull);
        try
        {
            var op = new ShFileOpStructW
            {
                hwnd = IntPtr.Zero,
                wFunc = FO_DELETE,
                pFrom = pFrom,
                pTo = IntPtr.Zero,
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT
            };
            int hr = SHFileOperationW(ref op);
            if (hr != 0 || op.fAnyOperationsAborted != 0)
                throw new IOException($"无法移至 Windows 回收站（错误码 0x{hr:X}，取消={op.fAnyOperationsAborted != 0}）。可在设置中关闭「删除会议移至回收站」改为直接永久删除。");
        }
        finally
        {
            Marshal.FreeHGlobal(pFrom);
        }
    }

    private static void MoveToMacTrash(string fullPath)
    {
        string escaped = fullPath.Replace("\\", "\\\\").Replace("\"", "\\\"");
        RunHelper("/usr/bin/osascript", ["-e", $"tell application \"Finder\" to delete POSIX file \"{escaped}\""], "macOS 废纸篓");
    }

    private static void MoveToLinuxTrash(string fullPath)
        => RunHelper("gio", ["trash", fullPath], "系统回收站 (gio trash)");

    private static void RunHelper(string fileName, string[] args, string label)
    {
        using var proc = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            }
        };
        foreach (string a in args) proc.StartInfo.ArgumentList.Add(a);
        try
        {
            proc.Start();
            string err = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            if (proc.ExitCode != 0)
                throw new IOException($"无法移至{label}：{err.Trim()}");
        }
        catch (Exception ex) when (ex is not IOException)
        {
            throw new IOException($"无法移至{label}：{ex.Message}", ex);
        }
    }
}
