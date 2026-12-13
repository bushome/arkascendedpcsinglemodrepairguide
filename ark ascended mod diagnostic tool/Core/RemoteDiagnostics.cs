using System.IO;

namespace AsaModDoctor.Core;

public static class RemoteDiagnostics
{
    internal static void CleanupStaleTransfers(string? directory = null)
    {
        try
        {
            var root = Path.GetFullPath(directory ?? Path.GetTempPath());
            const string prefix = "AsaModDoctor-transfer-";
            foreach (var path in Directory.EnumerateFiles(root, prefix + "*.tmp", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (!Guid.TryParseExact(name[prefix.Length..], "N", out _) ||
                    File.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddDays(-1) ||
                    File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) continue;
                try
                {
                    // Obtain exclusive access before deleting an old, app-named temporary file.
                    using var expired = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 1, FileOptions.DeleteOnClose);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }
    }
    public static async Task<bool> IsCurrentAsync(ModLibrary library, RemoteCredentials credentials, CancellationToken token)
    {
        await using var storage = RemoteStorage.Create(library.Install.Remote!, credentials);
        await storage.ConnectAsync(token);
        return library.MatchesRemoteContent(await RemoteStorage.ReadBytesAsync(storage, library.Install.LibraryJsonPath, token));
    }
    public static async Task<LibraryScanResult> ScanAsync(GameInstall source, RemoteCredentials credentials,
        IReadOnlyList<DevelopmentBuildPreference> preferences, bool captureHistory, CancellationToken token,
        IProgress<string>? progress = null)
    {
        var profile = source.Remote ?? throw new ArgumentException("A protocol source is required.");
        await using var storage = RemoteStorage.Create(profile, credentials);
        await storage.ConnectAsync(token);
        var library = ModLibrary.FromRemote(source, await RemoteStorage.ReadBytesAsync(storage, source.LibraryJsonPath, token));
        IReadOnlyList<StorageItem>? folders = null;
        try { folders = await storage.ListAsync(source.GameModsDir, token); }
        catch (IOException) { }
        var rows = new List<ScannedMod>();
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var entry in library.Entries)
        {
            token.ThrowIfCancellationRequested();
            progress?.Report($"Inspecting remote mod {++index}/{library.Entries.Count}: {entry.Name}");
            var health = HealthCheck.CheckMetadata(entry, source, preferences.Any(p => p.Matches(source.SourceKey, entry)));
            if (entry.PathOnDisk.Length > 0)
            {
                try
                {
                    var folder = source.ResolveModPath(entry.PathOnDisk);
                    if (!folder.StartsWith(source.GameModsDir + "/", StringComparison.Ordinal))
                        throw new InvalidDataException("Recorded folder is outside the game mod root.");
                    health.FolderPath = folder;
                    referenced.Add(folder);
                    if (folders is null) throw new RemoteAccessException("Mod-root listing is unavailable; folder existence and integrity are unverified.");
                    var listed = folders.FirstOrDefault(f => f.Path == folder);
                    if (listed is null)
                    {
                        health.FolderState = FolderState.Missing;
                        health.CheckUnavailableReason = "Recorded mod folder is absent from the readable server listing.";
                        health.Add(Severity.Error, health.CheckUnavailableReason);
                    }
                    else
                    {
                        if (listed.Kind != StorageItemKind.Directory) throw new RemoteAccessException("A mod folder is a link or unsupported item.");
                        health.FolderExists = true;
                        health.FolderState = FolderState.Present;
                        var parts = RemotePath.Name(folder).Split('_');
                        if (parts.Length == 2 && long.TryParse(parts[1], out var id) && id != entry.InstalledFileId)
                            health.Add(Severity.Error, "The folder file ID differs from the installed-file record.");
                        var tree = await CollectAsync(storage, folder, token);
                        health.SizeOnDisk = tree.Files.Sum(f => f.Size!.Value);
                        if (entry.ExpectedSizeOnDisk > 0 && health.SizeOnDisk != entry.ExpectedSizeOnDisk)
                            health.Add(Severity.Error, "Size mismatch: server files differ from the recorded installed size.");
                        foreach (var module in entry.Modules)
                        {
                            var modulePath = RemotePath.Under(folder, module.Name);
                            if (!tree.Directories.Contains(modulePath))
                            {
                                health.CheckUnavailableReason = "A recorded module directory is absent from the readable listing.";
                                health.Add(Severity.Error, health.CheckUnavailableReason);
                            }
                        }
                        if (entry.Modules.Count == 0)
                        {
                            health.CheckUnavailableReason = "No module fingerprints are recorded.";
                            health.Add(Severity.Warning, health.CheckUnavailableReason);
                        }
                    }
                }
                catch (Exception exception) when (exception is IOException or ArgumentException or InvalidDataException)
                {
                    health.FolderState = FolderState.Unreadable;
                    health.CheckUnavailableReason = "Remote files could not be fully inspected. Check paths, permissions, and connection status.";
                    health.Add(Severity.Warning, health.CheckUnavailableReason);
                }
            }
            rows.Add(new ScannedMod(entry, health, null, false));
        }
        if (!library.MatchesRemoteContent(await RemoteStorage.ReadBytesAsync(storage, source.LibraryJsonPath, token)))
            throw new RemoteAccessException("The remote library changed during scanning. Refresh and try again.");
        var orphans = folders?.Where(f => f.Kind == StorageItemKind.Directory && !referenced.Contains(f.Path) && RemotePath.Name(f.Path) != ".temp")
            .Select(f => RemotePath.Name(f.Path) + ": unreferenced in this library").ToList() ?? [];
        SnapshotResult? snapshot = null;
        string? snapshotError = folders is null ? "Remote folder coverage is incomplete; history was not saved." : null;
        if (captureHistory && folders is not null)
        {
            try { snapshot = Snapshots.CompareAndSave(library,
                folders.Where(f => f.Kind == StorageItemKind.Directory).Select(f => RemotePath.Name(f.Path)).ToList(), remoteChecked: true); }
            catch (Exception) { snapshotError = "Remote history could not be saved locally."; }
        }
        return new LibraryScanResult(library, rows, orphans, snapshot, snapshotError, new CosmeticSettings());
    }

    public static async Task<FingerprintResult> VerifyAsync(ModLibrary library, ModEntry entry,
        RemoteCredentials credentials, IProgress<long>? progress, IProgress<string>? phase, CancellationToken token,
        bool requireCompleteCoverage = false)
    {
        try
        {
            var source = library.Install;
            await using var storage = RemoteStorage.Create(source.Remote!, credentials);
            await storage.ConnectAsync(token);
            if (!library.MatchesRemoteContent(await RemoteStorage.ReadBytesAsync(storage, source.LibraryJsonPath, token)))
                return Changed();
            if (entry.Modules.Count == 0 || entry.InstalledFileId == 0 || entry.InstalledFileModId != entry.ProjectId)
                return new FingerprintResult(FingerprintState.Unavailable, "Installed-file fingerprints or metadata are incomplete.");
            var folder = source.ResolveModPath(entry.PathOnDisk);
            if (!folder.StartsWith(source.GameModsDir + "/", StringComparison.Ordinal))
                throw new InvalidDataException("Recorded folder escapes the mod root.");
            var before = await CollectAsync(storage, folder, token);
            if (requireCompleteCoverage)
            {
                if (before.Files.Any(f => !entry.Modules.Any(m => f.Path.StartsWith(RemotePath.Under(folder, m.Name) + "/", StringComparison.Ordinal))))
                    return new FingerprintResult(FingerprintState.Unavailable, "Some remote files are outside the reference modules; complete reference coverage is unavailable.");
                if (entry.ExpectedSizeOnDisk <= 0 || before.Files.Sum(f => f.Size!.Value) != entry.ExpectedSizeOnDisk)
                    return new FingerprintResult(FingerprintState.Mismatch, "Remote installed size does not match the live reference.");
            }
            var result = new FingerprintResult(true, "Server files match the recorded installed version.");
            foreach (var module in entry.Modules)
            {
                var modulePath = RemotePath.Under(folder, module.Name);
                if (!before.Directories.Contains(modulePath))
                    return new FingerprintResult(FingerprintState.Unavailable, "A recorded module directory is not accessible.");
                var fingerprints = new List<uint>();
                foreach (var file in before.Files.Where(f => f.Path.StartsWith(modulePath + "/", StringComparison.Ordinal)))
                {
                    token.ThrowIfCancellationRequested();
                    var temporary = Path.Combine(Path.GetTempPath(), "AsaModDoctor-transfer-" + Guid.NewGuid().ToString("N") + ".tmp");
                    var created = false;
                    try
                    {
                        if (new DriveInfo(Path.GetPathRoot(temporary)!).AvailableFreeSpace < file.Size!.Value + 1024 * 1024)
                            throw new IOException("Insufficient temporary disk space for the next server file.");
                        phase?.Report("Downloading: " + RemotePath.Name(file.Path));
                        await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
                        {
                            created = true;
                            await storage.CopyToAsync(file.Path, output, file.Size.Value, progress, token);
                        }
                        if (new FileInfo(temporary).Length != file.Size.Value) return Changed();
                        phase?.Report("Verifying downloaded file: " + RemotePath.Name(file.Path));
                        fingerprints.Add(await Task.Run(() => ModFingerprint.FileFingerprint(temporary, progress, token), token));
                    }
                    finally { if (created) File.Delete(temporary); }
                }
                var got = ModFingerprint.CombineFingerprints(fingerprints);
                if (got != module.Fingerprint)
                    result = new FingerprintResult(false, $"Server files do not match the installed version (module {module.Name}).");
            }
            var after = await CollectAsync(storage, folder, token);
            if (!before.Files.SequenceEqual(after.Files) || !before.Directories.SetEquals(after.Directories) ||
                !library.MatchesRemoteContent(await RemoteStorage.ReadBytesAsync(storage, source.LibraryJsonPath, token))) return Changed();
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (RemoteTrustException)
        { return new FingerprintResult(FingerprintState.Unavailable, "Server identity could not be verified. Reconnect and verify the saved server identity."); }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException or InvalidDataException or OverflowException)
        { return new FingerprintResult(FingerprintState.Unavailable, "Remote file verification is unavailable: check access, connection, and temporary disk space."); }
    }

    private static FingerprintResult Changed() => new(FingerprintState.ChangedDuringScan,
        "Remote files or library metadata changed. Refresh and repeat the check.");

    private sealed record RemoteTree(List<StorageItem> Files, HashSet<string> Directories);
    private static async Task<RemoteTree> CollectAsync(IModStorage storage, string root, CancellationToken token)
    {
        var files = new List<StorageItem>();
        var directories = new HashSet<string>(StringComparer.Ordinal) { root };
        var pending = new Queue<(string Path, int Depth)>(); pending.Enqueue((root, 0));
        while (pending.TryDequeue(out var directory))
        {
            token.ThrowIfCancellationRequested();
            if (directory.Depth > 64 || directories.Count + files.Count > 200000)
                throw new IOException("Remote listing exceeds diagnostic limits.");
            foreach (var item in await storage.ListAsync(directory.Path, token))
            {
                if (RemotePath.Parent(item.Path) != directory.Path || item.Kind == StorageItemKind.Link)
                    throw new IOException("Remote listing contains a link or unexpected path.");
                if (item.Kind == StorageItemKind.Directory)
                {
                    if (!directories.Add(item.Path)) throw new IOException("Remote listing contains a repeated directory.");
                    pending.Enqueue((item.Path, directory.Depth + 1));
                }
                else
                {
                    if (item.Size is null or < 0) throw new IOException("Remote file size is unavailable.");
                    files.Add(item);
                }
            }
        }
        return new RemoteTree(files.OrderBy(f => f.Path, StringComparer.Ordinal).ToList(), directories);
    }
}
