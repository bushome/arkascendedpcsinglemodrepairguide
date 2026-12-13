using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using System.ComponentModel;

namespace AsaModDoctor.Core;

public enum GamePlatform { Steam, Xbox, Unknown }
public enum GameLibraryKind { Client, Server }

/// <summary>
/// One ARK: Survival Ascended client install, identified by its mod library file:
///   Steam: ...\ARK Survival Ascended\ShooterGame\Binaries\Win64\ShooterGame\ModsUserData\83374\library.json
///   Xbox:  ...\XboxGames\ARK- Survival Ascended\Content\ShooterGame\Binaries\WinGDK\ShooterGame\ModsUserData\83374\library.json
/// </summary>
public sealed class GameInstall : INotifyPropertyChanged
{
    private const string SteamRelative = @"ShooterGame\Binaries\Win64\ShooterGame\ModsUserData\83374\library.json";
    private const string XboxRelative = @"ShooterGame\Binaries\WinGDK\ShooterGame\ModsUserData\83374\library.json";

    private readonly string? customModsRoot;
    public RemoteProfile? Remote { get; }
    public bool IsRemote => Remote is not null;
    private GameInstall(RemoteProfile profile)
    {
        Remote = profile.Validate();
        LibraryJsonPath = Remote.LibraryPath;
        Kind = GameLibraryKind.Server;
    }
    public static GameInstall FromRemote(RemoteProfile profile) => new(profile);
    public GameInstall(string libraryJsonPath, GameLibraryKind? kind = null, string? modsRoot = null)
    {
        LibraryJsonPath = Path.GetFullPath(libraryJsonPath);
        customModsRoot = string.IsNullOrWhiteSpace(modsRoot) ? null : NormalizeModsRoot(modsRoot);
        Kind = kind ?? (File.Exists(Path.Combine(BinariesDir, "ArkAscendedServer.exe"))
            ? GameLibraryKind.Server : GameLibraryKind.Client);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public GameLibraryKind Kind { get; private set; }
    public bool IsServer => Kind == GameLibraryKind.Server;
    public bool IsNetwork => IsRemote || IsNetworkPath(LibraryJsonPath) || IsNetworkPath(ModsRoot);
    public bool CanRepair => !IsServer && !IsNetwork;
    public bool CanRemoveServerEntries => IsServer && !IsRemote;
    public string? CustomModsRoot => customModsRoot;
    private static string NormalizeModsRoot(string path)
    {
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return Path.GetFileName(fullPath).Equals("83374", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(fullPath)! : fullPath;
    }
    public string SourceKey => Remote?.SourceKey ?? (customModsRoot is null ? LibraryJsonPath : LibraryJsonPath + "|" + ModsRoot).ToUpperInvariant();
    public string SourceNotice => IsServer
        ? IsRemote ? "Server library: checks use its installed server builds. Repairs over FTP/SFTP are not available in this version."
            : "Server library: checks use its installed server builds. Missing-folder entries can be removed with the server and manager stopped. Other server repairs are unavailable."
        : IsNetwork ? "Network library: file checks are available. Repairs over network shares are not available in this version."
        : "";

    internal void ObserveBuilds(IEnumerable<ModEntry> entries)
    {
        static bool ServerName(string name) => name.Contains("windowsserver", StringComparison.OrdinalIgnoreCase) ||
                                                name.Contains("linuxserver", StringComparison.OrdinalIgnoreCase);
        if (IsServer || !entries.Any(e => ServerName(e.InstalledFileName) || ServerName(e.InstalledArchiveName))) return;
        Kind = GameLibraryKind.Server;
        foreach (var name in new[] { nameof(Kind), nameof(IsServer), nameof(CanRepair), nameof(CanRemoveServerEntries), nameof(DisplayName), nameof(SourceNotice) })
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public void EnsureLocalClientRepair()
    {
        if (!CanRepair) throw new InvalidOperationException(SourceNotice);
    }

    private static bool IsNetworkPath(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal)) return true;
        try
        {
            var type = new DriveInfo(Path.GetPathRoot(path)!).DriveType;
            return type is not (DriveType.Fixed or DriveType.Removable);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return true; }
    }

    public string LibraryJsonPath { get; }

    /// <summary>...\ShooterGame\ModsUserData\83374</summary>
    public string ModsUserDataDir => IsRemote ? RemotePath.Parent(LibraryJsonPath) : Path.GetDirectoryName(LibraryJsonPath)!;

    public string UserInfoPath => IsRemote ? throw new InvalidOperationException("Remote user-info access is not supported.")
        : Path.Combine(ModsUserDataDir, "local", "user_info.json");

    /// <summary>The inner ...\Binaries\Win64\ShooterGame folder.</summary>
    public string ShooterGameDir => IsRemote ? RemotePath.Parent(RemotePath.Parent(ModsUserDataDir))
        : Path.GetFullPath(Path.Combine(ModsUserDataDir, "..", ".."));

    /// <summary>...\Binaries\Win64 (or WinGDK). downloadInfo.tempFile is relative to this.</summary>
    public string BinariesDir => IsRemote ? throw new InvalidOperationException("Protocol sources do not expose a Windows binaries path.")
        : Path.GetDirectoryName(ShooterGameDir)!;

    /// <summary>pathOnDisk values ("83374/948965_9417982") are relative to this.</summary>
    public string ModsRoot => Remote?.ModsRoot ?? customModsRoot ?? Path.Combine(ShooterGameDir, "Mods");

    /// <summary>Where the mod folders actually live.</summary>
    public string GameModsDir => IsRemote ? RemotePath.Under(ModsRoot, "83374") : Path.Combine(ModsRoot, "83374");

    public GamePlatform Platform => IsRemote ? GamePlatform.Unknown :
        LibraryJsonPath.Contains(@"\WinGDK\", StringComparison.OrdinalIgnoreCase) ? GamePlatform.Xbox :
        LibraryJsonPath.Contains(@"\Win64\", StringComparison.OrdinalIgnoreCase) ? GamePlatform.Steam :
        GamePlatform.Unknown;

    public string GameRoot
    {
        get
        {
            if (Remote is not null) return Remote.Host + ":" + Remote.Port + LibraryJsonPath;
            var i = LibraryJsonPath.IndexOf(@"\ShooterGame\Binaries\", StringComparison.OrdinalIgnoreCase);
            return i > 0 ? LibraryJsonPath[..i] : ModsUserDataDir;
        }
    }

    public string DisplayName => Remote?.DisplayName ?? (IsServer ? $"Server{(IsNetwork ? " (network)" : "")} — {GameRoot}" : Platform switch
    {
        GamePlatform.Steam => $"Steam — {GameRoot}",
        GamePlatform.Xbox => $"Game Pass / Microsoft Store — {GameRoot}",
        _ => GameRoot,
    });

    public string ResolveModPath(string pathOnDisk) =>
        IsRemote ? RemotePath.Under(ModsRoot, pathOnDisk)
        : Path.GetFullPath(Path.Combine(ModsRoot, pathOnDisk.Replace('/', Path.DirectorySeparatorChar)));

    public string ModFolderName(string pathOnDisk) => IsRemote ? RemotePath.Name(ResolveModPath(pathOnDisk))
        : Path.GetFileName(ResolveModPath(pathOnDisk));

    public string ResolveTempPath(string tempFile) =>
        IsRemote ? throw new InvalidOperationException("Remote temporary game files are not modified.")
        : Path.GetFullPath(Path.Combine(BinariesDir, tempFile.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>Where GameUserSettings.ini probably is (…\ShooterGame\Saved\Config\Windows or WinGDK).</summary>
    public IEnumerable<string> GameUserSettingsCandidates()
    {
        if (IsServer) yield break;
        var config = Path.Combine(GameRoot, "ShooterGame", "Saved", "Config");
        yield return Path.Combine(config, Platform == GamePlatform.Xbox ? "WinGDK" : "Windows", "GameUserSettings.ini");
        yield return Path.Combine(config, "Windows", "GameUserSettings.ini");
        yield return Path.Combine(config, "WinGDK", "GameUserSettings.ini");
    }

    public override string ToString() => DisplayName;

    /// <summary>True if the file looks like a game mod library (…\ModsUserData\83374\library.json).</summary>
    public static bool LooksLikeLibrary(string path) =>
        Path.GetFileName(path).Equals("library.json", StringComparison.OrdinalIgnoreCase) &&
        path.Replace('/', '\\').Contains(@"\ModsUserData\83374\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Finds Steam (all library folders) and Xbox/Game Pass installs on fixed drives.</summary>
    public static List<GameInstall> Detect()
    {
        var found = new List<GameInstall>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string candidate)
        {
            try
            {
                if (File.Exists(candidate) && seen.Add(Path.GetFullPath(candidate)))
                    found.Add(new GameInstall(candidate));
            }
            catch
            {
                // Unreadable path: skip.
            }
        }

        foreach (var lib in SteamLibraryFolders())
            Add(Path.Combine(lib, "steamapps", "common", "ARK Survival Ascended", SteamRelative));

        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                Add(Path.Combine(drive.RootDirectory.FullName, "XboxGames", "ARK- Survival Ascended", "Content", XboxRelative));
            }
            catch
            {
                // Drive not ready: skip.
            }
        }

        return found;
    }

    private static IEnumerable<string> SteamLibraryFolders()
    {
        var roots = new List<string>();
        try
        {
            if (Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) is string p1) roots.Add(p1);
            if (Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) is string p2) roots.Add(p2);
        }
        catch
        {
            // No Steam registry keys.
        }

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in roots)
        {
            var root = raw.Replace('/', '\\');
            result.Add(root);
            var vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            try
            {
                if (!File.Exists(vdf)) continue;
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                    result.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
            }
            catch
            {
                // Unreadable vdf: just use the main Steam folder.
            }
        }
        return result;
    }
}
