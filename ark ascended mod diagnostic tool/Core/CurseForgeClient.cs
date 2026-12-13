using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AsaModDoctor.Core;

public enum PublicPlatform { Windows, WindowsGdk, WindowsServer, LinuxServer }

public sealed class CurseForgeSession
{
    private readonly ICurseForgeKeyStore? keyStore;
    private string? savedKey;
    public CurseForgeSession() { }
    internal CurseForgeSession(ICurseForgeKeyStore keyStore) => this.keyStore = keyStore;
    internal string ApiKey { get; private set; } = "";
    public bool HasApiKey => ApiKey.Length > 0;
    public bool CanSaveLocally => keyStore is not null;
    public bool HasSavedKey { get; private set; }
    public bool SavedKeyUnavailable { get; private set; }
    internal bool SavedKeyMatches(string value) => savedKey is not null && value.Trim() == savedKey;
    internal void LoadSavedKey()
    {
        if (keyStore is null) return;
        try
        {
            var key = keyStore.Read();
            savedKey = null;
            HasSavedKey = key is not null;
            if (key is not null) { SetKey(key); savedKey = ApiKey; }
            SavedKeyUnavailable = false;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException)
        { SavedKeyUnavailable = true; savedKey = null; }
    }
    public void RememberKey(string key)
    {
        SetKey(key);
        if (keyStore is null) throw new IOException("Local key storage is not available in this session.");
        keyStore.Save(ApiKey);
        savedKey = ApiKey; HasSavedKey = true; SavedKeyUnavailable = false;
    }
    public void ForgetSavedKey()
    {
        if (keyStore is null) throw new IOException("Local key storage is not available in this session.");
        keyStore.Delete();
        savedKey = null; HasSavedKey = false; SavedKeyUnavailable = false;
    }
    public void SetKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > 4096 || key.Any(char.IsControl))
            throw new ArgumentException("Enter a valid CurseForge Core API key.");
        ApiKey = key.Trim();
    }
    public override string ToString() => "[session API credentials]";
    public async Task LoadConfigAsync(string path, CancellationToken token)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            if (stream.Length > 256 * 1024) throw new IOException();
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            var values = document.RootElement.EnumerateObject().Where(p => p.Name.Equals("apiKey", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (values.Length != 1 || values[0].Value.ValueKind != JsonValueKind.String) throw new IOException();
            SetKey(values[0].Value.GetString() ?? "");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException or ArgumentException or UnauthorizedAccessException)
        { throw new IOException("Could not load an API key from that config. Choose a readable JSON file with an apiKey string."); }
    }
}

public sealed record PublicTarget(long ProjectId, long FileId, string FileName, string PublicationStatus,
    long InstalledSize, DateTimeOffset FileDate, IReadOnlyList<ModuleInfo> Modules, PublicPlatform Platform, DateTimeOffset CheckedAt)
{
    public string Signature => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
    {
        ProjectId, FileId, FileName, PublicationStatus, InstalledSize, FileDate, Platform,
        Modules = Modules.OrderBy(m => m.Name, StringComparer.Ordinal),
    }))));

    internal ModEntry VerificationEntry(ModEntry installed)
    {
        if (installed.ProjectId != ProjectId || installed.InstalledFileId != FileId)
            throw new InvalidDataException("The reference is not the recorded installed file.");
        var node = installed.Node.DeepClone().AsObject();
        node["installedFile"] = new JsonObject
        {
            ["iD"] = FileId, ["modId"] = ProjectId, ["gameId"] = 83374L,
            ["filename"] = FileName, ["displayName"] = FileName, ["fileStatus"] = PublicationStatus,
            ["releaseType"] = "Release", ["fileSizeOnDisk"] = InstalledSize,
            ["modules"] = new JsonArray(Modules.Select(m => (JsonNode)new JsonObject
                { ["name"] = m.Name, ["fingerprint"] = (long)m.Fingerprint }).ToArray()),
        };
        return new ModEntry(node);
    }
}

public interface ICurseForgeCatalog
{
    Task<PublicTarget> LookupAsync(long projectId, PublicPlatform platform, string apiKey, CancellationToken token);
}

/// <summary>Metadata-only, fixed-origin, authenticated reads. No archive or player-token access.</summary>
public sealed class CurseForgeClient : ICurseForgeCatalog, IDisposable
{
    private readonly HttpClient http;
    public CurseForgeClient() : this(new HttpClientHandler { AllowAutoRedirect = false }) { }
    internal CurseForgeClient(HttpMessageHandler handler) => http = new HttpClient(handler)
        { BaseAddress = new Uri("https://api.curseforge.com/"), Timeout = TimeSpan.FromSeconds(20) };

    public static string PlatformHeader(PublicPlatform platform) => platform switch
    {
        PublicPlatform.Windows => "windows", PublicPlatform.WindowsGdk => "windows_gdk",
        PublicPlatform.WindowsServer => "windows_server", PublicPlatform.LinuxServer => "linux_server",
        _ => throw new ArgumentException("Choose a supported platform."),
    };
    public static bool IsServer(PublicPlatform platform) => platform is PublicPlatform.WindowsServer or PublicPlatform.LinuxServer;

    public static PublicPlatform? InferPlatform(GameInstall source, ModEntry entry)
    {
        var role = ArchiveRole(entry.InstalledArchiveName.Length > 0 ? entry.InstalledArchiveName : entry.InstalledFileName);
        if (source.IsServer) return role is "windowsserver" ? PublicPlatform.WindowsServer : role is "linuxserver" ? PublicPlatform.LinuxServer : null;
        if (source.Platform == GamePlatform.Xbox) return PublicPlatform.WindowsGdk;
        if (source.Platform == GamePlatform.Steam || role == "windows") return PublicPlatform.Windows;
        return null;
    }

    public async Task<PublicTarget> LookupAsync(long projectId, PublicPlatform platform, string apiKey, CancellationToken token)
    {
        if (projectId <= 0 || !Enum.IsDefined(platform)) throw new ArgumentException("Choose a valid project and platform.");
        var credentials = new CurseForgeSession(); credentials.SetKey(apiKey);
        try
        {
            using var modDocument = await ReadAsync($"v1/mods/{projectId}", platform, credentials.ApiKey, token);
            var mod = modDocument.RootElement.GetProperty("data");
            if (Number(mod, "id") != projectId || Number(mod, "gameId") != 83374 || Number(mod, "status") != 4 || !Flag(mod, "isAvailable"))
                throw new IOException("The API did not return an available approved ASA project for this request.");
            var mainId = Number(mod, "mainFileId");
            if (mainId <= 0 || !mod.TryGetProperty("latestFiles", out var list) || list.ValueKind != JsonValueKind.Array)
                throw new IOException("No current public target was returned for this platform.");
            var main = list.EnumerateArray().Where(f => Number(f, "id") == mainId).ToArray();
            if (main.Length != 1) throw new IOException("The API's main-file reference is missing or ambiguous; no target was selected.");
            var selected = ParseFile(main[0], projectId, mainId, platform);
            using var fileDocument = await ReadAsync($"v1/mods/{projectId}/files/{mainId}", platform, credentials.ApiKey, token);
            var full = ParseFile(fileDocument.RootElement.GetProperty("data"), projectId, mainId, platform);
            if (selected.Signature != full.Signature)
                throw new IOException("The API file records changed or disagree. Repeat the lookup before verification.");
            return full;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { throw new IOException("CurseForge metadata lookup timed out. Try again."); }
        catch (HttpRequestException) { throw new IOException("CurseForge metadata could not be reached. Check the connection and try again."); }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException or FormatException or OverflowException)
        { throw new IOException("CurseForge returned incomplete or unsupported file metadata. No target was accepted."); }
    }

    private async Task<JsonDocument> ReadAsync(string path, PublicPlatform platform, string key, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var requestToken = deadline.Token;
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Add("x-api-key", key); request.Headers.Add("x-platform", PlatformHeader(platform));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestToken);
        if (!response.IsSuccessStatusCode)
            throw new IOException(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "CurseForge rejected the API key or this key lacks access to the requested metadata.",
                HttpStatusCode.NotFound => "CurseForge did not expose this project/file. It may be private, removed, or unavailable to this API key.",
                HttpStatusCode.TooManyRequests => "CurseForge rate limit reached. Wait before trying again.",
                _ => "CurseForge metadata request failed. Try again later.",
            });
        const int limit = 8 * 1024 * 1024;
        if (response.Content.Headers.ContentLength > limit) throw new IOException("CurseForge metadata exceeded the size limit.");
        await using var input = await response.Content.ReadAsStreamAsync(requestToken);
        using var memory = new MemoryStream(); var buffer = new byte[65536];
        int read;
        while ((read = await input.ReadAsync(buffer, requestToken)) > 0)
        {
            if (memory.Length + read > limit) throw new IOException("CurseForge metadata exceeded the size limit.");
            memory.Write(buffer, 0, read);
        }
        return JsonDocument.Parse(memory.ToArray());
    }

    internal static PublicTarget ParseFile(JsonElement file, long projectId, long fileId, PublicPlatform platform)
    {
        var status = Number(file, "fileStatus");
        if (Number(file, "id") != fileId || Number(file, "modId") != projectId || Number(file, "gameId") != 83374 ||
            status is not (4 or 10) || Number(file, "releaseType") != 1 || !Flag(file, "isAvailable") || Flag(file, "isEarlyAccessContent"))
            throw new IOException("The API reference is not an available public Release build for this project.");
        var name = Text(file, "fileName"); var role = ArchiveRole(name);
        var matches = platform switch
        {
            PublicPlatform.Windows => role == "windows",
            PublicPlatform.WindowsGdk => role is "windows" or "windowsgdk",
            PublicPlatform.WindowsServer => role == "windowsserver",
            PublicPlatform.LinuxServer => role == "linuxserver", _ => false,
        };
        if (!matches || name.Any(char.IsControl) || name.Contains('/') || name.Contains('\\'))
            throw new IOException("The returned archive does not match the requested client/server platform.");
        var size = Number(file, "fileSizeOnDisk");
        if (size <= 0 || !DateTimeOffset.TryParse(Text(file, "fileDate"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ||
            !file.TryGetProperty("modules", out var modules) || modules.ValueKind != JsonValueKind.Array || modules.GetArrayLength() is < 1 or > 512)
            throw new IOException("The reference lacks a usable installed size, date, or module inventory.");
        var result = new List<ModuleInfo>(); var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var module in modules.EnumerateArray())
        {
            var moduleName = Text(module, "name");
            if (!module.TryGetProperty("fingerprint", out var value) || !value.TryGetInt64(out var fingerprint) || fingerprint is < 0 or > uint.MaxValue ||
                moduleName.Length == 0 || moduleName.Contains('\\') || moduleName.Contains(':') || moduleName.Any(char.IsControl) ||
                moduleName.Split('/').Any(s => s is "" or "." or "..") || !names.Add(moduleName))
                throw new IOException("The API module fingerprint inventory is incomplete or unsafe.");
            result.Add(new(moduleName, (uint)fingerprint));
        }
        if (names.Any(a => names.Any(b => a != b && b.StartsWith(a + "/", StringComparison.Ordinal))))
            throw new IOException("The API module inventory contains overlapping paths.");
        return new(projectId, fileId, name, status == 4 ? "Approved" : "Released", size, date,
            result.AsReadOnly(), platform, DateTimeOffset.UtcNow);
    }

    private static string ArchiveRole(string name)
    {
        var match = Regex.Match(name, @"(?:^|[-_ ])(?<role>windows_server|linux_server|windows_gdk|windowsserver|linuxserver|windowsgdk|windows|linux)[-_ ]\d+\.zip$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? match.Groups["role"].Value.Replace("_", "").ToLowerInvariant() : "";
    }
    private static long Number(JsonElement e, string key) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
    private static string Text(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    private static bool Flag(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.True;
    public void Dispose() => http.Dispose();
}
