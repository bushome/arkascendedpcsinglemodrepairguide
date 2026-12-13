using System.IO;
using System.Net.Security;
using System.Security.Cryptography;
using FluentFTP;
using FluentFTP.Exceptions;
using Renci.SshNet;
using Renci.SshNet.Common;

namespace AsaModDoctor.Core;

public enum StorageItemKind { File, Directory, Link }
public sealed record StorageItem(string Path, StorageItemKind Kind, long? Size, DateTime? Modified);

/// <summary>Read-only protocol boundary: no upload, rename, delete, or shell operation exists here.</summary>
public interface IModStorage : IAsyncDisposable
{
    Task ConnectAsync(CancellationToken token);
    Task<IReadOnlyList<StorageItem>> ListAsync(string path, CancellationToken token);
    Task CopyToAsync(string path, Stream destination, long limit, IProgress<long>? progress, CancellationToken token);
}

public sealed class RemoteAccessException(string message, string? failureKind = null) : IOException(message)
{
    public string? FailureKind { get; } = failureKind;
}
public sealed class RemoteTrustException(string fingerprint, bool changed, bool isSsh)
    : IOException(changed ? "The server identity changed. The saved fingerprint was not replaced."
        : "The server identity needs to be verified before connecting.")
{
    public string Fingerprint { get; } = fingerprint;
    public bool Changed { get; } = changed;
    public bool IsSsh { get; } = isSsh;
}

public static class RemoteStorage
{
    public static IModStorage Create(RemoteProfile profile, RemoteCredentials credentials) => profile.Protocol == RemoteProtocol.Sftp
        ? new SftpModStorage(profile.Validate(), credentials) : new FtpModStorage(profile.Validate(), credentials);

    public static async Task<byte[]> ReadBytesAsync(IModStorage storage, string path, CancellationToken token)
    {
        using var memory = new MemoryStream();
        await storage.CopyToAsync(path, memory, 16 * 1024 * 1024, null, token);
        return memory.ToArray();
    }

    internal static string Fingerprint(string value) => value.Replace("SHA256:", "", StringComparison.OrdinalIgnoreCase).Trim().TrimEnd('=');
}

internal sealed class BoundedOutput(Stream output, long limit, IProgress<long>? progress) : Stream
{
    private long written;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => written;
    public override long Position { get => written; set => throw new NotSupportedException(); }
    private void Count(int count)
    {
        if (count > limit - written) throw new IOException("Transfer exceeded its expected size limit.");
        written += count;
    }
    public override void Write(byte[] buffer, int offset, int count)
    { Count(count); output.Write(buffer, offset, count); progress?.Report(count); }
    public override void Write(ReadOnlySpan<byte> buffer)
    { Count(buffer.Length); output.Write(buffer); progress?.Report(buffer.Length); }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default)
    { Count(buffer.Length); await output.WriteAsync(buffer, token); progress?.Report(buffer.Length); }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken token) => WriteAsync(buffer.AsMemory(offset, count), token).AsTask();
    public override void Flush() => output.Flush();
    public override Task FlushAsync(CancellationToken token) => output.FlushAsync(token);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

internal sealed class FtpModStorage : IModStorage
{
    private readonly AsyncFtpClient client;
    private readonly RemoteProfile profile;
    private string? observedCertificate;
    private bool certificateRejected;

    public FtpModStorage(RemoteProfile profile, RemoteCredentials credentials)
    {
        this.profile = profile;
        client = new AsyncFtpClient(profile.Host, profile.Username, credentials.Password, profile.Port);
        client.Config.EncryptionMode = profile.Protocol == RemoteProtocol.Ftps ? FtpEncryptionMode.Explicit : FtpEncryptionMode.None;
        client.Config.DataConnectionEncryption = profile.Protocol == RemoteProtocol.Ftps;
        client.Config.DataConnectionType = FtpDataConnectionType.AutoPassive;
        client.Config.ConnectTimeout = 15000;
        client.Config.ReadTimeout = 15000;
        client.Config.DataConnectionConnectTimeout = 15000;
        client.Config.DataConnectionReadTimeout = 15000;
        client.Config.LogToConsole = false;
        client.Config.LogPassword = false;
        client.Config.LogUserName = false;
        client.ValidateCertificate += (_, args) =>
        {
            observedCertificate = Convert.ToBase64String(SHA256.HashData(args.Certificate.GetRawCertData())).TrimEnd('=');
            args.Accept = profile.TrustedTlsSha256 is { Length: > 0 } pin
                ? RemoteStorage.Fingerprint(pin) == observedCertificate
                : args.PolicyErrors == SslPolicyErrors.None;
            certificateRejected = !args.Accept;
        };
    }

    public async Task ConnectAsync(CancellationToken token)
    {
        try { await client.Connect(token); }
        catch (Exception) when (certificateRejected && observedCertificate is not null)
        { throw new RemoteTrustException(observedCertificate, !string.IsNullOrEmpty(profile.TrustedTlsSha256), false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (FtpAuthenticationException) { throw new RemoteAccessException("FTP sign-in failed. Check the username and password."); }
        catch (Exception) { throw new RemoteAccessException("FTP connection failed. Check the endpoint, protocol, and network access."); }
    }

    public async Task<IReadOnlyList<StorageItem>> ListAsync(string path, CancellationToken token)
    {
        try
        {
            var result = new List<StorageItem>();
            var listing = await client.GetListing(RemotePath.Normalize(path), FtpListOption.Size, token);
            // FluentFTP may return an empty array for FTP 550. That is not an empty directory.
            if (!client.LastReply.Success) throw new RemoteAccessException("The directory listing was rejected.");
            foreach (var item in listing)
            {
                if (item.Name is "." or "..") continue;
                var fullPath = RemotePath.Under(path, item.Name);
                var kind = item.Type == FtpObjectType.Directory ? StorageItemKind.Directory
                    : item.Type == FtpObjectType.Link ? StorageItemKind.Link : StorageItemKind.File;
                long? size = kind == StorageItemKind.File ? item.Size : null;
                if (kind == StorageItemKind.File && item.Size <= 0)
                {
                    var queried = await client.GetFileSize(fullPath, -1, token);
                    size = queried >= 0 ? queried : null;
                }
                result.Add(new StorageItem(fullPath, kind, size, item.Modified == DateTime.MinValue ? null : item.Modified));
            }
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { throw new RemoteAccessException("FTP directory listing is unavailable. The path may be missing, inaccessible, or disconnected."); }
    }

    public async Task CopyToAsync(string path, Stream destination, long limit, IProgress<long>? progress, CancellationToken token)
    {
        try
        {
            using var bounded = new BoundedOutput(destination, limit, progress);
            if (!await client.DownloadStream(bounded, RemotePath.Normalize(path), 0, null, token))
                throw new RemoteAccessException("FTP download could not be completed.");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { throw new RemoteAccessException("FTP file read is unavailable or incomplete. Check directory permissions and connection status."); }
    }

    public ValueTask DisposeAsync() { client.Dispose(); return ValueTask.CompletedTask; }
}

internal sealed class SftpModStorage : IModStorage
{
    private readonly SftpClient client;
    private readonly RemoteProfile profile;
    private readonly PrivateKeyFile? privateKey;
    private string? observedKey;
    private bool keyRejected;

    public SftpModStorage(RemoteProfile profile, RemoteCredentials credentials)
    {
        this.profile = profile;
        AuthenticationMethod authentication;
        if (!string.IsNullOrWhiteSpace(credentials.PrivateKeyPath))
        {
            try { privateKey = new PrivateKeyFile(credentials.PrivateKeyPath, credentials.KeyPassphrase); }
            catch (Exception) { throw new RemoteAccessException("The SFTP private key could not be opened. Check its file and passphrase."); }
            authentication = new PrivateKeyAuthenticationMethod(profile.Username, new OrderedKeySource(privateKey));
        }
        else authentication = new PasswordAuthenticationMethod(profile.Username, credentials.Password);
        client = new SftpClient(new ConnectionInfo(profile.Host, profile.Port, profile.Username, authentication)
        { Timeout = TimeSpan.FromSeconds(15) });
        client.OperationTimeout = TimeSpan.FromSeconds(15);
        client.HostKeyReceived += (_, args) =>
        {
            observedKey = RemoteStorage.Fingerprint(args.FingerPrintSHA256);
            args.CanTrust = !string.IsNullOrEmpty(profile.TrustedSshSha256) &&
                            RemoteStorage.Fingerprint(profile.TrustedSshSha256) == observedKey;
            keyRejected = !args.CanTrust;
        };
    }

    public async Task ConnectAsync(CancellationToken token)
    {
        try { await client.ConnectAsync(token); }
        catch (Exception) when (keyRejected && observedKey is not null)
        { throw new RemoteTrustException(observedKey, !string.IsNullOrEmpty(profile.TrustedSshSha256), true); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (SshAuthenticationException) { throw new RemoteAccessException("SFTP sign-in failed. Check the username, password, or private key."); }
        catch (Exception exception) { throw new RemoteAccessException("SFTP connection failed. Check the endpoint and network access.",
            exception.GetType().Name + (exception is SshConnectionException connection ? ": " + connection.DisconnectReason : "")); }
    }

    public async Task<IReadOnlyList<StorageItem>> ListAsync(string path, CancellationToken token)
    {
        try
        {
            var result = new List<StorageItem>();
            await foreach (var item in client.ListDirectoryAsync(RemotePath.Normalize(path), token))
            {
                if (item.Name is "." or "..") continue;
                var kind = item.IsSymbolicLink ? StorageItemKind.Link
                    : item.IsDirectory ? StorageItemKind.Directory : StorageItemKind.File;
                result.Add(new StorageItem(RemotePath.Under(path, item.Name), kind,
                    kind == StorageItemKind.File ? item.Length : null, item.LastWriteTimeUtc));
            }
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { throw new RemoteAccessException("SFTP directory listing is unavailable. Check the path, access, and connection."); }
    }

    public async Task CopyToAsync(string path, Stream destination, long limit, IProgress<long>? progress, CancellationToken token)
    {
        try
        {
            using var bounded = new BoundedOutput(destination, limit, progress);
            await client.DownloadFileAsync(RemotePath.Normalize(path), bounded, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { throw new RemoteAccessException("SFTP file read is unavailable or incomplete. Check directory permissions and connection status."); }
    }

    public ValueTask DisposeAsync() { client.Dispose(); privateKey?.Dispose(); return ValueTask.CompletedTask; }

    // SSH.NET lists ssh-rsa first; modern servers can disconnect before trying SHA-2 alternatives.
    private sealed class OrderedKeySource(PrivateKeyFile key) : IPrivateKeySource
    {
        public IReadOnlyCollection<Renci.SshNet.Security.HostAlgorithm> HostKeyAlgorithms { get; } =
            key.HostKeyAlgorithms.OrderBy(a => a.Name == "ssh-rsa" ? 1 : 0).ToArray();
    }
}
