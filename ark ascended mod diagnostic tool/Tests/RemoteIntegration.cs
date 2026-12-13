using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using AsaModDoctor.Core;
using AsaModDoctor.ViewModels;
using System.Windows.Threading;

namespace AsaModDoctor.RegressionTests;

internal static class RemoteIntegration
{
    public static async Task<int> RunAsync(string fixturePath, string reportPath)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(fixturePath));
        var root = document.RootElement;
        var protocol = root.GetProperty("protocol").GetString() switch
        { "FTPS" => RemoteProtocol.Ftps, "SFTP" => RemoteProtocol.Sftp, _ => RemoteProtocol.Ftp };
        var profile = new RemoteProfile("Controlled fixture", root.GetProperty("host").GetString()!,
            root.GetProperty("port").GetInt32(), "readonly", protocol,
            root.GetProperty("fixture").GetProperty("library").GetString()!,
            root.GetProperty("fixture").GetProperty("mods_root").GetString()!);
        var secret = new RemoteCredentials(root.GetProperty("accounts").GetProperty("readonly").GetString()!);
        var checks = new List<string>();
        void Check(bool condition, string name)
        {
            if (!condition) throw new Exception("Remote fixture assertion failed: " + name);
            checks.Add(name); Console.WriteLine("PASS " + protocol + " " + name);
        }
        if (protocol != RemoteProtocol.Ftp)
        {
            try
            {
                await using var untrusted = RemoteStorage.Create(profile, secret);
                await untrusted.ConnectAsync(CancellationToken.None);
                throw new Exception("Untrusted server was accepted.");
            }
            catch (RemoteTrustException trust)
            {
                Check(!trust.Changed && trust.Fingerprint.Length > 20, "untrusted server identity rejected");
                profile = protocol == RemoteProtocol.Sftp ? profile with { TrustedSshSha256 = trust.Fingerprint }
                    : profile with { TrustedTlsSha256 = trust.Fingerprint };
            }
            var wrongPin = protocol == RemoteProtocol.Sftp ? profile with { TrustedSshSha256 = "wrong-pinned-key" }
                : profile with { TrustedTlsSha256 = "wrong-pinned-certificate" };
            try
            {
                await using var changed = RemoteStorage.Create(wrongPin, secret);
                await changed.ConnectAsync(CancellationToken.None);
                throw new Exception("Changed identity was accepted.");
            }
            catch (RemoteTrustException trust) { Check(trust.Changed, "changed pinned identity rejected"); }
        }
        var source = GameInstall.FromRemote(profile);
        var scan = await RemoteDiagnostics.ScanAsync(source, secret, [], false, CancellationToken.None);
        Check(scan.Rows.Count == 3 && source.IsRemote && source.IsServer && !source.CanRepair, "server source and all fixture entries loaded");
        Check(scan.Library.UserInfoRoot is null && !scan.Cosmetics.Found, "no sign-in token or client settings read");
        var selectedGameDirectory = GameInstall.FromRemote(profile with { ModsRoot = RemotePath.Under(profile.ModsRoot, "83374") });
        var selectedDirectoryScan = await RemoteDiagnostics.ScanAsync(selectedGameDirectory, secret, [], false, CancellationToken.None);
        Check(selectedGameDirectory.SourceKey == source.SourceKey &&
            selectedDirectoryScan.Rows.Single(r => r.Entry.ProjectId == 900000001).Health.Worst == Severity.Ok,
            "selecting 83374 resolves the same remote mod root");
        var healthy = scan.Rows.Single(r => r.Entry.ProjectId == 900000001);
        var damaged = scan.Rows.Single(r => r.Entry.ProjectId == 900000002);
        var missing = scan.Rows.Single(r => r.Entry.ProjectId == 900000003);
        Check(healthy.Health.Worst == Severity.Ok && healthy.Health.SizeOnDisk == healthy.Entry.ExpectedSizeOnDisk,
            "healthy remote folder size verified");
        Check(damaged.Health.Worst == Severity.Ok, "same-size damage passes only the quick check");
        Check(missing.Health.FolderState == FolderState.Missing && missing.Health.Worst == Severity.Error,
            "missing folder is based on a readable parent listing");
        var match = await RemoteDiagnostics.VerifyAsync(scan.Library, healthy.Entry, secret, null, null, CancellationToken.None);
        Check(match.State == FingerprintState.Match, "downloaded healthy files match installed fingerprints");
        var mismatch = await RemoteDiagnostics.VerifyAsync(scan.Library, damaged.Entry, secret, null, null, CancellationToken.None);
        Check(mismatch.State == FingerprintState.Mismatch, "same-size damage detected by remote file check");
        var beforeTemporary = Directory.GetFiles(Path.GetTempPath(), "AsaModDoctor-transfer-*.tmp").Order().ToArray();
        using (var midway = new CancellationTokenSource())
        {
            try
            {
                await RemoteDiagnostics.VerifyAsync(scan.Library, healthy.Entry, secret,
                    new InlineProgress(() => midway.Cancel()), null, midway.Token);
                throw new Exception("Mid-transfer cancellation was ignored.");
            }
            catch (OperationCanceledException) { Check(true, "mid-transfer cancellation stops verification"); }
        }
        Check(beforeTemporary.SequenceEqual(Directory.GetFiles(Path.GetTempPath(), "AsaModDoctor-transfer-*.tmp").Order()),
            "temporary downloads cleaned after cancellation");
        var fixtureRoot = root.GetProperty("fixture_root").GetString()!;
        var localLibrary = Path.Combine(fixtureRoot, "ShooterGame", "ModsUserData", "83374", "library.json");
        var originalLibrary = File.ReadAllBytes(localLibrary);
        try
        {
            var changed = false;
            var changeResult = await RemoteDiagnostics.VerifyAsync(scan.Library, healthy.Entry, secret,
                new InlineProgress(() => { if (!changed) { changed = true; File.AppendAllText(localLibrary, " "); } }), null, CancellationToken.None);
            Check(changeResult.State == FingerprintState.ChangedDuringScan, "remote metadata change discards verification result");
        }
        finally { File.WriteAllBytes(localLibrary, originalLibrary); }
        var partialProfile = profile with { Username = "metadataonly" };
        var partialSecret = new RemoteCredentials(root.GetProperty("accounts").GetProperty("metadataonly").GetString()!);
        var partial = await RemoteDiagnostics.ScanAsync(GameInstall.FromRemote(partialProfile), partialSecret, [], false, CancellationToken.None);
        Check(partial.Rows.All(r => r.Health.CheckUnavailableReason is not null && r.Health.Worst == Severity.Warning),
            "denied mod access is unavailable rather than corruption");
        try
        {
            var savedProfile = profile with { Username = "savedonly" };
            await RemoteDiagnostics.ScanAsync(GameInstall.FromRemote(savedProfile),
                new RemoteCredentials(root.GetProperty("accounts").GetProperty("savedonly").GetString()!), [], false, CancellationToken.None);
            throw new Exception("Saved-only account unexpectedly read the library.");
        }
        catch (RemoteAccessException) { Check(true, "saved-only account cannot load mod metadata"); }
        try
        {
            await using var bad = RemoteStorage.Create(profile, new RemoteCredentials("incorrect-test-password"));
            await bad.ConnectAsync(CancellationToken.None);
            throw new Exception("Incorrect password accepted.");
        }
        catch (RemoteAccessException) { Check(true, "bad credentials rejected without echoing secrets"); }
        using (var cancel = new CancellationTokenSource())
        {
            cancel.Cancel();
            try
            {
                await RemoteDiagnostics.ScanAsync(source, secret, [], false, cancel.Token);
                throw new Exception("Canceled scan completed.");
            }
            catch (OperationCanceledException) { Check(true, "cancellation honored"); }
        }
        Check(!JsonSerializer.Serialize(SourceProfile.From(source)).Contains(secret.Password, StringComparison.Ordinal),
            "saved profile contains no password");
        if (protocol == RemoteProtocol.Sftp)
        {
            var keyCredentials = new RemoteCredentials("", root.GetProperty("private_key_path").GetString(),
                root.GetProperty("key_passphrase").GetString());
            LibraryScanResult keyed;
            try { keyed = await RemoteDiagnostics.ScanAsync(source, keyCredentials, [], false, CancellationToken.None); }
            catch (RemoteAccessException exception) { throw new Exception("Private-key fixture failure type: " + exception.FailureKind); }
            Check(keyed.Rows.Count == 3, "encrypted private-key authentication works");
            try
            {
                await using var badKey = RemoteStorage.Create(profile, new RemoteCredentials("", keyCredentials.PrivateKeyPath, "wrong-passphrase"));
                await badKey.ConnectAsync(CancellationToken.None);
                throw new Exception("Incorrect private-key passphrase accepted.");
            }
            catch (RemoteAccessException) { Check(true, "incorrect private-key passphrase rejected"); }
        }
        CheckViewModel(profile, secret, Path.Combine(Path.GetDirectoryName(fixtureRoot)!, "ui-test-settings.json"));
        Check(true, "application source selection refresh and read-only actions work");
        try
        {
            var metadata = JsonNode.Parse(System.Text.Encoding.UTF8.GetString(originalLibrary).TrimStart('\uFEFF'))!;
            var entry = metadata["installedMods"]![0]!;
            entry["status"] = "OutOfDate";
            entry["details"]!["gameId"] = 83374L;
            entry["installedFile"]!["gameId"] = 83374L;
            entry["installedFile"]!["filename"] = "fixture-windowsserver.zip";
            entry["installedFile"]!["fileStatus"] = "ReadyForReview";
            var reference = entry["installedFile"]!.DeepClone(); reference["fileStatus"] = "Approved";
            entry["details"]!["latestFiles"] = new JsonArray(reference);
            entry["latestUpdatedFile"]!["iD"] = 1000L;
            File.WriteAllText(localLibrary, metadata.ToJsonString());
            var metadataScan = await RemoteDiagnostics.ScanAsync(source, secret, [], false, CancellationToken.None);
            Check(metadataScan.Rows.Single(r => r.Entry.ProjectId == 900000001).Health.Metadata is { IsInconsistent: true, HasCandidate: true },
                "remote metadata conflicts produce a read-only reconciliation candidate");
            CheckViewModel(profile, secret, Path.Combine(Path.GetDirectoryName(fixtureRoot)!, "metadata-ui-test-settings.json"), localLibrary);
            Check(true, "remote metadata review rechecks freshness and keeps repairs unavailable");
        }
        finally { File.WriteAllBytes(localLibrary, originalLibrary); }
        try
        {
            var publicTarget = new PublicTarget(healthy.Entry.ProjectId, healthy.Entry.InstalledFileId,
                "fixture-windowsserver-1.zip", "Approved", healthy.Entry.ExpectedSizeOnDisk, DateTimeOffset.UtcNow,
                healthy.Entry.Modules, PublicPlatform.WindowsServer, DateTimeOffset.UtcNow);
            var changedMetadata = JsonNode.Parse(System.Text.Encoding.UTF8.GetString(originalLibrary).TrimStart('\uFEFF'))!;
            changedMetadata["installedMods"]![0]!["installedFile"]!["modules"]![0]!["fingerprint"] = 0L;
            File.WriteAllText(localLibrary, changedMetadata.ToJsonString());
            var referenceScan = await RemoteDiagnostics.ScanAsync(source, secret, [], false, CancellationToken.None);
            var selected = referenceScan.Rows.Single(r => r.Entry.ProjectId == publicTarget.ProjectId).Entry;
            var liveResult = await ReferenceVerification.VerifyAsync(referenceScan.Library, selected, publicTarget,
                new ReferenceTests.Catalog(publicTarget), "synthetic-key", secret, null, null, CancellationToken.None);
            Check(liveResult.Match && selected.Modules.Single().Fingerprint == 0,
                "remote live-reference verification ignores an incorrect cached fingerprint");
            var changedTarget = publicTarget with { FileId = 9999 };
            var changedReference = await ReferenceVerification.VerifyAsync(referenceScan.Library, selected, publicTarget,
                new ReferenceTests.Catalog(publicTarget) { ChangeAt = 2, Changed = changedTarget }, "synthetic-key", secret, null, null, CancellationToken.None);
            Check(changedReference.State == FingerprintState.ChangedDuringScan,
                "remote reference result is discarded when the public target changes");
            using var cancelReference = new CancellationTokenSource();
            try
            {
                await ReferenceVerification.VerifyAsync(referenceScan.Library, selected, publicTarget,
                    new ReferenceTests.Catalog(publicTarget), "synthetic-key", secret,
                    new InlineProgress(() => cancelReference.Cancel()), null, cancelReference.Token);
                throw new Exception("Reference-check cancellation was ignored.");
            }
            catch (OperationCanceledException) { Check(true, "remote live-reference transfer can be canceled without accepting a match"); }
        }
        finally { File.WriteAllBytes(localLibrary, originalLibrary); }
        File.WriteAllText(reportPath, JsonSerializer.Serialize(new { protocol = protocol.ToString(), passed = checks.Count, checks },
            new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static void CheckViewModel(RemoteProfile profile, RemoteCredentials credentials, string settingsPath, string? metadataLibrary = null)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                var vm = new MainViewModel(new AppSettings(settingsPath), captureHistory: false);
                void Settle(Func<bool>? completed = null)
                {
                    var deadline = DateTime.UtcNow.AddSeconds(15);
                    while (completed is null ? vm.IsBusy : !completed())
                    {
                        if (DateTime.UtcNow > deadline) throw new TimeoutException("Remote application load did not settle.");
                        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
                        Thread.Sleep(5);
                    }
                }
                vm.OpenRemoteSource(profile, credentials); Settle();
                if (vm.Rows.Count != 3 || vm.SelectedInstall?.IsRemote != true)
                    throw new Exception("Remote rows did not reach the application view model.");
                vm.SelectedRow = vm.Rows.Single(r => r.ProjectId == 900000001);
                if (!vm.CheckSelectedCommand.CanExecute(null) || vm.RemoveSelectedCommand.CanExecute(null) || vm.ResetSelectedCommand.CanExecute(null))
                    throw new Exception("Remote application actions have incorrect availability.");
                vm.RefreshCommand.Execute(null); Settle();
                if (vm.Rows.Count != 3 || vm.OpenFolderButtonText != "Copy remote path")
                    throw new Exception("Remote refresh did not retain the source context.");
                if (metadataLibrary is not null)
                {
                    vm.SelectedRow = vm.Rows.Single(r => r.ProjectId == 900000001);
                    if (!vm.ReviewMetadataCommand.CanExecute(null) || vm.RemoveSelectedCommand.CanExecute(null) || vm.ResetSelectedCommand.CanExecute(null))
                        throw new Exception("Metadata review changed remote repair availability.");
                    var review = vm.ReadMetadataReviewAsync(CancellationToken.None); Settle(() => review.IsCompleted);
                    if (!review.GetAwaiter().GetResult().HasCandidate) throw new Exception("Remote metadata review did not return a candidate.");
                    var before = File.ReadAllBytes(metadataLibrary);
                    try
                    {
                        File.AppendAllText(metadataLibrary, " ");
                        review = vm.ReadMetadataReviewAsync(CancellationToken.None); Settle(() => review.IsCompleted);
                        try { review.GetAwaiter().GetResult(); throw new Exception("Changed remote library was accepted for review."); }
                        catch (IOException) { }
                    }
                    finally { File.WriteAllBytes(metadataLibrary, before); }
                }
            }
            catch (Exception exception) { error = exception; }
            finally { Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(35))) throw new TimeoutException("Remote UI integration timed out.");
        if (error is not null) throw new Exception("Remote UI integration failed.", error);
    }
}
