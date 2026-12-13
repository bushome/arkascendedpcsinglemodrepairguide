namespace AsaModDoctor.Core;

public sealed record SourceProfile(string LibraryPath, GameLibraryKind Kind, string? ModsRoot, RemoteProfile? Remote = null)
{
    public string SourceKey => Open().SourceKey;
    public GameInstall Open() => Remote is not null ? GameInstall.FromRemote(Remote)
        : Enum.IsDefined(Kind) ? new(LibraryPath, Kind, ModsRoot)
        : throw new ArgumentException("Unknown library kind.");
    public static SourceProfile From(GameInstall install) => new(install.LibraryJsonPath, install.Kind, install.CustomModsRoot, install.Remote);
}
