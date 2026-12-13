using System.IO;
using System.Text.Json.Nodes;
using AsaModDoctor.Core;
using AsaModDoctor.ViewModels;
using static AsaModDoctor.RegressionTests.Program;

namespace AsaModDoctor.RegressionTests;

internal static class MetadataTests
{
    internal static void Configure(Fixture fixture)
    {
        fixture.FileStatus("ReadyForReview"); fixture.Status("OutOfDate"); fixture.Latest(50);
        fixture.Node["details"]!["gameId"] = 83374L;
        fixture.Node["details"]!["mainFileId"] = 100L;
        fixture.Node["installedFile"]!["gameId"] = 83374L;
        fixture.Node["installedFile"]!["filename"] = "fixture-windows-2.zip";
        var reference = fixture.Node["installedFile"]!.DeepClone().AsObject();
        reference["fileStatus"] = "Approved";
        fixture.Node["details"]!["latestFiles"] = new JsonArray(reference);
    }
    private static JsonObject Reference(Fixture fixture) => fixture.Node["details"]!["latestFiles"]![0]!.AsObject();

    internal static void Run(Action<string, Action<Fixture>> test)
    {
        test("ASR-like conflicts get a conditional three-field preview without changing data", f =>
        {
            Configure(f); var original = f.Node.ToJsonString();
            var assessment = MetadataAssessment.For(f.Entry);
            Check(assessment.IsInconsistent && assessment.HasCandidate && assessment.Findings.Count == 2);
            Check(assessment.ProjectMainFileId == 100 && assessment.ReferenceFileId == 100);
            Check(assessment.ProposedChanges.Count == 3 && assessment.ProposedChanges.Any(c => c.Field == "Game status" && c.Candidate.Contains("only after")));
            var row = f.Row(); row.SetFileCheck(f.Verify());
            Check(row.StatusText == "Metadata inconsistent" && row.FileCheck == FileCheckState.Match);
            Check(row.Facts.Any(p => p.Key == "Project file status (cached)" && p.Value == "Approved"));
            Check(f.Node.ToJsonString() == original);
        });
        test("incidental URLs never become preview changes or metadata conflicts", f =>
        {
            Configure(f); f.Node["installedFile"]!["downloadUrl"] = "https://example.invalid/secret-token";
            Reference(f)["downloadUrl"] = "https://example.invalid/another-token";
            var assessment = MetadataAssessment.For(f.Entry);
            Check(assessment.HasCandidate && !assessment.ToString().Contains("secret-token"));
            Check(!assessment.ProposedChanges.Any(c => c.Current.Contains("https:") || c.Candidate.Contains("https:")));
            f.FileStatus("Approved"); f.Status("Normal"); f.Latest(100);
            Check(!MetadataAssessment.For(f.Entry).IsInconsistent);
        });
        test("content disagreements block a reconciliation candidate", f =>
        {
            foreach (var key in new[] { "fileSizeOnDisk", "filename", "modules" })
            {
                Configure(f);
                Reference(f)[key] = key switch { "fileSizeOnDisk" => JsonValue.Create(99L), "filename" => JsonValue.Create("different-platform.zip"), _ => new JsonArray() };
                var assessment = MetadataAssessment.For(f.Entry);
                Check(assessment.IsInconsistent && !assessment.HasCandidate && assessment.PreviewReason.Contains("Content metadata differs"));
            }
        });
        test("duplicate project references cannot select a reconciliation target", f =>
        {
            Configure(f); f.Node["details"]!["latestFiles"]!.AsArray().Add(Reference(f).DeepClone());
            var assessment = MetadataAssessment.For(f.Entry);
            Check(assessment.IsInconsistent && !assessment.HasCandidate && assessment.ReferenceFileId == 0);
        });
        test("reference game and project identities must match", f =>
        {
            foreach (var key in new[] { "gameId", "modId" })
            {
                Configure(f); Reference(f)[key] = 999L;
                Check(MetadataAssessment.For(f.Entry) is { IsInconsistent: true, HasCandidate: false });
            }
        });
        test("incomplete or unsafe module references cannot create a candidate", f =>
        {
            foreach (var name in new[] { "../outside", "/outside", "C:/outside", "Module\\outside", "" })
            {
                Configure(f);
                f.Node["installedFile"]!["modules"]![0]!["name"] = name;
                Reference(f)["modules"] = f.Node["installedFile"]!["modules"]!.DeepClone();
                Check(!MetadataAssessment.For(f.Entry).HasCandidate);
            }
            Configure(f); f.Node["installedFile"]!["modules"]![0]!.AsObject().Remove("fingerprint");
            Reference(f)["modules"] = f.Node["installedFile"]!["modules"]!.DeepClone();
            Check(!MetadataAssessment.For(f.Entry).HasCandidate);
        });
        test("ordinary update metadata does not inherit the ASR finding", f =>
        {
            Configure(f); f.FileStatus("Approved");
            var latest = Reference(f).DeepClone().AsObject(); latest["iD"] = 50L;
            f.Node["details"]!["mainFileId"] = 50L;
            f.Node["details"]!["latestFiles"] = new JsonArray(latest);
            Check(!MetadataAssessment.For(f.Entry).IsInconsistent && f.Row().StatusText == "Update reported");
        });
        test("unpublished-looking project metadata is not a file conflict or automatic declaration", f =>
        {
            Configure(f); f.Node["details"]!["status"] = "New"; f.Node["details"]!["mainFileId"] = 0L;
            f.Node["details"]!["latestFiles"] = new JsonArray(); f.Status("Normal"); f.Latest(100);
            Check(!MetadataAssessment.For(f.Entry).IsInconsistent && !f.Row().IsDevelopmentBuild && f.Row().StatusText == "Valid");
        });
        test("Pending and Invalid states cannot be cleared by a metadata preview", f =>
        {
            foreach (var status in new[] { "Pending", "Invalid" })
            {
                Configure(f); f.Status(status);
                Check(!MetadataAssessment.For(f.Entry).HasCandidate && !f.Row().Health.CanResetInvalid && f.Row().Severity == Severity.Error);
            }
            Configure(f); f.FileStatus("Approved"); Reference(f)["fileStatus"] = "Released"; f.Status("Invalid");
            Check(!f.Row().Health.CanResetInvalid);
        });
        test("intentional test builds keep their target policy during metadata review", f =>
        {
            Configure(f); var assessment = MetadataAssessment.For(f.Entry, intentional: true);
            Check(assessment.IsInconsistent && !assessment.HasCandidate && assessment.PreviewReason.Contains("intentional test"));
            Check(f.Row(true).StatusText == "Metadata inconsistent");
        });
        test("file mismatch remains more severe than a metadata conflict", f =>
        {
            Configure(f); var row = f.Row(); row.SetFileCheck(new(FingerprintState.Mismatch, "Synthetic damaged files"));
            Check(row.StatusText == "Problem" && row.Severity == Severity.Error && row.HasMetadataConflict);
        });
        test("metadata review supports source isolation and rejects a changed library", f =>
        {
            Configure(f); f.SaveLibrary();
            var settings = new AppSettings(Path.Combine(f.Install.ModsUserDataDir, "test-settings.json"));
            var vm = new MainViewModel(settings, false);
            vm.Installs.Add(f.Install); vm.SelectedInstall = f.Install; PumpUntil(() => !vm.IsBusy);
            vm.SelectedRow = vm.Rows.Single();
            Check(vm.ReviewMetadataCommand.CanExecute(null) && vm.Summary.Contains("1 metadata inconsistencies") && vm.Summary.Contains("0 version notices"));
            vm.FilterIndex = 6; Check(vm.RowsView.Cast<ModRowViewModel>().Count() == 1);
            var review = vm.ReadMetadataReviewAsync(CancellationToken.None); PumpUntil(() => review.IsCompleted);
            Check(review.GetAwaiter().GetResult().HasCandidate);
            var original = File.ReadAllBytes(f.Install.LibraryJsonPath);
            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            review = vm.ReadMetadataReviewAsync(canceled.Token); PumpUntil(() => review.IsCompleted);
            Throws<OperationCanceledException>(() => review.GetAwaiter().GetResult());
            Check(File.ReadAllBytes(f.Install.LibraryJsonPath).SequenceEqual(original));
            File.AppendAllText(f.Install.LibraryJsonPath, " ");
            review = vm.ReadMetadataReviewAsync(CancellationToken.None); PumpUntil(() => review.IsCompleted);
            Throws<IOException>(() => review.GetAwaiter().GetResult());
            vm.SelectedRow = f.Row();
            review = vm.ReadMetadataReviewAsync(CancellationToken.None); PumpUntil(() => review.IsCompleted);
            Throws<InvalidOperationException>(() => review.GetAwaiter().GetResult());
        });
        test("server and protocol metadata previews never enable repairs", f =>
        {
            Configure(f); f.SaveLibrary();
            var server = new GameInstall(f.Install.LibraryJsonPath, GameLibraryKind.Server);
            var row = new ModRowViewModel(f.Entry, HealthCheck.Check(f.Entry, server), null, false, true);
            Check(row.HasMetadataConflict && row.Health.Metadata.HasCandidate && !row.Health.CanResetInvalid && !server.CanRepair);
            var remote = GameInstall.FromRemote(new("Fixture", "example.invalid", 21, "readonly", RemoteProtocol.Ftp,
                "/ModsUserData/83374/library.json", "/Mods"));
            Check(HealthCheck.CheckMetadata(f.Entry, remote).Metadata.IsInconsistent && !remote.CanRepair);
        });
        test("sanitized reported metadata preserves one conflict seven updates and three private patterns", f =>
        {
            var root = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "reported-metadata.json")))!;
            var entries = root["installedMods"]!.AsArray().OfType<JsonObject>().Select(n => new ModEntry(n)).ToArray();
            Check(entries.Length == 11);
            var conflicts = entries.Where(e => MetadataAssessment.For(e).IsInconsistent).ToArray();
            Check(conflicts.Length == 1 && conflicts.Single().ProjectId == 931874);
            Check(MetadataAssessment.For(conflicts.Single()).HasCandidate);
            Check(entries.Count(e => BuildAssessment.For(e).HasUpdateNotice && !MetadataAssessment.For(e).IsInconsistent) == 7);
            Check(entries.Count(e => e.ProjectStatus == "New") == 3 && entries.All(e => !BuildAssessment.For(e).IsDevelopmentBuild));
        });
    }
}
