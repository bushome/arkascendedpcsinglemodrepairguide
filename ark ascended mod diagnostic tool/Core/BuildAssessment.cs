namespace AsaModDoctor.Core;

/// <summary>Version information is independent of installed-file health and tester entitlement.</summary>
public sealed record BuildAssessment(bool HasReviewStatus, bool IsIntentional, bool HasFileDifference,
    bool GameReportsUpdate)
{
    public bool IsDevelopmentBuild => IsIntentional;
    public bool RestrictReset => IsDevelopmentBuild || HasReviewStatus;
    public bool HasUpdateNotice => !IsDevelopmentBuild && (HasFileDifference || GameReportsUpdate);
    public string UpdateLabel => GameReportsUpdate ? "Update reported" : "Version differs";

    public string Description => Describe(false);
    public string Describe(bool isServer)
    {
        var publication = HasReviewStatus
            ? "Stored file publication status is ReadyForReview. This may be stale and does not establish current public or development availability. "
            : "";
        var version = IsDevelopmentBuild
        ? "Marked as an intentional development/test build for this installed file." +
          (HasFileDifference || GameReportsUpdate
              ? " The latest-known comparison does not establish a development update; no update is recommended."
              : " No newer development build has been checked.")
        : GameReportsUpdate ? "The library reports OutOfDate. Check the intended version in " +
            (isServer ? "the server manager." : "the game's mod browser.")
        : HasFileDifference ? "The installed file differs from the latest-known file. This alone does not establish which version is newer."
        : "";
        return (publication + version).TrimEnd();
    }

    public static BuildAssessment For(ModEntry entry, bool intentional = false) => new(
        entry.InstalledFileStatus == "ReadyForReview",
        intentional && entry.InstalledFileId > 0,
        entry.InstalledFileId > 0 && entry.LatestFileId > 0 && entry.InstalledFileId != entry.LatestFileId,
        entry.Status == "OutOfDate");
}

/// <summary>Preferences belong to a source/project/file, never to all versions of a project.</summary>
public sealed record DevelopmentBuildPreference(string LibraryPath, long ProjectId, long InstalledFileId)
{
    private static StringComparison Comparison(string sourceKey) => sourceKey.Contains("://", StringComparison.Ordinal)
        ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    public bool Matches(string libraryPath, ModEntry entry) => entry.InstalledFileId > 0 &&
        ProjectId == entry.ProjectId && InstalledFileId == entry.InstalledFileId &&
        string.Equals(LibraryPath, libraryPath, Comparison(libraryPath));

    public static int ExpireForSource(List<DevelopmentBuildPreference> preferences, string libraryPath,
        IReadOnlyList<ModEntry> entries) => preferences.RemoveAll(p =>
            string.Equals(p.LibraryPath, libraryPath, Comparison(libraryPath)) &&
            !entries.Any(e => p.Matches(libraryPath, e)));
}
