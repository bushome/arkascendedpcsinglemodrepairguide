using System.IO;
using System.Text.Json;

namespace AsaModDoctor.Core;

/// <summary>Where the tool keeps its own files. Never inside the game folder.</summary>
internal static class AppPaths
{
    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AsaModDoctor");

    /// <summary>Repair backups. Metadata reconciliation backs up library.json only.</summary>
    public static string Backups => Path.Combine(Root, "backups");

    /// <summary>Library history used for the "Changes since last run" tab.</summary>
    public static string Snapshots => Path.Combine(Root, "snapshots");

    public static string SettingsFile => Path.Combine(Root, "settings.json");
}

internal sealed class AppSettings
{
    private readonly string storagePath = AppPaths.SettingsFile;
    public AppSettings() { }
    internal AppSettings(string storagePath) => this.storagePath = storagePath;
    public string? LastLibraryPath { get; set; }
    public string? LastSourceKey { get; set; }
    public List<DevelopmentBuildPreference> DevelopmentBuilds { get; set; } = [];
    public List<SourceProfile> Sources { get; set; } = [];

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(AppPaths.SettingsFile)) ?? new AppSettings();
                settings.DevelopmentBuilds ??= [];
                settings.Sources ??= [];
                settings.Sources.RemoveAll(s => s is null || string.IsNullOrWhiteSpace(s.LibraryPath));
                settings.DevelopmentBuilds.RemoveAll(p => p is null || string.IsNullOrWhiteSpace(p.LibraryPath) ||
                    p.ProjectId <= 0 || p.InstalledFileId <= 0);
                settings.NormalizeSources();
                return settings;
            }
        }
        catch
        {
            // A broken settings file just means "start fresh".
        }
        return new AppSettings();
    }

    internal void NormalizeSources()
    {
        var normalized = new List<SourceProfile>();
        foreach (var profile in Sources)
        {
            try
            {
                var oldKey = profile.Remote?.SourceKey ?? (profile.ModsRoot is null
                    ? profile.LibraryPath : profile.LibraryPath + "|" + profile.ModsRoot).ToUpperInvariant();
                var canonical = SourceProfile.From(profile.Open());
                var comparison = profile.Remote is null ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (string.Equals(LastSourceKey, oldKey, comparison)) LastSourceKey = canonical.SourceKey;
                for (var index = 0; index < DevelopmentBuilds.Count; index++)
                    if (string.Equals(DevelopmentBuilds[index].LibraryPath, oldKey, comparison))
                        DevelopmentBuilds[index] = DevelopmentBuilds[index] with { LibraryPath = canonical.SourceKey };
                normalized.RemoveAll(s => s.SourceKey == canonical.SourceKey);
                normalized.Add(canonical);
            }
            catch (Exception exception) when (exception is IOException or ArgumentException or NotSupportedException) { }
        }
        Sources = normalized;
    }

    public bool Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(storagePath)!);
            File.WriteAllText(storagePath,
                JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            return true;
        }
        catch
        {
            return false;
        }
    }
}
