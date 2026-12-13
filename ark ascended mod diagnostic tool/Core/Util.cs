using System.IO;
using System.Diagnostics;
using System.Globalization;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace AsaModDoctor.Core;

internal static class Fmt
{
    /// <summary>Decimal units (1 MB = 1,000,000 bytes), matching the sizes CurseForge shows.</summary>
    public static string Bytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        var i = 0;
        while (v >= 1000 && i < units.Length - 1) { v /= 1000; i++; }
        return i == 0 ? $"{bytes} B" : string.Format(CultureInfo.CurrentCulture, "{0:0.0} {1}", v, units[i]);
    }

    /// <summary>Two sizes that differ, formatted so the difference is visible even if it's a few bytes.</summary>
    public static (string A, string B) BytesPair(long a, long b)
    {
        var fa = Bytes(a);
        var fb = Bytes(b);
        return fa == fb ? ($"{a:N0} bytes", $"{b:N0} bytes") : (fa, fb);
    }
}

internal static class DiskUtil
{
    public static long DirSize(string dir)
    {
        long total = 0;
        foreach (var f in SafeFiles(dir)) total += new FileInfo(f).Length;
        return total;
    }

    public static void EnsureNoReparsePoints(string path, string root)
    {
        var current = Path.GetFullPath(path);
        var boundary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        while (true)
        {
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("A linked folder or file cannot be inspected safely.");
            if (current.Equals(boundary, StringComparison.OrdinalIgnoreCase)) break;
            current = Path.GetDirectoryName(current) ?? throw new IOException("Path escapes the configured root.");
        }
    }

    public static IEnumerable<string> SafeFiles(string directory)
    {
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Linked folders cannot be inspected safely.");
        foreach (var item in new DirectoryInfo(directory).EnumerateFileSystemInfos())
        {
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("Linked folders or files cannot be inspected safely.");
            if (item is DirectoryInfo sub)
            {
                foreach (var file in SafeFiles(sub.FullName)) yield return file;
            }
            else yield return item.FullName;
        }
    }

    /// <summary>True only if <paramref name="path"/> is strictly inside <paramref name="dir"/>.</summary>
    public static bool IsInside(string path, string dir)
    {
        var p = Path.GetFullPath(path).TrimEnd('\\') + "\\";
        var d = Path.GetFullPath(dir).TrimEnd('\\') + "\\";
        return p.Length > d.Length && p.StartsWith(d, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Reads the build timestamp the DevKit writes next to the .uplugin in
    /// Manifest_NonUFSFiles_*.txt ("ShooterGame/Mods/X/X.uplugin&lt;TAB&gt;2026-11-10T14:51:59.421Z").
    /// </summary>
    public static DateTimeOffset? ReadBuildDate(string modFolder, IEnumerable<ModuleInfo> modules)
    {
        foreach (var m in modules)
        {
            try
            {
                var dir = Path.GetFullPath(Path.Combine(modFolder, m.Name));
                if (!IsInside(dir, modFolder) || !Directory.Exists(dir)) continue;
                EnsureNoReparsePoints(dir, modFolder);
                foreach (var manifest in Directory.EnumerateFiles(dir, "Manifest_NonUFSFiles_*.txt"))
                foreach (var line in File.ReadLines(manifest))
                {
                    var parts = line.Split('\t');
                    if (parts.Length >= 2 && parts[0].EndsWith(".uplugin", StringComparison.OrdinalIgnoreCase) &&
                        DateTimeOffset.TryParse(parts[1].Trim(), CultureInfo.InvariantCulture,
                            DateTimeStyles.AssumeUniversal, out var when))
                        return when;
                }
            }
            catch
            {
                // Manifest missing or unreadable: no date.
            }
        }
        return null;
    }
}

internal static class GameProcess
{
    /// <summary>Best-effort local check. Stop confirmation is still required from the operator.</summary>
    public static bool IsServerRunning(GameInstall install) => IsServerRunning(install, ServerExecutablePaths());

    internal static bool IsServerRunning(GameInstall install, IEnumerable<string?> executablePaths)
    {
        if (!install.IsServer || install.IsNetwork) return false;
        var selectedDirectory = NormalizeExecutablePath(install.BinariesDir);
        foreach (var path in executablePaths)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            try
            {
                var image = NormalizeExecutablePath(path);
                var name = Path.GetFileName(image);
                if (name.StartsWith("ArkAscendedServer", StringComparison.OrdinalIgnoreCase) &&
                    name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(Path.GetDirectoryName(image), selectedDirectory, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { /* Not a usable executable path. */ }
        }
        return false;
    }

    private static string NormalizeExecutablePath(string path)
    {
        path = path.Replace('/', '\\');
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("An executable path must be absolute.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static IEnumerable<string> ServerExecutablePaths()
    {
        var processes = Process.GetProcesses();
        try
        {
            foreach (var process in processes)
            {
                string? path = null;
                try
                {
                    if (process.ProcessName.StartsWith("ArkAscendedServer", StringComparison.OrdinalIgnoreCase))
                        path = ReadExecutablePath(process);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { /* Exited or inaccessible. */ }
                if (path is not null) yield return path;
            }
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    // Limited-information access avoids the VM-read permissions required by MainModule.
    internal static string? ReadExecutablePath(Process process)
    {
        using var handle = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, process.Id);
        if (handle.IsInvalid) return null;
        var path = new StringBuilder(32768);
        var size = (uint)path.Capacity;
        return QueryFullProcessImageName(handle, 0, path, ref size) ? path.ToString() : null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref uint size);

    /// <summary>True if the ARK client (ArkAscended*.exe, not the dedicated server) is running.</summary>
    public static bool IsGameRunning()
    {
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                var name = p.ProcessName;
                if (name.StartsWith("ArkAscended", StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains("Server", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch
            {
                // Process exited while we looked.
            }
            finally
            {
                p.Dispose();
            }
        }
        return false;
    }
}
