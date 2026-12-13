using System.IO;

namespace AsaModDoctor.Core;

public sealed record ScannedMod(ModEntry Entry, HealthResult Health, DateTimeOffset? BuildDate, bool Suppressed);
public sealed record LibraryScanResult(ModLibrary Library, List<ScannedMod> Rows, List<string> Orphans,
    SnapshotResult? Snapshot, string? SnapshotError, CosmeticSettings Cosmetics);

/// <summary>The shared filesystem diagnostic flow for clients, servers, and network shares.</summary>
public static class LibraryScan
{
    public static LibraryScanResult Run(GameInstall install, IReadOnlyList<DevelopmentBuildPreference> preferences,
        bool captureHistory = true)
    {
        var library = ModLibrary.Load(install);
        var cosmetics = CosmeticSettings.Load(install);
        var rows = new List<ScannedMod>();
        foreach (var entry in library.Entries)
        {
            var health = HealthCheck.Check(entry, install, preferences.Any(p => p.Matches(install.SourceKey, entry)));
            var built = health.FolderExists && health.FolderPath is not null
                ? DiskUtil.ReadBuildDate(health.FolderPath, entry.Modules) : null;
            var suppressed = cosmetics.Suppressed.Contains(entry.ProjectId);
            if (!install.IsServer && entry.DynamicContent && health.FolderExists)
                health.Add(Severity.Info, "Dynamic download: the game's mod browser doesn't list it, so it has no Uninstall button there. " +
                    "To remove it: suppress it in the game's Cosmetics settings and use \"uninstall suppressed cosmetics\" from the main menu, or use Remove here.");
            if (!install.IsServer && suppressed && health.FolderExists)
                health.Add(Severity.Info, "Suppressed in the game's Cosmetics settings, but its files are still on disk. " +
                    "The game's \"uninstall suppressed cosmetics\" button (main menu only, not in a session) removes it, or use Remove here.");
            rows.Add(new ScannedMod(entry, health, built, suppressed));
        }

        var orphans = OrphanScan.Find(library);
        if (library.ChangedOnDisk())
            throw new IOException("The library changed during scanning. Refresh and try again.");
        SnapshotResult? snapshot = null;
        string? snapshotError = null;
        if (captureHistory)
        {
            try { snapshot = Snapshots.CompareAndSave(library, OrphanScan.CurrentFolders(install)); }
            catch (Exception exception) { snapshotError = exception.Message; }
        }
        return new LibraryScanResult(library, rows, orphans, snapshot, snapshotError, cosmetics);
    }
}
