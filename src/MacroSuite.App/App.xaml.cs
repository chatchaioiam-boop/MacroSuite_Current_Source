using System.Windows;
using System.Windows.Threading;

namespace MacroSuite.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnCrash;
        base.OnStartup(e);
    }

    void OnCrash(object? s, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(e.Exception.ToString(), "MacroSuite — unhandled",
            MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}