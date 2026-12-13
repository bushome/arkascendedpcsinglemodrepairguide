using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AsaModDoctor.Core;
using static AsaModDoctor.RegressionTests.Program;

namespace AsaModDoctor.RegressionTests;

internal static class ReferenceTests
{
    internal static JsonObject File(Fixture f)
    {
        return new JsonObject
        {
            ["id"] = 100L, ["modId"] = 42L, ["gameId"] = 83374L, ["isAvailable"] = true,
            ["fileName"] = "fixture-windows-2.zip", ["fileStatus"] = 4L, ["releaseType"] = 1L,
            ["fileSizeOnDisk"] = 8L, ["fileDate"] = "2026-11-18T00:00:00Z",
            ["modules"] = f.Node["installedFile"]!["modules"]!.DeepClone(),
        };
    }
    private static PublicTarget Target(JsonObject file, PublicPlatform platform = PublicPlatform.Windows)
    {
        using var document = JsonDocument.Parse(file.ToJsonString());
        return CurseForgeClient.ParseFile(document.RootElement, 42, file["id"]!.GetValue<long>(), platform);
    }
    internal static T Await<T>(Task<T> task) { PumpUntil(() => task.IsCompleted); return task.GetAwaiter().GetResult(); }
    private static void Await(Task task) { PumpUntil(() => task.IsCompleted); task.GetAwaiter().GetResult(); }

    internal static void Run(Action<string, Action<Fixture>> test)
    {
        test("public lookup uses authenticated fixed-origin platform requests and exact file lookup", f =>
        {
            var handler = new ApiHandler(File(f)); using var client = new CurseForgeClient(handler);
            var target = Await(client.LookupAsync(42, PublicPlatform.Windows, "synthetic-key", CancellationToken.None));
            Check(target.FileId == 100 && target.InstalledSize == 8 && target.Modules.Count == 1);
            Check(handler.Requests.SequenceEqual(new[] { "/v1/mods/42", "/v1/mods/42/files/100" }));
            Check(handler.HeadersValid && handler.PlatformHeaders.All(p => p == "windows"));
        });
        test("platform header and archive role distinguish clients GDK and dedicated servers", f =>
        {
            foreach (var platform in Enum.GetValues<PublicPlatform>())
            {
                var file = File(f); file["fileName"] = platform switch
                {
                    PublicPlatform.WindowsServer => "fixture-windowsserver-2.zip", PublicPlatform.LinuxServer => "fixture-linuxserver-2.zip", _ => "fixture-windows-2.zip",
                };
                var handler = new ApiHandler(file); using var client = new CurseForgeClient(handler);
                Check(Await(client.LookupAsync(42, platform, "synthetic-key", CancellationToken.None)).Platform == platform);
                Check(handler.PlatformHeaders.All(p => p == CurseForgeClient.PlatformHeader(platform)));
            }
            var wrong = File(f); wrong["fileName"] = "fixture-windowsserver-2.zip";
            Throws<IOException>(() => Target(wrong));
        });
        test("lookup rejects a missing or ambiguous main file rather than sorting by numeric IDs", f =>
        {
            foreach (var mode in new[] { "missing", "duplicate", "other-game" })
            {
                var handler = new ApiHandler(File(f)) { ModEdit = mod =>
                {
                    if (mode == "missing") mod["mainFileId"] = 999999L;
                    else if (mode == "duplicate") mod["latestFiles"]!.AsArray().Add(mod["latestFiles"]![0]!.DeepClone());
                    else mod["gameId"] = 123L;
                }};
                using var client = new CurseForgeClient(handler);
                Throws<IOException>(() => Await(client.LookupAsync(42, PublicPlatform.Windows, "synthetic-key", CancellationToken.None)));
            }
        });
        test("lookup rejects restricted unavailable early-access and non-Release references", f =>
        {
            foreach (var mode in new[] { "review", "beta", "early", "unavailable", "identity" })
            {
                var file = File(f);
                if (mode == "review") file["fileStatus"] = 11L;
                if (mode == "beta") file["releaseType"] = 2L;
                if (mode == "early") file["isEarlyAccessContent"] = true;
                if (mode == "unavailable") file["isAvailable"] = false;
                if (mode == "identity") file["modId"] = 999L;
                Throws<IOException>(() => Target(file));
            }
        });
        test("API modules require complete unique contained fingerprints and installed size", f =>
        {
            foreach (var mode in new[] { "size", "missing", "unsafe", "duplicate", "overlap", "overflow" })
            {
                var file = File(f);
                if (mode == "size") file["fileSizeOnDisk"] = null;
                if (mode == "missing") file["modules"]![0]!.AsObject().Remove("fingerprint");
                if (mode == "unsafe") file["modules"]![0]!["name"] = "../outside";
                if (mode == "duplicate") file["modules"]!.AsArray().Add(file["modules"]![0]!.DeepClone());
                if (mode == "overlap") file["modules"]!.AsArray().Add(new JsonObject { ["name"] = "Module/nested", ["fingerprint"] = 1L });
                if (mode == "overflow") file["modules"]![0]!["fingerprint"] = (long)uint.MaxValue + 1;
                Throws<IOException>(() => Target(file));
            }
        });
        test("API status failures omit bodies credentials and redirect targets", f =>
        {
            foreach (var status in new[] { 401, 403, 404, 429, 500, 302 })
            {
                var handler = new ApiHandler(File(f)) { Status = status }; using var client = new CurseForgeClient(handler);
                try { Await(client.LookupAsync(42, PublicPlatform.Windows, "synthetic-key", CancellationToken.None)); throw new Exception("Failure status accepted"); }
                catch (IOException error) { Check(!error.Message.Contains("secret-response-body") && !error.Message.Contains("synthetic-key")); }
                Check(handler.Requests.Count == 1);
            }
        });
        test("mismatched mod and full-file API records invalidate the target", f =>
        {
            var handler = new ApiHandler(File(f)) { FullEdit = file => file["modules"]![0]!["fingerprint"] = 123L };
            using var client = new CurseForgeClient(handler);
            Throws<IOException>(() => Await(client.LookupAsync(42, PublicPlatform.Windows, "synthetic-key", CancellationToken.None)));
        });
        test("lookup cancellation is propagated and not turned into a successful cache result", f =>
        {
            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            using var client = new CurseForgeClient(new ApiHandler(File(f)));
            Throws<OperationCanceledException>(() => Await(client.LookupAsync(42, PublicPlatform.Windows, "synthetic-key", canceled.Token)));
        });
        test("oversized malformed and timed-out API responses never expose content", f =>
        {
            foreach (var mode in new[] { "oversized", "malformed", "timeout" })
            {
                using var client = new CurseForgeClient(new FailureHandler(mode));
                try { Await(client.LookupAsync(42, PublicPlatform.Windows, "synthetic-key", CancellationToken.None)); throw new Exception("Invalid response accepted"); }
                catch (IOException error) { Check(!error.Message.Contains("secret-response-body") && !error.Message.Contains("synthetic-key")); }
            }
        });
        test("reference verification uses live fingerprints even when cached fingerprints are wrong", f =>
        {
            var target = Target(File(f)); f.Node["installedFile"]!["modules"]![0]!["fingerprint"] = 0L; f.Status("OutOfDate"); f.SaveLibrary();
            var original = System.IO.File.ReadAllBytes(f.Install.LibraryJsonPath);
            Directory.CreateDirectory(Path.GetDirectoryName(f.Install.UserInfoPath)!); System.IO.File.WriteAllText(f.Install.UserInfoPath, "not JSON; must not be read");
            var catalog = new Catalog(target); var library = ModLibrary.Load(f.Install);
            var result = Await(ReferenceVerification.VerifyAsync(library, library.Entries.Single(), target, catalog, "synthetic-key", null, null, null, CancellationToken.None));
            Check(result.Match && catalog.Calls == 2 && library.UserInfoRoot is null);
            Check(System.IO.File.ReadAllBytes(f.Install.LibraryJsonPath).SequenceEqual(original));
            Check(library.Entries.Single().Status == "OutOfDate" && library.Entries.Single().Modules.Single().Fingerprint == 0);
        });
        test("cached file matches cannot override different live fingerprints or size", f =>
        {
            f.SaveLibrary(); var library = ModLibrary.Load(f.Install);
            foreach (var mode in new[] { "hash", "size" })
            {
                var file = File(f);
                if (mode == "hash") file["modules"]![0]!["fingerprint"] = 0L; else file["fileSizeOnDisk"] = 9L;
                var target = Target(file);
                var result = Await(ReferenceVerification.VerifyAsync(library, library.Entries.Single(), target, new Catalog(target), "synthetic-key", null, null, null, CancellationToken.None));
                Check(result.State == FingerprintState.Mismatch);
            }
        });
        test("different API target is reported without hashing or pretending a metadata edit installs it", f =>
        {
            var file = File(f); file["id"] = 101L; var target = Target(file); var library = ModLibrary.Load(f.Install); var catalog = new Catalog(target);
            var result = Await(ReferenceVerification.VerifyAsync(library, library.Entries.Single(), target, catalog, "synthetic-key", null, null, null, CancellationToken.None));
            Check(result.State == FingerprintState.Unavailable && result.Detail.Contains("different") && catalog.Calls == 0);
        });
        test("target changes before or after hashing discard the reference result", f =>
        {
            var target = Target(File(f)); var other = target with { FileId = 101 }; var library = ModLibrary.Load(f.Install);
            foreach (var threshold in new[] { 1, 2 })
            {
                var catalog = new Catalog(target) { ChangeAt = threshold, Changed = other };
                var result = Await(ReferenceVerification.VerifyAsync(library, library.Entries.Single(), target, catalog, "synthetic-key", null, null, null, CancellationToken.None));
                Check(result.State == FingerprintState.ChangedDuringScan);
            }
        });
        test("changed foreign and canceled local reference checks do not modify metadata", f =>
        {
            var target = Target(File(f)); var library = ModLibrary.Load(f.Install);
            var foreign = new ModEntry(library.Entries.Single().Node.DeepClone().AsObject());
            Check(Await(ReferenceVerification.VerifyAsync(library, foreign, target, new Catalog(target), "synthetic-key", null, null, null, CancellationToken.None)).State == FingerprintState.Unavailable);
            using var canceled = new CancellationTokenSource(); canceled.Cancel();
            Throws<OperationCanceledException>(() => Await(ReferenceVerification.VerifyAsync(library, library.Entries.Single(), target, new Catalog(target), "synthetic-key", null, null, null, canceled.Token)));
            System.IO.File.AppendAllText(f.Install.LibraryJsonPath, " ");
            Check(Await(ReferenceVerification.VerifyAsync(library, library.Entries.Single(), target, new Catalog(target), "synthetic-key", null, null, null, CancellationToken.None)).State == FingerprintState.ChangedDuringScan);
        });
        test("reference checks detect a library change during hashing", f =>
        {
            var target = Target(File(f)); var library = ModLibrary.Load(f.Install); var changed = false;
            var progress = new InlineProgress(() => { if (!changed) { changed = true; System.IO.File.AppendAllText(f.Install.LibraryJsonPath, " "); } });
            var result = Await(ReferenceVerification.VerifyAsync(library, library.Entries.Single(), target, new Catalog(target), "synthetic-key", null, progress, null, CancellationToken.None));
            Check(result.State == FingerprintState.ChangedDuringScan);
        });
        test("unreferenced installed files prevent complete live-reference coverage", f =>
        {
            System.IO.File.WriteAllBytes(Path.Combine(f.Folder, "unreferenced.bin"), [1]);
            var file = File(f); file["fileSizeOnDisk"] = 9L; var target = Target(file); var library = ModLibrary.Load(f.Install);
            var result = Await(ReferenceVerification.VerifyAsync(library, library.Entries.Single(), target, new Catalog(target), "synthetic-key", null, null, null, CancellationToken.None));
            Check(result.State == FingerprintState.Unavailable && result.Detail.Contains("coverage"));
        });
        test("API key config loading is session-only and normal serialization exposes no secret", f =>
        {
            var path = Path.Combine(f.Install.ModsUserDataDir, "api-config.json");
            System.IO.File.WriteAllText(path, "{\"apiKey\":\"synthetic-key\",\"unrelated\":\"do-not-copy\"}", new UTF8Encoding(true));
            var session = new CurseForgeSession(); Await(session.LoadConfigAsync(path, CancellationToken.None));
            Check(session.HasApiKey && session.ApiKey == "synthetic-key");
            Check(!session.ToString().Contains("synthetic-key") && !JsonSerializer.Serialize(session).Contains("synthetic-key"));
            System.IO.File.WriteAllText(path, "{\"apiKey\":\"a\",\"APIKEY\":\"b\"}");
            Throws<IOException>(() => Await(session.LoadConfigAsync(path, CancellationToken.None)));
        });
        test("sanitized live ASR response validates the public reference independently of cached status", f =>
        {
            using var response = JsonDocument.Parse(System.IO.File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "asr-public-reference.json")));
            var target = CurseForgeClient.ParseFile(response.RootElement, 931874, 9642577, PublicPlatform.Windows);
            Check(target.PublicationStatus == "Approved" && target.InstalledSize == 1765616367 && target.Modules.Single().Fingerprint == 4178414037);
            var cached = JsonNode.Parse(System.IO.File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "reported-metadata.json")))!["installedMods"]!.AsArray()
                .OfType<JsonObject>().Select(n => new ModEntry(n)).Single(e => e.ProjectId == 931874);
            Check(cached.InstalledFileStatus == "ReadyForReview" && cached.InstalledFileId == target.FileId);
        });
    }

    internal sealed class Catalog(PublicTarget target) : ICurseForgeCatalog
    {
        public int Calls { get; private set; }
        public int ChangeAt { get; init; } = int.MaxValue;
        public PublicTarget? Changed { get; init; }
        public Task<PublicTarget> LookupAsync(long projectId, PublicPlatform platform, string apiKey, CancellationToken token)
        { token.ThrowIfCancellationRequested(); return Task.FromResult(++Calls >= ChangeAt ? Changed! : target); }
    }
    private sealed class FailureHandler(string mode) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (mode == "timeout") return Task.FromException<HttpResponseMessage>(new TaskCanceledException("secret-response-body synthetic-key"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(mode == "oversized" ? new string('x', 8 * 1024 * 1024 + 1) : "secret-response-body synthetic-key") });
        }
    }
    private sealed class ApiHandler(JsonObject file) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public List<string> PlatformHeaders { get; } = [];
        public bool HeadersValid { get; private set; } = true;
        public int Status { get; init; } = 200;
        public Action<JsonObject>? ModEdit { get; init; }
        public Action<JsonObject>? FullEdit { get; init; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Requests.Add(request.RequestUri!.AbsolutePath);
            HeadersValid &= request.Method == HttpMethod.Get && request.RequestUri.Host == "api.curseforge.com" && request.RequestUri.Scheme == "https" &&
                request.Headers.GetValues("x-api-key").Single() == "synthetic-key" && request.Headers.CacheControl?.NoCache == true;
            PlatformHeaders.Add(request.Headers.GetValues("x-platform").Single());
            var response = new HttpResponseMessage((HttpStatusCode)Status);
            if (Status != 200) { response.Content = new StringContent("secret-response-body synthetic-key"); response.Headers.Location = new Uri("https://example.invalid/key-collector"); return Task.FromResult(response); }
            JsonObject data;
            if (request.RequestUri.AbsolutePath == "/v1/mods/42")
            {
                data = new JsonObject { ["id"] = 42L, ["gameId"] = 83374L, ["status"] = 4L, ["mainFileId"] = file["id"]!.DeepClone(), ["isAvailable"] = true, ["latestFiles"] = new JsonArray(file.DeepClone()) };
                ModEdit?.Invoke(data);
            }
            else { data = file.DeepClone().AsObject(); FullEdit?.Invoke(data); }
            response.Content = new StringContent(new JsonObject { ["data"] = data }.ToJsonString(), Encoding.UTF8, "application/json");
            return Task.FromResult(response);
        }
    }
}
