using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using AsaModDoctor.Core;
using AsaModDoctor.ViewModels;
using static AsaModDoctor.RegressionTests.Program;

namespace AsaModDoctor.RegressionTests;

internal static class ServerEntryRemovalTests
{
    private static ModLibrary Missing(Fixture fixture)
    {
        fixture.Status("Invalid");
        fixture.SaveLibrary();
        Directory.Move(fixture.Folder, Path.Combine(fixture.Install.ModsUserDataDir, "removed-content"));
        return ModLibrary.Load(new GameInstall(fixture.Install.LibraryJsonPath, GameLibraryKind.Server));
    }

    private static ServerEntryRemoval.RemovalEnvironment Environment(Fixture fixture, Action<string>? checkpoint = null,
        Func<bool>? running = null) => new()
    {
        BackupRoot = Path.Combine(fixture.Install.ModsUserDataDir, "test-backups"),
        Checkpoint = checkpoint,
        IsServerRunning = _ => running?.Invoke() ?? false,
    };

    internal static void Run(Action<string, Action<Fixture>> test)
    {
        test("stale server removal preserves other records and unknown fields, backs up exact bytes, and never loads user-info", f =>
        {
            var library = Missing(f);
            var other = f.Node.DeepClone().AsObject();
            other["iD"] = "other-entry";
            other["details"]!["iD"] = 43;
            var root = new JsonObject { ["futureRoot"] = new JsonObject { ["keep"] = "雪 & unknown" },
                ["installedMods"] = new JsonArray(f.Node.DeepClone(), other.DeepClone()) };
            File.WriteAllText(library.Install.LibraryJsonPath, root.ToJsonString(), new UTF8Encoding(true));
            library = ModLibrary.Load(library.Install);
            Directory.CreateDirectory(Path.GetDirectoryName(library.Install.UserInfoPath)!);
            File.WriteAllText(library.Install.UserInfoPath, "intentionally invalid JSON; must not be loaded");
            var userBytes = File.ReadAllBytes(library.Install.UserInfoPath);
            var original = File.ReadAllBytes(library.Install.LibraryJsonPath);
            var plan = ServerEntryRemoval.Preview(library, library.Entries[0]);
            var backup = ServerEntryRemoval.ApplyCore(plan, true, Environment(f));
            var saved = ModLibrary.Load(library.Install);
            Check(saved.Entries.Count == 1 && JsonNode.DeepEquals(saved.Entries[0].Node, other));
            Check(JsonNode.DeepEquals(saved.LibraryRoot["futureRoot"], root["futureRoot"]));
            Check(File.ReadAllBytes(Path.Combine(backup, "library.json")).SequenceEqual(original));
            Check(File.ReadAllBytes(Path.Combine(backup, "library-before-swap.json")).SequenceEqual(original));
            Check(File.ReadAllBytes(library.Install.UserInfoPath).SequenceEqual(userBytes));
            Check(File.ReadAllBytes(library.Install.LibraryJsonPath).AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }));
            Check(File.Exists(Path.Combine(f.Install.ModsUserDataDir, "removed-content", "Module", "sample.bin")));
        });
        test("stale server removal requires stopped-server confirmation and rejects a running local server", f =>
        {
            var library = Missing(f);
            var plan = ServerEntryRemoval.Preview(library, library.Entries.Single());
            Throws<IOException>(() => ServerEntryRemoval.ApplyCore(plan, false, Environment(f)));
            Throws<IOException>(() => ServerEntryRemoval.ApplyCore(plan, true, Environment(f, running: () => true)));
            Check(File.ReadAllBytes(library.Install.LibraryJsonPath).SequenceEqual(plan.Original));
        });
        test("server entry cleanup rejects present content, another revision and a file occupying the folder name", f =>
        {
            var source = new GameInstall(f.Install.LibraryJsonPath, GameLibraryKind.Server);
            var library = ModLibrary.Load(source);
            Throws<IOException>(() => ServerEntryRemoval.Preview(library, library.Entries.Single()));
            library = Missing(f);
            var other = Path.Combine(source.GameModsDir, "42_101");
            Directory.CreateDirectory(other);
            Throws<IOException>(() => ServerEntryRemoval.Preview(library, library.Entries.Single()));
            Directory.Move(other, Path.Combine(source.ModsUserDataDir, "other-revision"));
            File.WriteAllText(f.Folder, "a file is present");
            Throws<IOException>(() => ServerEntryRemoval.Preview(library, library.Entries.Single()));
        });
        test("server entry cleanup rejects Pending, an unsafe path, foreign entries and ambiguous IDs", f =>
        {
            var library = Missing(f);
            Throws<IOException>(() => ServerEntryRemoval.Preview(library, f.Entry));
            f.Status("Pending"); f.SaveLibrary();
            library = ModLibrary.Load(library.Install);
            Throws<IOException>(() => ServerEntryRemoval.Preview(library, library.Entries.Single()));
            f.Status("Invalid"); f.Node["pathOnDisk"] = "../42_100"; f.SaveLibrary();
            library = ModLibrary.Load(library.Install);
            Throws<IOException>(() => ServerEntryRemoval.Preview(library, library.Entries.Single()));
            f.Node["pathOnDisk"] = "83374/42_100";
            File.WriteAllText(library.Install.LibraryJsonPath, new JsonObject
                { ["installedMods"] = new JsonArray(f.Node.DeepClone(), f.Node.DeepClone()) }.ToJsonString());
            library = ModLibrary.Load(library.Install);
            Throws<IOException>(() => ServerEntryRemoval.Preview(library, library.Entries[0]));
        });
        test("server entry cleanup refuses to infer absence from an unavailable mod root", f =>
        {
            var library = Missing(f);
            Directory.Move(library.Install.ModsRoot, Path.Combine(library.Install.ModsUserDataDir, "unavailable-root"));
            Throws<IOException>(() => ServerEntryRemoval.Preview(library, library.Entries.Single()));
        });
        test("server entry cleanup accepts a missing game-ID directory only when its parent is reachable", f =>
        {
            var library = Missing(f);
            Directory.Move(library.Install.GameModsDir, Path.Combine(library.Install.ModsUserDataDir, "removed-game-root"));
            var plan = ServerEntryRemoval.Preview(library, library.Entries.Single());
            ServerEntryRemoval.ApplyCore(plan, true, Environment(f));
            Check(ModLibrary.Load(library.Install).Entries.Count == 0);
        });
        test("server entry cleanup refuses a remaining temporary download", f =>
        {
            var library = Missing(f);
            var temp = Path.Combine(library.Install.GameModsDir, ".temp", "remaining.zip.tmp");
            Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
            File.WriteAllText(temp, "partial download");
            f.Node["downloadInfo"] = new JsonObject { ["tempFile"] = temp };
            f.SaveLibrary(); library = ModLibrary.Load(library.Install);
            Throws<IOException>(() => ServerEntryRemoval.Preview(library, library.Entries.Single()));
            Check(File.ReadAllText(temp) == "partial download");
        });
        test("server entry cleanup aborts if a folder reappears before commit", f =>
        {
            var library = Missing(f);
            var plan = ServerEntryRemoval.Preview(library, library.Entries.Single());
            Throws<IOException>(() => ServerEntryRemoval.ApplyCore(plan, true, Environment(f, phase =>
            { if (phase == "before-commit") Directory.CreateDirectory(f.Folder); })));
            Check(File.ReadAllBytes(library.Install.LibraryJsonPath).SequenceEqual(plan.Original));
        });
        test("server entry cleanup rejects a library changed after preview", f =>
        {
            var library = Missing(f);
            var plan = ServerEntryRemoval.Preview(library, library.Entries.Single());
            File.AppendAllText(library.Install.LibraryJsonPath, " ");
            var changed = File.ReadAllBytes(library.Install.LibraryJsonPath);
            Throws<IOException>(() => ServerEntryRemoval.ApplyCore(plan, true, Environment(f)));
            Check(File.ReadAllBytes(library.Install.LibraryJsonPath).SequenceEqual(changed));
        });
        test("server entry cleanup preserves an external replacement made before commit", f =>
        {
            var library = Missing(f);
            var plan = ServerEntryRemoval.Preview(library, library.Entries.Single());
            var concurrent = plan.Original.Concat(Encoding.UTF8.GetBytes(" ")).ToArray();
            var replaced = false;
            Throws<IOException>(() => ServerEntryRemoval.ApplyCore(plan, true, Environment(f, phase =>
            {
                if (phase != "before-commit") return;
                var next = library.Install.LibraryJsonPath + ".external";
                File.WriteAllBytes(next, concurrent);
                File.Replace(next, library.Install.LibraryJsonPath, null);
                replaced = true;
            })));
            Check(replaced);
            Check(File.ReadAllBytes(library.Install.LibraryJsonPath).SequenceEqual(concurrent));
        });
        test("server entry cleanup rolls back when content reappears after replacement", f =>
        {
            var library = Missing(f);
            var plan = ServerEntryRemoval.Preview(library, library.Entries.Single());
            Throws<IOException>(() => ServerEntryRemoval.ApplyCore(plan, true, Environment(f, phase =>
            { if (phase == "replaced") Directory.CreateDirectory(f.Folder); })));
            Check(File.ReadAllBytes(library.Install.LibraryJsonPath).SequenceEqual(plan.Original));
        });
        test("server entry cleanup preserves an external replacement made after its swap", f =>
        {
            var library = Missing(f);
            var plan = ServerEntryRemoval.Preview(library, library.Entries.Single());
            var concurrent = plan.Original.Concat(Encoding.UTF8.GetBytes(" ")).ToArray();
            var replaced = false;
            Throws<IOException>(() => ServerEntryRemoval.ApplyCore(plan, true, Environment(f, phase =>
            {
                if (phase != "replaced") return;
                var next = library.Install.LibraryJsonPath + ".external";
                File.WriteAllBytes(next, concurrent);
                File.Replace(next, library.Install.LibraryJsonPath, null);
                replaced = true;
            })));
            Check(replaced);
            Check(File.ReadAllBytes(library.Install.LibraryJsonPath).SequenceEqual(concurrent));
        });
        test("server entry cleanup leaves the library untouched when a writer holds it", f =>
        {
            var library = Missing(f);
            var plan = ServerEntryRemoval.Preview(library, library.Entries.Single());
            using (var writer = new FileStream(library.Install.LibraryJsonPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
                Throws<IOException>(() => ServerEntryRemoval.ApplyCore(plan, true, Environment(f)));
            Check(File.ReadAllBytes(library.Install.LibraryJsonPath).SequenceEqual(plan.Original));
        });
        test("server entry cleanup leaves a read-only library intact", f =>
        {
            var library = Missing(f);
            var plan = ServerEntryRemoval.Preview(library, library.Entries.Single());
            File.SetAttributes(library.Install.LibraryJsonPath, FileAttributes.ReadOnly);
            try
            {
                Throws<IOException>(() => ServerEntryRemoval.ApplyCore(plan, true, Environment(f)));
                Check(File.ReadAllBytes(library.Install.LibraryJsonPath).SequenceEqual(plan.Original));
            }
            finally { File.SetAttributes(library.Install.LibraryJsonPath, FileAttributes.Normal); }
        });
        test("stale server action is available for missing entries while resets and protocol/client writes remain blocked", f =>
        {
            var library = Missing(f);
            var vm = new MainViewModel(new AppSettings(Path.Combine(f.Install.ModsUserDataDir, "test-settings.json")), false);
            vm.SelectedInstall = library.Install;
            PumpUntil(() => !vm.IsBusy && vm.Rows.Count == 1);
            vm.SelectedRow = vm.Rows.Single();
            Check(vm.ShowServerEntryRemoval && vm.RemoveStaleServerEntryCommand.CanExecute(null));
            Check(!vm.ResetSelectedCommand.CanExecute(null) && !vm.RemoveSelectedCommand.CanExecute(null));
            Check(!f.Install.CanRemoveServerEntries && new GameInstall(@"\\example.invalid\servers\ShooterGame\ModsUserData\83374\library.json",
                GameLibraryKind.Server).CanRemoveServerEntries);
            var remote = GameInstall.FromRemote(new RemoteProfile("Fixture", "example.invalid", 22, "fixture", RemoteProtocol.Sftp,
                "/ModsUserData/83374/library.json", "/Mods"));
            Check(!remote.CanRemoveServerEntries);
            Throws<InvalidOperationException>(() => ServerEntryRemoval.Preview(ModLibrary.Load(f.Install), ModLibrary.Load(f.Install).Entries[0]));
        });
        test("server removal scopes every process guard to the selected library and permits unrelated servers", f =>
        {
            var library = Missing(f);
            var plan = ServerEntryRemoval.Preview(library, library.Entries.Single());
            var checks = 0;
            var unrelated = Path.Combine(library.Install.BinariesDir, "..", "OtherServer", "ArkAscendedServer.exe");
            ServerEntryRemoval.ApplyCore(plan, true, new ServerEntryRemoval.RemovalEnvironment
            {
                BackupRoot = Path.Combine(f.Install.ModsUserDataDir, "test-backups"),
                IsServerRunning = source =>
                {
                    Check(ReferenceEquals(source, library.Install)); checks++;
                    return GameProcess.IsServerRunning(source, [unrelated]);
                }
            });
            Check(checks == 3 && ModLibrary.Load(library.Install).Entries.Count == 0);
        });
        test("server removal blocks the selected executable before creating a backup", f =>
        {
            var library = Missing(f);
            var plan = ServerEntryRemoval.Preview(library, library.Entries.Single());
            var backup = Path.Combine(f.Install.ModsUserDataDir, "test-backups");
            var selected = Path.Combine(library.Install.BinariesDir, "ArkAscendedServer.exe");
            Throws<IOException>(() => ServerEntryRemoval.ApplyCore(plan, true, new ServerEntryRemoval.RemovalEnvironment
            {
                BackupRoot = backup,
                IsServerRunning = source => GameProcess.IsServerRunning(source, [selected])
            }));
            Check(!Directory.Exists(backup) && File.ReadAllBytes(library.Install.LibraryJsonPath).SequenceEqual(plan.Original));
        });
        foreach (var boundary in new[] { "before-commit", "replaced" })
            test($"selected server starting at {boundary} aborts or restores removal", f =>
            {
                var library = Missing(f);
                var plan = ServerEntryRemoval.Preview(library, library.Entries.Single());
                var active = new List<string?> { Path.Combine(library.Install.BinariesDir, "..", "OtherServer", "ArkAscendedServer.exe") };
                Throws<IOException>(() => ServerEntryRemoval.ApplyCore(plan, true, new ServerEntryRemoval.RemovalEnvironment
                {
                    BackupRoot = Path.Combine(f.Install.ModsUserDataDir, "test-backups"),
                    IsServerRunning = source => GameProcess.IsServerRunning(source, active),
                    Checkpoint = stage =>
                    {
                        if (stage == boundary) active.Add(Path.Combine(library.Install.BinariesDir, "ArkAscendedServer.exe"));
                    }
                }));
                Check(File.ReadAllBytes(library.Install.LibraryJsonPath).SequenceEqual(plan.Original));
            });
    }
}
