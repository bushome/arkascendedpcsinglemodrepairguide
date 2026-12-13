using System.IO;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using AsaModDoctor.Core;
using Microsoft.Win32;

namespace AsaModDoctor.ViewModels;

public sealed class MainViewModel : ObservableObject
{
    private const string AppTitle = "ASA Mod Doctor";

    private readonly AppSettings _settings;
    private readonly bool captureHistory;
    private readonly Dictionary<string, RemoteCredentials> remoteSessions = new(StringComparer.Ordinal);
    private readonly CurseForgeSession curseForgeSession;
    private ModLibrary? _library;
    private CancellationTokenSource? _cts;

    private GameInstall? _selectedInstall;
    private ModRowViewModel? _selectedRow;
    private int _filterIndex;
    private IReadOnlyList<ModRowViewModel> _selectedRows = [];
    private CosmeticSettings _cosmetics = new();
    private bool _isBusy;
    private double _progressValue;
    private string _progressText = "";
    private string _summary = "";
    private string _changesHeader = "Changes";
    private string _orphansHeader = "Orphaned folders";
    private bool _suppressInstallReload;

    public MainViewModel() : this(AppSettings.Load(), apiSession: LoadDesktopApiSession()) { }

    private static CurseForgeSession LoadDesktopApiSession()
    {
        var session = new CurseForgeSession(new WindowsApiKeyStore());
        session.LoadSavedKey();
        return session;
    }

    internal MainViewModel(AppSettings settings, bool captureHistory = true, CurseForgeSession? apiSession = null)
    {
        _settings = settings;
        curseForgeSession = apiSession ?? new CurseForgeSession();
        this.captureHistory = captureHistory;
        RowsView = CollectionViewSource.GetDefaultView(Rows);
        RowsView.SortDescriptions.Add(new SortDescription(nameof(ModRowViewModel.SeveritySort), ListSortDirection.Ascending));
        RowsView.SortDescriptions.Add(new SortDescription(nameof(ModRowViewModel.Name), ListSortDirection.Ascending));
        RowsView.Filter = o => o is ModRowViewModel r && FilterIndex switch
        {
            1 => r.Severity >= Severity.Warning,
            2 => r.IsDynamic,
            3 => r.IsPremium,
            4 => r.IsSuppressed,
            5 => r.IsDevelopmentBuild,
            6 => r.HasMetadataConflict,
            _ => true,
        };

        RefreshCommand = new RelayCommand(() => _ = ReloadAsync(SelectedRow?.Entry.EntryId), () => !IsBusy && SelectedInstall is not null);
        BrowseCommand = new RelayCommand(Browse, () => !IsBusy);
        AddServerCommand = new RelayCommand(AddServer, () => !IsBusy);
        ConnectRemoteCommand = new RelayCommand(ConnectRemote, () => !IsBusy);
        ForgetSourceCommand = new RelayCommand(ForgetSelectedSource, () => !IsBusy && SelectedInstall is not null);
        DeepCheckAllCommand = new RelayCommand(() => _ = DeepCheckAllAsync(), () => !IsBusy && SelectedInstall is not null);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => IsBusy && _cts is not null);
        CheckSelectedCommand = new RelayCommand(() => _ = CheckSelectedAsync(), () => !IsBusy && SelectedRow?.CanCheckFiles == true);
        ResetSelectedCommand = new RelayCommand(() => _ = ResetSelectedAsync(),
            () => !IsBusy && SelectedInstall?.CanRepair == true && SelectedRow?.Health.CanResetInvalid == true);
        RemoveSelectedCommand = new RelayCommand(() => _ = RemoveSelectedAsync(),
            () => !IsBusy && SelectedInstall?.CanRepair == true && (SelectedRows.Count > 0 || SelectedRow is not null));
        RemoveStaleServerEntryCommand = new RelayCommand(() => _ = RemoveStaleServerEntryAsync(),
            () => !IsBusy && _library?.Install.CanRemoveServerEntries == true &&
                SelectedRow is { Health.FolderState: FolderState.Missing, Entry.ProjectId: > 0, Entry.InstalledFileId: > 0 } row &&
                row.Entry.Status is "Normal" or "Invalid" or "OutOfDate" or "Uninstalled");
        OpenFolderCommand = new RelayCommand(OpenSelectedFolder, () => SelectedInstall is not null);
        OpenCurseForgeCommand = new RelayCommand(OpenCurseForge, () => SelectedRow is not null);
        OpenBackupsCommand = new RelayCommand(() => OpenInExplorer(AppPaths.Backups, create: true));
        ToggleDevelopmentBuildCommand = new RelayCommand(() => _ = ToggleDevelopmentBuildAsync(),
            () => !IsBusy && SelectedRow is { Entry.InstalledFileId: > 0 });
        ReviewMetadataCommand = new RelayCommand(() => _ = ReviewMetadataAsync(),
            () => !IsBusy && _library is not null && SelectedRow?.CanReviewMetadata == true);
    }

    // ---- bindable state -------------------------------------------------------------------

    public ObservableCollection<GameInstall> Installs { get; } = [];
    public ObservableCollection<ModRowViewModel> Rows { get; } = [];
    public ICollectionView RowsView { get; }
    public ObservableCollection<MessageView> Changes { get; } = [];
    public ObservableCollection<string> Orphans { get; } = [];

    public GameInstall? SelectedInstall
    {
        get => _selectedInstall;
        set
        {
            if (IsBusy || !SetProperty(ref _selectedInstall, value)) return;
            NotifySourceChanged();
            if (value is null)
            {
                _library = null; Rows.Clear(); SelectedRow = null; SelectedRows = []; Orphans.Clear(); Changes.Clear();
                ChangesHeader = "Changes"; OrphansHeader = "Orphaned folders (none)";
                Summary = "Choose a library, or use Browse…, Add server…, or Connect… to add one.";
                ProgressText = ""; ProgressValue = 0;
                return;
            }
            _settings.LastLibraryPath = value.LibraryJsonPath;
            _settings.LastSourceKey = value.SourceKey;
            RememberSource(value);
            NotifySourceChanged();
            if (!_suppressInstallReload) _ = ReloadAsync(null);
        }
    }

    public ModRowViewModel? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (SetProperty(ref _selectedRow, value))
            {
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(HasNoSelection));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool HasSelection => SelectedRow is not null;
    public bool HasNoSelection => SelectedRow is null;
    public string SourceNotice => SelectedInstall?.SourceNotice ?? "";
    public bool HasSourceNotice => SourceNotice.Length > 0;
    public bool CanSelectSource => !IsBusy;
    public string OpenFolderButtonText => SelectedInstall?.IsRemote == true ? "Copy remote path" : "Open folder";
    public bool ShowServerEntryRemoval => SelectedInstall?.CanRemoveServerEntries == true;

    private void NotifySourceChanged()
    {
        OnPropertyChanged(nameof(SourceNotice));
        OnPropertyChanged(nameof(HasSourceNotice));
        OnPropertyChanged(nameof(OpenFolderButtonText));
        OnPropertyChanged(nameof(ShowServerEntryRemoval));
        CommandManager.InvalidateRequerySuggested();
    }

    private void RememberSource(GameInstall source)
    {
        _settings.Sources.RemoveAll(s => s.SourceKey.Equals(source.SourceKey, StringComparison.Ordinal));
        _settings.Sources.Add(SourceProfile.From(source));
        _settings.Save();
    }

    private void ForgetSelectedSource()
    {
        var source = SelectedInstall;
        if (IsBusy || source is null) return;
        _settings.Sources.RemoveAll(s => s.SourceKey == source.SourceKey);
        remoteSessions.Remove(source.SourceKey);
        _settings.LastLibraryPath = null;
        _settings.LastSourceKey = null;
        // Clear selection before removing the item so binding cannot select/remember it again.
        SelectedInstall = null;
        Installs.Remove(source);
        var saved = _settings.Save();
        ProgressText = saved ? "Library forgotten. Server files and diagnostic history were kept."
            : "Library removed for this session; settings could not be saved.";
    }

    public IReadOnlyList<string> FilterOptions { get; } =
        ["All mods", "Problems and versions", "Dynamic downloads", "Premium", "Suppressed in game", "Marked test builds", "Metadata inconsistencies"];

    public int FilterIndex
    {
        get => _filterIndex;
        set { if (SetProperty(ref _filterIndex, value)) RowsView.Refresh(); }
    }

    /// <summary>All selected rows (the list allows Ctrl/Shift multi-select). Set from the window.</summary>
    public IReadOnlyList<ModRowViewModel> SelectedRows
    {
        get => _selectedRows;
        set
        {
            _selectedRows = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RemoveButtonText));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public string RemoveButtonText => SelectedRows.Count > 1 ? $"Remove {SelectedRows.Count} mods…" : "Remove mod…";

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(CanSelectSource));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public double ProgressValue { get => _progressValue; private set => SetProperty(ref _progressValue, value); }
    public string ProgressText { get => _progressText; private set => SetProperty(ref _progressText, value); }
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }
    public string ChangesHeader { get => _changesHeader; private set => SetProperty(ref _changesHeader, value); }
    public string OrphansHeader { get => _orphansHeader; private set => SetProperty(ref _orphansHeader, value); }

    public ICommand RefreshCommand { get; }
    public ICommand BrowseCommand { get; }
    public ICommand AddServerCommand { get; }
    public ICommand ConnectRemoteCommand { get; }
    public ICommand ForgetSourceCommand { get; }
    public ICommand DeepCheckAllCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand CheckSelectedCommand { get; }
    public ICommand ResetSelectedCommand { get; }
    public ICommand RemoveSelectedCommand { get; }
    public ICommand RemoveStaleServerEntryCommand { get; }
    public ICommand OpenFolderCommand { get; }
    public ICommand OpenCurseForgeCommand { get; }
    public ICommand OpenBackupsCommand { get; }
    public ICommand ToggleDevelopmentBuildCommand { get; }
    public ICommand ReviewMetadataCommand { get; }

    internal async Task<MetadataAssessment> ReadMetadataReviewAsync(CancellationToken token)
    {
        var library = _library ?? throw new InvalidOperationException("Load a library first.");
        var row = SelectedRow ?? throw new InvalidOperationException("Select a mod first.");
        if (!library.Entries.Contains(row.Entry)) throw new InvalidOperationException("The selected entry does not belong to this library.");
        token.ThrowIfCancellationRequested();
        var current = library.Install.IsRemote
            ? remoteSessions.TryGetValue(library.Install.SourceKey, out var credentials) &&
                await RemoteDiagnostics.IsCurrentAsync(library, credentials, token)
            : await Task.Run(() => !library.ChangedOnDisk(), token);
        token.ThrowIfCancellationRequested();
        if (!current) throw new IOException("The library changed. Refresh before reviewing reconciliation candidates.");
        return MetadataAssessment.For(row.Entry, row.Health.Build.IsIntentional);
    }

    private async Task ReviewMetadataAsync()
    {
        if (IsBusy || _library is null || SelectedRow is not { CanReviewMetadata: true } row) return;
        var library = _library;
        var source = library.Install;
        IsBusy = true;
        using var cancellation = new CancellationTokenSource();
        _cts = cancellation; CommandManager.InvalidateRequerySuggested();
        ProgressText = "Checking library before metadata review…";
        var reload = false;
        try
        {
            var assessment = await ReadMetadataReviewAsync(cancellation.Token);
            var dialog = new MetadataReviewDialog(row.Name, assessment, source, row.FileCheck)
                { Owner = Application.Current?.MainWindow };
            remoteSessions.TryGetValue(source.SourceKey, out var remoteCredentials);
            dialog.EnableLiveChecks(library, row.Entry, curseForgeSession, remoteCredentials, row.Health.Build.IsIntentional);
            dialog.ShowDialog();
            reload = dialog.RepairAttempted;
            if (!reload && dialog.LiveVerification is { } live && dialog.VerifiedTarget is { } target && dialog.VerifiedAt is { } checkedAt &&
                await ReferenceVerification.CurrentAsync(library, remoteCredentials, cancellation.Token))
                row.SetLiveReference(target, live, checkedAt);
            ProgressText = dialog.RepairResult is { } repair
                ? "Metadata repair completed. Backup: " + repair.BackupDirectory
                : reload ? "Metadata repair finished or stopped. Reloading the library; check the result before continuing."
                : dialog.LiveVerification?.Match == true ? "Live public reference matched during this check. Metadata remains unchanged."
                : "Metadata review complete. No library changes were made.";
        }
        catch (OperationCanceledException) { ProgressText = "Metadata review canceled."; }
        catch (Exception exception) { ProgressText = "Metadata review unavailable: " + exception.Message; }
        finally { _cts = null; IsBusy = false; }
        if (reload) await ReloadAsync(row.Entry.EntryId);
    }

    private async Task ToggleDevelopmentBuildAsync()
    {
        var row = SelectedRow;
        var install = SelectedInstall;
        if (row is null || install is null || IsBusy) return;
        _settings.DevelopmentBuilds.RemoveAll(p => p.ProjectId == row.ProjectId &&
            p.LibraryPath.Equals(install.SourceKey, install.IsRemote ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase));
        if (!row.Health.Build.IsIntentional)
            _settings.DevelopmentBuilds.Add(new DevelopmentBuildPreference(install.SourceKey,
                row.ProjectId, row.Entry.InstalledFileId));
        var saved = _settings.Save();
        ProgressText = saved ? "Build preference saved for this installed file."
            : "Build preference applies this session; settings could not be saved.";
        await ReloadAsync(row.Entry.EntryId);
    }

    // ---- startup / loading ----------------------------------------------------------------

    public Task InitializeAsync() => InitializeAsync(GameInstall.Detect);

    internal async Task InitializeAsync(Func<List<GameInstall>> detect)
    {
        ProgressText = "Looking for ARK: Survival Ascended installs…";
        await Task.Run(() => RemoteDiagnostics.CleanupStaleTransfers());
        var found = await Task.Run(detect);
        _settings.NormalizeSources();

        foreach (var profile in _settings.Sources)
        {
            try
            {
                var source = profile.Open();
                found.RemoveAll(i => i.SourceKey.Equals(source.SourceKey, StringComparison.Ordinal));
                found.Add(source);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException) { }
        }

        var last = _settings.LastLibraryPath;
        if (last is not null && !_settings.Sources.Any(s => s.Remote is not null && s.LibraryPath == last) && File.Exists(last) &&
            !found.Any(i => i.LibraryJsonPath.Equals(Path.GetFullPath(last), StringComparison.OrdinalIgnoreCase)))
            found.Add(new GameInstall(last));

        _suppressInstallReload = true;
        foreach (var i in found) Installs.Add(i);
        SelectedInstall = found.FirstOrDefault(i => i.SourceKey == _settings.LastSourceKey)
                          ?? found.FirstOrDefault(i => !i.IsRemote && last is not null &&
                              i.LibraryJsonPath.Equals(Path.GetFullPath(last), StringComparison.OrdinalIgnoreCase))
                          ?? found.FirstOrDefault();
        _suppressInstallReload = false;

        if (SelectedInstall is null)
        {
            ProgressText = "";
            Summary = "No install found. Use Browse… to pick your library.json (…\\ShooterGame\\ModsUserData\\83374\\library.json).";
            return;
        }
        ProgressText = "";
        await ReloadAsync(null);
    }

    private async Task<bool> ReloadAsync(string? selectEntryId)
    {
        var install = SelectedInstall;
        if (install is null || IsBusy) return false;
        RemoteCredentials? credentials = null;
        if (install.IsRemote && !remoteSessions.TryGetValue(install.SourceKey, out credentials))
        {
            _library = null; Rows.Clear(); SelectedRow = null; SelectedRows = []; Orphans.Clear(); Changes.Clear();
            Summary = "Use Connect… to enter credentials for this saved server profile.";
            ProgressText = "Passwords are kept only for this app session.";
            return false;
        }

        IsBusy = true;
        using var loadCancellation = install.IsRemote ? new CancellationTokenSource() : null;
        if (loadCancellation is not null) { _cts = loadCancellation; CommandManager.InvalidateRequerySuggested(); }
        ProgressValue = 0;
        var keepText = ProgressText;
        var selectedProjectId = SelectedRow?.ProjectId;
        ProgressText = "Reading library…";
        try
        {
            var preferences = _settings.DevelopmentBuilds.ToArray();
            var result = install.IsRemote
                ? await RemoteDiagnostics.ScanAsync(install, credentials!, preferences, captureHistory, loadCancellation!.Token,
                    new Progress<string>(text => ProgressText = text))
                : await Task.Run(() => LibraryScan.Run(install, preferences, captureHistory));
            _library = result.Library;
            _cosmetics = result.Cosmetics;
            RememberSource(install);
            NotifySourceChanged();
            // A switch to another file expires the old preference, even if the user later switches back.
            if (DevelopmentBuildPreference.ExpireForSource(_settings.DevelopmentBuilds,
                install.SourceKey, result.Library.Entries) > 0)
                _settings.Save();

            Rows.Clear();
            SelectedRows = [];
            SelectedRow = null;
            foreach (var r in result.Rows)
                Rows.Add(new ModRowViewModel(r.Entry, r.Health, r.BuildDate, r.Suppressed, install.IsServer));

            Orphans.Clear();
            foreach (var o in result.Orphans) Orphans.Add(o);
            OrphansHeader = Orphans.Count == 0 ? "Unreferenced folders (none)"
                : install.IsServer ? $"Unreferenced folders ({Orphans.Count})"
                : $"Unreferenced folders / temporary downloads ({Orphans.Count})";

            Changes.Clear();
            if (result.SnapshotError is not null)
            {
                ChangesHeader = "Changes (unavailable)";
                Changes.Add(new MessageView($"Couldn't read or save library history: {result.SnapshotError}", Palette.Amber));
            }
            else if (result.Snapshot is { } snap)
            {
                foreach (var c in snap.Changes) Changes.Add(new MessageView(c.Text, Palette.ForMessage(c.Severity)));
                var since = snap.PreviousTimeUtc is { } t ? t.ToLocalTime().ToString("MMM d, h:mm tt") : "";
                ChangesHeader = snap.IsFirstRun ? "Changes (first run: history starts now)"
                    : Changes.Count == 0 ? $"Changes (none since {since})"
                    : $"Changes since {since} ({Changes.Count})";
            }

            UpdateSummary();
            SelectedRow = selectEntryId is null ? null :
                Rows.FirstOrDefault(r => r.Entry.EntryId == selectEntryId)
                ?? Rows.FirstOrDefault(r => r.ProjectId == selectedProjectId);
            ProgressText = install.IsRemote ? "Connected: " + install.DisplayName : keepText;
            return true;
        }
        catch (OperationCanceledException)
        {
            _library = null; Rows.Clear(); SelectedRow = null; SelectedRows = []; Orphans.Clear(); Changes.Clear();
            Summary = "Remote scan canceled."; ProgressText = "";
            return false;
        }
        catch (Exception ex)
        {
            _library = null;
            Rows.Clear();
            SelectedRow = null; SelectedRows = []; Orphans.Clear(); Changes.Clear();
            Summary = $"Couldn't read the library: {ex.Message}";
            ProgressText = "";
            return false;
        }
        finally
        {
            if (loadCancellation is not null) _cts = null;
            IsBusy = false;
        }
    }

    private void UpdateSummary()
    {
        var problems = Rows.Count(r => r.Severity == Severity.Error);
        var updates = Rows.Count(r => r.Entry.Status != "Pending" && r.Health.Build.HasUpdateNotice && !r.HasMetadataConflict);
        var metadata = Rows.Count(r => r.HasMetadataConflict);
        var development = Rows.Count(r => r.IsDevelopmentBuild);
        var premium = Rows.Count(r => r.IsPremium);
        var dynamicRows = Rows.Where(r => r.IsDynamic).ToList();
        var dynamicBytes = dynamicRows.Sum(r => r.Health.SizeOnDisk ?? 0);
        var suppressedOnDisk = Rows.Count(r => r.IsSuppressed && r.Health.FolderExists);
        var summary = $"{Rows.Count} mods · {problems} with problems · {updates} version notices · {premium} premium · " +
                      $"{dynamicRows.Count} dynamic downloads ({Fmt.Bytes(dynamicBytes)})";
        if (metadata > 0) summary += $" · {metadata} metadata inconsistencies";
        if (development > 0) summary += $" · {development} marked test builds";
        if (suppressedOnDisk > 0) summary += $" · {suppressedOnDisk} suppressed but still on disk";
        if (_cosmetics.Found) summary += _cosmetics.DynamicDownloadingDisabled ? " · dynamic downloading: off" : " · dynamic downloading: on";
        Summary = summary;
        RowsView.Refresh();
    }

    // ---- file checks (fingerprints) --------------------------------------------------------

    internal async Task DeepCheckAllAsync()
    {
        if (SelectedInstall is null || IsBusy) return;
        // Updates in ARK can replace entries, file IDs and folders since the last scan.
        if (!await ReloadAsync(SelectedRow?.Entry.EntryId) || _library is null) return;
        var install = _library.Install;
        var targets = Rows.Where(r => r.CanCheckFiles).ToList();
        if (!ConfirmRemoteTransfer(targets)) return;
        long total = targets.Sum(r => (r.Health.SizeOnDisk ?? 0) * (install.IsRemote ? 3 : 2));
        long done = 0;

        IsBusy = true;
        var cts = new CancellationTokenSource();
        _cts = cts;
        var token = cts.Token;
        var progress = new Progress<long>(n =>
        {
            done += n;
            ProgressValue = total > 0 ? Math.Min(100, done * 100.0 / total) : 0;
        });

        var bad = 0;
        var unavailable = 0;
        var index = 0;
        try
        {
            foreach (var row in targets)
            {
                index++;
                ProgressText = $"Checking files {index}/{targets.Count}: {row.Name}";
                row.SetChecking();
                var result = await CheckEntryAsync(row, progress, token);
                row.SetFileCheck(result);
                if (result.State == FingerprintState.Mismatch) bad++;
                else if (!result.Match) unavailable++;
            }
            var current = install.IsRemote
                ? await RemoteDiagnostics.IsCurrentAsync(_library, remoteSessions[install.SourceKey], token)
                : !_library.ChangedOnDisk();
            if (!current)
            {
                foreach (var row in targets)
                    row.SetFileCheck(new FingerprintResult(FingerprintState.ChangedDuringScan,
                        "The library changed during the batch check. Refresh before using these results."));
                bad = 0;
                unavailable = targets.Count;
            }
            ProgressText = $"File check done: {targets.Count - bad - unavailable} match, {bad} mismatches, {unavailable} unavailable or changed; " +
                           $"{Rows.Count - targets.Count} not checkable.";
        }
        catch (OperationCanceledException)
        {
            ProgressText = "File check cancelled.";
        }
        catch (Exception ex)
        {
            ProgressText = $"File check stopped: {ex.Message}";
        }
        finally
        {
            foreach (var r in targets.Where(r => r.FileCheck == FileCheckState.Checking)) r.ClearFileCheck();
            cts.Dispose();
            _cts = null;
            IsBusy = false;
            ProgressValue = 0;
            UpdateSummary();
        }
    }

    private async Task<FingerprintResult?> VerifyRowAsync(ModRowViewModel row)
    {
        if (_library is null) return null;
        var install = _library.Install;
        long total = (row.Health.SizeOnDisk ?? 0) * (install.IsRemote ? 3 : 2);
        long done = 0;
        var cts = new CancellationTokenSource();
        _cts = cts;
        var token = cts.Token;
        var progress = new Progress<long>(n =>
        {
            done += n;
            ProgressValue = total > 0 ? Math.Min(100, done * 100.0 / total) : 0;
        });

        try
        {
            ProgressText = $"Checking files: {row.Name}";
            row.SetChecking();
            var result = await CheckEntryAsync(row, progress, token);
            row.SetFileCheck(result);
            ProgressText = $"{row.Name}: {result.Detail}";
            return result;
        }
        catch (OperationCanceledException)
        {
            row.ClearFileCheck();
            ProgressText = "File check cancelled.";
            return null;
        }
        finally
        {
            cts.Dispose();
            _cts = null;
            ProgressValue = 0;
        }
    }

    private async Task CheckSelectedAsync()
    {
        var row = SelectedRow;
        if (row is null || IsBusy) return;
        if (!ConfirmRemoteTransfer([row])) return;
        IsBusy = true;
        try
        {
            await VerifyRowAsync(row);
        }
        catch (Exception ex)
        {
            ProgressText = $"File check failed: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            UpdateSummary();
        }
    }

    // ---- repairs ---------------------------------------------------------------------------

    private async Task<FingerprintResult> CheckEntryAsync(ModRowViewModel row, IProgress<long> progress, CancellationToken token)
    {
        if (_library is null) return new FingerprintResult(FingerprintState.Unavailable, "Refresh the library before checking files.");
        var library = _library;
        if (library.Install.IsRemote)
        {
            if (!remoteSessions.TryGetValue(library.Install.SourceKey, out var credentials))
                return new FingerprintResult(FingerprintState.Unavailable, "Reconnect to the remote server.");
            return await RemoteDiagnostics.VerifyAsync(library, row.Entry, credentials, progress,
                new Progress<string>(text => ProgressText = text), token);
        }
        return library.ChangedOnDisk()
            ? new FingerprintResult(FingerprintState.ChangedDuringScan, "The library changed since loading. Refresh before checking files.")
            : await Task.Run(() => ModFingerprint.VerifyEntry(library.Install, row.Entry, progress, token), token);
    }

    private bool ConfirmRemoteTransfer(IReadOnlyList<ModRowViewModel> rows)
    {
        if (SelectedInstall?.IsRemote != true) return true;
        var total = rows.Sum(r => r.Health.SizeOnDisk ?? 0);
        var maximum = rows.Count == 0 ? 0 : rows.Max(r => r.Health.SizeOnDisk ?? 0);
        return MessageBox.Show($"Download approximately {Fmt.Bytes(total)} to verify {rows.Count} mod(s)?\n\n" +
            $"Files are checked one at a time and removed afterward. Temporary disk use is at most {Fmt.Bytes(maximum)} per mod.\n\nContinue?",
            AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;
    }

    private bool EnsureSafeToEdit()
    {
        if (_library is null) return false;
        if (!_library.Install.CanRepair)
        {
            ProgressText = _library.Install.SourceNotice;
            return false;
        }
        if (GameProcess.IsGameRunning())
        {
            MessageBox.Show("ARK is running. Close the game completely first: it rewrites the mod library while it runs.",
                AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (_library.ChangedOnDisk())
        {
            MessageBox.Show("The library changed on disk since it was loaded (the game probably wrote it). Press Refresh, then try again.",
                AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        return true;
    }

    private async Task ResetSelectedAsync()
    {
        var row = SelectedRow;
        if (row is null || _library is null || IsBusy || !row.Health.CanResetInvalid) return;
        if (!EnsureSafeToEdit()) return;

        var entryId = row.Entry.EntryId;
        IsBusy = true;
        try
        {
            // Never trust size alone for this: verify the actual files first.
            var result = await VerifyRowAsync(row);
            if (result is null) return;
            if (!result.Match)
            {
                MessageBox.Show($"{row.Name} can't be reset: {result.Detail}\n\n" +
                    (result.State == FingerprintState.Mismatch ? "Use Remove, then reinstall it in the game."
                        : "Refresh and resolve the file-check issue before attempting a repair."),
                    AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var newStatus = row.Entry.LatestFileId != 0 && row.Entry.LatestFileId != row.Entry.InstalledFileId ? "OutOfDate" : "Normal";
            var answer = MessageBox.Show(
                $"The files for {row.Name} match the installed version.\n\n" +
                $"Change its status from Invalid to {newStatus}? A backup of the library is saved first.",
                AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes || !EnsureSafeToEdit()) return;

            var backup = LibraryEditor.SetStatus(_library, row.Entry, newStatus);
            ProgressText = $"{row.Name} set to {newStatus}. Backup saved to {backup}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Reset failed: {ex.Message}", AppTitle, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
        await ReloadAsync(entryId);
    }

    private async Task RemoveStaleServerEntryAsync()
    {
        var library = _library;
        if (library is null || SelectedRow is not { } row || IsBusy || !library.Install.CanRemoveServerEntries) return;
        IsBusy = true;
        try
        {
            var plan = await Task.Run(() => ServerEntryRemoval.Preview(library, row.Entry));
            var answer = MessageBox.Show(
                $"Remove the leftover library entry for {row.Name} (project {row.ProjectId})?\n\n" +
                "The recorded mod folder is missing. No other installed folder for this project or recorded temporary download was found. " +
                "This removes only the selected entry from library.json and saves a verified backup first.\n\n" +
                "Stop this server and its manager, including automatic restart/update jobs, before continuing. " +
                "Mod Doctor cannot verify that processes on another machine are stopped.\n\n" +
                "Server mod settings are not changed. If this mod is still configured, the server manager may download it again.\n\n" +
                "Are the server and manager stopped, and do you want to remove this entry?",
                AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
            var backup = await Task.Run(() => ServerEntryRemoval.Apply(plan, serverAndManagerStopped: true));
            ProgressText = $"Removed stale entry for {row.Name}. Backup saved to {backup}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Stale entry removal failed: {ex.Message}", AppTitle, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { IsBusy = false; }
        await ReloadAsync(row.Entry.EntryId);
    }

    private async Task RemoveSelectedAsync()
    {
        if (_library is null || IsBusy) return;
        var rows = SelectedRows.Count > 0 ? SelectedRows.ToList() : new List<ModRowViewModel>();
        if (rows.Count == 0 && SelectedRow is not null) rows.Add(SelectedRow);
        if (rows.Count == 0 || !EnsureSafeToEdit()) return;

        var install = _library.Install;
        var plan = rows.Select(r => new RemovalPlan(r.Entry, LibraryEditor.FoldersFor(_library, r.Entry))).ToList();
        var totalBytes = rows.Sum(r => r.Health.SizeOnDisk ?? 0);

        var sb = new StringBuilder();
        if (rows.Count == 1)
        {
            var row = rows[0];
            sb.AppendLine($"Remove {row.Name} (project {row.ProjectId})?");
            sb.AppendLine();
            sb.AppendLine("This will:");
            if (plan[0].Folders.Count == 0)
                sb.AppendLine("  • find no folder on disk to delete");
            foreach (var f in plan[0].Folders)
                sb.AppendLine($"  • move the folder {Path.GetFileName(f)} to the Recycle Bin");
        }
        else
        {
            sb.AppendLine($"Remove these {rows.Count} mods ({Fmt.Bytes(totalBytes)} on disk)?");
            sb.AppendLine();
            foreach (var r in rows.Take(15))
                sb.AppendLine($"  • {r.DisplayName}");
            if (rows.Count > 15)
                sb.AppendLine($"  • …and {rows.Count - 15} more");
            sb.AppendLine();
            sb.AppendLine("This will:");
            sb.AppendLine($"  • move {plan.Sum(p => p.Folders.Count)} folder(s) to the Recycle Bin");
        }
        sb.AppendLine("  • remove the entries from library.json and user_info.json");
        sb.AppendLine("  • save one backup of both files first");
        sb.AppendLine();
        sb.AppendLine("This is the same end result as Uninstall in the game.");
        if (rows.Any(r => r.IsDynamic))
        {
            sb.AppendLine();
            sb.AppendLine("Dynamic downloads can come back the next time the game sees them in use. " +
                          "Suppressing them in the game's Cosmetics settings doesn't stop a download already underway; " +
                          "turning off dynamic downloading in the game's settings should.");
        }
        if (install.Platform == GamePlatform.Xbox)
        {
            sb.AppendLine();
            sb.AppendLine("Game Pass / Microsoft Store install: uninstalling mods on Game Pass has been known to cause problems. " +
                          "If a mod only needs an update, update it in the game instead.");
        }

        if (MessageBox.Show(sb.ToString(), AppTitle, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        if (!EnsureSafeToEdit()) return;

        IsBusy = true;
        try
        {
            // Runs on the UI thread on purpose: the shell's Recycle Bin call may show a dialog.
            var backup = LibraryEditor.RemoveMods(_library, plan);
            ProgressText = rows.Count == 1
                ? $"Removed {rows[0].Name}. Backup saved to {backup}"
                : $"Removed {rows.Count} mods ({Fmt.Bytes(totalBytes)}). Backup saved to {backup}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Remove failed: {ex.Message}\n\nAny mods removed before the error were saved. Backups are in {AppPaths.Backups}.",
                AppTitle, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
        }
        await ReloadAsync(null);
    }

    // ---- misc ------------------------------------------------------------------------------

    private void Browse()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select library.json (…\\ShooterGame\\ModsUserData\\83374\\library.json)",
            Filter = "Mod library|library.json|JSON files|*.json",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog() != true) return;

        if (!GameInstall.LooksLikeLibrary(dlg.FileName))
        {
            MessageBox.Show("That doesn't look like the game's mod library. It should be …\\ShooterGame\\ModsUserData\\83374\\library.json.",
                AppTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var existing = Installs.FirstOrDefault(i => i.LibraryJsonPath.Equals(Path.GetFullPath(dlg.FileName), StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            existing = new GameInstall(dlg.FileName);
            Installs.Add(existing);
        }
        SelectedInstall = existing;
    }

    private void AddServer()
    {
        var dialog = new ServerLibraryDialog { Owner = Application.Current?.MainWindow };
        if (dialog.ShowDialog() != true || dialog.SelectedSource is not { } source) return;
        var existing = Installs.FirstOrDefault(i => i.LibraryJsonPath.Equals(source.LibraryJsonPath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) Installs.Remove(existing);
        Installs.Add(source);
        SelectedInstall = source;
    }

    private void ConnectRemote()
    {
        var dialog = new RemoteConnectionDialog(SelectedInstall?.Remote) { Owner = Application.Current?.MainWindow };
        if (dialog.ShowDialog() != true || dialog.SelectedProfile is null || dialog.Credentials is null) return;
        OpenRemoteSource(dialog.SelectedProfile, dialog.Credentials);
    }

    internal void OpenRemoteSource(RemoteProfile profile, RemoteCredentials credentials)
    {
        var source = GameInstall.FromRemote(profile);
        remoteSessions[source.SourceKey] = credentials;
        var existing = Installs.FirstOrDefault(i => i.SourceKey == source.SourceKey);
        if (existing is not null) Installs.Remove(existing);
        Installs.Add(source); SelectedInstall = source;
    }

    private void OpenSelectedFolder()
    {
        var install = SelectedInstall;
        if (install is null) return;
        if (install.IsRemote)
        {
            try { Clipboard.SetText(SelectedRow?.Health.FolderPath ?? install.GameModsDir); ProgressText = "Remote mod path copied."; }
            catch (Exception) { ProgressText = "The remote path could not be copied."; }
            return;
        }
        var folder = SelectedRow?.Health.FolderPath;
        OpenInExplorer(folder is not null && Directory.Exists(folder) ? folder : install.GameModsDir, create: false);
    }

    private void OpenCurseForge()
    {
        if (SelectedRow is null) return;
        try { Process.Start(new ProcessStartInfo(SelectedRow.Entry.CurseForgeUrl) { UseShellExecute = true }); }
        catch (Exception ex) { ProgressText = $"Couldn't open the browser: {ex.Message}"; }
    }

    private void OpenInExplorer(string folder, bool create)
    {
        try
        {
            if (create) Directory.CreateDirectory(folder);
            if (!Directory.Exists(folder)) return;
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            ProgressText = $"Couldn't open {folder}: {ex.Message}";
        }
    }
}
