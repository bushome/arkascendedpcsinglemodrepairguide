using System.IO;
using System.Text.Json.Nodes;

namespace AsaModDoctor.Core;

public sealed record ModuleInfo(string Name, uint Fingerprint);

/// <summary>
/// Read-only view over one installedMods[] object in library.json. The underlying JsonObject is
/// kept as-is so that saving writes back every field the game wrote, untouched.
/// </summary>
public sealed class ModEntry
{
    public ModEntry(JsonObject node) => Node = node;

    public JsonObject Node { get; }

    private JsonObject? Details => Node["details"] as JsonObject;
    private JsonObject? InstalledFile => Node["installedFile"] as JsonObject;
    private JsonObject? LatestFile => Node["latestUpdatedFile"] as JsonObject;
    private JsonObject? DownloadInfo => Node["downloadInfo"] as JsonObject;
    private JsonObject? Premium => Details?["premiumDetails"] as JsonObject;

    /// <summary>The game's own key for this entry (32 hex chars). Shared with user_info.json.</summary>
    public string EntryId => Str(Node, "iD");
    public string Status => Str(Node, "status");
    public string PathOnDisk => Str(Node, "pathOnDisk");
    public string DateInstalled => Str(Node, "dateInstalled");
    public bool Enabled => Bool(Node, "enabled", true);
    public bool DynamicContent => Bool(Node, "dynamicContent");
    public bool Unmanaged => Bool(Node, "unmanaged");

    public long ProjectId => Long(Details, "iD");
    public string Name => Str(Details, "name") is { Length: > 0 } n ? n : $"Project {ProjectId}";
    public string Slug => Str(Details, "slug");
    public string WebsiteUrl => (Details?["links"] as JsonObject) is { } links ? Str(links, "websiteUrl") : "";

    public bool IsPremium => Bool(Premium, "isPremium");
    public bool IsFreemium => Bool(Premium, "isFreemium");

    public long InstalledFileId => Long(InstalledFile, "iD");
    public long InstalledFileModId => Long(InstalledFile, "modId");
    public string InstalledFileName => Str(InstalledFile, "displayName");
    public string InstalledArchiveName => Str(InstalledFile, "filename");
    public string InstalledFileStatus => Str(InstalledFile, "fileStatus");
    public string InstalledReleaseType => Str(InstalledFile, "releaseType");
    public string ProjectStatus => Str(Details, "status");
    public long ExpectedSizeOnDisk => Long(InstalledFile, "fileSizeOnDisk");
    public long LatestFileId => Long(LatestFile, "iD");

    public string TempFile => Str(DownloadInfo, "tempFile");
    public long DownloadTotalBytes => Long(DownloadInfo, "fileSizeInBytes");

    public long DownloadedBytes
    {
        get
        {
            long total = 0;
            if (DownloadInfo?["downloaded"] is JsonArray ranges)
                foreach (var r in ranges.OfType<JsonObject>())
                    total += Math.Max(0, Long(r, "to_bytes") - Long(r, "from_bytes") + 1);
            return total;
        }
    }

    public IReadOnlyList<ModuleInfo> Modules
    {
        get
        {
            var list = new List<ModuleInfo>();
            if (InstalledFile?["modules"] is JsonArray arr)
                foreach (var m in arr.OfType<JsonObject>())
                    list.Add(new ModuleInfo(Str(m, "name"), unchecked((uint)Long(m, "fingerprint"))));
            return list;
        }
    }

    public string CurseForgeUrl =>
        WebsiteUrl.Length > 0 ? WebsiteUrl :
        Slug.Length > 0 ? $"https://www.curseforge.com/ark-survival-ascended/mods/{Slug}" :
        $"https://www.curseforge.com/projects/{ProjectId}";

    public void SetStatus(string status) => Node["status"] = status;

    private static string Str(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static long Long(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.TryGetValue<long>(out var l) ? l : 0;

    private static bool Bool(JsonObject? o, string key, bool fallback = false) =>
        o?[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;
}
