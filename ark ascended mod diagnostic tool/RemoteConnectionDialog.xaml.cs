using System.IO;
using System.Windows;
using System.Windows.Controls;
using AsaModDoctor.Core;
using Microsoft.Win32;

namespace AsaModDoctor;

public partial class RemoteConnectionDialog : Window
{
    private bool initializing = true;
    private bool closed;
    private CancellationTokenSource? cancellation;
    private string? trustedEndpoint;
    private string? tlsPin;
    private string? sshPin;
    public RemoteProfile? SelectedProfile { get; private set; }
    public RemoteCredentials? Credentials { get; private set; }

    public RemoteConnectionDialog(RemoteProfile? initial = null)
    {
        InitializeComponent();
        if (initial is not null)
        {
            NameBox.Text = initial.Name; HostBox.Text = initial.Host; PortBox.Text = initial.Port.ToString();
            UsernameBox.Text = initial.Username; ProtocolBox.SelectedIndex = (int)initial.Protocol;
            LibraryBox.Text = initial.LibraryPath; ModsBox.Text = initial.ModsRoot;
            trustedEndpoint = Endpoint(initial.Protocol, initial.Host, initial.Port);
            tlsPin = initial.TrustedTlsSha256; sshPin = initial.TrustedSshSha256;
        }
        initializing = false;
        UpdateProtocolFields();
        Closed += (_, _) => { closed = true; cancellation?.Cancel(); };
    }

    private static string Endpoint(RemoteProtocol protocol, string host, int port) => $"{protocol}|{host.Trim().ToLowerInvariant()}|{port}";
    private void ProtocolChanged(object sender, SelectionChangedEventArgs e)
    {
        if (initializing) return;
        PortBox.Text = ProtocolBox.SelectedIndex == 2 ? "22" : "21";
        UpdateProtocolFields();
    }
    private void KeyModeChanged(object sender, RoutedEventArgs e) { if (!initializing) UpdateProtocolFields(); }
    private void UpdateProtocolFields()
    {
        var sftp = ProtocolBox.SelectedIndex == 2;
        UseKeyBox.IsEnabled = sftp;
        UseKeyBox.Visibility = KeyFields.Visibility = sftp ? Visibility.Visible : Visibility.Collapsed;
        ForgetIdentityButton.Visibility = ProtocolBox.SelectedIndex == 0 ? Visibility.Collapsed : Visibility.Visible;
        KeyFields.IsEnabled = sftp && UseKeyBox.IsChecked == true;
        PasswordInput.IsEnabled = !KeyFields.IsEnabled;
        ProtocolNotice.Text = ProtocolBox.SelectedIndex switch
        {
            0 => "FTP sends credentials and data without encryption. Passive data connections are used.",
            1 => "FTPS requires TLS for the control and data connections. It never falls back to plain FTP.",
            _ => "SFTP verifies the SSH host key. A new identity must be verified before it is trusted.",
        };
    }
    private void BrowseKey_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Select SFTP private key", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) KeyPathBox.Text = dialog.FileName;
    }
    private void ForgetIdentity_Click(object sender, RoutedEventArgs e)
    {
        tlsPin = sshPin = trustedEndpoint = null;
        StatusText.Text = "Saved identity cleared in this dialog. Verify the fingerprint on the next connection test.";
    }
    private RemoteProfile ReadProfile(bool browsing = false)
    {
        if (!int.TryParse(PortBox.Text, out var port)) throw new ArgumentException("Enter a valid port.");
        var protocol = (RemoteProtocol)ProtocolBox.SelectedIndex;
        var sameEndpoint = trustedEndpoint == Endpoint(protocol, HostBox.Text, port);
        return new RemoteProfile(string.IsNullOrWhiteSpace(NameBox.Text) ? HostBox.Text.Trim() : NameBox.Text.Trim(),
            HostBox.Text.Trim(), port, UsernameBox.Text, protocol,
            browsing && string.IsNullOrWhiteSpace(LibraryBox.Text) ? "/library.json" : LibraryBox.Text.Trim(),
            browsing && string.IsNullOrWhiteSpace(ModsBox.Text) ? "/" : ModsBox.Text.Trim(),
            sameEndpoint ? tlsPin : null, sameEndpoint ? sshPin : null).Validate();
    }
    private void SetBusy(bool busy)
    { Fields.IsEnabled = TestButton.IsEnabled = ConnectButton.IsEnabled = !busy; }
    private async void Test_Click(object sender, RoutedEventArgs e) => await TestAsync(false);
    private async void Connect_Click(object sender, RoutedEventArgs e) => await TestAsync(true);
    private async void BrowseLibrary_Click(object sender, RoutedEventArgs e) => await TestAsync(false, 1);
    private async void BrowseMods_Click(object sender, RoutedEventArgs e) => await TestAsync(false, 2);

    private async Task TestAsync(bool open, int browse = 0)
    {
        SetBusy(true);
        cancellation = new CancellationTokenSource();
        try
        {
            var profile = ReadProfile(browse > 0);
            if (profile.Protocol == RemoteProtocol.Sftp && UseKeyBox.IsChecked == true && string.IsNullOrWhiteSpace(KeyPathBox.Text))
                throw new ArgumentException("Choose a private-key file for SFTP key authentication.");
            var credentials = new RemoteCredentials(PasswordInput.Password,
                profile.Protocol == RemoteProtocol.Sftp && UseKeyBox.IsChecked == true ? KeyPathBox.Text.Trim() : null,
                KeyPassphraseBox.Password);
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    StatusText.Text = "Connecting and checking readable paths…";
                    await using var storage = RemoteStorage.Create(profile, credentials);
                    await storage.ConnectAsync(cancellation.Token);
                    if (browse > 0)
                    {
                        var browser = new RemotePathDialog(storage, browse == 2,
                            browse == 2 ? profile.ModsRoot : RemotePath.Parent(profile.LibraryPath), cancellation.Token) { Owner = this };
                        if (browser.ShowDialog() == true)
                        {
                            if (browse == 2) ModsBox.Text = browser.SelectedPath; else LibraryBox.Text = browser.SelectedPath;
                            StatusText.Text = "Remote path selected. Test or connect to inspect the library.";
                        }
                        else StatusText.Text = "Remote browsing canceled.";
                        return;
                    }
                    var source = GameInstall.FromRemote(profile);
                    var library = ModLibrary.FromRemote(source, await RemoteStorage.ReadBytesAsync(storage, profile.LibraryPath, cancellation.Token));
                    var listing = "Mod-root listing available; individual module access is not yet verified.";
                    try { await storage.ListAsync(source.GameModsDir, cancellation.Token); }
                    catch (IOException) { listing = "Mod-root listing unavailable. Opening will show metadata with unverified file access."; }
                    if (closed) return;
                    StatusText.Text = $"Library readable: {library.Entries.Count} entries. {listing}";
                    if (open) { SelectedProfile = profile; Credentials = credentials; DialogResult = true; }
                    return;
                }
                catch (RemoteTrustException trust) when (!trust.Changed && attempt == 0 && !closed)
                {
                    var identity = trust.IsSsh ? "SSH host key" : "TLS certificate";
                    var answer = MessageBox.Show(this,
                        $"Verify this {identity} fingerprint with the server operator before trusting it.\n\n" +
                        $"{profile.Host}:{profile.Port}\nSHA256:{trust.Fingerprint}\n\nTrust this identity for this connection profile?",
                        "Verify server identity", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (answer != MessageBoxResult.Yes) { StatusText.Text = "Server identity was not trusted."; return; }
                    trustedEndpoint = Endpoint(profile.Protocol, profile.Host, profile.Port);
                    if (trust.IsSsh) sshPin = trust.Fingerprint; else tlsPin = trust.Fingerprint;
                    profile = profile with { TrustedSshSha256 = sshPin, TrustedTlsSha256 = tlsPin };
                }
            }
        }
        catch (OperationCanceledException) { if (!closed) StatusText.Text = "Connection canceled."; }
        catch (Exception exception) when (exception is IOException or ArgumentException or InvalidDataException or System.Text.Json.JsonException)
        { if (!closed) StatusText.Text = exception.Message; }
        finally
        {
            cancellation.Dispose(); cancellation = null;
            if (!closed) SetBusy(false);
        }
    }
}
