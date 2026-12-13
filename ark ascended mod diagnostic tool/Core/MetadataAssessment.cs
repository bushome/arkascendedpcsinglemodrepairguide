using System.Text.Json.Nodes;

namespace AsaModDoctor.Core;

public sealed record MetadataChange(string Field, string Current, string Candidate);

/// <summary>Compares cached records only. This is not proof of the current CurseForge target.</summary>
public sealed record MetadataAssessment(bool IsInconsistent, long ProjectMainFileId,
    long ReferenceFileId, string ReferencePublicationStatus, IReadOnlyList<string> Findings,
    IReadOnlyList<MetadataChange> ProposedChanges, string PreviewReason)
{
    public bool HasCandidate => ProposedChanges.Count > 0;
    public static MetadataAssessment Empty { get; } = new(false, 0, 0, "", [], [], "No conflicting file records were found.");

    public static MetadataAssessment For(ModEntry entry, bool intentional = false)
    {
        var details = entry.Node["details"] as JsonObject;
        var installed = entry.Node["installedFile"] as JsonObject;
        var main = Number(details, "mainFileId");
        if (installed is null || entry.InstalledFileId <= 0) return Empty;
        var references = (details?["latestFiles"] as JsonArray)?.OfType<JsonObject>()
            .Where(f => Number(f, "iD") == entry.InstalledFileId).ToArray() ?? [];
        var findings = new List<string>();
        var changes = new List<MetadataChange>();
        var reference = references.Length == 1 ? references[0] : null;
        var reason = "No unique project file record is available for the installed file.";
        if (references.Length > 1)
            findings.Add($"The project contains multiple records for installed file {entry.InstalledFileId}; the reference is ambiguous.");
        var identity = reference is not null && entry.ProjectId > 0 && entry.InstalledFileModId == entry.ProjectId &&
            Number(installed, "gameId") == 83374 && Number(details, "gameId") == 83374 &&
            Number(reference, "modId") == entry.ProjectId && Number(reference, "gameId") == 83374;
        if (reference is not null && !identity)
            findings.Add("The project reference for the installed file has a conflicting project or game identity.");
        var publication = Text(reference, "fileStatus");
        var sameContent = identity && SameContent(installed, reference!);
        if (identity)
        {
            if (entry.InstalledFileStatus.Length > 0 && publication.Length > 0 && entry.InstalledFileStatus != publication)
                findings.Add($"Stored publication states disagree for installed file {entry.InstalledFileId}.");
            if (!sameContent)
                findings.Add($"Installed and project records for file {entry.InstalledFileId} disagree on content metadata.");
            if (main == entry.InstalledFileId && entry.LatestFileId > 0 && entry.LatestFileId != main)
                findings.Add($"Latest-known file {entry.LatestFileId} differs from project main file {main}, which is already recorded as installed.");
            if (entry.Status == "OutOfDate" && main == entry.InstalledFileId && entry.LatestFileId == main)
                findings.Add("The library reports OutOfDate although its cached installed, latest-known and main file IDs agree. A live target check is required.");
        }
        var inventory = sameContent && Text(reference, "filename").Length > 0 &&
            Number(reference, "fileSizeOnDisk") > 0 && ValidModules(reference!) && ValidModules(installed);
        if (findings.Count > 0)
        {
            if (intentional) reason = "An intentional test build is selected. Its intended target must be established separately.";
            else if (!identity) reason = "A unique matching project/game file reference is required.";
            else if (!sameContent) reason = "Content metadata differs. Publication or version edits cannot establish which files are installed.";
            else if (!inventory) reason = "The reference lacks complete file identity, installed-size, or module-fingerprint metadata.";
            else if (main != entry.InstalledFileId) reason = "The installed file is not the project's recorded main file; its intended target is unresolved.";
            else if (Text(details, "status") != "Approved" || publication is not ("Approved" or "Released"))
                reason = "The cached project reference does not describe an approved/released candidate.";
            else if (entry.Status is not ("Normal" or "OutOfDate"))
                reason = "Pending, Invalid, or other installation states require a separate diagnosis; this preview cannot clear them.";
            else
            {
                if (entry.InstalledFileStatus != publication)
                    changes.Add(new("Installed publication status", entry.InstalledFileStatus, publication));
                if (entry.LatestFileId > 0 && entry.LatestFileId != entry.InstalledFileId)
                    changes.Add(new("Latest-known file", entry.LatestFileId.ToString(), entry.InstalledFileId.ToString()));
                if (entry.Status == "OutOfDate") changes.Add(new("Game status", "OutOfDate", "Normal — only after target and files are verified"));
                reason = "Candidate comes from this library's cached project record. Current CurseForge target and actual files must still be verified.";
            }
        }
        return new(findings.Count > 0, main, identity ? entry.InstalledFileId : 0, identity ? publication : "",
            findings.AsReadOnly(), changes.AsReadOnly(), findings.Count == 0 ? Empty.PreviewReason : reason);
    }

    internal static bool SameContent(JsonObject installed, JsonObject reference)
    {
        // URLs and incidental API fields are deliberately excluded from the comparison and preview.
        foreach (var key in new[] { "filename", "fileSizeOnDisk", "fileLength", "fileDate", "releaseType", "cookingInfo", "gameVersions" })
            if (!JsonNode.DeepEquals(installed[key], reference[key])) return false;
        if (installed["modules"] is not JsonArray a || reference["modules"] is not JsonArray b) return false;
        return a.Count == b.Count && ModuleKeys(a).SequenceEqual(ModuleKeys(b));
    }
    private static IEnumerable<string> ModuleKeys(JsonArray modules) => modules.Select(m =>
        m is JsonObject obj ? Text(obj, "name") + "|" + Number(obj, "fingerprint") : "[invalid]").Order(StringComparer.Ordinal);

    private static bool ValidModules(JsonObject file)
    {
        if (file["modules"] is not JsonArray { Count: > 0 } modules) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in modules)
        {
            if (node is not JsonObject module || module["fingerprint"] is not JsonValue value ||
                !value.TryGetValue<long>(out var fingerprint) || fingerprint is < 0 or > uint.MaxValue) return false;
            var name = Text(module, "name");
            if (name.Length == 0 || name.Contains('\\') || name.Contains(':') || name.Any(char.IsControl) ||
                name.Split('/').Any(p => p is "" or "." or "..") || !names.Add(name)) return false;
        }
        return true;
    }
    private static long Number(JsonObject? node, string key) => node?[key] is JsonValue value && value.TryGetValue<long>(out var n) ? n : 0;
    private static string Text(JsonObject? node, string key) => node?[key] is JsonValue value && value.TryGetValue<string>(out var s) ? s : "";
}
