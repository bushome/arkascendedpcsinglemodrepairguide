using System.IO;

namespace AsaModDoctor.Core;

public enum RemoteProtocol { Ftp, Ftps, Sftp }

public sealed record RemoteProfile(string Name, string Host, int Port, string Username,
    RemoteProtocol Protocol, string LibraryPath, string ModsRoot,
    string? TrustedTlsSha256 = null, string? TrustedSshSha256 = null)
{
    public string SourceKey => $"{Protocol.ToString().ToLowerInvariant()}://{Host.ToLowerInvariant()}:{Port}/" +
        Uri.EscapeDataString(Username) + "|" + LibraryPath + "|" + ModsRoot;
    public string DisplayName => $"{Protocol} — {Name} ({Host}:{Port})";

    public RemoteProfile Validate()
    {
        if (string.IsNullOrWhiteSpace(Host) || Host.IndexOfAny(['/', '\\', '\r', '\n', '@']) >= 0 ||
            Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(Username) || Username.Any(char.IsControl) || !Enum.IsDefined(Protocol))
            throw new ArgumentException("Enter a hostname, valid port, protocol, and username.");
        var root = RemotePath.Normalize(ModsRoot);
        if (RemotePath.Name(root) == "83374") root = RemotePath.Parent(root);
        return this with { Host = Host.Trim(), LibraryPath = RemotePath.Normalize(LibraryPath), ModsRoot = root };
    }
}

public sealed class RemoteCredentials(string password, string? privateKeyPath = null, string? keyPassphrase = null)
{
    public string Password { get; } = password;
    public string? PrivateKeyPath { get; } = privateKeyPath;
    public string? KeyPassphrase { get; } = keyPassphrase;
    public override string ToString() => "[session credentials]";
}

public static class RemotePath
{
    public static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !path.StartsWith('/') || path.Contains('\\') || path.Any(char.IsControl))
            throw new ArgumentException("Remote paths must start with / and use forward slashes.");
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s is "." or ".." || s.Contains(':')))
            throw new ArgumentException("Remote paths cannot contain traversal or drive prefixes.");
        return "/" + string.Join('/', segments);
    }

    public static string Under(string root, string relative)
    {
        root = Normalize(root);
        if (string.IsNullOrEmpty(relative) || relative.StartsWith('/') || relative.Contains('\\') || relative.Any(char.IsControl))
            throw new InvalidDataException("A recorded path is invalid or outside its remote root.");
        var result = Normalize(root.TrimEnd('/') + "/" + relative);
        if (!result.StartsWith(root.TrimEnd('/') + "/", StringComparison.Ordinal))
            throw new InvalidDataException("A recorded path escapes its remote root.");
        return result;
    }

    public static string Name(string path) => Normalize(path).Split('/').Last();
    public static string Parent(string path)
    {
        path = Normalize(path);
        var index = path.LastIndexOf('/');
        return index <= 0 ? "/" : path[..index];
    }
}
