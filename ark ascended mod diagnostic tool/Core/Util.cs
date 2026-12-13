using System.IO;
using System.Diagnostics;
using System.Globalization;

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
    public static bool IsServerRunning()
    {
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.ProcessName.StartsWith("ArkAscendedServer", StringComparison.OrdinalIgnoreCase)) return true;
            }
            catch (InvalidOperationException) { /* Process exited while being inspected. */ }
            finally { process.Dispose(); }
        }
        return false;
    }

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
