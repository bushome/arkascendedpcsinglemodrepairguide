using System.Diagnostics;
using System.IO;
using AsaModDoctor.Core;
using static AsaModDoctor.RegressionTests.Program;

namespace AsaModDoctor.RegressionTests;

internal static class GameProcessTests
{
    internal static void Run(Action<string, Action<Fixture>> test)
    {
        test("running server detection distinguishes selected and unrelated executable paths", f =>
        {
            var source = new GameInstall(f.Install.LibraryJsonPath, GameLibraryKind.Server);
            var selected = Path.Combine(source.BinariesDir, "ArkAscendedServer.exe");
            var unrelated = Path.Combine(source.BinariesDir, "..", "OtherServer", "ArkAscendedServer.exe");
            Check(!GameProcess.IsServerRunning(source, [unrelated]));
            Check(GameProcess.IsServerRunning(source, [unrelated, selected]));
        });
        test("running server detection normalizes case separators and extended Windows paths", f =>
        {
            var source = new GameInstall(f.Install.LibraryJsonPath, GameLibraryKind.Server);
            var selected = Path.Combine(source.BinariesDir, "ArkAscendedServer.exe");
            Check(GameProcess.IsServerRunning(source, [selected.ToUpperInvariant().Replace('\\', '/')]));
            Check(GameProcess.IsServerRunning(source, [@"\\?\" + selected]));
            Check(GameProcess.IsServerRunning(source, [Path.Combine(source.BinariesDir, "child", "..", "ArkAscendedServer.exe")]));
            Check(GameProcess.IsServerRunning(source, [Path.Combine(source.BinariesDir, "ArkAscendedServer-Win64-Shipping.exe")]));
        });
        test("running server detection uses exact directory boundaries and server executable names", f =>
        {
            var source = new GameInstall(f.Install.LibraryJsonPath, GameLibraryKind.Server);
            Check(!GameProcess.IsServerRunning(source, [
                Path.Combine(source.BinariesDir + "-other", "ArkAscendedServer.exe"),
                Path.Combine(source.BinariesDir, "OtherInstall", "ArkAscendedServer.exe"),
                Path.Combine(source.BinariesDir, "ArkAscended.exe"),
                Path.Combine(source.BinariesDir, "UnrelatedServer.exe"),
                Path.Combine(source.BinariesDir, "ArkAscendedServer.dll")]));
        });
        test("unavailable process paths do not become a machine-wide running-server flag", f =>
        {
            var source = new GameInstall(f.Install.LibraryJsonPath, GameLibraryKind.Server);
            string?[] unavailable = [null, "", " ", "ArkAscendedServer.exe", "bad\0path"];
            Check(!GameProcess.IsServerRunning(source, unavailable));
            Check(GameProcess.IsServerRunning(source, unavailable.Append(Path.Combine(source.BinariesDir, "ArkAscendedServer.exe"))));
        });
        test("client share and protocol sources do not inspect local server processes", f =>
        {
            var share = new GameInstall(@"\\example.invalid\servers\ShooterGame\ModsUserData\83374\library.json", GameLibraryKind.Server);
            var remote = GameInstall.FromRemote(new RemoteProfile("Fixture", "example.invalid", 22, "fixture", RemoteProtocol.Sftp,
                "/ModsUserData/83374/library.json", "/Mods"));
            Check(!GameProcess.IsServerRunning(f.Install, UnavailableEnumeration()));
            Check(!GameProcess.IsServerRunning(share, UnavailableEnumeration()));
            Check(!GameProcess.IsServerRunning(remote, UnavailableEnumeration()));
        });
        test("limited-information process image lookup agrees with the running test executable", f =>
        {
            using var process = Process.GetCurrentProcess();
            var actual = GameProcess.ReadExecutablePath(process);
            Check(actual is not null && string.Equals(Path.GetFullPath(actual), Path.GetFullPath(System.Environment.ProcessPath!), StringComparison.OrdinalIgnoreCase));
        });
    }

    private static IEnumerable<string?> UnavailableEnumeration() =>
        Enumerable.Repeat<string?>(null, 1).Select<string?, string?>(_ =>
            throw new InvalidOperationException("Local process enumeration must not be used for this source."));
}
