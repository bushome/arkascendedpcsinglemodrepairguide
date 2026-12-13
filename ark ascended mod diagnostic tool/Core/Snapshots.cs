using System.IO;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace AsaModDoctor.Core;

public sealed record LibraryChange(Severity Severity, string Text);

public sealed record SnapshotResult(DateTime? PreviousTimeUtc, IReadOnlyList<LibraryChange> Changes, bool IsFirstRun);

/// <summary>
/// Library history. Each load compares library.json and the list of mod folders with the last
/// saved copy, then saves a new copy if anything changed. Shows exactly what the game did between
/// runs, e.g. for the "mods uninstall themselves" reports. Only library.json and folder names are
/// stored (never user_info.json, which holds the sign-in token).
/// </summary>
public static class Snapshots
{
    private const int Keep = 60;
    private const string TimeFormat = "yyyyMMdd-HHmmss";

    public static SnapshotResult CompareAndSave(ModLibrary lib, IReadOnlyCollection<string> currentFolders, bool remoteChecked = false)
    {
        var dir = DirFor(lib.Install);
        Directory.CreateDirectory(dir);

        var latest = Directory.GetDirectories(dir).OrderBy(d => d, StringComparer.Ordinal).LastOrDefault();
        if (lib.Install.IsRemote ? !remoteChecked : lib.ChangedOnDisk())
            throw new IOException("The library changed or was not checked; history was not saved. Refresh to retry.");
        var currentText = lib.LibraryText;

        if (latest is null)
        {
            Save(dir, currentText, currentFolders);
            return new SnapshotResult(null, [], true);
        }

        var prevText = File.ReadAllText(Path.Combine(latest, "library.json"));
        var foldersFile = Path.Combine(latest, "folders.txt");
        var prevFolders = new HashSet<string>(
            File.Exists(foldersFile) ? File.ReadAllLines(foldersFile).Where(l => l.Length > 0) : Enumerable.Empty<string>(),
            lib.Install.IsRemote ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        var changes = Diff(Parse(prevText), lib.Entries, prevFolders, currentFolders, lib.Install);

        if (currentText != prevText || !prevFolders.SetEquals(currentFolders))
            Save(dir, currentText, currentFolders);

        return new SnapshotResult(ParseTime(Path.GetFileName(latest)), changes, false);
    }

    public static string DirFor(GameInstall install)
    {
        var identity = install.IsRemote ? install.SourceKey : install.SourceKey.ToLowerInvariant();
        var key = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(identity)))[..12];
        return Path.Combine(AppPaths.Snapshots, key);
    }

    private static void Save(string dir, string libraryText, IReadOnlyCollection<string> folders)
    {
        var name = DateTime.UtcNow.ToString(TimeFormat, CultureInfo.InvariantCulture);
        var target = Path.Combine(dir, name);
        for (var n = 1; Directory.Exists(target); n++) target = Path.Combine(dir, $"{name}-{n}");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "library.json"), libraryText, new UTF8Encoding(true));
        File.WriteAllLines(Path.Combine(target, "folders.txt"), folders.OrderBy(f => f, StringComparer.OrdinalIgnoreCase));

        foreach (var old in Directory.GetDirectories(dir).OrderByDescending(d => d, StringComparer.Ordinal).Skip(Keep))
        {
            try { Directory.Delete(old, recursive: true); }
            catch { /* best effort */ }
        }
    }

    private static List<ModEntry> Parse(string text)
    {
        try
        {
            return (JsonNode.Parse(text)?["installedMods"] as JsonArray)?
                   .OfType<JsonObject>().Select(o => new ModEntry(o)).ToList() ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static DateTime? ParseTime(string folderName) =>
        DateTime.TryParseExact(folderName.Length >= TimeFormat.Length ? folderName[..TimeFormat.Length] : folderName,
            TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var t) ? t : null;

    private static List<LibraryChange> Diff(List<ModEntry> prev, IReadOnlyList<ModEntry> cur,
        HashSet<string> prevFolders, IReadOnlyCollection<string> curFolders, GameInstall install)
    {
        var changes = new List<LibraryChange>();
        var p = ById(prev);
        var c = ById(cur);

        var removed = p.Keys.Where(k => !c.ContainsKey(k)).Select(k => p[k]).ToList();
        var added = c.Keys.Where(k => !p.ContainsKey(k)).Select(k => c[k]).ToList();

        foreach (var r in removed)
        {
            // A reinstall replaces the entry with a new ID for the same project.
            var again = added.FirstOrDefault(a => a.ProjectId == r.ProjectId);
            if (again is not null)
            {
                added.Remove(again);
                changes.Add(new(Severity.Info, $"{again.Name}: reinstalled (new library entry, status {again.Status})."));
            }
            else
            {
                changes.Add(new(Severity.Warning, $"{r.Name}: removed from the library."));
            }
        }

        foreach (var a in added)
            changes.Add(new(StatusSeverity(a.Status), $"{a.Name}: added (status {a.Status})."));

        foreach (var (id, now) in c)
        {
            if (!p.TryGetValue(id, out var before)) continue;
            if (before.Status != now.Status)
                changes.Add(new(StatusSeverity(now.Status), $"{now.Name}: status {Show(before.Status)} → {Show(now.Status)}."));
            if (before.InstalledFileId != now.InstalledFileId)
                changes.Add(new(Severity.Info, $"{now.Name}: installed file {before.InstalledFileId} → {now.InstalledFileId}."));
            else if (before.PathOnDisk != now.PathOnDisk)
                changes.Add(new(Severity.Warning, $"{now.Name}: folder {Show(before.PathOnDisk)} → {Show(now.PathOnDisk)}."));
            if (before.Enabled != now.Enabled)
                changes.Add(new(Severity.Info, $"{now.Name}: {(now.Enabled ? "enabled" : "disabled")}."));
        }

        // A folder vanishing is expected after an uninstall or update. It's a problem only if
        // the library still points at it.
        var curSet = new HashSet<string>(curFolders, install.IsRemote ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var gone in prevFolders.Where(f => !curSet.Contains(f)))
        {
            var owner = cur.FirstOrDefault(e => e.PathOnDisk.Length > 0 &&
                string.Equals(install.ModFolderName(e.PathOnDisk), gone,
                    install.IsRemote ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase));
            if (owner is not null)
                changes.Add(new(Severity.Error, $"{owner.Name}: its folder {gone} was deleted, but the library still lists it."));
        }

        return changes.OrderByDescending(x => x.Severity).ToList();
    }

    private static Dictionary<string, ModEntry> ById(IEnumerable<ModEntry> entries)
    {
        var d = new Dictionary<string, ModEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
            if (e.EntryId.Length > 0) d.TryAdd(e.EntryId, e);
        return d;
    }

    private static Severity StatusSeverity(string status) => status switch
    {
        "Normal" => Severity.Info,
        "OutOfDate" => Severity.Warning,
        _ => Severity.Error,
    };

    private static string Show(string s) => s.Length == 0 ? "(none)" : s;
}
