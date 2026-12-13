using System.IO;
using System.Windows;
using System.Windows.Input;
using AsaModDoctor.Core;

namespace AsaModDoctor;

public partial class RemotePathDialog : Window
{
    private readonly IModStorage storage;
    private readonly bool chooseDirectory;
    private readonly CancellationTokenSource cancellation;
    private readonly CancellationToken token;
    private bool closed;
    private string current;
    public string? SelectedPath { get; private set; }

    private sealed record BrowserItem(StorageItem Item)
    {
        public string DisplayName => (Item.Kind == StorageItemKind.Directory ? "[Folder] " : Item.Kind == StorageItemKind.Link ? "[Link] " : "") +
            RemotePath.Name(Item.Path) + (Item.Kind == StorageItemKind.File && Item.Size is { } size ? "  (" + Fmt.Bytes(size) + ")" : "");
    }

    public RemotePathDialog(IModStorage storage, bool chooseDirectory, string startPath, CancellationToken parentToken)
    {
        this.storage = storage; this.chooseDirectory = chooseDirectory; current = RemotePath.Normalize(startPath);
        cancellation = CancellationTokenSource.CreateLinkedTokenSource(parentToken); token = cancellation.Token;
        InitializeComponent();
        Title = chooseDirectory ? "Select remote Mods directory" : "Select remote library.json";
        ChooseButton.Content = chooseDirectory ? "Use this directory" : "Use library.json";
        Loaded += async (_, _) => await LoadAsync(current);
        Closed += (_, _) => { closed = true; cancellation.Cancel(); cancellation.Dispose(); };
    }

    private async Task LoadAsync(string path)
    {
        var available = false;
        current = path; PathText.Text = path;
        RootButton.IsEnabled = UpButton.IsEnabled = ChooseButton.IsEnabled = Entries.IsEnabled = false;
        StatusText.Text = "Reading remote directory…";
        try
        {
            var items = await storage.ListAsync(path, token);
            if (closed) return;
            current = path; PathText.Text = path;
            available = true;
            Entries.ItemsSource = items.OrderBy(i => i.Kind == StorageItemKind.Directory ? 0 : 1)
                .ThenBy(i => i.Path, StringComparer.Ordinal).Select(i => new BrowserItem(i)).ToList();
            StatusText.Text = chooseDirectory ? "Select Mods or its 83374 directory. Either will resolve to the same mod root."
                : "Open folders to navigate, then select library.json. Links are not followed.";
        }
        catch (OperationCanceledException) { }
        catch (IOException) { if (!closed) { Entries.ItemsSource = null; StatusText.Text = "Directory listing unavailable. Check access or browse from Root /."; } }
        finally
        {
            if (!closed)
            {
                RootButton.IsEnabled = UpButton.IsEnabled = Entries.IsEnabled = true;
                ChooseButton.IsEnabled = available;
            }
        }
    }
    private async void Root_Click(object sender, RoutedEventArgs e) => await LoadAsync("/");
    private async void Up_Click(object sender, RoutedEventArgs e) => await LoadAsync(RemotePath.Parent(current));
    private async void Entry_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Entries.SelectedItem is not BrowserItem row) return;
        if (row.Item.Kind == StorageItemKind.Directory) await LoadAsync(row.Item.Path);
        else if (!chooseDirectory) Choose_Click(sender, e);
    }
    private void Choose_Click(object sender, RoutedEventArgs e)
    {
        if (chooseDirectory) { SelectedPath = current; DialogResult = true; return; }
        if (Entries.SelectedItem is BrowserItem row && row.Item.Kind == StorageItemKind.File && RemotePath.Name(row.Item.Path) == "library.json")
        { SelectedPath = row.Item.Path; DialogResult = true; }
        else StatusText.Text = "Select the library.json file.";
    }
}
