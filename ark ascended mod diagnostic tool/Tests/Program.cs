using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AsaModDoctor.Core;
using AsaModDoctor.ViewModels;

namespace AsaModDoctor.RegressionTests;

internal static class Program
{
    private static int passed;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 2 && args[0] == "--credential-read-check") return KeyStoreTests.ReadSavedFromChild(args[1]);
            if (args.Length == 4 && args[0] == "--remote-fixture" && args[2] == "--remote-report")
                return RemoteIntegration.RunAsync(args[1], args[3]).GetAwaiter().GetResult();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            MetadataTests.Run(Test);
            ReferenceTests.Run(Test);
            KeyStoreTests.Run(Test);
            RepairTests.Run(Test);
            FinalClientTests.Run(Test);
            ServerEntryRemovalTests.Run(Test);
            GameProcessTests.Run(Test);
            Test("stored ReadyForReview does not establish current development availability", f =>
            {
                f.FileStatus("ReadyForReview");
                var build = BuildAssessment.For(f.Entry);
                Check(build.HasReviewStatus && !build.IsDevelopmentBuild && !build.HasUpdateNotice);
                Check(f.Entry.InstalledReleaseType == "Release");
                Check(f.Row().StatusText == "Valid" && build.Description.Contains("may be stale"));
            });
            Test("review status does not hide differing file IDs without an explicit test preference", f =>
            {
                f.FileStatus("ReadyForReview"); f.Latest(50);
                var row = f.Row();
                Check(!row.IsDevelopmentBuild && row.Health.Build.HasUpdateNotice);
                Check(row.StatusText == "Version differs" && row.Severity == Severity.Warning);
                Check(row.Facts.Any(p => p.Key == "Latest-known file" && p.Value == "50"));
                Check(f.Row(true).StatusText == "Development build" && !f.Row(true).Health.Build.HasUpdateNotice);
            });
            Test("stale review status cannot suppress the game OutOfDate flag", f =>
            {
                f.Status("OutOfDate"); f.FileStatus("ReadyForReview");
                var row = f.Row();
                Check(row.StatusText == "Update reported" && row.Health.Build.GameReportsUpdate && !row.IsDevelopmentBuild);
                Check(row.Facts.Any(p => p.Key == "Game status" && p.Value == "OutOfDate"));
                Check(row.Facts.Any(p => p.Key == "File publication status" && p.Value == "ReadyForReview"));
            });
            Test("approved and unknown statuses do not imply a development build", f =>
            {
                foreach (var status in new[] { "Approved", "Rejected", "FutureUnknownStatus", "" })
                {
                    f.FileStatus(status);
                    Check(!BuildAssessment.For(f.Entry).IsDevelopmentBuild);
                }
            });
            Test("new project status alone does not classify the installed file", f =>
            {
                f.Node["details"]!["status"] = "New";
                Check(!BuildAssessment.For(f.Entry).IsDevelopmentBuild);
            });
            Test("numeric ID differences are not described as newer", f =>
            {
                f.Latest(50);
                var row = f.Row();
                Check(row.Health.Build.HasUpdateNotice && row.StatusText == "Version differs");
                Check(!row.Issues.Any(i => i.Text.Contains("A newer file", StringComparison.Ordinal)));
            });
            Test("public OutOfDate is explicitly game-reported", f =>
            {
                f.Status("OutOfDate");
                Check(f.Row().StatusText == "Update reported");
            });
            Test("manual preference affects version information only", f =>
            {
                f.Latest(50);
                Check(f.Row(true).IsDevelopmentBuild && !f.Row(true).Health.Build.HasUpdateNotice);
                File.AppendAllText(f.DataFile, "damaged");
                Check(f.Row(true).Severity == Severity.Error);
            });
            Test("preference is scoped to source project and file", f =>
            {
                var preference = new DevelopmentBuildPreference(f.Install.LibraryJsonPath, 42, 100);
                Check(preference.Matches(f.Install.LibraryJsonPath.ToUpperInvariant(), f.Entry));
                Check(!preference.Matches(f.Install.LibraryJsonPath + ".other", f.Entry));
                f.Node["installedFile"]!["iD"] = 101L;
                Check(!preference.Matches(f.Install.LibraryJsonPath, f.Entry));
            });
            Test("switching files expires preference even after switching back", f =>
            {
                var preferences = new List<DevelopmentBuildPreference> { new(f.Install.LibraryJsonPath, 42, 100) };
                f.Node["installedFile"]!["iD"] = 101L;
                Check(DevelopmentBuildPreference.ExpireForSource(preferences, f.Install.LibraryJsonPath, [f.Entry]) == 1);
                f.Node["installedFile"]!["iD"] = 100L;
                Check(preferences.Count == 0);
            });
            Test("other sources retain preferences and settings roundtrip", f =>
            {
                var preference = new DevelopmentBuildPreference(f.Install.LibraryJsonPath, 42, 100);
                var preferences = JsonSerializer.Deserialize<List<DevelopmentBuildPreference>>(JsonSerializer.Serialize(new[] { preference }))!;
                Check(DevelopmentBuildPreference.ExpireForSource(preferences, "another source", []) == 0);
                Check(preferences.Single().Matches(f.Install.LibraryJsonPath, f.Entry));
            });
            Test("Pending with files can be inspected without enabling reset", f =>
            {
                f.Status("Pending");
                var row = f.Row();
                Check(row.Health.FolderExists && row.Health.SizeOnDisk > 0 && row.CanCheckFiles);
                Check(!row.Health.CanResetInvalid && row.StatusText == "Pending download");
                Check(!row.Issues.Any(i => i.Text.Contains("never finished", StringComparison.OrdinalIgnoreCase)));
                Check(f.Verify().Match);
            });
            Test("Pending without a recorded path does not claim a missing folder", f =>
            {
                f.Status("Pending"); f.Node["pathOnDisk"] = "";
                var row = f.Row();
                Check(row.Health.FolderState == FolderState.NotRecorded && !row.CanCheckFiles);
                Check(row.Facts.Single(p => p.Key == "File check").Value.Contains("No install folder is recorded"));
            });
            Test("missing folder is reported independently of fingerprint metadata", f =>
            {
                Directory.Move(f.Folder, f.Folder + "-moved");
                var row = f.Row();
                Check(row.Health.FolderState == FolderState.Missing && !row.CanCheckFiles);
            });
            Test("present folder without fingerprints is unavailable rather than missing", f =>
            {
                f.Node["installedFile"]!["modules"] = new JsonArray();
                var row = f.Row();
                Check(row.Health.FolderExists && !row.CanCheckFiles && row.StatusText == "Needs attention");
                Check(f.Verify().State == FingerprintState.Unavailable);
            });
            Test("verified public Invalid candidate remains eligible for guarded reset", f =>
            {
                f.Status("Invalid");
                Check(f.Row().Health.CanResetInvalid && f.Verify().Match);
            });
            Test("development Invalid reset stays gated without hiding corruption", f =>
            {
                f.Status("Invalid"); f.FileStatus("ReadyForReview");
                Check(!f.Row().Health.CanResetInvalid);
                f.FileStatus("Approved");
                Check(!f.Row(true).Health.CanResetInvalid);
            });
            Test("valid module fingerprints match", f => Check(f.Verify().State == FingerprintState.Match));
            Test("same-size damage is still a fingerprint mismatch on a test build", f =>
            {
                f.FileStatus("ReadyForReview");
                var bytes = File.ReadAllBytes(f.DataFile); bytes[0] ^= 0x40; File.WriteAllBytes(f.DataFile, bytes);
                var row = f.Row(true);
                Check(row.Severity < Severity.Warning);
                row.SetFileCheck(f.Verify());
                Check(row.FileCheck == FileCheckState.Mismatch && row.Severity == Severity.Error && row.IsDevelopmentBuild);
            });
            Test("locked files are unavailable rather than mismatches", f =>
            {
                using var locked = new FileStream(f.DataFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                var result = f.Verify();
                Check(result.State == FingerprintState.Unavailable);
                var row = f.Row(); row.SetFileCheck(result);
                Check(row.FileCheck == FileCheckState.Unavailable && row.StatusText != "Version differs");
            });
            Test("a file-set change invalidates the scan result", f =>
            {
                var changed = false;
                var progress = new InlineProgress(() =>
                {
                    if (changed) return;
                    changed = true;
                    File.WriteAllText(Path.Combine(f.Folder, "added-during-scan.txt"), "new file");
                });
                Check(f.Verify(progress).State == FingerprintState.ChangedDuringScan);
            });
            Test("a library-content change invalidates the scan result", f =>
            {
                var changed = false;
                Check(f.Verify(new InlineProgress(() =>
                {
                    if (changed) return;
                    changed = true; File.AppendAllText(f.Install.LibraryJsonPath, " ");
                })).State == FingerprintState.ChangedDuringScan);
            });
            Test("content change is detected even with preserved timestamp", f =>
            {
                var library = ModLibrary.Load(f.Install);
                var originalTime = File.GetLastWriteTimeUtc(f.Install.LibraryJsonPath);
                File.AppendAllText(f.Install.LibraryJsonPath, " ");
                File.SetLastWriteTimeUtc(f.Install.LibraryJsonPath, originalTime);
                Check(library.ChangedOnDisk());
            });
            Test("cancellation is not reported as corruption", f =>
            {
                using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
                try { ModFingerprint.VerifyEntry(f.Install, f.Entry, null, cancellation.Token); }
                catch (OperationCanceledException) { return; }
                throw new Exception("Expected cancellation.");
            });
            Test("module traversal is rejected before reading outside the mod", f =>
            {
                f.Node["installedFile"]!["modules"]![0]!["name"] = "../../outside";
                Check(!f.Row().CanCheckFiles && f.Verify().State == FingerprintState.Unavailable);
            });
            Test("folder traversal is rejected", f =>
            {
                f.Node["pathOnDisk"] = "../../outside";
                Check(!f.Row().CanCheckFiles && f.Verify().State == FingerprintState.Unavailable);
            });
            Test("a missing module cannot enable Invalid reset", f =>
            {
                f.Status("Invalid"); Directory.Move(Path.GetDirectoryName(f.DataFile)!, Path.GetDirectoryName(f.DataFile)! + "-moved");
                Check(!f.Row().Health.CanResetInvalid && !f.Row().CanCheckFiles);
            });
            Test("diagnostics never parse or require user_info.json", f =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(f.Install.UserInfoPath)!);
                File.WriteAllText(f.Install.UserInfoPath, "deliberately invalid JSON");
                using var locked = new FileStream(f.Install.UserInfoPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                var library = ModLibrary.Load(f.Install);
                Check(library.Entries.Count == 1 && library.UserInfoRoot is null && !library.PreparedForEdit);
                Check(!library.ChangedOnDisk());
            });
            Test("local repair loads user metadata only when prepared and preserves fields", f =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(f.Install.UserInfoPath)!);
                File.WriteAllText(f.Install.UserInfoPath, "{\"installedMods\":[{\"iD\":\"fixture-entry\"}],\"opaqueField\":\"preserve-fixture-value\"}");
                var library = ModLibrary.Load(f.Install);
                Check(library.UserInfoRoot is null);
                library.PrepareForEdit();
                Check(library.UserInfoRoot is not null && library.PreparedForEdit);
                library.RemoveEntry(library.Entries.Single());
                library.Save();
                var saved = JsonNode.Parse(File.ReadAllText(f.Install.UserInfoPath))!;
                Check(saved["opaqueField"]!.GetValue<string>() == "preserve-fixture-value");
                Check(saved["installedMods"]!.AsArray().Count == 0);
            });
            Test("unprepared diagnostic libraries cannot be saved", f =>
            {
                var library = ModLibrary.Load(f.Install);
                Throws<InvalidOperationException>(() => library.Save());
            });
            Test("user metadata changes abort a prepared repair even with preserved time", f =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(f.Install.UserInfoPath)!);
                File.WriteAllText(f.Install.UserInfoPath, "{\"installedMods\":[]}");
                var library = ModLibrary.Load(f.Install); library.PrepareForEdit();
                var timestamp = File.GetLastWriteTimeUtc(f.Install.UserInfoPath);
                File.AppendAllText(f.Install.UserInfoPath, " ");
                File.SetLastWriteTimeUtc(f.Install.UserInfoPath, timestamp);
                Check(library.ChangedOnDisk()); Throws<IOException>(() => library.Save());
            });
            Test("foreign selections cannot enter a library repair", f =>
            {
                var library = ModLibrary.Load(f.Install);
                var foreign = new ModEntry(f.Node.DeepClone().AsObject());
                Throws<InvalidOperationException>(() => LibraryEditor.SetStatus(library, foreign, "Normal"));
                Throws<InvalidOperationException>(() => LibraryEditor.RemoveMods(library, [new RemovalPlan(foreign, [])]));
                Check(!library.PreparedForEdit && File.Exists(f.DataFile));
            });
            Test("server sources have no client cosmetics or repair eligibility", f =>
            {
                var server = new GameInstall(f.Install.LibraryJsonPath, GameLibraryKind.Server);
                Check(server.IsServer && !server.CanRepair && server.DisplayName.StartsWith("Server"));
                Check(!server.GameUserSettingsCandidates().Any() && !CosmeticSettings.Load(server).Found);
                f.Status("Invalid");
                Check(!HealthCheck.Check(f.Entry, server).CanResetInvalid);
            });
            Test("server build metadata promotes a source before any repair", f =>
            {
                f.Node["installedFile"]!["displayName"] = "fixture-windowsserver.zip";
                f.SaveLibrary();
                var library = ModLibrary.Load(f.Install);
                Check(f.Install.IsServer && !f.Install.CanRepair);
                Throws<InvalidOperationException>(() => library.PrepareForEdit());
                Throws<InvalidOperationException>(() => LibraryEditor.SetStatus(library, library.Entries.Single(), "Normal"));
                Throws<InvalidOperationException>(() => LibraryEditor.RemoveMods(library, []));
                Check(File.Exists(f.DataFile));
            });
            Test("UNC sources cannot enter local-client repair path", f =>
            {
                var share = new GameInstall(@"\\example.invalid\share\ShooterGame\ModsUserData\83374\library.json", GameLibraryKind.Client);
                Check(share.IsNetwork && !share.CanRepair);
                Throws<InvalidOperationException>(() => share.EnsureLocalClientRepair());
            });
            Test("custom Mods roots resolve and verify through the same checker", f =>
            {
                var customMods = Path.Combine(Path.GetDirectoryName(f.Install.GameRoot)!, "SeparateMods");
                Directory.Move(f.Install.ModsRoot, customMods);
                var server = new GameInstall(f.Install.LibraryJsonPath, GameLibraryKind.Server, customMods);
                var health = HealthCheck.Check(f.Entry, server);
                Check(health.FolderExists && health.SizeOnDisk == 8 && !health.CanResetInvalid);
                Check(ModFingerprint.VerifyEntry(server, f.Entry, null, CancellationToken.None).Match);
                Check(server.SourceKey != f.Install.SourceKey && Snapshots.DirFor(server) != Snapshots.DirFor(f.Install));
            });
            Test("server source profiles roundtrip kind and custom root", f =>
            {
                var server = new GameInstall(f.Install.LibraryJsonPath, GameLibraryKind.Server, f.Install.ModsRoot);
                var profile = JsonSerializer.Deserialize<SourceProfile>(JsonSerializer.Serialize(SourceProfile.From(server)))!;
                var reopened = profile.Open();
                Check(reopened.IsServer && reopened.ModsRoot == server.ModsRoot && reopened.SourceKey == server.SourceKey);
            });
            Test("Mods and 83374 selections resolve the same installed files", f =>
            {
                var root = new GameInstall(f.Install.LibraryJsonPath, GameLibraryKind.Server, f.Install.ModsRoot);
                foreach (var path in new[] { f.Install.GameModsDir, f.Install.GameModsDir + "\\", f.Install.GameModsDir.Replace('\\', '/') + "/" })
                {
                    var selected = new GameInstall(f.Install.LibraryJsonPath, GameLibraryKind.Server, path);
                    Check(selected.SourceKey == root.SourceKey && selected.GameModsDir == root.GameModsDir);
                    Check(selected.ResolveModPath(f.Entry.PathOnDisk) == root.ResolveModPath(f.Entry.PathOnDisk));
                    var scan = LibraryScan.Run(selected, [], false);
                    Check(scan.Rows.Single().Health.Worst == Severity.Ok);
                    Check(ModFingerprint.VerifyEntry(selected, f.Entry, null, CancellationToken.None).Match);
                }
            });
            Test("UNC game directory selections do not duplicate 83374", f =>
            {
                const string library = @"\\server\share\ShooterGame\ModsUserData\83374\library.json";
                var parent = new GameInstall(library, GameLibraryKind.Server, @"\\server\share\ShooterGame\Mods");
                var child = new GameInstall(library, GameLibraryKind.Server, @"\\server\share\ShooterGame\Mods\83374\");
                Check(parent.SourceKey == child.SourceKey && parent.GameModsDir == child.GameModsDir);
                Check(child.ResolveModPath("83374/42_100") == @"\\server\share\ShooterGame\Mods\83374\42_100");
            });
            Test("saved erroneous roots migrate selection preferences and duplicate profiles", f =>
            {
                var broken = new SourceProfile(f.Install.LibraryJsonPath, GameLibraryKind.Server, f.Install.GameModsDir);
                var oldKey = (broken.LibraryPath + "|" + broken.ModsRoot).ToUpperInvariant();
                var canonical = new GameInstall(f.Install.LibraryJsonPath, GameLibraryKind.Server, f.Install.ModsRoot);
                var settings = new AppSettings(Path.Combine(f.Install.ModsUserDataDir, "test-settings.json"))
                {
                    Sources = [SourceProfile.From(canonical), broken], LastSourceKey = oldKey,
                    DevelopmentBuilds = [new(oldKey, 42, 100)], LastLibraryPath = broken.LibraryPath,
                };
                settings.NormalizeSources();
                Check(settings.Sources.Count == 1 && settings.Sources.Single().ModsRoot == canonical.ModsRoot);
                Check(settings.LastSourceKey == canonical.SourceKey && settings.DevelopmentBuilds.Single().Matches(canonical.SourceKey, f.Entry));
                settings.NormalizeSources();
                Check(settings.Sources.Count == 1 && settings.Save());
                var saved = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(Path.Combine(f.Install.ModsUserDataDir, "test-settings.json")))!;
                Check(saved.Sources.Single().Open().GameModsDir == f.Install.GameModsDir);
            });
            Test("forget library persists removal and clears stale UI without changing files", f =>
            {
                var settingsPath = Path.Combine(f.Install.ModsUserDataDir, "test-settings.json");
                var settings = new AppSettings(settingsPath);
                var vm = new MainViewModel(settings, false);
                var server = new GameInstall(f.Install.LibraryJsonPath, GameLibraryKind.Server);
                var libraryBytes = File.ReadAllBytes(server.LibraryJsonPath);
                var modBytes = File.ReadAllBytes(f.DataFile);
                settings.DevelopmentBuilds.Add(new(server.SourceKey, 42, 100));
                vm.Installs.Add(server); vm.SelectedInstall = server;
                Check(vm.IsBusy && !vm.ForgetSourceCommand.CanExecute(null));
                vm.ForgetSourceCommand.Execute(null);
                Check(vm.Installs.Contains(server));
                PumpUntil(() => !vm.IsBusy);
                vm.SelectedRow = vm.Rows.Single(); vm.SelectedRows = [vm.SelectedRow];
                Check(vm.ForgetSourceCommand.CanExecute(null));
                vm.ForgetSourceCommand.Execute(null);
                PumpUntil(() => !vm.IsBusy);
                Check(vm.Installs.Count == 0 && vm.SelectedInstall is null && vm.Rows.Count == 0 && !vm.HasSelection);
                Check(vm.SelectedRows.Count == 0 && vm.Orphans.Count == 0 && vm.Changes.Count == 0);
                Check(!vm.RefreshCommand.CanExecute(null) && !vm.RemoveSelectedCommand.CanExecute(null) && !vm.ForgetSourceCommand.CanExecute(null));
                var saved = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(settingsPath))!;
                Check(saved.Sources.Count == 0 && saved.LastLibraryPath is null && saved.LastSourceKey is null);
                Check(saved.DevelopmentBuilds.Count == 1);
                Check(File.ReadAllBytes(server.LibraryJsonPath).SequenceEqual(libraryBytes) && File.ReadAllBytes(f.DataFile).SequenceEqual(modBytes));
            });
            Test("forget saved remote profile preserves other sources", f =>
            {
                var settings = new AppSettings(Path.Combine(f.Install.ModsUserDataDir, "test-settings.json"));
                var vm = new MainViewModel(settings, false);
                var a = GameInstall.FromRemote(new("A", "example.invalid", 21, "tester", RemoteProtocol.Ftp, "/A/library.json", "/A/Mods"));
                var b = GameInstall.FromRemote(new("B", "example.invalid", 22, "tester", RemoteProtocol.Sftp, "/B/library.json", "/B/Mods"));
                vm.Installs.Add(a); vm.Installs.Add(b);
                vm.SelectedInstall = b; vm.SelectedInstall = a;
                vm.ForgetSourceCommand.Execute(null);
                Check(vm.Installs.Single() == b && settings.Sources.Single().SourceKey == b.SourceKey && vm.SelectedInstall is null);
                vm.SelectedInstall = b;
                Check(vm.Summary.Contains("credentials") && vm.ForgetSourceCommand.CanExecute(null));
            });
            Test("server version guidance and shared diagnostics omit client instructions", f =>
            {
                f.Status("OutOfDate"); f.Node["dynamicContent"] = true; f.SaveLibrary();
                var server = new GameInstall(f.Install.LibraryJsonPath, GameLibraryKind.Server);
                var scan = LibraryScan.Run(server, [], captureHistory: false);
                var row = new ModRowViewModel(scan.Rows[0].Entry, scan.Rows[0].Health, null, false, true);
                Check(!scan.Cosmetics.Found && scan.Library.UserInfoRoot is null && scan.Snapshot is null);
                Check(row.Issues.Any(i => i.Text.Contains("server manager")));
                Check(!row.Issues.Any(i => i.Text.Contains("mod browser") || i.Text.Contains("Cosmetics settings")));
            });
            Test("a malformed library is rejected instead of appearing empty", f =>
            {
                File.WriteAllText(f.Install.LibraryJsonPath, "{}");
                Throws<InvalidDataException>(() => ModLibrary.Load(f.Install));
            });
            Test("server UI disables both repair commands while keeping file checks", f =>
            {
                var settings = new AppSettings(Path.Combine(f.Install.ModsUserDataDir, "test-settings.json"));
                var vm = new MainViewModel(settings, captureHistory: false);
                var server = new GameInstall(f.Install.LibraryJsonPath, GameLibraryKind.Server);
                vm.Installs.Add(server); vm.SelectedInstall = server;
                PumpUntil(() => !vm.IsBusy);
                Check(vm.Rows.Count == 1 && vm.HasSourceNotice && server.IsServer);
                vm.SelectedRow = vm.Rows.Single();
                Check(!vm.ResetSelectedCommand.CanExecute(null) && !vm.RemoveSelectedCommand.CanExecute(null));
                Check(vm.CheckSelectedCommand.CanExecute(null) && settings.Sources.Single().Kind == GameLibraryKind.Server);
                Check(vm.Rows.Single().IsServer);
            });
            Test("switching server and client sources refreshes context and actions", f =>
            {
                var settings = new AppSettings(Path.Combine(f.Install.ModsUserDataDir, "test-settings.json"));
                var vm = new MainViewModel(settings, captureHistory: false);
                vm.SelectedInstall = new GameInstall(f.Install.LibraryJsonPath, GameLibraryKind.Server);
                PumpUntil(() => !vm.IsBusy);
                vm.SelectedInstall = new GameInstall(f.Install.LibraryJsonPath, GameLibraryKind.Client);
                PumpUntil(() => !vm.IsBusy);
                vm.SelectedRow = vm.Rows.Single();
                Check(!vm.HasSourceNotice && !vm.SelectedRow.IsServer && vm.RemoveSelectedCommand.CanExecute(null));
            });
            Test("startup and refresh clear discovery progress after a successful scan", f =>
            {
                var vm = new MainViewModel(new AppSettings(Path.Combine(f.Install.ModsUserDataDir, "test-settings.json")), false);
                var initialization = vm.InitializeAsync(() => [f.Install]);
                PumpUntil(() => initialization.IsCompleted);
                initialization.GetAwaiter().GetResult();
                Check(!vm.IsBusy && vm.Rows.Count == 1 && vm.ProgressText == "");
                vm.RefreshCommand.Execute(null);
                PumpUntil(() => !vm.IsBusy);
                Check(vm.Rows.Count == 1 && vm.ProgressText == "");
            });
            Test("startup progress clears when discovery finds no library or scanning fails", f =>
            {
                var settingsPath = Path.Combine(f.Install.ModsUserDataDir, "test-settings.json");
                var empty = new MainViewModel(new AppSettings(settingsPath), false);
                var initialization = empty.InitializeAsync(() => []);
                PumpUntil(() => initialization.IsCompleted); initialization.GetAwaiter().GetResult();
                Check(empty.SelectedInstall is null && !empty.IsBusy && empty.ProgressText == "");
                File.WriteAllText(f.Install.LibraryJsonPath, "{}");
                var failed = new MainViewModel(new AppSettings(settingsPath), false);
                initialization = failed.InitializeAsync(() => [f.Install]);
                PumpUntil(() => initialization.IsCompleted); initialization.GetAwaiter().GetResult();
                Check(!failed.IsBusy && failed.Rows.Count == 0 && failed.ProgressText == "" && failed.Summary.Contains("Couldn't read"));
            });
            Test("stored review status can be explicitly marked and cleared without changing the library", f =>
            {
                f.FileStatus("ReadyForReview"); f.Status("OutOfDate"); f.SaveLibrary();
                var originalBytes = File.ReadAllBytes(f.Install.LibraryJsonPath);
                var settings = new AppSettings(Path.Combine(f.Install.ModsUserDataDir, "test-settings.json"));
                var vm = new MainViewModel(settings, false);
                vm.Installs.Add(f.Install); vm.SelectedInstall = f.Install;
                PumpUntil(() => !vm.IsBusy);
                vm.SelectedRow = vm.Rows.Single();
                Check(vm.SelectedRow.StatusText == "Update reported" && vm.ToggleDevelopmentBuildCommand.CanExecute(null));
                vm.ToggleDevelopmentBuildCommand.Execute(null); PumpUntil(() => !vm.IsBusy);
                Check(vm.Rows.Single().StatusText == "Development build" && settings.DevelopmentBuilds.Count == 1);
                vm.FilterIndex = 5; Check(vm.RowsView.Cast<ModRowViewModel>().Count() == 1);
                vm.SelectedRow = vm.Rows.Single(); vm.ToggleDevelopmentBuildCommand.Execute(null); PumpUntil(() => !vm.IsBusy);
                Check(vm.Rows.Single().StatusText == "Update reported" && settings.DevelopmentBuilds.Count == 0);
                Check(!vm.RowsView.Cast<ModRowViewModel>().Any() && File.ReadAllBytes(f.Install.LibraryJsonPath).SequenceEqual(originalBytes));
            });
            Test("ASR-like installed files can match while stale game metadata reports an update", f =>
            {
                f.FileStatus("ReadyForReview"); f.Status("OutOfDate"); f.Latest(50);
                var row = f.Row(); row.SetFileCheck(f.Verify());
                Check(row.FileCheck == FileCheckState.Match && row.StatusText == "Update reported" && !row.IsDevelopmentBuild);
                Check(row.Issues.Any(i => i.Text.Contains("library reports OutOfDate")));
                Check(!row.Issues.Any(i => i.Text.Contains("unpublished/test build")));
            });
            Test("protocol profiles retain paths and kind without Windows path conversion", f =>
            {
                var profile = new RemoteProfile("Fixture", "example.invalid", 2121, "tester", RemoteProtocol.Ftp,
                    "/ShooterGame/ModsUserData/83374/library.json", "/ShooterGame/Mods");
                var source = GameInstall.FromRemote(profile);
                Check(source.LibraryJsonPath == profile.LibraryPath && source.GameModsDir == "/ShooterGame/Mods/83374");
                Check(source.ResolveModPath("83374/42_100") == "/ShooterGame/Mods/83374/42_100");
                var roundtrip = JsonSerializer.Deserialize<SourceProfile>(JsonSerializer.Serialize(SourceProfile.From(source)))!.Open();
                Check(roundtrip.SourceKey == source.SourceKey && !roundtrip.CanRepair);
                Throws<InvalidOperationException>(() => source.EnsureLocalClientRepair());
            });
            Test("remote traversal absolute and drive paths are rejected", f =>
            {
                foreach (var path in new[] { "../outside", "/outside", "C:/outside", "83374/../outside", "83374\\outside" })
                    Throws<InvalidDataException>(() => { try { RemotePath.Under("/Mods", path); }
                        catch (ArgumentException) { throw new InvalidDataException(); } });
            });
            Test("remote game directory selections normalize without changing path case", f =>
            {
                foreach (var protocol in Enum.GetValues<RemoteProtocol>())
                {
                    var parent = new RemoteProfile("Fixture", "example.invalid", 2121, "CaseUser", protocol, "/Root/library.json", "/Root/Mods");
                    var child = parent with { ModsRoot = "/Root/Mods/83374/" };
                    var source = GameInstall.FromRemote(child);
                    Check(source.SourceKey == GameInstall.FromRemote(parent).SourceKey);
                    Check(source.GameModsDir == "/Root/Mods/83374" && source.ResolveModPath("83374/42_100") == "/Root/Mods/83374/42_100");
                    var oldKey = child.SourceKey;
                    var settings = new AppSettings { Sources = [new(child.LibraryPath, GameLibraryKind.Server, null, child)], LastSourceKey = oldKey };
                    settings.NormalizeSources();
                    Check(settings.LastSourceKey == source.SourceKey && settings.Sources.Single().Remote!.ModsRoot == "/Root/Mods");
                }
            });
            Test("remote source and history identity preserve account and path case", f =>
            {
                var a = new RemoteProfile("A", "example.invalid", 22, "CaseUser", RemoteProtocol.Sftp, "/Root/library.json", "/Mods");
                var b = a with { LibraryPath = "/root/library.json" };
                Check(GameInstall.FromRemote(a).SourceKey != GameInstall.FromRemote(b).SourceKey);
                Check(Snapshots.DirFor(GameInstall.FromRemote(a)) != Snapshots.DirFor(GameInstall.FromRemote(b)));
                Check(a.SourceKey != (a with { Username = "caseuser" }).SourceKey);
            });
            Test("saved remote selection requests session credentials instead of local IO", f =>
            {
                var vm = new MainViewModel(new AppSettings(Path.Combine(f.Install.ModsUserDataDir, "test-settings.json")), false);
                vm.SelectedInstall = GameInstall.FromRemote(new RemoteProfile("Saved server", "example.invalid", 21, "fixture", RemoteProtocol.Ftp,
                    "/ModsUserData/83374/library.json", "/Mods"));
                Check(!vm.IsBusy && vm.Rows.Count == 0 && vm.Summary.Contains("credentials"));
                Check(!vm.RemoveSelectedCommand.CanExecute(null) && vm.OpenFolderButtonText == "Copy remote path");
            });
            Test("development preferences do not cross remote path or account case", f =>
            {
                var a = new RemoteProfile("A", "example.invalid", 22, "CaseUser", RemoteProtocol.Sftp, "/Root/library.json", "/Mods");
                var b = a with { LibraryPath = "/root/library.json" };
                var preferences = new List<DevelopmentBuildPreference> { new(a.SourceKey, 42, 100) };
                Check(preferences.Single().Matches(a.SourceKey, f.Entry));
                Check(!preferences.Single().Matches(b.SourceKey, f.Entry));
                Check(DevelopmentBuildPreference.ExpireForSource(preferences, b.SourceKey, []) == 0);
            });
            Test("stale transfer cleanup preserves fresh and unrelated files", f =>
            {
                var old = Path.Combine(f.Install.ModsUserDataDir, "AsaModDoctor-transfer-" + Guid.NewGuid().ToString("N") + ".tmp");
                var fresh = Path.Combine(f.Install.ModsUserDataDir, "AsaModDoctor-transfer-" + Guid.NewGuid().ToString("N") + ".tmp");
                var unrelated = Path.Combine(f.Install.ModsUserDataDir, "unrelated.tmp");
                File.WriteAllText(old, "expired fixture"); File.WriteAllText(fresh, "fresh fixture"); File.WriteAllText(unrelated, "unrelated fixture");
                File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
                RemoteDiagnostics.CleanupStaleTransfers(f.Install.ModsUserDataDir);
                Check(!File.Exists(old) && File.Exists(fresh) && File.Exists(unrelated));
            });
            if (args.Length == 2 && args[0] == "--render") RenderSmoke(args[1]);
            Console.WriteLine($"Passed {passed} regression scenarios.");
            return 0;
        }
        catch (Exception exception) { Console.Error.WriteLine(exception); return 1; }
    }

    private static void Test(string name, Action<Fixture> action)
    {
        using var fixture = new Fixture();
        try { action(fixture); passed++; Console.WriteLine("PASS " + name); }
        catch (Exception exception) { throw new Exception("FAIL " + name, exception); }
    }

    internal static void Check(bool condition)
    {
        if (!condition) throw new Exception("Scenario assertion failed.");
    }

    internal static void Throws<TException>(Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new Exception($"Expected {typeof(TException).Name}.");
    }

    internal static void PumpUntil(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow >= until) throw new TimeoutException("View model did not settle.");
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
            Thread.Sleep(5);
        }
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
    }

    private static void RenderSmoke(string output)
    {
        using var fixture = new Fixture();
        var app = new App(); app.InitializeComponent();
        var vm = new MainViewModel(new AppSettings(Path.Combine(fixture.Install.ModsUserDataDir, "test-settings.json")), captureHistory: false);
        var window = new MainWindow(vm);
        fixture.FileStatus("ReadyForReview");
        var development = fixture.Row(true);
        vm.Rows.Add(development);
        var ambiguous = new ModEntry(fixture.Node.DeepClone().AsObject());
        ambiguous.Node["installedFile"]!["fileStatus"] = "Approved";
        ambiguous.Node["details"]!["name"] = "Public build with a different known file";
        ambiguous.Node["latestUpdatedFile"]!["iD"] = 50L;
        vm.Rows.Add(new ModRowViewModel(ambiguous, HealthCheck.Check(ambiguous, fixture.Install), null, false));
        vm.SelectedRow = development;
        window.DataContext = vm;
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(1240, 780)); content.Arrange(new Rect(0, 0, 1240, 780)); content.UpdateLayout();
        content.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        content.Measure(new Size(1240, 780)); content.Arrange(new Rect(0, 0, 1240, 780)); content.UpdateLayout();
        var bitmap = new RenderTargetBitmap(1240, 780, 96, 96, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var context = background.RenderOpen()) context.DrawRectangle(Brushes.White, null, new Rect(0, 0, 1240, 780));
        bitmap.Render(background); bitmap.Render(content);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var stream = File.Create(output)) encoder.Save(stream);
        window.Close();
        Console.WriteLine("Rendered WPF smoke fixture: " + output);
        RenderServerSmoke(Path.Combine(Path.GetDirectoryName(output)!, Path.GetFileNameWithoutExtension(output) + "-server.png"));
        RenderMetadataSmoke(Path.Combine(Path.GetDirectoryName(output)!, Path.GetFileNameWithoutExtension(output)));
        var dialog = new ServerLibraryDialog();
        RenderContent(dialog, Path.Combine(Path.GetDirectoryName(output)!, Path.GetFileNameWithoutExtension(output) + "-dialog.png"), 740, 390);
        dialog.Close();
        var remoteDialog = new RemoteConnectionDialog();
        RenderContent(remoteDialog, Path.Combine(Path.GetDirectoryName(output)!, Path.GetFileNameWithoutExtension(output) + "-connection.png"), 780, 710);
        remoteDialog.Close();
    }

    private static void RenderServerSmoke(string output)
    {
        using var fixture = new Fixture();
        fixture.Node["details"]!["name"] = "Dedicated server build";
        fixture.Node["installedFile"]!["displayName"] = "fixture-windowsserver.zip";
        fixture.SaveLibrary();
        var vm = new MainViewModel(new AppSettings(Path.Combine(fixture.Install.ModsUserDataDir, "test-settings.json")), captureHistory: false);
        vm.Installs.Add(fixture.Install); vm.SelectedInstall = fixture.Install;
        PumpUntil(() => !vm.IsBusy);
        vm.SelectedRow = vm.Rows.Single();
        var window = new MainWindow(vm);
        RenderContent(window, output, 1240, 780); window.Close();
    }

    private static void RenderMetadataSmoke(string outputPrefix)
    {
        using var fixture = new Fixture();
        MetadataTests.Configure(fixture);
        fixture.Node["details"]!["name"] = "Metadata conflict fixture"; fixture.SaveLibrary();
        var vm = new MainViewModel(new AppSettings(Path.Combine(fixture.Install.ModsUserDataDir, "test-settings.json")), false);
        vm.Installs.Add(fixture.Install); vm.SelectedInstall = fixture.Install; PumpUntil(() => !vm.IsBusy);
        var row = vm.Rows.Single(); row.SetFileCheck(fixture.Verify()); vm.SelectedRow = row;
        var window = new MainWindow(vm);
        RenderContent(window, outputPrefix + "-metadata.png", 1240, 780); window.Close();
        var dialog = new MetadataReviewDialog(row.Name, row.Health.Metadata, fixture.Install, row.FileCheck);
        RenderContent(dialog, outputPrefix + "-review.png", 830, 620); dialog.Close();
        var library = ModLibrary.Load(fixture.Install);
        var liveDialog = new MetadataReviewDialog(row.Name, row.Health.Metadata, fixture.Install, row.FileCheck);
        var session = new CurseForgeSession(new KeyStoreTests.MemoryStore()); session.SetKey("synthetic-render-key");
        liveDialog.EnableLiveChecks(library, library.Entries.Single(), session, null, false);
        RenderContent(liveDialog, outputPrefix + "-live-review.png", 900, 800); liveDialog.Close();
        session.RememberKey(session.ApiKey);
        var savedDialog = new MetadataReviewDialog(row.Name, row.Health.Metadata, fixture.Install, row.FileCheck);
        savedDialog.EnableLiveChecks(library, library.Entries.Single(), session, null, false);
        RenderContent(savedDialog, outputPrefix + "-saved-key.png", 900, 800); savedDialog.Close();
        var repairCase = new RepairTests.Case(fixture, true, true);
        var repairEntry = repairCase.Entry;
        var match = new FingerprintResult(FingerprintState.Match, "Installed files matched the public Windows reference; API target was rechecked.");
        var repairDialog = new MetadataReviewDialog(repairEntry.Name, MetadataAssessment.For(repairEntry), repairCase.Install, FileCheckState.NotChecked);
        repairDialog.EnableLiveChecks(repairCase.Library, repairEntry, session, null, false);
        repairDialog.PresentVerification(repairCase.Target, match, DateTimeOffset.Now);
        RenderContent(repairDialog, outputPrefix + "-verified-repair.png", 900, 1050);
        repairDialog.PresentRepairResult(new MetadataRepairResult(@"C:\Users\Tester\AppData\Local\AsaModDoctor\backups\metadata-example", 100));
        RenderContent(repairDialog, outputPrefix + "-applied-repair.png", 900, 1050); repairDialog.Close();
        var verifiedRow = new ModRowViewModel(repairEntry, HealthCheck.Check(repairEntry, repairCase.Install), null, false);
        verifiedRow.SetLiveReference(repairCase.Target, match, DateTimeOffset.Now);
        vm.Rows.Clear(); vm.Rows.Add(verifiedRow); vm.SelectedRow = verifiedRow;
        var verifiedWindow = new MainWindow(vm);
        RenderContent(verifiedWindow, outputPrefix + "-verified-main.png", 1240, 900); verifiedWindow.Close();
    }

    private static void RenderContent(Window window, string output, int width, int height)
    {
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(width, height)); content.Arrange(new Rect(0, 0, width, height)); content.UpdateLayout();
        content.Dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        content.Measure(new Size(width, height)); content.Arrange(new Rect(0, 0, width, height)); content.UpdateLayout();
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        var background = new DrawingVisual();
        using (var context = background.RenderOpen()) context.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
        bitmap.Render(background); bitmap.Render(content);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(output); encoder.Save(stream);
        Console.WriteLine("Rendered WPF smoke fixture: " + output);
    }
}

internal sealed class InlineProgress(Action callback) : IProgress<long>
{
    public void Report(long value) => callback();
}

internal sealed class Fixture : IDisposable
{
    private static readonly string TestRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "AsaModDoctor-regression"));
    private readonly string root = Path.Combine(TestRoot, Guid.NewGuid().ToString("N"));
    public GameInstall Install { get; }
    public string Folder { get; }
    public string DataFile { get; }
    public JsonObject Node { get; }
    public ModEntry Entry => new(Node);

    public Fixture()
    {
        Install = new GameInstall(Path.Combine(root, "ShooterGame", "ModsUserData", "83374", "library.json"));
        Folder = Path.Combine(Install.GameModsDir, "42_100");
        DataFile = Path.Combine(Folder, "Module", "sample.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(DataFile)!);
        File.WriteAllBytes(DataFile, [1, 2, 3, 4, 5, 6, 7, 8]);
        var fingerprint = ModFingerprint.ModuleFingerprint([DataFile], null, CancellationToken.None);
        Node = new JsonObject
        {
            ["iD"] = "fixture-entry", ["status"] = "Normal", ["pathOnDisk"] = "83374/42_100",
            ["dateInstalled"] = "2026.11.18-00.00.00", ["enabled"] = true,
            ["details"] = new JsonObject { ["iD"] = 42, ["name"] = "Development build smoke fixture", ["status"] = "Approved" },
            ["installedFile"] = new JsonObject
            {
                ["iD"] = 100, ["modId"] = 42, ["displayName"] = "fixture-windows.zip", ["fileStatus"] = "Approved",
                ["releaseType"] = "Release", ["fileSizeOnDisk"] = 8,
                ["modules"] = new JsonArray(new JsonObject { ["name"] = "Module", ["fingerprint"] = (long)fingerprint })
            },
            ["latestUpdatedFile"] = new JsonObject { ["iD"] = 100 }
        };
        // Match the numeric representation produced when the application parses library.json.
        Node = JsonNode.Parse(Node.ToJsonString())!.AsObject();
        Directory.CreateDirectory(Install.ModsUserDataDir);
        File.WriteAllText(Install.LibraryJsonPath, new JsonObject { ["installedMods"] = new JsonArray(Node.DeepClone()) }.ToJsonString());
    }

    public void Status(string status) => Node["status"] = status;
    public void FileStatus(string status) => Node["installedFile"]!["fileStatus"] = status;
    public void Latest(long id) => Node["latestUpdatedFile"]!["iD"] = id;
    public void SaveLibrary() => File.WriteAllText(Install.LibraryJsonPath,
        new JsonObject { ["installedMods"] = new JsonArray(Node.DeepClone()) }.ToJsonString());
    public ModRowViewModel Row(bool intentional = false) => new(Entry, HealthCheck.Check(Entry, Install, intentional), null, false);
    public FingerprintResult Verify(IProgress<long>? progress = null) =>
        ModFingerprint.VerifyEntry(Install, Entry, progress, CancellationToken.None);

    public void Dispose()
    {
        var absolute = Path.GetFullPath(root);
        if (!absolute.StartsWith(TestRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Refusing cleanup outside the regression test directory.");
        Directory.Delete(absolute, true);
    }
}
