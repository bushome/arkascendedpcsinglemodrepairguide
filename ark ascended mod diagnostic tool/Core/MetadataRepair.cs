using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AsaModDoctor.Core;

/// <summary>An exact, source-bound preview. Applying it always repeats live verification.</summary>
public sealed class MetadataRepairPlan
{
    internal MetadataRepairPlan(ModLibrary library, ModEntry entry, PublicTarget target, byte[] original,
        byte[] replacement, IReadOnlyList<MetadataChange> changes)
    { Library = library; Entry = entry; Target = target; Original = original; Replacement = replacement; Changes = changes; }
    internal ModLibrary Library { get; }
    internal ModEntry Entry { get; }
    internal PublicTarget Target { get; }
    internal byte[] Original { get; }
    internal byte[] Replacement { get; }
    public IReadOnlyList<MetadataChange> Changes { get; }
}

public sealed record MetadataRepairResult(string BackupDirectory, long FileId);

/// <summary>One-file metadata transaction. No user-info access, content download, or mod-file writes.</summary>
public static class MetadataRepair
{
    // Copy the known file-record schema; retain future/unknown fields in the destination record.
    private static readonly string[] FileFields = ["iD", "gameId", "modId", "isAvailable", "displayName", "filename",
        "releaseType", "fileStatus", "hashes", "fileDate", "fileLength", "fileSizeOnDisk", "downloadCount", "downloadUrl",
        "gameVersions", "sortableGameVersions", "dependencies", "exposeAsAlternative", "parentProjectFileId",
        "alternateFileId", "isServerPack", "serverPackFileId", "fileFingerprint", "modules", "cookingInfo"];
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static MetadataRepairPlan Preview(ModLibrary library, ModEntry entry, PublicTarget target, bool intentional)
    {
        library.Install.EnsureLocalClientRepair();
        if (library.Install.Platform == GamePlatform.Unknown)
            throw new IOException("Metadata repair requires a recognized local Windows or Game Pass client library.");
        if (!library.Entries.Contains(entry) || library.ChangedOnDisk())
            throw new IOException("The library or selection changed. Refresh and verify again.");
        if (intentional) throw new IOException("Clear intentional test-build selection before considering a public-release repair.");
        if (entry.Status is not ("Normal" or "OutOfDate") || entry.Unmanaged || entry.InstalledReleaseType != "Release" ||
            entry.InstalledFileModId != entry.ProjectId || entry.Node["installedFile"]?["gameId"]?.GetValue<long>() != 83374 ||
            entry.Node["details"]?["gameId"]?.GetValue<long>() != 83374)
            throw new IOException("This entry's installation state, ownership of the record, or file identity does not support metadata reconciliation.");
        if (target.ProjectId != entry.ProjectId || target.FileId != entry.InstalledFileId ||
            target.Platform != (library.Install.Platform == GamePlatform.Xbox ? PublicPlatform.WindowsGdk : PublicPlatform.Windows) ||
            target.FileName != entry.InstalledArchiveName || target.InstalledSize != entry.ExpectedSizeOnDisk ||
            target.InstalledSize <= 0 || target.Modules.Count == 0 || target.PublicationStatus is not ("Approved" or "Released") ||
            !target.Modules.OrderBy(m => m.Name, StringComparer.Ordinal).SequenceEqual(entry.Modules.OrderBy(m => m.Name, StringComparer.Ordinal)))
            throw new IOException("The live target does not agree with the candidate's platform, identity, publication, size, or modules.");

        var original = File.ReadAllBytes(library.Install.LibraryJsonPath);
        var bom = original.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) ? 3 : 0;
        var text = new UTF8Encoding(false, true).GetString(original, bom, original.Length - bom);
        if (text != library.LibraryText) throw new IOException("The library changed before creating the repair preview.");
        using var document = JsonDocument.Parse(original.AsMemory(bom));
        UniqueProperties(document.RootElement);
        var root = JsonNode.Parse(text)!.AsObject();
        var index = library.Entries.ToList().IndexOf(entry);
        var entries = root["installedMods"]!.AsArray();
        if (entries.Count != library.Entries.Count || entry.EntryId.Length == 0 ||
            entries.OfType<JsonObject>().Count(n => n["iD"] is JsonValue idValue && idValue.TryGetValue<string>(out var id) && id == entry.EntryId) != 1 ||
            !JsonNode.DeepEquals(entries[index], entry.Node))
            throw new IOException("The selected entry is ambiguous or changed. Refresh before repairing.");
        var changed = entries[index]!.AsObject();
        var cachedFiles = changed["details"]?["latestFiles"] as JsonArray;
        var references = cachedFiles?.OfType<JsonObject>()
            .Where(n => n["iD"] is JsonValue idValue && idValue.TryGetValue<long>(out var id) && id == entry.InstalledFileId).ToArray() ?? [];
        if (references.Length > 1 || references.Any(r => r["modId"]?.GetValue<long>() != entry.ProjectId ||
            r["gameId"]?.GetValue<long>() != 83374 || !MetadataAssessment.SameContent(entry.Node["installedFile"]!.AsObject(), r)))
            throw new IOException("The cached same-file reference is ambiguous or disagrees on identity/content. Resolve it separately.");
        var reference = changed["installedFile"]!.DeepClone().AsObject();
        reference["fileStatus"] = target.PublicationStatus;
        if (entry.LatestFileId == target.FileId && changed["latestUpdatedFile"] is JsonObject sameFile &&
            sameFile.ContainsKey("modules") && !MetadataAssessment.SameContent(entry.Node["installedFile"]!.AsObject(), sameFile))
            throw new IOException("The same-ID latest-known record disagrees on content metadata. Resolve it separately.");
        var edits = new Dictionary<string, JsonNode>();
        var prefix = "/installedMods/" + index;
        var changes = new List<MetadataChange>();
        if (entry.InstalledFileStatus != target.PublicationStatus)
        {
            changed["installedFile"]!["fileStatus"] = target.PublicationStatus;
            edits.Add(prefix + "/installedFile/fileStatus", JsonValue.Create(target.PublicationStatus)!);
            changes.Add(new("Installed publication status", entry.InstalledFileStatus, target.PublicationStatus));
        }
        if (entry.LatestFileId != target.FileId)
        {
            var latest = changed["latestUpdatedFile"] as JsonObject ?? throw new IOException("The latest-known record is missing or invalid.");
            foreach (var name in FileFields)
            {
                if (reference.TryGetPropertyValue(name, out var value)) latest[name] = value?.DeepClone();
                else latest.Remove(name); // Do not carry an old build's known metadata into the current build.
            }
            edits.Add(prefix + "/latestUpdatedFile", latest);
            changes.Add(new("Latest-known file", entry.LatestFileId.ToString(), target.FileId.ToString()));
        }
        else if (changed["latestUpdatedFile"] is JsonObject latest && latest["fileStatus"] is JsonValue latestStatus &&
            latestStatus.TryGetValue<string>(out var latestPublication) && latestPublication != target.PublicationStatus)
        {
            latest["fileStatus"] = target.PublicationStatus;
            edits.Add(prefix + "/latestUpdatedFile/fileStatus", JsonValue.Create(target.PublicationStatus)!);
            changes.Add(new("Latest-known publication status", latestPublication, target.PublicationStatus));
        }
        if (references.SingleOrDefault() is { } cached && cached["fileStatus"] is JsonValue cachedStatus &&
            cachedStatus.TryGetValue<string>(out var cachedPublication) && cachedPublication != target.PublicationStatus)
        {
            cached["fileStatus"] = target.PublicationStatus;
            edits.Add(prefix + "/details/latestFiles/" + cachedFiles!.IndexOf(cached) + "/fileStatus", JsonValue.Create(target.PublicationStatus)!);
            changes.Add(new("Cached project file publication", cachedPublication, target.PublicationStatus));
        }
        if (entry.Status == "OutOfDate")
        {
            changed["status"] = "Normal";
            edits.Add(prefix + "/status", JsonValue.Create("Normal")!);
            changes.Add(new("Game status", "OutOfDate", "Normal"));
        }
        if (changes.Count == 0) throw new IOException("The supported metadata fields already agree with the live public target. No repair is needed.");
        var replacement = Patch(original, bom, edits);
        if (!JsonNode.DeepEquals(JsonNode.Parse(new UTF8Encoding(false, true).GetString(replacement, bom, replacement.Length - bom)), root))
            throw new IOException("The staged metadata did not match the exact preview.");
        return new(library, entry, target, original, replacement, changes.AsReadOnly());
    }

    public static Task<MetadataRepairResult> ApplyAsync(MetadataRepairPlan plan, ICurseForgeCatalog catalog,
        string apiKey, IProgress<string>? phase, CancellationToken token) =>
        ApplyCoreAsync(plan, catalog, apiKey, phase, token, new RepairEnvironment());

    internal sealed class RepairEnvironment
    {
        internal Func<bool> IsGameRunning { get; init; } = GameProcess.IsGameRunning;
        internal string BackupRoot { get; init; } = AppPaths.Backups;
        internal Action<string>? Checkpoint { get; init; }
    }

    internal static async Task<MetadataRepairResult> ApplyCoreAsync(MetadataRepairPlan plan, ICurseForgeCatalog catalog,
        string apiKey, IProgress<string>? phase, CancellationToken token, RepairEnvironment environment)
    {
        var library = plan.Library;
        var source = library.Install;
        source.EnsureLocalClientRepair();
        void ClosedGame()
        {
            if (environment.IsGameRunning()) throw new IOException("ARK is running. Close the game completely before repairing metadata.");
        }
        ClosedGame(); token.ThrowIfCancellationRequested();
        var currentPlan = Preview(library, plan.Entry, plan.Target, false);
        if (!currentPlan.Original.SequenceEqual(plan.Original) || !currentPlan.Replacement.SequenceEqual(plan.Replacement))
            throw new IOException("The repair preview changed. Review it again before applying.");
        // Hold the existing library against in-place writes throughout verification.
        using var libraryGuard = new FileStream(source.LibraryJsonPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        DiskUtil.EnsureNoReparsePoints(source.LibraryJsonPath, Path.GetPathRoot(source.LibraryJsonPath)!);
        var folder = source.ResolveModPath(plan.Entry.PathOnDisk);
        if (!DiskUtil.IsInside(folder, source.GameModsDir)) throw new IOException("The recorded mod folder is outside the configured mod directory.");
        DiskUtil.EnsureNoReparsePoints(folder, Path.GetPathRoot(folder)!);
        var locks = new List<FileStream>();
        var temporary = source.LibraryJsonPath + "." + Guid.NewGuid().ToString("N") + ".asamoddoctor.tmp";
        string? backup = null;
        try
        {
            phase?.Report("Locking installed files against changes during repair…");
            var inventory = Inventory(folder);
            if (inventory.Length > 8192) throw new IOException("This install has too many files for the protected metadata repair. No changes were made.");
            foreach (var path in inventory)
            {
                token.ThrowIfCancellationRequested();
                DiskUtil.EnsureNoReparsePoints(path, source.GameModsDir);
                locks.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read));
            }
            var verified = await ReferenceVerification.VerifyAsync(library, plan.Entry, plan.Target, catalog,
                apiKey, null, null, phase, token).ConfigureAwait(false);
            if (!verified.Match) throw new IOException("Repair stopped: " + verified.Detail);
            environment.Checkpoint?.Invoke("verified");
            ClosedGame(); token.ThrowIfCancellationRequested();
            if (!inventory.SequenceEqual(Inventory(folder)) || library.ChangedOnDisk())
                throw new IOException("The library or file inventory changed. Refresh and verify again.");
            backup = Path.Combine(environment.BackupRoot, "metadata-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(backup);
            DurableWrite(Path.Combine(backup, "library.json"), plan.Original);
            File.WriteAllText(Path.Combine(backup, "restore-to.txt"),
                $"With ARK closed, restore library.json to:\r\n{source.LibraryJsonPath}\r\nNo user_info.json or mod files were edited.\r\n");
            if (!File.ReadAllBytes(Path.Combine(backup, "library.json")).SequenceEqual(plan.Original))
                throw new IOException("The metadata backup could not be verified.");
            environment.Checkpoint?.Invoke("backed-up");
            DurableWrite(temporary, plan.Replacement);
            if (!File.ReadAllBytes(temporary).SequenceEqual(plan.Replacement)) throw new IOException("The staged metadata could not be verified.");
            phase?.Report("Rechecking the public target before committing metadata…");
            var finalTarget = await catalog.LookupAsync(plan.Entry.ProjectId, plan.Target.Platform, apiKey, token).ConfigureAwait(false);
            if (finalTarget.Signature != plan.Target.Signature) throw new IOException("The public target changed. Repeat the lookup and verification.");
            ClosedGame(); token.ThrowIfCancellationRequested();
            environment.Checkpoint?.Invoke("before-commit");
            ClosedGame(); token.ThrowIfCancellationRequested();
            if (!inventory.SequenceEqual(Inventory(folder)) || library.ChangedOnDisk() ||
                !File.ReadAllBytes(source.LibraryJsonPath).SequenceEqual(plan.Original))
                throw new IOException("The library or installed files changed before saving. No repair was committed.");
            // File.Replace captures the exact file displaced by the atomic swap as a second recovery copy.
            var displaced = temporary + ".rollback"; // ReplaceFile requires its backup on the game's volume.
            try
            {
                File.Replace(temporary, source.LibraryJsonPath, displaced);
                environment.Checkpoint?.Invoke("replaced");
                if (!File.ReadAllBytes(displaced).SequenceEqual(plan.Original) ||
                    !File.ReadAllBytes(source.LibraryJsonPath).SequenceEqual(plan.Replacement))
                    throw new IOException("Concurrent metadata replacement was detected.");
                var saved = ModLibrary.Load(source);
                var savedEntry = saved.Entries.Single(e => e.EntryId == plan.Entry.EntryId);
                if (MetadataAssessment.For(savedEntry).IsInconsistent || savedEntry.Status != "Normal" ||
                    savedEntry.LatestFileId != plan.Target.FileId || savedEntry.InstalledFileStatus != plan.Target.PublicationStatus)
                    throw new IOException("Saved metadata failed validation.");
            }
            catch
            {
                // Never overwrite a new external change during recovery.
                libraryGuard.Dispose(); // The original handle now names the rollback file; release it before restoring.
                if (!File.Exists(source.LibraryJsonPath) && File.Exists(displaced))
                    File.Move(displaced, source.LibraryJsonPath);
                else if (File.Exists(displaced) && File.ReadAllBytes(source.LibraryJsonPath).SequenceEqual(plan.Replacement))
                {
                    var rejected = temporary + ".rejected";
                    File.Replace(displaced, source.LibraryJsonPath, rejected);
                    File.Copy(rejected, Path.Combine(backup, "rejected-repair.json"));
                    File.Delete(rejected);
                }
                throw new IOException($"Metadata repair could not be validated. Recovery copies are in {backup}; any additional recovery file is {displaced}. Refresh before continuing.");
            }
            File.Copy(displaced, Path.Combine(backup, "library-before-swap.json"));
            File.Delete(displaced);
            return new(backup, plan.Target.FileId);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new IOException(exception.Message + (backup is null ? "" : $" Backup: {backup}"), exception);
        }
        finally
        {
            foreach (var file in locks) file.Dispose();
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* Recovery copies remain available. */ }
        }
    }

    private static string[] Inventory(string folder) => DiskUtil.SafeFiles(folder).Order(StringComparer.Ordinal).ToArray();
    private static void DurableWrite(string path, byte[] bytes)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        file.Write(bytes); file.Flush(true);
    }
    private static void UniqueProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new IOException("Duplicate JSON properties prevent an unambiguous metadata repair.");
                UniqueProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array) foreach (var item in element.EnumerateArray()) UniqueProperties(item);
    }
    private sealed record Edit(int Start, int Length, byte[] Bytes);
    private static byte[] Patch(byte[] original, int bom, Dictionary<string, JsonNode> replacements)
    {
        var edits = new List<Edit>();
        var reader = new Utf8JsonReader(original.AsSpan(bom)); reader.Read();
        Locate(ref reader, "", replacements, edits, bom);
        if (edits.Count != replacements.Count) throw new IOException("A repair field could not be located unambiguously.");
        using var output = new MemoryStream(); var offset = 0;
        foreach (var edit in edits.OrderBy(e => e.Start))
        {
            output.Write(original, offset, edit.Start - offset); output.Write(edit.Bytes); offset = edit.Start + edit.Length;
        }
        output.Write(original, offset, original.Length - offset); return output.ToArray();
    }
    private static void Locate(ref Utf8JsonReader reader, string path, Dictionary<string, JsonNode> replacements, List<Edit> edits, int bom)
    {
        if (replacements.TryGetValue(path, out var value))
        {
            var start = reader.TokenStartIndex; reader.Skip();
            edits.Add(new(checked((int)start + bom), checked((int)(reader.BytesConsumed - start)), Encoding.UTF8.GetBytes(value.ToJsonString(JsonOptions))));
        }
        else if (reader.TokenType == JsonTokenType.StartObject)
        {
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var name = reader.GetString()!.Replace("~", "~0").Replace("/", "~1"); reader.Read();
                Locate(ref reader, path + "/" + name, replacements, edits, bom);
            }
        }
        else if (reader.TokenType == JsonTokenType.StartArray)
        {
            var index = 0;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) Locate(ref reader, path + "/" + index++, replacements, edits, bom);
        }
    }
}
