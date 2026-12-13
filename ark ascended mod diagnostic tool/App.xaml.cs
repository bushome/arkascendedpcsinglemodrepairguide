using System.Windows;
using System.Windows.Threading;

namespace AsaModDoctor;

public partial class App : Application
{
    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show($"Something went wrong:\n\n{e.Exception.Message}", "ASA Mod Doctor",
            MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}
