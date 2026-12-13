using System.IO;

namespace AsaModDoctor.Core;

/// <summary>Read-only verification using freshly fetched reference fingerprints, not cached installed fingerprints.</summary>
public static class ReferenceVerification
{
    public static async Task<FingerprintResult> VerifyAsync(ModLibrary library, ModEntry entry, PublicTarget target,
        ICurseForgeCatalog catalog, string apiKey, RemoteCredentials? remoteCredentials,
        IProgress<long>? progress, IProgress<string>? phase, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            if (!library.Entries.Contains(entry) || entry.ProjectId != target.ProjectId)
                return Unavailable("The selected entry/reference does not belong to this library.");
            if (library.Install.IsServer != CurseForgeClient.IsServer(target.Platform) ||
                (!library.Install.IsServer && library.Install.Platform == GamePlatform.Xbox && target.Platform != PublicPlatform.WindowsGdk) ||
                (!library.Install.IsServer && library.Install.Platform == GamePlatform.Steam && target.Platform != PublicPlatform.Windows))
                return Unavailable("The reference platform does not match the selected source.");
            if (entry.InstalledFileId != target.FileId)
                return Unavailable($"The API's public target is file {target.FileId}; installed file {entry.InstalledFileId} is different. Metadata edits cannot install that target.");
            if (target.InstalledSize <= 0 || target.Modules.Count == 0)
                return Unavailable("The API reference is incomplete.");
            if (!await CurrentAsync(library, remoteCredentials, token)) return Changed();
            phase?.Report("Rechecking the current CurseForge target…");
            var current = await catalog.LookupAsync(entry.ProjectId, target.Platform, apiKey, token);
            if (current.Signature != target.Signature) return TargetChanged();
            var referenceEntry = current.VerificationEntry(entry);
            phase?.Report("Verifying files against the live reference…");
            var result = library.Install.IsRemote
                ? await RemoteDiagnostics.VerifyAsync(library, referenceEntry, remoteCredentials!, progress, phase, token, requireCompleteCoverage: true)
                : await Task.Run(() => VerifyLocal(library, referenceEntry, progress, token), token);
            if (!await CurrentAsync(library, remoteCredentials, token)) return Changed();
            if (!result.Match) return result;
            phase?.Report("Rechecking CurseForge after file verification…");
            var after = await catalog.LookupAsync(entry.ProjectId, target.Platform, apiKey, token);
            if (after.Signature != target.Signature) return TargetChanged();
            if (!await CurrentAsync(library, remoteCredentials, token)) return Changed();
            return new(FingerprintState.Match,
                $"Installed files matched public {CurseForgeClient.PlatformHeader(target.Platform)} file {target.FileId} during this check. API target was rechecked; no metadata was changed.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException or OverflowException)
        { return Unavailable("Live reference verification is unavailable. Check API access, file permissions, connection, and available temporary space."); }
    }

    internal static async Task<bool> CurrentAsync(ModLibrary library, RemoteCredentials? credentials, CancellationToken token) =>
        library.Install.IsRemote ? credentials is not null && await RemoteDiagnostics.IsCurrentAsync(library, credentials, token)
            : await Task.Run(() => !library.ChangedOnDisk(), token);

    private static FingerprintResult VerifyLocal(ModLibrary library, ModEntry reference, IProgress<long>? progress, CancellationToken token)
    {
        var source = library.Install;
        var folder = source.ResolveModPath(reference.PathOnDisk);
        if (!DiskUtil.IsInside(folder, source.GameModsDir)) return Unavailable("The recorded folder is outside the configured mod directory.");
        DiskUtil.EnsureNoReparsePoints(folder, source.GameModsDir);
        var before = Observe(folder, token);
        var modules = reference.Modules.Select(m => Path.GetFullPath(Path.Combine(folder, m.Name.Replace('/', Path.DirectorySeparatorChar)))).ToArray();
        if (modules.Any(m => !DiskUtil.IsInside(m, folder))) return Unavailable("A reference module is outside the mod directory.");
        if (before.Any(f => !modules.Any(m => DiskUtil.IsInside(f.Path, m))))
            return Unavailable("Some installed files are outside the reference modules; complete reference coverage is unavailable.");
        if (before.Sum(f => f.Size) != reference.ExpectedSizeOnDisk)
            return new(FingerprintState.Mismatch, "Installed size does not match the live reference.");
        var result = ModFingerprint.VerifyEntry(source, reference, progress, token);
        if (!before.SequenceEqual(Observe(folder, token)) || library.ChangedOnDisk()) return Changed();
        return result;
    }
    private static List<(string Path, long Size, DateTime Modified)> Observe(string folder, CancellationToken token) =>
        DiskUtil.SafeFiles(folder).Order(StringComparer.Ordinal).Select(path =>
        {
            token.ThrowIfCancellationRequested(); var info = new FileInfo(path);
            return (path, info.Length, info.LastWriteTimeUtc);
        }).ToList();
    private static FingerprintResult Unavailable(string detail) => new(FingerprintState.Unavailable, detail);
    private static FingerprintResult Changed() => new(FingerprintState.ChangedDuringScan, "The library or installed files changed. Refresh and verify again.");
    private static FingerprintResult TargetChanged() => new(FingerprintState.ChangedDuringScan, "The API target changed or its records disagree. Repeat the lookup and file check.");
}
