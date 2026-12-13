using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AsaModDoctor.Core;

public sealed class ServerEntryRemovalPlan
{
    internal ServerEntryRemovalPlan(ModLibrary library, ModEntry entry, byte[] original, byte[] replacement)
    { Library = library; Entry = entry; Original = original; Replacement = replacement; }
    internal ModLibrary Library { get; }
    internal ModEntry Entry { get; }
    internal byte[] Original { get; }
    internal byte[] Replacement { get; }
}

/// <summary>
/// Removes one leftover server library record after its files were removed elsewhere.
/// Filesystem sources only; never loads user_info.json or deletes mod/download content.
/// </summary>
public static class ServerEntryRemoval
{
    public static ServerEntryRemovalPlan Preview(ModLibrary library, ModEntry entry)
    {
        var source = library.Install;
        if (!source.CanRemoveServerEntries)
            throw new InvalidOperationException("Stale server-entry removal requires a local or network-share server library.");
        if (!library.Entries.Contains(entry) || string.IsNullOrWhiteSpace(entry.EntryId) ||
            library.Entries.Count(e => e.EntryId.Equals(entry.EntryId, StringComparison.OrdinalIgnoreCase)) != 1)
            throw new IOException("The selected entry is ambiguous or belongs to another library. Refresh before continuing.");
        if (entry.Status is not ("Normal" or "Invalid" or "OutOfDate" or "Uninstalled") ||
            entry.ProjectId <= 0 || entry.InstalledFileId <= 0 || entry.InstalledFileModId != entry.ProjectId)
            throw new IOException("Only previously installed entries can be removed here. Resolve pending or incomplete installations through the server manager.");
        CheckMissingContent(source, entry);
        DiskUtil.EnsureNoReparsePoints(source.LibraryJsonPath, Path.GetPathRoot(source.LibraryJsonPath)!);
        if (library.ChangedOnDisk()) throw new IOException("The library changed. Refresh before continuing.");
        var original = File.ReadAllBytes(source.LibraryJsonPath);
        var bom = original.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }) ? 3 : 0;
        var text = new UTF8Encoding(false, true).GetString(original, bom, original.Length - bom);
        if (text != library.LibraryText) throw new IOException("The library changed. Refresh before continuing.");
        using var document = JsonDocument.Parse(original.AsMemory(bom));
        UniqueProperties(document.RootElement);
        var root = JsonNode.Parse(text)!.AsObject();
        var entries = root["installedMods"]!.AsArray();
        var index = library.Entries.ToList().IndexOf(entry);
        if (entries.Count != library.Entries.Count || !JsonNode.DeepEquals(entries[index], entry.Node))
            throw new IOException("The selected entry changed. Refresh before continuing.");
        entries.RemoveAt(index);
        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var body = Encoding.UTF8.GetBytes(root.ToJsonString(options) + "\r\n");
        var replacement = bom == 0 ? body : new byte[] { 0xEF, 0xBB, 0xBF }.Concat(body).ToArray();
        return new(library, entry, original, replacement);
    }

    private static void CheckMissingContent(GameInstall source, ModEntry entry)
    {
        var folder = source.ResolveModPath(entry.PathOnDisk);
        if (!string.Equals(Path.GetDirectoryName(folder), Path.TrimEndingDirectorySeparator(source.GameModsDir), StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(folder).Equals($"{entry.ProjectId}_{entry.InstalledFileId}", StringComparison.OrdinalIgnoreCase))
            throw new IOException("The recorded folder does not match this server mod's identity.");
        // Enumerating a reachable, unlinked parent distinguishes absence from an offline or denied share.
        DiskUtil.EnsureNoReparsePoints(source.ModsRoot, Path.GetPathRoot(source.ModsRoot)!);
        var gameRootExists = Directory.EnumerateFileSystemEntries(source.ModsRoot)
            .Any(path => Path.GetFileName(path).Equals("83374", StringComparison.OrdinalIgnoreCase));
        if (gameRootExists)
        {
            DiskUtil.EnsureNoReparsePoints(source.GameModsDir, source.ModsRoot);
            foreach (var path in Directory.EnumerateFileSystemEntries(source.GameModsDir))
                if (Path.GetFileName(path).StartsWith(entry.ProjectId + "_", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Files or a folder for this project still exist. Refresh and resolve them through the server manager.");
        }
        if (entry.TempFile.Length == 0) return;
        var temporary = source.ResolveTempPath(entry.TempFile);
        if (!DiskUtil.IsInside(temporary, source.GameModsDir))
            throw new IOException("The saved download path is outside this server's mod directory.");
        try { _ = File.GetAttributes(temporary); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return; }
        throw new IOException("A temporary download still exists for this entry. Resolve it through the server manager.");
    }

    public static string Apply(ServerEntryRemovalPlan plan, bool serverAndManagerStopped) =>
        ApplyCore(plan, serverAndManagerStopped, new RemovalEnvironment());

    internal sealed class RemovalEnvironment
    {
        internal Func<GameInstall, bool> IsServerRunning { get; init; } = GameProcess.IsServerRunning;
        internal string BackupRoot { get; init; } = AppPaths.Backups;
        internal Action<string>? Checkpoint { get; init; }
    }

    internal static string ApplyCore(ServerEntryRemovalPlan plan, bool serverAndManagerStopped, RemovalEnvironment environment)
    {
        if (!serverAndManagerStopped)
            throw new IOException("Confirm that the server and its manager are stopped before removing the entry.");
        var source = plan.Library.Install;
        void CheckStopped()
        {
            if (!source.IsNetwork && environment.IsServerRunning(source))
                throw new IOException($"The ARK server for the selected library is running from {source.BinariesDir}. Stop that instance and its manager before removing the entry.");
        }
        CheckStopped();
        var current = Preview(plan.Library, plan.Entry);
        if (!current.Original.SequenceEqual(plan.Original) || !current.Replacement.SequenceEqual(plan.Replacement))
            throw new IOException("The removal preview changed. Refresh and review it again.");
        using var guard = new FileStream(source.LibraryJsonPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var temporary = source.LibraryJsonPath + "." + Guid.NewGuid().ToString("N") + ".asamoddoctor.tmp";
        var displaced = temporary + ".rollback";
        string? backup = null;
        try
        {
            backup = Path.Combine(environment.BackupRoot, "server-entry-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(backup);
            DurableWrite(Path.Combine(backup, "library.json"), plan.Original);
            File.WriteAllText(Path.Combine(backup, "restore-to.txt"),
                $"With the server and manager stopped, restore library.json to:\r\n{source.LibraryJsonPath}\r\n" +
                "Only one stale library entry was removed. Mod files, downloads, user_info.json and server settings were not edited.\r\n");
            if (!File.ReadAllBytes(Path.Combine(backup, "library.json")).SequenceEqual(plan.Original))
                throw new IOException("The library backup could not be verified.");
            DurableWrite(temporary, plan.Replacement);
            if (!File.ReadAllBytes(temporary).SequenceEqual(plan.Replacement))
                throw new IOException("The staged library could not be verified.");
            environment.Checkpoint?.Invoke("before-commit");
            CheckStopped();
            CheckMissingContent(source, plan.Entry);
            DiskUtil.EnsureNoReparsePoints(source.LibraryJsonPath, Path.GetPathRoot(source.LibraryJsonPath)!);
            if (plan.Library.ChangedOnDisk() || !File.ReadAllBytes(source.LibraryJsonPath).SequenceEqual(plan.Original))
                throw new IOException("The library changed before saving. Refresh before continuing.");
            try
            {
                // No copy-overwrite fallback: a share must support a recoverable atomic replacement.
                File.Replace(temporary, source.LibraryJsonPath, displaced);
                environment.Checkpoint?.Invoke("replaced");
                if (!File.ReadAllBytes(displaced).SequenceEqual(plan.Original) ||
                    !File.ReadAllBytes(source.LibraryJsonPath).SequenceEqual(plan.Replacement))
                    throw new IOException("Concurrent library replacement was detected.");
                CheckStopped();
                CheckMissingContent(source, plan.Entry);
                var saved = ModLibrary.Load(source);
                if (saved.Entries.Count != plan.Library.Entries.Count - 1 ||
                    saved.Entries.Any(e => e.EntryId.Equals(plan.Entry.EntryId, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("The saved library failed validation.");
            }
            catch
            {
                guard.Dispose();
                if (!File.Exists(source.LibraryJsonPath) && File.Exists(displaced))
                    File.Move(displaced, source.LibraryJsonPath);
                else if (File.Exists(displaced) && File.ReadAllBytes(source.LibraryJsonPath).SequenceEqual(plan.Replacement))
                {
                    var rejected = temporary + ".rejected";
                    File.Replace(displaced, source.LibraryJsonPath, rejected);
                    File.Copy(rejected, Path.Combine(backup, "rejected-removal.json"));
                    File.Delete(rejected);
                }
                throw new IOException($"Removal could not be validated. Recovery copies: {backup}; {displaced}. Refresh before continuing.");
            }
            File.Copy(displaced, Path.Combine(backup, "library-before-swap.json"));
            File.Delete(displaced);
            return backup;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException(ex.Message + (backup is null ? "" : $" Backup: {backup}"), ex);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Backup/recovery files remain. */ }
        }
    }

    private static void DurableWrite(string path, byte[] bytes)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough);
        file.Write(bytes);
        file.Flush(true);
    }

    private static void UniqueProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new IOException("Duplicate JSON fields prevent an unambiguous removal.");
                UniqueProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
            foreach (var item in element.EnumerateArray()) UniqueProperties(item);
    }
}
