using System.IO;
using System.Windows.Media;
using AsaModDoctor.Core;

namespace AsaModDoctor.ViewModels;

public enum FileCheckState { NotChecked, Checking, Match, Mismatch, Unavailable, ChangedDuringScan }

public sealed class ModRowViewModel : ObservableObject
{
    private FileCheckState _fileCheck = FileCheckState.NotChecked;
    private string _fileCheckDetail = "";
    private string? liveReferenceDetail;
    private bool liveReferenceMatched;

    public ModRowViewModel(ModEntry entry, HealthResult health, DateTimeOffset? buildDate, bool isSuppressed, bool isServer = false)
    {
        Entry = entry;
        Health = health;
        BuildDate = buildDate;
        IsSuppressed = isSuppressed;
        IsServer = isServer;
    }

    /// <summary>Marked suppressed in the game's Cosmetics settings (GameUserSettings.ini).</summary>
    public bool IsSuppressed { get; }
    public bool IsServer { get; }

    public ModEntry Entry { get; }
    public HealthResult Health { get; }
    public DateTimeOffset? BuildDate { get; }

    public string Name => Entry.Name;
    public string DisplayName => Entry.IsPremium ? $"{Entry.Name} ( Premium )" : Entry.Name;
    public long ProjectId => Entry.ProjectId;
    public bool IsPremium => Entry.IsPremium;
    public bool IsFreemium => Entry.IsFreemium;
    public bool IsDynamic => Entry.DynamicContent;
    public bool IsDisabled => !Entry.Enabled;
    public bool IsDevelopmentBuild => Health.Build.IsDevelopmentBuild;
    public bool HasMetadataConflict => Health.Metadata.IsInconsistent;
    public bool CanReviewMetadata => Entry.InstalledFileId > 0 && Entry.ProjectId > 0 && Entry.Status is "Normal" or "OutOfDate";
    public string DevelopmentSettingText => Health.Build.IsIntentional
        ? "Clear intentional test build" : "Mark intentional test build";

    public FileCheckState FileCheck
    {
        get => _fileCheck;
        private set => SetProperty(ref _fileCheck, value);
    }

    public Severity Severity =>
        FileCheck == FileCheckState.Mismatch ? Severity.Error :
        (Severity)Math.Max((int)Health.Worst,
            Health.Build.HasUpdateNotice || HasMetadataConflict || FileCheck is FileCheckState.Unavailable or FileCheckState.ChangedDuringScan
                ? (int)Severity.Warning : 0);

    /// <summary>Sort key: problems first.</summary>
    public int SeveritySort => -(int)Severity;

    public string StatusText => Severity switch
    {
        Severity.Error when Entry.Status == "Pending" => "Pending download",
        Severity.Error when Entry.Status == "Invalid" => "Invalid",
        Severity.Error when Entry.Status == "Uninstalled" => "Broken (uninstall)",
        Severity.Error => "Problem",
        Severity.Warning when FileCheck == FileCheckState.ChangedDuringScan => "Check changed",
        Severity.Warning when FileCheck == FileCheckState.Unavailable => "Check unavailable",
        Severity.Warning when Health.Worst == Severity.Warning => "Needs attention",
        Severity.Warning when HasMetadataConflict => "Metadata inconsistent",
        Severity.Warning when Health.Build.HasUpdateNotice => Health.Build.UpdateLabel,
        _ when IsDevelopmentBuild => "Development build",
        _ => "Valid",
    };

    public Brush StatusBrush => Palette.ForStatus(Severity);

    public long SizeSort => Health.SizeOnDisk ?? 0;
    public string SizeText => Health.SizeOnDisk is { } s ? Fmt.Bytes(s) : "—";

    public bool CanCheckFiles => Health.FolderExists && Entry.Modules.Count > 0 && Health.CheckUnavailableReason is null;

    public IReadOnlyList<MessageView> Issues
    {
        get
        {
            var list = Health.Issues.Select(i => new MessageView(i.Text, Palette.ForMessage(i.Severity))).ToList();
            foreach (var finding in Health.Metadata.Findings) list.Add(new MessageView(finding, Palette.Amber));
            if (Health.Build.Description.Length > 0 && !(liveReferenceMatched && HasMetadataConflict))
                list.Add(new MessageView(Health.Build.Describe(IsServer),
                    Health.Build.HasUpdateNotice ? Palette.Amber : Palette.Gray));
            if (FileCheck is FileCheckState.Unavailable or FileCheckState.ChangedDuringScan)
                list.Insert(0, new MessageView(_fileCheckDetail, Palette.Amber));
            if (FileCheck == FileCheckState.Mismatch)
            {
                var built = BuildDate is { } b ? $" These files were built {b.ToLocalTime():yyyy-MM-dd}." : "";
                list.Insert(0, new MessageView(_fileCheckDetail + built, Palette.Red));
            }
            if (list.Count == 0)
                list.Add(new MessageView("No problems found.", Palette.Green));
            return list;
        }
    }

    public IReadOnlyList<KeyValuePair<string, string>> Facts
    {
        get
        {
            var e = Entry;
            var facts = new List<KeyValuePair<string, string>>
            {
                new(IsServer ? "Server status" : "Game status", e.Status.Length > 0 ? e.Status : "(none)"),
                new("Folder", e.PathOnDisk.Length > 0 ? e.PathOnDisk : "(none recorded)"),
                new("Installed file", e.InstalledFileId != 0 ? $"{e.InstalledFileName} ({e.InstalledFileId})" : "(none)"),
                new("File publication status", e.InstalledFileStatus.Length > 0 ? e.InstalledFileStatus : "(not recorded)"),
                new("Release type", e.InstalledReleaseType.Length > 0 ? e.InstalledReleaseType : "(not recorded)"),
            };
            if (e.LatestFileId != 0 && e.LatestFileId != e.InstalledFileId)
                facts.Add(new("Latest-known file", e.LatestFileId.ToString()));
            if (HasMetadataConflict)
            {
                if (Health.Metadata.ProjectMainFileId > 0) facts.Add(new("Project main file (cached)", Health.Metadata.ProjectMainFileId.ToString()));
                if (Health.Metadata.ReferenceFileId > 0) facts.Add(new("Project file status (cached)", Health.Metadata.ReferencePublicationStatus));
                facts.Add(new("Metadata review", liveReferenceDetail is null
                    ? Health.Metadata.HasCandidate ? "Candidate available — current target and files unverified" : Health.Metadata.PreviewReason
                    : liveReferenceMatched ? "Files and public target matched during review; candidate not applied." : "Live check did not establish a current install."));
            }
            if (liveReferenceDetail is not null) facts.Add(new("Live public reference", liveReferenceDetail));
            facts.Add(new("Size on disk", Health.SizeOnDisk is { } s ? $"{Fmt.Bytes(s)} ({s:N0} bytes)" : "—"));
            facts.Add(new("Expected size", e.ExpectedSizeOnDisk > 0 ? $"{Fmt.Bytes(e.ExpectedSizeOnDisk)} ({e.ExpectedSizeOnDisk:N0} bytes)" : "—"));
            facts.Add(new("Files built", BuildDate is { } b ? b.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : "—"));
            facts.Add(new(liveReferenceDetail is null ? "File check" : "Installed-record file check", FileCheck switch
            {
                FileCheckState.NotChecked => CanCheckFiles ? "Not checked yet (use Check files)"
                    : Health.CheckUnavailableReason ?? "The folder has not been inspected.",
                FileCheckState.Checking => "Checking…",
                _ => _fileCheckDetail,
            }));
            facts.Add(new("Installed on", e.DateInstalled.StartsWith("0001", StringComparison.Ordinal) ? "never finished" : e.DateInstalled));
            facts.Add(new("Enabled", e.Enabled ? "yes" : "no"));
            facts.Add(new("Dynamic download", e.DynamicContent
                ? IsServer ? "yes (recorded by the server library)" : "yes (downloaded to show another player's content; hidden from the game's mod browser)"
                : "no"));
            if (IsSuppressed)
                facts.Add(new("Cosmetics setting", "Suppressed in the game"));
            if (e.IsPremium)
                facts.Add(new("Premium", e.IsFreemium ? "yes (freemium: usable without buying)" : "yes"));
            facts.Add(new("Entry ID", e.EntryId));
            return facts;
        }
    }

    public void SetChecking()
    {
        FileCheck = FileCheckState.Checking;
        OnPropertyChanged(string.Empty);
    }

    public void SetLiveReference(PublicTarget target, FingerprintResult result, DateTimeOffset checkedAt)
    {
        liveReferenceMatched = result.Match;
        liveReferenceDetail = $"{result.State} at {checkedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss} — public {CurseForgeClient.PlatformHeader(target.Platform)} file {target.FileId}. " +
            (result.Match ? "Files and API target matched during that check; metadata remains unchanged. Apply always verifies again." : result.Detail);
        OnPropertyChanged(string.Empty);
    }

    public void SetFileCheck(FingerprintResult result)
    {
        _fileCheckDetail = result.Detail;
        FileCheck = result.State switch
        {
            FingerprintState.Match => FileCheckState.Match,
            FingerprintState.Mismatch => FileCheckState.Mismatch,
            FingerprintState.ChangedDuringScan => FileCheckState.ChangedDuringScan,
            _ => FileCheckState.Unavailable,
        };
        OnPropertyChanged(string.Empty);
    }

    public void ClearFileCheck()
    {
        _fileCheckDetail = "";
        FileCheck = FileCheckState.NotChecked;
        OnPropertyChanged(string.Empty);
    }
}
