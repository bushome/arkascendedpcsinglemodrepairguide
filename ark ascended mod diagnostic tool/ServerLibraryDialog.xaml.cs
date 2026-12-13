using System.IO;
using System.Windows;
using AsaModDoctor.Core;
using Microsoft.Win32;

namespace AsaModDoctor;

public partial class ServerLibraryDialog : Window
{
    public GameInstall? SelectedSource { get; private set; }
    public ServerLibraryDialog() => InitializeComponent();

    private void BrowseLibrary_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Title = "Select server library.json", Filter = "Mod library|library.json", CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) LibraryPathBox.Text = dialog.FileName;
    }

    private void BrowseMods_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Select Mods or its 83374 directory" };
        if (dialog.ShowDialog(this) == true) ModsRootBox.Text = dialog.FolderName;
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = LibraryPathBox.Text.Trim();
            if (!File.Exists(path) || !Path.GetFileName(path).Equals("library.json", StringComparison.OrdinalIgnoreCase))
                throw new IOException("Choose an accessible library.json file.");
            var modsRoot = ModsRootBox.Text.Trim();
            if (modsRoot.Length > 0 && !Directory.Exists(modsRoot))
                throw new IOException("The selected Mods directory is unavailable.");
            SelectedSource = new GameInstall(path, GameLibraryKind.Server, modsRoot);
            DialogResult = true;
        }
        catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException)
        {
            ErrorText.Text = exception.Message;
        }
    }
}
