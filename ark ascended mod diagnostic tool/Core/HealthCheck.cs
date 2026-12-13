using System.IO;
namespace AsaModDoctor.Core;

public enum Severity { Ok = 0, Info = 1, Warning = 2, Error = 3 }

public sealed record Issue(Severity Severity, string Text);
public enum FolderState { NotChecked, NotRecorded, Present, Missing, Unreadable }

public sealed class HealthResult
{
    public List<Issue> Issues { get; } = [];
    public string? FolderPath { get; set; }
    public bool FolderExists { get; set; }
    public long? SizeOnDisk { get; set; }
    public FolderState FolderState { get; set; }
    public BuildAssessment Build { get; init; } = new(false, false, false, false);
    public MetadataAssessment Metadata { get; init; } = MetadataAssessment.Empty;
    public string? CheckUnavailableReason { get; set; }

    /// <summary>
    /// The entry is marked Invalid but nothing else is wrong on disk, so a verified reset to
    /// Normal is safe (the same move the SDK's own validation makes, which ASA never runs).
    /// </summary>
    public bool CanResetInvalid { get; set; }

    public Severity Worst => Issues.Count == 0 ? Severity.Ok : Issues.Max(i => i.Severity);

    public void Add(Severity s, string text) => Issues.Add(new Issue(s, text));
}

/// <summary>
/// The quick checks, run on every load. They cover what ASA itself skips: it only checks that a
/// mod's folder exists, never its contents, and never clears Invalid by itself.
/// </summary>
public static class HealthCheck
{
    public static HealthResult CheckMetadata(ModEntry e, GameInstall install, bool intentionalBuild = false)
    {
        var r = new HealthResult { Build = BuildAssessment.For(e, intentionalBuild), Metadata = MetadataAssessment.For(e, intentionalBuild) };

        switch (e.Status)
        {
            case "Normal":
                break;
            case "OutOfDate":
                break;
            case "Pending" when e.DynamicContent:
                r.Add(Severity.Error, install.IsServer
                    ? "A server installation or update is Pending. Existing installed files are checked separately."
                    : (e.DownloadTotalBytes > 0
                        ? $"Dynamic download didn't finish ({Fmt.Bytes(e.DownloadedBytes)} of {Fmt.Bytes(e.DownloadTotalBytes)}). "
                        : "Dynamic installation or update is Pending. ") +
                    "The game may finish it the next time it sees this cosmetic in use. Remove clears it.");
                break;
            case "Pending":
                r.Add(Severity.Error, e.DownloadTotalBytes > 0
                    ? $"Installation or update is Pending ({Fmt.Bytes(e.DownloadedBytes)} of {Fmt.Bytes(e.DownloadTotalBytes)} downloaded). Existing installed files are checked separately."
                    : "Installation or update is Pending. Existing installed files are checked separately.");
                break;
            case "Invalid":
                r.Add(Severity.Error, install.IsServer ? "Marked Invalid in the server library."
                    : "Marked Invalid by the game. The game never re-checks this by itself.");
                break;
            case "Uninstalled":
                r.Add(Severity.Error, install.CanRepair ? "An uninstall didn't finish. Use Remove to finish it."
                    : "An uninstall didn't finish. Resolve it through the source's game or server manager.");
                break;
            case "":
                r.Add(Severity.Error, "No status recorded in the library.");
                break;
            default:
                r.Add(Severity.Error, $"Unrecognised status \"{e.Status}\".");
                break;
        }

        if (e.InstalledFileId == 0 || (e.ProjectId != 0 && e.InstalledFileModId != e.ProjectId))
        {
            r.Add(Severity.Error, "The install record is incomplete (no installed file is recorded).");
            r.CheckUnavailableReason = "No complete installed-file record.";
        }

        if (string.IsNullOrEmpty(e.PathOnDisk))
        {
            r.Add(Severity.Error, "No install folder is recorded.");
            r.FolderState = FolderState.NotRecorded;
            r.CheckUnavailableReason = "No install folder is recorded.";
            return r;
        }

        return r;
    }

    public static HealthResult Check(ModEntry e, GameInstall install, bool intentionalBuild = false)
    {
        if (install.IsRemote) throw new InvalidOperationException("Use asynchronous remote diagnostics for protocol sources.");
        var r = CheckMetadata(e, install, intentionalBuild);
        if (string.IsNullOrEmpty(e.PathOnDisk)) return r;
        string folder;
        try { folder = install.ResolveModPath(e.PathOnDisk); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            r.Add(Severity.Error, "The recorded folder path is invalid.");
            r.CheckUnavailableReason = "Invalid recorded folder path.";
            return r;
        }
        r.FolderPath = folder;
        if (!DiskUtil.IsInside(folder, install.GameModsDir))
        {
            r.Add(Severity.Error, "The recorded folder is outside the mod directory.");
            r.CheckUnavailableReason = "Recorded folder is outside the mod directory.";
            return r;
        }

        // Folder names are <projectId>_<fileId>; the file part should be the installed file.
        var parts = Path.GetFileName(folder).Split('_');
        if (parts.Length == 2 && long.TryParse(parts[1], out var folderFileId) &&
            e.InstalledFileId != 0 && folderFileId != e.InstalledFileId)
            r.Add(Severity.Error, $"The folder is for file {folderFileId}, but the library says file {e.InstalledFileId} is installed.");

        try
        {
            if (!File.GetAttributes(folder).HasFlag(FileAttributes.Directory))
                throw new IOException("The recorded location is not a directory.");
            DiskUtil.EnsureNoReparsePoints(folder, install.GameModsDir);
        }
        catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
        {
            r.FolderState = FolderState.Missing;
            r.Add(Severity.Error, "The mod's folder is missing.");
            r.CheckUnavailableReason = "The mod's folder is missing.";
            return r;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            r.FolderState = FolderState.Unreadable;
            r.Add(Severity.Error, $"Couldn't inspect the folder: {ex.Message}");
            r.CheckUnavailableReason = "The mod's folder could not be inspected.";
            return r;
        }
        r.FolderState = FolderState.Present;
        r.FolderExists = true;

        foreach (var m in e.Modules)
        {
            string modulePath;
            try { modulePath = Path.GetFullPath(Path.Combine(folder, m.Name)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
            {
                r.Add(Severity.Error, "A module path is invalid.");
                r.CheckUnavailableReason = "Invalid module path.";
                continue;
            }
            if (!DiskUtil.IsInside(modulePath, folder))
            {
                r.Add(Severity.Error, "A module path is outside the mod folder.");
                r.CheckUnavailableReason = "Invalid module path.";
            }
            else
            {
                try
                {
                    if (!File.GetAttributes(modulePath).HasFlag(FileAttributes.Directory))
                        throw new IOException("The module location is not a directory.");
                    DiskUtil.EnsureNoReparsePoints(modulePath, folder);
                }
                catch (Exception ex) when (ex is DirectoryNotFoundException or FileNotFoundException)
                {
                    r.Add(Severity.Error, $"Module folder \"{m.Name}\" is missing.");
                    r.CheckUnavailableReason = "A module folder is missing.";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    r.Add(Severity.Error, $"Couldn't inspect module \"{m.Name}\": {ex.Message}");
                    r.CheckUnavailableReason = "A module folder could not be inspected.";
                }
            }
        }
        if (e.Modules.Count == 0)
        {
            r.Add(Severity.Warning, "No module fingerprints are recorded; file verification is unavailable.");
            r.CheckUnavailableReason = "No module fingerprints are recorded.";
        }

        long size;
        try { size = DiskUtil.DirSize(folder); }
        catch (Exception ex)
        {
            r.Add(Severity.Error, $"Couldn't read the folder: {ex.Message}");
            r.CheckUnavailableReason = "The mod's files could not be read.";
            return r;
        }
        r.SizeOnDisk = size;

        if (e.ExpectedSizeOnDisk > 0 && size != e.ExpectedSizeOnDisk)
        {
            var (onDisk, expected) = Fmt.BytesPair(size, e.ExpectedSizeOnDisk);
            r.Add(Severity.Error, $"Size mismatch: {onDisk} on disk, {expected} expected. Files are missing, damaged or from another version.");
        }

        if (!e.Enabled)
            r.Add(Severity.Info, install.IsServer ? "Disabled in the server library." : "Disabled in the game.");

        // Only "Invalid" itself may be wrong for a reset to be safe.
        r.CanResetInvalid = e.Status == "Invalid" && r.FolderExists &&
                            install.CanRepair &&
                            r.CheckUnavailableReason is null && !r.Build.RestrictReset && !r.Metadata.IsInconsistent &&
                            r.Issues.Count(i => i.Severity == Severity.Error) == 1;
        if (e.Status == "Invalid" && r.Build.RestrictReset)
            r.Add(Severity.Info, r.Build.IsDevelopmentBuild
                ? "Reset for intentional development/test builds is unavailable until its game behavior has been validated. File checks remain available."
                : "Reset is unavailable while the stored file publication status is ReadyForReview and the intended build is unconfirmed. File checks remain available.");
        if (e.Status == "Invalid" && r.Metadata.IsInconsistent)
            r.Add(Severity.Info, "Reset is unavailable while the library's file records disagree. Review metadata first.");
        return r;
    }
}
