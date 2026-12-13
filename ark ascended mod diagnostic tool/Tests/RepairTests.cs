using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AsaModDoctor.Core;
using AsaModDoctor.ViewModels;
using static AsaModDoctor.RegressionTests.Program;
using static AsaModDoctor.RegressionTests.ReferenceTests;

namespace AsaModDoctor.RegressionTests;

internal static class RepairTests
{
    internal sealed class Case
    {
        internal GameInstall Install { get; }
        internal ModLibrary Library { get; private set; } = null!;
        internal ModEntry Entry => Library.Entries.Single();
        internal PublicTarget Target { get; }
        internal string DataFile { get; }
        internal string BackupRoot => Path.Combine(Install.ModsUserDataDir, "test-backups");
        internal byte[] Original { get; private set; } = [];
        internal Case(Fixture fixture, bool bom = false, bool pretty = false)
        {
            MetadataTests.Configure(fixture);
            fixture.Node["futureEntry"] = new JsonObject { ["keep"] = "unchanged & Unicode 雪" };
            fixture.Node["latestUpdatedFile"]!["futureLatest"] = new JsonObject { ["version"] = 999 };
            fixture.Node["latestUpdatedFile"]!["filename"] = "old-windows-1.zip";
            fixture.Node["latestUpdatedFile"]!["fileSizeOnDisk"] = 900L;
            fixture.Node["latestUpdatedFile"]!["obsoleteKnown"] = "retain unknown field";
            fixture.Node["installedFile"]!["fileFingerprint"] = 12345L;
            fixture.Node["details"]!["latestFiles"]![0]!["fileFingerprint"] = 12345L;
            Install = new GameInstall(Path.Combine(fixture.Install.ShooterGameDir, "client", "ShooterGame", "Binaries", "Win64", "ShooterGame", "ModsUserData", "83374", "library.json"));
            Directory.CreateDirectory(Install.ModsUserDataDir);
            DataFile = Path.Combine(Install.GameModsDir, "42_100", "Module", "sample.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(DataFile)!);
            System.IO.File.Copy(fixture.DataFile, DataFile);
            var root = new JsonObject { ["futureRoot"] = new JsonObject { ["keep"] = "original" }, ["installedMods"] = new JsonArray(fixture.Node.DeepClone()) };
            var text = root.ToJsonString(new JsonSerializerOptions { WriteIndented = pretty });
            text = text.Replace("\r\n", "\n").Replace("\n", pretty ? "\r\n" : "\n") + (pretty ? "\r\n" : "\n");
            System.IO.File.WriteAllText(Install.LibraryJsonPath, text, new UTF8Encoding(bom));
            Reload();
            Target = new(42, 100, "fixture-windows-2.zip", "Approved", 8, DateTimeOffset.Parse("2026-11-18T00:00:00Z"), Entry.Modules, PublicPlatform.Windows, DateTimeOffset.UtcNow);
        }
        internal void Reload() { Original = System.IO.File.ReadAllBytes(Install.LibraryJsonPath); Library = ModLibrary.Load(Install); }
        internal MetadataRepairPlan Plan() => MetadataRepair.Preview(Library, Entry, Target, false);
        internal MetadataRepairResult Apply(MetadataRepairPlan? plan = null, ICurseForgeCatalog? catalog = null,
            Action<string>? checkpoint = null, Func<bool>? running = null, CancellationToken token = default) =>
            Await(MetadataRepair.ApplyCoreAsync(plan ?? Plan(), catalog ?? new Catalog(Target), "synthetic-key", null, token,
                new MetadataRepair.RepairEnvironment { BackupRoot = BackupRoot, IsGameRunning = running ?? (() => false), Checkpoint = checkpoint }));
        internal void Unchanged() => Check(System.IO.File.ReadAllBytes(Install.LibraryJsonPath).SequenceEqual(Original));
        internal void Clean() => Check(!Directory.GetFiles(Install.ModsUserDataDir, "*.asamoddoctor.tmp*").Any());
    }

    internal static void Run(Action<string, Action<Fixture>> test)
    {
        test("metadata Apply backs up exact bytes and reloads the corrected entry without touching files or user info", f =>
        {
            var c = new Case(f); var plan = c.Plan();
            Check(plan.Changes.Count == 3 && plan.Changes.Single(p => p.Field == "Game status").Candidate == "Normal");
            Directory.CreateDirectory(Path.GetDirectoryName(c.Install.UserInfoPath)!);
            System.IO.File.WriteAllText(c.Install.UserInfoPath, "deliberately not JSON; never read or rewritten");
            var userBytes = System.IO.File.ReadAllBytes(c.Install.UserInfoPath);
            var fileBytes = System.IO.File.ReadAllBytes(c.DataFile); var modified = System.IO.File.GetLastWriteTimeUtc(c.DataFile);
            using var unreadableUser = new FileStream(c.Install.UserInfoPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var catalog = new Catalog(c.Target); var result = c.Apply(plan, catalog);
            Check(catalog.Calls == 3 && result.FileId == 100);
            Check(System.IO.File.ReadAllBytes(Path.Combine(result.BackupDirectory, "library.json")).SequenceEqual(c.Original));
            Check(System.IO.File.ReadAllBytes(Path.Combine(result.BackupDirectory, "library-before-swap.json")).SequenceEqual(c.Original));
            var reload = ModLibrary.Load(c.Install); var entry = reload.Entries.Single();
            Check(entry.Status == "Normal" && entry.LatestFileId == 100 && entry.InstalledFileStatus == "Approved" && !MetadataAssessment.For(entry).IsInconsistent);
            Check(entry.EntryId == c.Entry.EntryId && entry.PathOnDisk == c.Entry.PathOnDisk && entry.DateInstalled == c.Entry.DateInstalled);
            Check(entry.Node["futureEntry"]!.ToJsonString() == c.Entry.Node["futureEntry"]!.ToJsonString());
            Check(entry.Node["latestUpdatedFile"]!["futureLatest"]!["version"]!.GetValue<int>() == 999);
            Check(entry.Node["latestUpdatedFile"]!["obsoleteKnown"]!.GetValue<string>() == "retain unknown field");
            Check(entry.Node["latestUpdatedFile"]!["filename"]!.GetValue<string>() == c.Target.FileName &&
                entry.Node["latestUpdatedFile"]!["fileFingerprint"]!.GetValue<int>() == 12345);
            Check(System.IO.File.ReadAllBytes(c.DataFile).SequenceEqual(fileBytes) && System.IO.File.GetLastWriteTimeUtc(c.DataFile) == modified);
            unreadableUser.Dispose(); Check(System.IO.File.ReadAllBytes(c.Install.UserInfoPath).SequenceEqual(userBytes)); c.Clean();
            Throws<IOException>(() => c.Apply(plan));
        });
        test("metadata repair preserves BOM, trailing CRLF, unknown fields and untouched lexical JSON", f =>
        {
            var c = new Case(f, true, true); var original = Encoding.UTF8.GetString(c.Original);
            c.Apply(); var bytes = System.IO.File.ReadAllBytes(c.Install.LibraryJsonPath); var text = Encoding.UTF8.GetString(bytes);
            Check(bytes.AsSpan().StartsWith(new byte[] { 239, 187, 191 }) && text.EndsWith("\r\n"));
            Check(text[..text.IndexOf("\"installedMods\"", StringComparison.Ordinal)] == original[..original.IndexOf("\"installedMods\"", StringComparison.Ordinal)]);
            Check(!text.Replace("\r\n", "").Contains('\n')); c.Clean();
        });
        test("metadata repair retains BOM-free UTF8 and original trailing LF", f =>
        {
            var c = new Case(f); c.Apply(); var bytes = System.IO.File.ReadAllBytes(c.Install.LibraryJsonPath);
            Check(bytes[0] == '{' && bytes[^1] == '\n' && !Encoding.UTF8.GetString(bytes).Contains('\r')); c.Clean();
        });
        test("repair rejects unsupported network server protocol and unknown-platform sources", f =>
        {
            var c = new Case(f);
            foreach (var source in new[] { new GameInstall(c.Install.LibraryJsonPath, GameLibraryKind.Server),
                new GameInstall(@"\\server\share\ShooterGame\Binaries\Win64\ShooterGame\ModsUserData\83374\library.json") })
            {
                Check(!source.CanRepair);
            }
            var server = ModLibrary.Load(new GameInstall(c.Install.LibraryJsonPath, GameLibraryKind.Server));
            Throws<InvalidOperationException>(() => MetadataRepair.Preview(server, server.Entries.Single(), c.Target, false));
            var remote = ModLibrary.FromRemote(GameInstall.FromRemote(new RemoteProfile("fixture", "example.invalid", 21, "reader",
                RemoteProtocol.Ftp, "/game/ModsUserData/83374/library.json", "/game/Mods")), c.Original);
            Throws<InvalidOperationException>(() => MetadataRepair.Preview(remote, remote.Entries.Single(), c.Target, false));
            f.SaveLibrary(); Throws<IOException>(() => MetadataRepair.Preview(ModLibrary.Load(f.Install), ModLibrary.Load(f.Install).Entries.Single(), c.Target, false));
            c.Unchanged();
        });
        test("repair rejects intentional, Pending, Invalid, different-ID and wrong-platform candidates", f =>
        {
            var c = new Case(f);
            Throws<IOException>(() => MetadataRepair.Preview(c.Library, c.Entry, c.Target, true));
            foreach (var status in new[] { "Pending", "Invalid" })
            {
                c.Entry.Node["status"] = status; Throws<IOException>(() => c.Plan());
            }
            c.Entry.Node["status"] = "OutOfDate";
            foreach (var target in new[] { c.Target with { FileId = 101 }, c.Target with { Platform = PublicPlatform.WindowsGdk }, c.Target with { InstalledSize = 9 } })
                Throws<IOException>(() => MetadataRepair.Preview(c.Library, c.Entry, target, false));
            c.Unchanged();
        });
        test("repair refuses duplicate JSON properties and duplicate entry identities", f =>
        {
            var c = new Case(f); var text = System.IO.File.ReadAllText(c.Install.LibraryJsonPath);
            System.IO.File.WriteAllText(c.Install.LibraryJsonPath, text.Replace("\"keep\":\"original\"", "\"keep\":\"first\",\"keep\":\"original\"")); c.Reload();
            Throws<IOException>(() => c.Plan());
            System.IO.File.WriteAllText(c.Install.LibraryJsonPath, text); c.Reload();
            c.Library.LibraryRoot["installedMods"]!.AsArray().Add(c.Entry.Node.DeepClone());
            System.IO.File.WriteAllText(c.Install.LibraryJsonPath, c.Library.LibraryRoot.ToJsonString()); c.Reload();
            Throws<IOException>(() => MetadataRepair.Preview(c.Library, c.Library.Entries.First(), c.Target, false));
        });
        test("unrelated incomplete cached file records cannot crash a valid repair preview", f =>
        {
            var c = new Case(f);
            c.Entry.Node["details"]!["latestFiles"]!.AsArray().Add(new JsonObject { ["futureRecord"] = true });
            System.IO.File.WriteAllText(c.Install.LibraryJsonPath, c.Library.LibraryRoot.ToJsonString()); c.Reload();
            Check(c.Plan().Changes.Count == 3); c.Apply(); c.Clean();
        });
        test("repair rejects a recorded path outside Mods before inspecting files or contacting the API", f =>
        {
            var c = new Case(f); c.Entry.Node["pathOnDisk"] = "../../outside";
            System.IO.File.WriteAllText(c.Install.LibraryJsonPath, c.Library.LibraryRoot.ToJsonString()); c.Reload();
            var catalog = new Catalog(c.Target);
            Throws<IOException>(() => c.Apply(catalog: catalog)); Check(catalog.Calls == 0); c.Unchanged();
        });
        test("repair aborts for a running game before verification or backup", f =>
        {
            var c = new Case(f); var catalog = new Catalog(c.Target);
            Throws<IOException>(() => c.Apply(catalog: catalog, running: () => true));
            Check(catalog.Calls == 0 && !Directory.Exists(c.BackupRoot)); c.Unchanged(); c.Clean();
        });
        test("repair aborts if ARK starts immediately before commit", f =>
        {
            var c = new Case(f); var running = false;
            Throws<IOException>(() => c.Apply(checkpoint: stage => { if (stage == "before-commit") running = true; }, running: () => running));
            c.Unchanged(); c.Clean();
        });
        test("repair aborts on damaged or uncovered installed contents", f =>
        {
            var c = new Case(f); System.IO.File.WriteAllBytes(c.DataFile, [8, 7, 6, 5, 4, 3, 2, 1]);
            Throws<IOException>(() => c.Apply()); c.Unchanged(); c.Clean();
        });
        test("repair aborts on changed public target at each fresh lookup", f =>
        {
            var c = new Case(f);
            foreach (var at in new[] { 1, 2, 3 })
            {
                Throws<IOException>(() => c.Apply(catalog: new Catalog(c.Target) { ChangeAt = at, Changed = c.Target with { FileId = 101 } }));
                c.Unchanged(); c.Clean();
            }
        });
        test("repair cancellation before commit leaves original and exact backup", f =>
        {
            var c = new Case(f); using var cancel = new CancellationTokenSource();
            Throws<OperationCanceledException>(() => c.Apply(checkpoint: stage => { if (stage == "before-commit") cancel.Cancel(); }, token: cancel.Token));
            c.Unchanged(); c.Clean();
            Check(Directory.GetFiles(c.BackupRoot, "library.json", SearchOption.AllDirectories).Any());
        });
        test("repair fails safely when its backup cannot be written", f =>
        {
            var c = new Case(f); System.IO.File.WriteAllText(c.BackupRoot, "blocks directory creation");
            Throws<IOException>(() => c.Apply()); c.Unchanged(); c.Clean();
        });
        test("repair fails safely when the library is read-only", f =>
        {
            var c = new Case(f);
            System.IO.File.SetAttributes(c.Install.LibraryJsonPath, FileAttributes.ReadOnly);
            try { Throws<IOException>(() => c.Apply()); c.Unchanged(); c.Clean(); }
            finally { System.IO.File.SetAttributes(c.Install.LibraryJsonPath, FileAttributes.Normal); }
        });
        test("reported ASR fixture produces exact repair bytes while preserving the other ten entries", f =>
        {
            var c = new Case(f);
            var bytes = System.IO.File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "reported-metadata.json"));
            System.IO.File.WriteAllBytes(c.Install.LibraryJsonPath, bytes); c.Reload();
            using var response = JsonDocument.Parse(System.IO.File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "asr-public-reference.json")));
            var target = CurseForgeClient.ParseFile(response.RootElement, 931874, 9642577, PublicPlatform.Windows);
            var entry = c.Library.Entries.Single(e => e.ProjectId == 931874);
            var plan = MetadataRepair.Preview(c.Library, entry, target, false);
            var repaired = JsonNode.Parse(Encoding.UTF8.GetString(plan.Replacement).TrimStart('\uFEFF'))!;
            var other = repaired["installedMods"]!.AsArray().OfType<JsonObject>().Select(n => new ModEntry(n)).ToArray();
            foreach (var before in c.Library.Entries.Where(e => e.ProjectId != 931874))
                Check(JsonNode.DeepEquals(before.Node, other.Single(e => e.EntryId == before.EntryId).Node));
            var saved = other.Single(e => e.ProjectId == 931874);
            Check(saved.Status == "Normal" && saved.LatestFileId == 9642577 && saved.InstalledFileStatus == "Approved");
            Check(!MetadataAssessment.For(saved).IsInconsistent && other.Count(e => e.Status == "OutOfDate") == 7);
            c.Unchanged();
        });
        test("repair refuses library replacement and newly added files after verification", f =>
        {
            var c = new Case(f);
            Throws<IOException>(() => c.Apply(checkpoint: stage => { if (stage == "verified") System.IO.File.WriteAllText(Path.Combine(Path.GetDirectoryName(c.DataFile)!, "extra.bin"), "new"); }));
            c.Unchanged(); c.Clean();
        });
        test("repair detects external atomic library changes without overwriting them", f =>
        {
            var c = new Case(f); byte[]? external = null;
            Throws<IOException>(() => c.Apply(checkpoint: stage =>
            {
                if (stage != "before-commit") return;
                var node = JsonNode.Parse(c.Library.LibraryText)!; node["externalChange"] = "preserve me";
                var path = c.Install.LibraryJsonPath + ".external"; System.IO.File.WriteAllText(path, node.ToJsonString());
                external = System.IO.File.ReadAllBytes(path); System.IO.File.Replace(path, c.Install.LibraryJsonPath, null);
            }));
            Check(System.IO.File.ReadAllBytes(c.Install.LibraryJsonPath).SequenceEqual(external!)); c.Clean();
        });
        test("repair locks installed content against writes and deletion through commit", f =>
        {
            var c = new Case(f); var checkedLocks = false;
            c.Apply(checkpoint: stage =>
            {
                if (stage != "verified") return;
                Throws<IOException>(() => System.IO.File.WriteAllBytes(c.DataFile, [0]));
                Throws<IOException>(() => System.IO.File.Delete(c.DataFile)); checkedLocks = true;
            }); Check(checkedLocks); c.Clean();
        });
        test("postcommit validation failure restores the exact original and retains recovery evidence", f =>
        {
            var c = new Case(f);
            Throws<IOException>(() => c.Apply(checkpoint: stage => { if (stage == "replaced") throw new IOException("injected validation fault"); }));
            c.Unchanged(); c.Clean();
            Check(Directory.GetFiles(c.BackupRoot, "rejected-repair.json", SearchOption.AllDirectories).Length == 1);
        });
        test("postcommit recovery preserves a concurrent external change", f =>
        {
            var c = new Case(f); byte[]? external = null;
            Throws<IOException>(() => c.Apply(checkpoint: stage =>
            {
                if (stage != "replaced") return;
                System.IO.File.WriteAllText(c.Install.LibraryJsonPath, "external replacement after commit");
                external = System.IO.File.ReadAllBytes(c.Install.LibraryJsonPath);
            }));
            Check(System.IO.File.ReadAllBytes(c.Install.LibraryJsonPath).SequenceEqual(external!));
        });
        test("successful live verification display separates public observation from cached file check", f =>
        {
            var c = new Case(f); var row = new ModRowViewModel(c.Entry, HealthCheck.Check(c.Entry, c.Install), null, false);
            var result = new FingerprintResult(FingerprintState.Match, "Live reference matched.");
            row.SetLiveReference(c.Target, result, DateTimeOffset.Now);
            Check(row.Facts.Any(p => p.Key == "Metadata review" && p.Value.Contains("matched during review")));
            Check(row.Facts.Any(p => p.Key == "Installed-record file check") && row.StatusText == "Metadata inconsistent");
            var dialog = new MetadataReviewDialog(c.Entry.Name, MetadataAssessment.For(c.Entry), c.Install, FileCheckState.NotChecked);
            var session = new CurseForgeSession(); session.SetKey("synthetic-key");
            dialog.EnableLiveChecks(c.Library, c.Entry, session, null, false);
            dialog.PresentVerification(c.Target, result, DateTimeOffset.Now);
            Check(dialog.ApplyButton.IsEnabled && dialog.CandidateColumn.Header.ToString()!.Contains("verified, not applied"));
            Check(dialog.ChangesGrid.ItemsSource.Cast<MetadataChange>().Single(p => p.Field == "Game status").Candidate == "Normal");
            dialog.PlatformInput.SelectedItem = PublicPlatform.WindowsGdk;
            Check(!dialog.ApplyButton.IsEnabled && dialog.LiveVerification is null && dialog.CandidateColumn.Header.ToString()!.Contains("unverified"));
            dialog.Close();
        });
    }
}
