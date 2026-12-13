using System.IO;
using System.Globalization;
using System.Runtime.InteropServices;

namespace AsaModDoctor.Core;

/// <summary>
/// Existing reset/remove repairs. MetadataRepair handles the separate library-only reconciliation transaction.
/// Rules (all from testing on a real install):
///  - The game must be closed (it rewrites library.json while it runs).
///  - Both files are backed up to %LOCALAPPDATA%\AsaModDoctor\backups first.
///  - Removing a mod deletes its folder FIRST, then its entries, as in the manual repair guide.
///  - A mod folder is never left without a library entry: the game deletes such folders at launch.
///  - Nothing outside ...\Mods\83374 is ever deleted. Deletes go to the Recycle Bin.
/// </summary>
public static class LibraryEditor
{
    public static string Backup(GameInstall install)
    {
        install.EnsureLocalClientRepair();
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var dir = Path.Combine(AppPaths.Backups, stamp);
        for (var n = 1; Directory.Exists(dir); n++) dir = Path.Combine(AppPaths.Backups, $"{stamp}-{n}");
        Directory.CreateDirectory(dir);

        File.Copy(install.LibraryJsonPath, Path.Combine(dir, "library.json"));
        if (File.Exists(install.UserInfoPath))
            File.Copy(install.UserInfoPath, Path.Combine(dir, "user_info.json"));
        File.WriteAllText(Path.Combine(dir, "restore-to.txt"),
            $"library.json   -> {install.LibraryJsonPath}\r\nuser_info.json -> {install.UserInfoPath}\r\n");
        return dir;
    }

    /// <summary>Sets an entry's status (used for Invalid → Normal/OutOfDate after the files verify).</summary>
    public static string SetStatus(ModLibrary lib, ModEntry entry, string newStatus)
    {
        if (!lib.Entries.Contains(entry)) throw new InvalidOperationException("The selected entry does not belong to this library.");
        lib.PrepareForEdit();
        var backup = Backup(lib.Install);
        entry.SetStatus(newStatus);
        lib.Save();
        return backup;
    }

    /// <summary>
    /// The folder(s) that belong to an entry. Uses pathOnDisk; if that's empty (unfinished install),
    /// falls back to Mods\83374\&lt;projectId&gt;_* folders no other entry uses, like the manual guide.
    /// </summary>
    public static List<string> FoldersFor(ModLibrary lib, ModEntry entry)
    {
        var install = lib.Install;
        var list = new List<string>();

        if (entry.PathOnDisk.Length > 0)
        {
            var p = install.ResolveModPath(entry.PathOnDisk);
            if (Directory.Exists(p)) list.Add(p);
        }
        else if (entry.ProjectId > 0 && Directory.Exists(install.GameModsDir))
        {
            var usedByOthers = lib.Entries
                .Where(x => !ReferenceEquals(x, entry) && x.PathOnDisk.Length > 0)
                .Select(x => Path.GetFileName(install.ResolveModPath(x.PathOnDisk)))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var d in Directory.GetDirectories(install.GameModsDir, $"{entry.ProjectId}_*"))
                if (!usedByOthers.Contains(Path.GetFileName(d))) list.Add(d);
        }

        return list.Where(p => DiskUtil.IsInside(p, install.GameModsDir)).ToList();
    }

    /// <summary>Removes a mod completely: same end state as the in-game Uninstall.</summary>
    public static string RemoveMod(ModLibrary lib, ModEntry entry, IReadOnlyList<string> folders) =>
        RemoveMods(lib, [new RemovalPlan(entry, folders)]);

    /// <summary>
    /// Removes several mods with one backup and one save. For each mod: folder(s) to the Recycle
    /// Bin first, then its entries. If a delete fails part-way, the mods already done are saved
    /// before the error is passed on, so the library never points at deleted folders.
    /// </summary>
    public static string RemoveMods(ModLibrary lib, IReadOnlyList<RemovalPlan> plan)
    {
        if (plan.Any(item => !lib.Entries.Contains(item.Entry)))
            throw new InvalidOperationException("A selected entry does not belong to this library.");
        lib.PrepareForEdit();
        var install = lib.Install;
        var backup = Backup(install);
        var done = 0;
        try
        {
            foreach (var item in plan)
            {
                foreach (var f in item.Folders)
                {
                    if (!DiskUtil.IsInside(f, install.GameModsDir))
                        throw new InvalidOperationException($"Refusing to delete {f}: it isn't inside {install.GameModsDir}.");
                    RecycleBin.Delete(f);
                }

                if (item.Entry.TempFile.Length > 0)
                {
                    var tmp = install.ResolveTempPath(item.Entry.TempFile);
                    if (File.Exists(tmp) && DiskUtil.IsInside(tmp, install.GameModsDir))
                        RecycleBin.Delete(tmp);
                }

                lib.RemoveEntry(item.Entry);
                done++;
            }
        }
        catch
        {
            if (done > 0) lib.Save();
            throw;
        }

        lib.Save();
        return backup;
    }
}

public sealed record RemovalPlan(ModEntry Entry, IReadOnlyList<string> Folders);

/// <summary>Deletes via the shell so files go to the Recycle Bin (warns if too big to recycle).</summary>
internal static class RecycleBin
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_WANTNUKEWARNING = 0x4000;

    public static void Delete(string path)
    {
        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = Path.GetFullPath(path) + "\0", // list must end in a double null
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_WANTNUKEWARNING,
        };
        var rc = SHFileOperation(ref op);
        if (rc != 0 || op.fAnyOperationsAborted)
            throw new IOException($"Couldn't move \"{path}\" to the Recycle Bin (code 0x{rc:X}). Nothing else was changed after this point.");
        if (Directory.Exists(path) || File.Exists(path))
            throw new IOException($"\"{path}\" is still there after deleting.");
    }
}
