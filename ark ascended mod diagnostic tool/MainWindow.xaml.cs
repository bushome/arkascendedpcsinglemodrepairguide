using System.Windows;
using System.Windows.Controls;
using AsaModDoctor.ViewModels;

namespace AsaModDoctor;

public partial class MainWindow : Window
{
    public MainWindow() : this(new MainViewModel()) { }

    internal MainWindow(MainViewModel vm)
    {
        InitializeComponent();
        DataContext = vm;
        Loaded += async (_, _) => await vm.InitializeAsync();
    }

    // DataGrid.SelectedItems can't be bound, so pass the multi-selection to the view model here.
    private void ModGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
            vm.SelectedRows = ModGrid.SelectedItems.OfType<ModRowViewModel>().ToList();
    }
}
