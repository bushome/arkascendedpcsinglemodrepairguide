using System.Windows;
using System.Windows.Controls;
using System.IO;
using AsaModDoctor.Core;
using AsaModDoctor.ViewModels;

namespace AsaModDoctor;

public partial class MetadataReviewDialog : Window
{
    private ModLibrary? library;
    private ModEntry? entry;
    private CurseForgeSession? session;
    private RemoteCredentials? remoteCredentials;
    private bool intentional;
    private bool closed;
    private bool busy;
    private CancellationTokenSource? cancellation;
    private PublicTarget? target;
    private MetadataRepairPlan? repairPlan;
    public FingerprintResult? LiveVerification { get; private set; }
    public PublicTarget? VerifiedTarget { get; private set; }
    public DateTimeOffset? VerifiedAt { get; private set; }
    public MetadataRepairResult? RepairResult { get; private set; }
    public bool RepairAttempted { get; private set; }
    private readonly MetadataAssessment assessment;
    public MetadataReviewDialog(string modName, MetadataAssessment assessment, GameInstall source, FileCheckState fileCheck)
    {
        this.assessment = assessment;
        InitializeComponent();
        MaxHeight = Math.Max(MinHeight, SystemParameters.WorkArea.Height - 32);
        Height = Math.Min(Height, MaxHeight);
        Closed += (_, _) => { closed = true; cancellation?.Cancel(); };
        Closing += (_, e) => { if (busy) { e.Cancel = true; cancellation?.Cancel(); } };
        DataContext = new
        {
            ModName = modName,
            Assessment = assessment,
            FileCheckDescription = fileCheck switch
            {
                FileCheckState.Match => "Last file check matched the installed record. The current intended target remains unverified.",
                FileCheckState.Mismatch => "Last file check found a mismatch. Editing metadata cannot repair damaged or different files.",
                FileCheckState.Unavailable => "Last file check was unavailable. File verification is still required.",
                FileCheckState.ChangedDuringScan => "Files or library changed during the last check. Refresh and verify again.",
                _ => "Actual files have not been verified for this reconciliation preview.",
            },
            SourceDescription = source.CanRepair
                ? "Local repair requires the game closed, live verification, a backup, and confirmation of the exact changes."
                : "This server/network source supports read-only diagnostics. This preview does not enable server repairs.",
        };
    }

    internal void EnableLiveChecks(ModLibrary library, ModEntry entry, CurseForgeSession session,
        RemoteCredentials? credentials, bool intentional)
    {
        this.library = library; this.entry = entry; this.session = session;
        remoteCredentials = credentials; this.intentional = intentional;
        LiveChecksPanel.Visibility = Visibility.Visible;
        ApplyButton.Visibility = library.Install.CanRepair ? Visibility.Visible : Visibility.Collapsed;
        ApiKeyInput.Password = session.ApiKey;
        PlatformInput.ItemsSource = Enum.GetValues<PublicPlatform>().Where(p => CurseForgeClient.IsServer(p) == library.Install.IsServer).ToArray();
        PlatformInput.SelectedItem = CurseForgeClient.InferPlatform(library.Install, entry);
        UpdateButtons();
    }
    private void UpdateButtons()
    {
        if (closed) return;
        var available = !busy && RepairResult is null;
        ApiKeyInput.IsEnabled = PlatformInput.IsEnabled = available;
        LookupButton.IsEnabled = available && session is not null && PlatformInput.SelectedItem is PublicPlatform;
        VerifyReferenceButton.IsEnabled = available && !intentional && target is not null && target.FileId == entry?.InstalledFileId;
        ApplyButton.IsEnabled = available && repairPlan is not null && LiveVerification?.Match == true;
        CancelCheckButton.IsEnabled = busy;
        SaveKeyButton.IsEnabled = !busy && session?.CanSaveLocally == true && !string.IsNullOrWhiteSpace(ApiKeyInput.Password);
        ForgetKeyButton.IsEnabled = !busy && session?.CanSaveLocally == true && (session.HasSavedKey || session.SavedKeyUnavailable);
        KeyStorageText.Text = session?.SavedKeyUnavailable == true
            ? "A saved key could not be restored. Enter a key for this session or use Forget saved key."
            : session?.HasSavedKey == true
                ? session.SavedKeyMatches(ApiKeyInput.Password)
                    ? "Saved on this PC for your Windows account. It will load automatically next time."
                    : "A different key is saved on this PC. Save this key to replace it."
                : "Session only unless you choose Save key locally.";
    }
    private void KeyChanged(object sender, RoutedEventArgs e)
    {
        InvalidateTarget();
        if (PlatformInput is not null) UpdateButtons();
    }
    private void PlatformChanged(object sender, SelectionChangedEventArgs e) { InvalidateTarget(); UpdateButtons(); }
    private void InvalidateTarget()
    {
        target = null;
        repairPlan = null; LiveVerification = null; VerifiedTarget = null; VerifiedAt = null;
        if (library is null || closed) return;
        CandidateColumn.Header = "Candidate — unverified";
        ChangesGrid.ItemsSource = assessment.ProposedChanges;
        EvidenceText.Text = "These records are stored in the same library. The current selection needs a live lookup.";
        PreviewReasonText.Text = assessment.PreviewReason;
        VerificationHeading.Text = "Verification still required";
        FileCheckText.Text = "No live-reference file verification has been completed for the current selection.";
        VerificationRequirementsText.Text = "Check the intended public platform target, then verify actual files against that reference. No metadata changes are applied here.";
    }
    private void CancelCheck_Click(object sender, RoutedEventArgs e) => cancellation?.Cancel();
    private void SaveKey_Click(object sender, RoutedEventArgs e)
    {
        if (busy || session is null) return;
        try
        {
            session.RememberKey(ApiKeyInput.Password);
            LiveStatusText.Text = "API key saved locally for this Windows account on this PC.";
        }
        catch (Exception exception) when (exception is IOException or ArgumentException)
        { LiveStatusText.Text = exception.Message; }
        UpdateButtons();
    }
    private void ForgetKey_Click(object sender, RoutedEventArgs e)
    {
        if (busy || session is null) return;
        try
        {
            session.ForgetSavedKey();
            LiveStatusText.Text = "Saved key removed. The current key remains available for this app session.";
        }
        catch (IOException exception) { LiveStatusText.Text = exception.Message; }
        UpdateButtons();
    }
    private async void Lookup_Click(object sender, RoutedEventArgs e)
    {
        if (library is null || entry is null || session is null || PlatformInput.SelectedItem is not PublicPlatform platform || busy) return;
        InvalidateTarget();
        await RunCheckAsync(async token =>
        {
            session.SetKey(ApiKeyInput.Password);
            if (!await ReferenceVerification.CurrentAsync(library, remoteCredentials, token))
                throw new IOException("The library changed. Close this preview and refresh before lookup.");
            using var client = new CurseForgeClient();
            var found = await client.LookupAsync(entry.ProjectId, platform, session.ApiKey, token);
            if (!await ReferenceVerification.CurrentAsync(library, remoteCredentials, token))
                throw new IOException("The library changed during lookup. Close this preview and refresh.");
            if (closed) return;
            target = found;
            EvidenceText.Text = $"Live API observation: {found.CheckedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}. No library metadata has been changed.";
            LiveStatusText.Text = $"Public {CurseForgeClient.PlatformHeader(platform)} target: {found.FileName} ({found.FileId}), {found.PublicationStatus}, " +
                $"{Fmt.Bytes(found.InstalledSize)}, {found.Modules.Count} module(s). " +
                (found.FileId == entry.InstalledFileId ? "The file ID matches the installed record. Verify the actual files next."
                    : $"Installed file {entry.InstalledFileId} differs. A metadata edit cannot install the API target.");
            if (intentional) LiveStatusText.Text += " Intentional test-build selection is preserved; public-reference verification is not enabled for that selection.";
            PreviewReasonText.Text = found.FileId == entry.InstalledFileId
                ? "The live API file ID agrees with the installed record. Cached candidate changes remain unapplied; actual-file and repair validation are still required."
                : "The live target differs from the installed file. The cached candidate cannot be treated as a current-release repair.";
        });
    }
    private async void VerifyReference_Click(object sender, RoutedEventArgs e)
    {
        if (library is null || entry is null || session is null || target is null || busy || intentional) return;
        if (library.Install.IsRemote && MessageBox.Show(this,
            $"Reference verification will download about {Fmt.Bytes(target.InstalledSize)} from the configured server into temporary storage, one file at a time. Continue?",
            "Verify server files", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var reference = target;
        repairPlan = null; LiveVerification = null; VerifiedTarget = null; VerifiedAt = null;
        FileCheckText.Text = "Live-reference verification in progress…";
        await RunCheckAsync(async token =>
        {
            using var client = new CurseForgeClient();
            var result = await ReferenceVerification.VerifyAsync(library, entry, reference, client, session.ApiKey,
                remoteCredentials, null, new Progress<string>(text => { if (!closed) LiveStatusText.Text = text; }), token);
            if (closed) return;
            PresentVerification(reference, result, DateTimeOffset.Now);
        });
    }

    internal void PresentVerification(PublicTarget reference, FingerprintResult result, DateTimeOffset checkedAt)
    {
            LiveVerification = result; VerifiedTarget = reference; VerifiedAt = checkedAt;
            LiveStatusText.Text = result.Detail;
            FileCheckText.Text = "Live-reference verification: " + result.State + ". " + result.Detail;
            PreviewReasonText.Text = result.Match
                ? "The live target and actual contents matched during this check. The candidate changes have not been applied."
                : "This check did not verify a current install. The cached candidate cannot be approved as a current-release repair.";
            EvidenceText.Text = $"Live-reference check completed: {checkedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}. No library metadata has been changed.";
            VerificationHeading.Text = "Verification result";
            VerificationRequirementsText.Text = result.Match
                ? "The public API target and installed files matched during this check. A local repair will verify again before saving."
                : "The target/file check did not establish a verified current install. No metadata correction can be applied from this result.";
            if (!result.Match) target = null;
            repairPlan = null;
            if (result.Match)
            {
                CandidateColumn.Header = "Candidate — verified, not applied";
                if (library?.Install.CanRepair == true && entry is not null)
                {
                    try
                    {
                        repairPlan = MetadataRepair.Preview(library, entry, reference, intentional);
                        ChangesGrid.ItemsSource = repairPlan.Changes;
                        PreviewReasonText.Text = "These exact changes are ready for review. Apply will reverify the files and target, then back up and repair the library with ARK closed.";
                    }
                    catch (Exception exception) when (exception is IOException or ArgumentException or InvalidOperationException)
                    { PreviewReasonText.Text = "Live verification matched, but this candidate cannot be applied: " + exception.Message; }
                }
            }
            UpdateButtons();
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (busy || repairPlan is null || session is null || LiveVerification?.Match != true || RepairResult is not null) return;
        if (GameProcess.IsGameRunning())
        {
            LiveStatusText.Text = "ARK is running. Close the game completely before applying the metadata repair.";
            return;
        }
        var plan = repairPlan;
        var changes = string.Join("\n", plan.Changes.Select(c => $"{c.Field}: {c.Current} → {c.Candidate}"));
        if (MessageBox.Show(this, $"Apply these changes to {entry!.Name}?\n\n{changes}\n\n" +
            "ARK must remain closed. The files and public target will be verified again, and an exact library backup will be saved first. " +
            "Only the listed publication/version fields in this entry will be corrected.",
            "Confirm metadata repair", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        RepairAttempted = true;
        await RunCheckAsync(async token =>
        {
            using var client = new CurseForgeClient();
            var result = await MetadataRepair.ApplyAsync(plan, client, session.ApiKey,
                new Progress<string>(text => { if (!closed) LiveStatusText.Text = text; }), token);
            PresentRepairResult(result);
        });
    }

    internal void PresentRepairResult(MetadataRepairResult result)
    {
        RepairResult = result;
        repairPlan = null;
        CandidateColumn.Header = "Applied";
        EvidenceText.Text = "Metadata repair completed. Close this dialog to refresh the library.";
        PreviewReasonText.Text = "The reviewed metadata changes were applied after fresh verification.";
        VerificationRequirementsText.Text = "Library saved and reloaded successfully. Check the mod in ARK after closing this dialog.";
        SourceText.Text = "Backup: " + result.BackupDirectory;
        RepairNoticeText.Text = "Metadata repair applied. Mod files and user_info.json were not changed.";
        LiveStatusText.Text = "Repair completed. Backup: " + result.BackupDirectory;
        FileCheckText.Text = "Installed files matched the live public reference again during repair.";
        UpdateButtons();
    }
    private async Task RunCheckAsync(Func<CancellationToken, Task> action)
    {
        if (busy || closed) return;
        busy = true; cancellation = new CancellationTokenSource(); UpdateButtons();
        LiveStatusText.Text = "Checking…";
        try { await action(cancellation.Token); }
        catch (OperationCanceledException) { InvalidateTarget(); if (!closed) LiveStatusText.Text = "Check canceled before saving. No metadata repair was committed."; }
        catch (Exception exception) when (exception is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        { InvalidateTarget(); if (!closed) LiveStatusText.Text = exception.Message; }
        finally { cancellation.Dispose(); cancellation = null; busy = false; UpdateButtons(); }
    }
}
