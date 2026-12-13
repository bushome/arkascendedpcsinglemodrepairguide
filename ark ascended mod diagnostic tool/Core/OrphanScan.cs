using System.IO;
namespace AsaModDoctor.Core;

/// <summary>
/// Folders in Mods\83374 that no library entry points to, plus leftover partial downloads.
/// Startup cleanup has been observed for an uninstalled project; old-version cleanup is not assumed.
/// </summary>
public static class OrphanScan
{
    public static List<string> CurrentFolders(GameInstall install)
    {
        // An inaccessible/missing root is not a complete empty listing and must not erase history.
        if (!File.GetAttributes(install.GameModsDir).HasFlag(FileAttributes.Directory))
            throw new IOException("The mod root is not an accessible directory.");
        return Directory.GetDirectories(install.GameModsDir)
            .Select(d => Path.GetFileName(d))
            .Where(n => !n.Equals(".temp", StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public static List<string> Find(ModLibrary lib)
    {
        var install = lib.Install;
        var list = new List<string>();
        if (!Directory.Exists(install.GameModsDir)) return list;

        var referenced = lib.Entries
            .Where(e => e.PathOnDisk.Length > 0)
            .Select(e => Path.GetFileName(install.ResolveModPath(e.PathOnDisk)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var byProject = new Dictionary<long, ModEntry>();
        foreach (var e in lib.Entries) byProject.TryAdd(e.ProjectId, e);

        foreach (var dir in Directory.GetDirectories(install.GameModsDir))
        {
            var name = Path.GetFileName(dir);
            try
            {
                if (name.Equals(".temp", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                        list.Add($"Temporary download: {Path.GetFileName(f)} ({Fmt.Bytes(new FileInfo(f).Length)})");
                    continue;
                }
                if (referenced.Contains(name)) continue;

                var who = long.TryParse(name.Split('_')[0], out var pid) && byProject.TryGetValue(pid, out var owner)
                    ? $"an old copy of {owner.Name}"
                    : "a mod that isn't in the library";
                list.Add($"{name}: {who} ({Fmt.Bytes(DiskUtil.DirSize(dir))})");
            }
            catch (Exception ex)
            {
                list.Add($"{name}: couldn't read ({ex.Message})");
            }
        }
        return list;
    }
}
