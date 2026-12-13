using System.Diagnostics;
using System.IO;
using System.Text.Json;
using AsaModDoctor.Core;
using static AsaModDoctor.RegressionTests.Program;

namespace AsaModDoctor.RegressionTests;

internal static class KeyStoreTests
{
    private const string NativeTestKey = "synthetic-native-api-key-π";
    internal static int ReadSavedFromChild(string target)
    {
        if (!target.StartsWith("AsaModDoctor/Tests/", StringComparison.Ordinal)) return 2;
        try
        {
            var session = new CurseForgeSession(new WindowsApiKeyStore(target)); session.LoadSavedKey();
            var valid = session.ApiKey == NativeTestKey && session.HasSavedKey && !session.SavedKeyUnavailable;
            Console.WriteLine(valid ? "Isolated saved credential restored in a new process." : "Isolated credential restoration failed.");
            return valid ? 0 : 1;
        }
        catch { Console.WriteLine("Isolated credential restoration unavailable."); return 1; }
    }
    internal static void Run(Action<string, Action<Fixture>> test)
    {
        test("typing and importing an API key do not save it without a user action", f =>
        {
            var store = new MemoryStore(); var session = new CurseForgeSession(store);
            session.SetKey("synthetic-key");
            var path = Path.Combine(f.Install.ModsUserDataDir, "key-config.json");
            File.WriteAllText(path, "{\"apiKey\":\"synthetic-imported-key\"}");
            var load = session.LoadConfigAsync(path, CancellationToken.None); PumpUntil(() => load.IsCompleted); load.GetAwaiter().GetResult();
            Check(session.ApiKey == "synthetic-imported-key" && !session.HasSavedKey && store.Writes == 0 && store.Reads == 0);
        });
        test("explicit local save restores the key in a new application session", f =>
        {
            var store = new MemoryStore(); var first = new CurseForgeSession(store);
            first.RememberKey("synthetic-saved-key");
            var restored = new CurseForgeSession(store); restored.LoadSavedKey();
            Check(restored.ApiKey == "synthetic-saved-key" && restored.HasSavedKey && restored.SavedKeyMatches("synthetic-saved-key"));
            Check(store.Writes == 1 && !restored.SavedKeyUnavailable);
        });
        test("session replacement does not overwrite a saved key until explicitly saved", f =>
        {
            var store = new MemoryStore(); var session = new CurseForgeSession(store);
            session.RememberKey("synthetic-old"); session.SetKey("synthetic-new");
            var restored = new CurseForgeSession(store); restored.LoadSavedKey();
            Check(restored.ApiKey == "synthetic-old" && session.ApiKey == "synthetic-new" && !session.SavedKeyMatches(session.ApiKey));
            session.RememberKey(session.ApiKey); restored.LoadSavedKey();
            Check(restored.ApiKey == "synthetic-new" && store.Writes == 2);
        });
        test("forgetting a saved key preserves session use and removes next-start restoration", f =>
        {
            var store = new MemoryStore(); var session = new CurseForgeSession(store); session.RememberKey("synthetic-key");
            session.ForgetSavedKey();
            Check(session.ApiKey == "synthetic-key" && !session.HasSavedKey && !session.SavedKeyMatches("synthetic-key"));
            var next = new CurseForgeSession(store); next.LoadSavedKey();
            Check(!next.HasApiKey && !next.HasSavedKey && !next.SavedKeyUnavailable);
        });
        test("failed credential writes preserve the previous saved key and current session key", f =>
        {
            var store = new MemoryStore(); var session = new CurseForgeSession(store); session.RememberKey("synthetic-old");
            store.FailWrite = true;
            Throws<IOException>(() => session.RememberKey("synthetic-new"));
            Check(session.ApiKey == "synthetic-new" && session.HasSavedKey && session.SavedKeyMatches("synthetic-old"));
            var restored = new CurseForgeSession(store); restored.LoadSavedKey();
            Check(restored.ApiKey == "synthetic-old");
            store.FailDelete = true; Throws<IOException>(() => session.ForgetSavedKey());
            Check(session.HasSavedKey);
        });
        test("unavailable and invalid saved credentials do not prevent session-only use", f =>
        {
            var store = new MemoryStore { FailRead = true }; var session = new CurseForgeSession(store); session.LoadSavedKey();
            Check(session.SavedKeyUnavailable && !session.HasApiKey);
            session.SetKey("synthetic-session"); Check(session.HasApiKey);
            store.FailRead = false; store.Value = "invalid\ncredential"; session.LoadSavedKey();
            Check(session.SavedKeyUnavailable && session.HasSavedKey && session.ApiKey == "synthetic-session");
            session.ForgetSavedKey(); Check(!session.SavedKeyUnavailable && !session.HasSavedKey && session.HasApiKey);
        });
        test("saved secrets are absent from profile serialization and mod metadata", f =>
        {
            var before = File.ReadAllBytes(f.Install.LibraryJsonPath);
            var session = new CurseForgeSession(new MemoryStore()); session.RememberKey("synthetic-private-key");
            var settings = new AppSettings(Path.Combine(f.Install.ModsUserDataDir, "test-settings.json"))
                { Sources = [SourceProfile.From(f.Install)] };
            Check(settings.Save());
            Check(!JsonSerializer.Serialize(session).Contains("synthetic-private-key") && !session.ToString().Contains("synthetic-private-key"));
            Check(!File.ReadAllText(Path.Combine(f.Install.ModsUserDataDir, "test-settings.json")).Contains("synthetic-private-key"));
            Check(File.ReadAllBytes(f.Install.LibraryJsonPath).SequenceEqual(before));
        });
        test("Windows credential storage survives a new process and deletes only the isolated target", f =>
        {
            var target = "AsaModDoctor/Tests/" + Guid.NewGuid().ToString("N"); var store = new WindowsApiKeyStore(target);
            try
            {
                Check(store.Read() is null);
                var session = new CurseForgeSession(store); session.RememberKey(NativeTestKey);
                var start = new ProcessStartInfo("dotnet")
                { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true };
                start.ArgumentList.Add(typeof(Program).Assembly.Location); start.ArgumentList.Add("--credential-read-check"); start.ArgumentList.Add(target);
                using var child = Process.Start(start) ?? throw new IOException("Could not start isolated credential reader.");
                if (!child.WaitForExit(15000)) { child.Kill(); throw new TimeoutException("Isolated credential reader timed out."); }
                Check(child.ExitCode == 0);
                session.RememberKey("synthetic-replaced-key"); Check(store.Read() == "synthetic-replaced-key");
                Throws<IOException>(() => session.RememberKey(new string('x', 2000)));
                Check(store.Read() == "synthetic-replaced-key");
                session.ForgetSavedKey(); Check(store.Read() is null && session.HasApiKey);
                store.Delete();
            }
            finally { store.Delete(); }
        });
    }
    internal sealed class MemoryStore : ICurseForgeKeyStore
    {
        internal string? Value { get; set; }
        internal bool FailRead { get; set; }
        internal bool FailWrite { get; set; }
        internal bool FailDelete { get; set; }
        internal int Reads { get; private set; }
        internal int Writes { get; private set; }
        public string? Read() { Reads++; if (FailRead) throw new IOException("Test store unavailable."); return Value; }
        public void Save(string key) { if (FailWrite) throw new IOException("Test store unavailable."); Writes++; Value = key; }
        public void Delete() { if (FailDelete) throw new IOException("Test store unavailable."); Value = null; }
    }
}
