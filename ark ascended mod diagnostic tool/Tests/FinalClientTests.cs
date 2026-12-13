using System.IO;
using System.Text.Json.Nodes;
using AsaModDoctor.Core;
using AsaModDoctor.ViewModels;
using static AsaModDoctor.RegressionTests.Program;
using static AsaModDoctor.RegressionTests.ReferenceTests;

namespace AsaModDoctor.RegressionTests;

internal static class FinalClientTests
{
    private static void Wait(Task task) { PumpUntil(() => task.IsCompleted); task.GetAwaiter().GetResult(); }
    private static MainViewModel View(Fixture f)
    {
        var vm = new MainViewModel(new AppSettings(Path.Combine(f.Install.ModsUserDataDir, "settings-test.json")), false);
        vm.Installs.Add(f.Install); vm.SelectedInstall = f.Install; PumpUntil(() => !vm.IsBusy);
        return vm;
    }
    internal static void Run(Action<string, Action<Fixture>> test)
    {
        test("Check all remains available to refresh an empty previously loaded library", f =>
        {
            System.IO.File.WriteAllText(f.Install.LibraryJsonPath, "{\"installedMods\":[]}");
            var vm = View(f); Check(vm.Rows.Count == 0 && vm.DeepCheckAllCommand.CanExecute(null));
            f.SaveLibrary(); Wait(vm.DeepCheckAllAsync());
            Check(vm.Rows.Count == 1 && vm.Rows.Single().FileCheck == FileCheckState.Match);
        });
        test("Check all files refreshes changed file IDs and checks the new records", f =>
        {
            f.Status("OutOfDate"); f.Latest(101); f.SaveLibrary(); var vm = View(f);
            var oldRow = vm.Rows.Single(); vm.SelectedRow = oldRow;
            f.Node["installedFile"]!["iD"] = 101L; f.Status("Normal"); f.SaveLibrary();
            Wait(vm.DeepCheckAllAsync());
            Check(vm.Rows.Single().Entry.InstalledFileId == 101 && vm.Rows.Single().FileCheck == FileCheckState.Match);
            Check(!ReferenceEquals(oldRow, vm.Rows.Single()) && vm.SelectedRow == vm.Rows.Single() && vm.Summary.Contains("0 version notices"));
        });
        test("Check all files reloads added and removed entries rather than hashing stale rows", f =>
        {
            var vm = View(f); var root = JsonNode.Parse(System.IO.File.ReadAllText(f.Install.LibraryJsonPath))!;
            var replacement = f.Node.DeepClone().AsObject(); replacement["iD"] = "replacement-entry"; replacement["details"]!["name"] = "Replacement";
            root["installedMods"] = new JsonArray(replacement);
            System.IO.File.WriteAllText(f.Install.LibraryJsonPath, root.ToJsonString());
            Wait(vm.DeepCheckAllAsync());
            Check(vm.Rows.Single().Entry.EntryId == "replacement-entry" && vm.Rows.Single().FileCheck == FileCheckState.Match);
        });
        test("failed pre-check refresh never checks the old library", f =>
        {
            var vm = View(f); var old = vm.Rows.Single();
            System.IO.File.WriteAllText(f.Install.LibraryJsonPath, "{}");
            Wait(vm.DeepCheckAllAsync());
            Check(!vm.IsBusy && vm.Rows.Count == 0 && old.FileCheck == FileCheckState.NotChecked && vm.Summary.Contains("Couldn't read"));
        });
        test("batch refresh retains the Pending guard and does not count a pending update twice", f =>
        {
            f.Status("OutOfDate"); f.Latest(101); f.SaveLibrary(); var vm = View(f);
            f.Status("Pending"); f.SaveLibrary(); Wait(vm.DeepCheckAllAsync());
            var row = vm.Rows.Single();
            Check(row.Entry.Status == "Pending" && row.StatusText == "Pending download" && row.FileCheck == FileCheckState.Match);
            Check(!row.CanReviewMetadata && !row.Health.CanResetInvalid && vm.Summary.Contains("1 with problems") && vm.Summary.Contains("0 version notices"));
        });
        test("normal and review-status records can reach live review without a cached contradiction", f =>
        {
            MetadataTests.Configure(f); f.Status("Normal"); f.Latest(100);
            f.Node["details"]!["latestFiles"]![0]!["fileStatus"] = "ReadyForReview";
            f.SaveLibrary(); var vm = View(f); vm.SelectedRow = vm.Rows.Single();
            Check(!vm.SelectedRow.HasMetadataConflict && vm.SelectedRow.CanReviewMetadata && vm.ReviewMetadataCommand.CanExecute(null));
            var assessment = Await(vm.ReadMetadataReviewAsync(CancellationToken.None));
            Check(!assessment.IsInconsistent && !assessment.HasCandidate && !vm.SelectedRow.IsDevelopmentBuild);
        });
        test("OutOfDate alone with matching cached IDs is flagged for live review", f =>
        {
            MetadataTests.Configure(f); f.FileStatus("Approved"); f.Latest(100);
            var assessment = MetadataAssessment.For(f.Entry);
            Check(assessment.IsInconsistent && assessment.ProposedChanges.Count == 1 && assessment.ProposedChanges[0].Field == "Game status");
        });
        test("verified status-only stale flag is repaired without changing file identities", f =>
        {
            var c = new RepairTests.Case(f);
            c.Entry.Node["installedFile"]!["fileStatus"] = "Approved";
            c.Entry.Node["latestUpdatedFile"] = c.Entry.Node["installedFile"]!.DeepClone();
            System.IO.File.WriteAllText(c.Install.LibraryJsonPath, c.Library.LibraryRoot.ToJsonString()); c.Reload();
            var plan = c.Plan(); Check(plan.Changes.Count == 1 && plan.Changes[0].Field == "Game status");
            c.Apply(plan); var result = ModLibrary.Load(c.Install).Entries.Single();
            Check(result.Status == "Normal" && result.InstalledFileId == 100 && result.LatestFileId == 100); c.Clean();
        });
        test("live reference can reconcile consistently stale publication fields without a cached approved reference", f =>
        {
            var c = new RepairTests.Case(f); c.Entry.Node["status"] = "Normal";
            c.Entry.Node["latestUpdatedFile"] = c.Entry.Node["installedFile"]!.DeepClone();
            c.Entry.Node["details"]!["latestFiles"]![0]!["fileStatus"] = "ReadyForReview";
            System.IO.File.WriteAllText(c.Install.LibraryJsonPath, c.Library.LibraryRoot.ToJsonString()); c.Reload();
            Check(!MetadataAssessment.For(c.Entry).IsInconsistent);
            var plan = c.Plan(); Check(plan.Changes.Count == 3 && !plan.Changes.Any(p => p.Field == "Game status"));
            c.Apply(plan); var saved = ModLibrary.Load(c.Install).Entries.Single();
            Check(saved.InstalledFileStatus == "Approved" && saved.Node["latestUpdatedFile"]!["fileStatus"]!.GetValue<string>() == "Approved");
            Check(saved.Node["details"]!["latestFiles"]![0]!["fileStatus"]!.GetValue<string>() == "Approved" && !MetadataAssessment.For(saved).IsInconsistent); c.Clean();
        });
        test("live-only reference works with no cached project file and preserves its unknown project fields", f =>
        {
            var c = new RepairTests.Case(f);
            c.Entry.Node["details"]!["latestFiles"] = new JsonArray(); c.Entry.Node["details"]!["mainFileId"] = 0L;
            c.Entry.Node["details"]!["status"] = "New";
            System.IO.File.WriteAllText(c.Install.LibraryJsonPath, c.Library.LibraryRoot.ToJsonString()); c.Reload();
            c.Apply(); var saved = ModLibrary.Load(c.Install).Entries.Single();
            Check(saved.Status == "Normal" && saved.InstalledFileStatus == "Approved" && saved.LatestFileId == 100);
            Check(saved.ProjectStatus == "New" && saved.Node["details"]!["mainFileId"]!.GetValue<int>() == 0); c.Clean();
        });
        test("broader live review still refuses different targets intentional builds and no-op repairs", f =>
        {
            var c = new RepairTests.Case(f);
            Throws<IOException>(() => MetadataRepair.Preview(c.Library, c.Entry, c.Target, true));
            Throws<IOException>(() => MetadataRepair.Preview(c.Library, c.Entry, c.Target with { FileId = 101 }, false));
            c.Apply(); c.Reload(); Throws<IOException>(() => c.Plan()); c.Clean();
        });
        test("same-ID contradictory latest content and unmanaged records are never normalized", f =>
        {
            var c = new RepairTests.Case(f); c.Entry.Node["latestUpdatedFile"] = c.Entry.Node["installedFile"]!.DeepClone();
            c.Entry.Node["latestUpdatedFile"]!["fileSizeOnDisk"] = 9L;
            System.IO.File.WriteAllText(c.Install.LibraryJsonPath, c.Library.LibraryRoot.ToJsonString()); c.Reload();
            Throws<IOException>(() => c.Plan()); c.Unchanged();
            c.Entry.Node["latestUpdatedFile"] = c.Entry.Node["installedFile"]!.DeepClone(); c.Entry.Node["unmanaged"] = true;
            System.IO.File.WriteAllText(c.Install.LibraryJsonPath, c.Library.LibraryRoot.ToJsonString()); c.Reload();
            Throws<IOException>(() => c.Plan()); c.Unchanged();
        });
        test("unreferenced folders and temporary downloads do not promise deletion on next launch", f =>
        {
            Directory.CreateDirectory(Path.Combine(f.Install.GameModsDir, "42_99"));
            var temporary = Path.Combine(f.Install.GameModsDir, ".temp"); Directory.CreateDirectory(temporary);
            System.IO.File.WriteAllText(Path.Combine(temporary, "partial.tmp"), "download");
            var vm = View(f);
            Check(vm.Orphans.Count == 2 && !vm.OrphansHeader.Contains("next launch") && vm.Orphans.Any(x => x.StartsWith("Temporary download:")));
        });
    }
}
