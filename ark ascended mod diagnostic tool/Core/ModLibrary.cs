using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;

namespace AsaModDoctor.Core;

/// <summary>
/// library.json + local\user_info.json for one install.
/// Both files are UTF-8 with BOM, minified, ending in CRLF; Save() writes them back the same way.
/// Diagnostics read library.json only. Token-bearing user_info.json is loaded only when a
/// supported local-client repair is about to edit it; it is never shown or sent anywhere.
/// </summary>
public sealed class ModLibrary
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        // Keep characters like & and ' as the game writes them, instead of & escapes.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private static readonly UTF8Encoding Utf8WithBom = new(encoderShouldEmitUTF8Identifier: true);

    private ModLibrary(GameInstall install, JsonObject libraryRoot, JsonObject? userInfoRoot,
        DateTime libraryWriteTime, DateTime? userInfoWriteTime, string libraryContentHash, string libraryText)
    {
        Install = install;
        LibraryRoot = libraryRoot;
        UserInfoRoot = userInfoRoot;
        LibraryWriteTimeUtc = libraryWriteTime;
        UserInfoWriteTimeUtc = userInfoWriteTime;
        LibraryContentHash = libraryContentHash;
        LibraryText = libraryText;
        Entries = (libraryRoot["installedMods"] as JsonArray ?? new JsonArray())
            .OfType<JsonObject>().Select(o => new ModEntry(o)).ToList();
    }

    public GameInstall Install { get; }
    public JsonObject LibraryRoot { get; }
    public JsonObject? UserInfoRoot { get; private set; }
    public IReadOnlyList<ModEntry> Entries { get; }
    public DateTime LibraryWriteTimeUtc { get; }
    public DateTime? UserInfoWriteTimeUtc { get; private set; }
    public string LibraryContentHash { get; }
    public string LibraryText { get; }
    public bool PreparedForEdit { get; private set; }
    private bool userInfoExisted;
    private string? userInfoHash;

    public static ModLibrary Load(GameInstall install)
    {
        if (install.IsRemote) throw new InvalidOperationException("Use the remote library reader for protocol sources.");
        var libTime = File.GetLastWriteTimeUtc(install.LibraryJsonPath);
        var text = File.ReadAllText(install.LibraryJsonPath);
        var root = JsonNode.Parse(text) as JsonObject
                   ?? throw new InvalidDataException("library.json is not a JSON object.");

        if (root["installedMods"] is not JsonArray)
            throw new InvalidDataException("library.json has no installedMods array.");
        var library = new ModLibrary(install, root, null, libTime, null, ContentHash(text), text);
        install.ObserveBuilds(library.Entries);
        return library;
    }

    public static ModLibrary FromRemote(GameInstall install, byte[] bytes)
    {
        if (!install.IsRemote) throw new ArgumentException("A protocol source is required.");
        var text = Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF');
        var root = JsonNode.Parse(text) as JsonObject;
        if (root?["installedMods"] is not JsonArray) throw new InvalidDataException("Remote library has no installedMods array.");
        return new ModLibrary(install, root, null, DateTime.MinValue, null, ContentHash(text), text);
    }

    public bool MatchesRemoteContent(byte[] bytes) => ContentHash(Encoding.UTF8.GetString(bytes).TrimStart('\uFEFF')) == LibraryContentHash;

    public void PrepareForEdit()
    {
        Install.EnsureLocalClientRepair();
        if (ChangedOnDisk()) throw new IOException("The library changed since loading. Refresh before repairing.");
        try
        {
            if (File.GetAttributes(Install.UserInfoPath).HasFlag(FileAttributes.Directory))
                throw new IOException("user_info.json is a directory, not a file.");
            userInfoExisted = true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            userInfoExisted = false;
        }
        if (userInfoExisted)
        {
            UserInfoWriteTimeUtc = File.GetLastWriteTimeUtc(Install.UserInfoPath);
            var text = File.ReadAllText(Install.UserInfoPath);
            UserInfoRoot = JsonNode.Parse(text) as JsonObject
                ?? throw new InvalidDataException("user_info.json is not a JSON object.");
            userInfoHash = ContentHash(text);
        }
        PreparedForEdit = true;
        if (ChangedOnDisk()) throw new IOException("The library changed while preparing the repair. Refresh and try again.");
    }

    /// <summary>True if the game (or anything else) rewrote either file since it was loaded.</summary>
    public bool ChangedOnDisk()
    {
        if (Install.IsRemote) throw new InvalidOperationException("Remote changes must be checked asynchronously.");
        try
        {
            if (File.GetLastWriteTimeUtc(Install.LibraryJsonPath) != LibraryWriteTimeUtc ||
                ContentHash(File.ReadAllText(Install.LibraryJsonPath)) != LibraryContentHash) return true;
            if (PreparedForEdit)
            {
                var exists = File.Exists(Install.UserInfoPath);
                if (exists != userInfoExisted) return true;
                if (exists && (File.GetLastWriteTimeUtc(Install.UserInfoPath) != UserInfoWriteTimeUtc ||
                    ContentHash(File.ReadAllText(Install.UserInfoPath)) != userInfoHash)) return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private static string ContentHash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>Removes the entry from library.json and (by entry ID) from user_info.json.</summary>
    public void RemoveEntry(ModEntry entry)
    {
        if (LibraryRoot["installedMods"] is JsonArray libMods)
        {
            libMods.Remove(entry.Node);
            RemoveById(libMods, entry.EntryId);
        }
        if (UserInfoRoot?["installedMods"] is JsonArray uiMods)
            RemoveById(uiMods, entry.EntryId);
    }

    public void Save()
    {
        Install.EnsureLocalClientRepair();
        if (!PreparedForEdit) throw new InvalidOperationException("Prepare the local-client repair before saving.");
        if (ChangedOnDisk()) throw new IOException("The library changed before saving. Refresh before repairing.");
        WriteFile(Install.LibraryJsonPath, LibraryRoot);
        if (UserInfoRoot is not null && File.Exists(Install.UserInfoPath))
            WriteFile(Install.UserInfoPath, UserInfoRoot);
    }

    private static void RemoveById(JsonArray arr, string entryId)
    {
        if (string.IsNullOrEmpty(entryId)) return;
        for (var i = arr.Count - 1; i >= 0; i--)
        {
            if (arr[i] is JsonObject o && o["iD"] is JsonValue v && v.TryGetValue<string>(out var id) &&
                string.Equals(id, entryId, StringComparison.OrdinalIgnoreCase))
                arr.RemoveAt(i);
        }
    }

    private static void WriteFile(string path, JsonObject root)
    {
        // Write next to the target, then swap in, so a crash never leaves a half-written library.
        var tmp = path + ".asamoddoctor.tmp";
        File.WriteAllText(tmp, root.ToJsonString(WriteOptions) + "\r\n", Utf8WithBom);
        File.Move(tmp, path, overwrite: true);
    }
}
