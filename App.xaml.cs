using System.Windows;
using System.Windows.Threading;

namespace ToolsDA;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += App_DispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
        TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
        base.OnStartup(e);
    }

    private void App_DispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(DbHelper.FormatError(e.Exception), "Unhandled UI Error", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    private static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        var msg = e.ExceptionObject is Exception ex ? DbHelper.FormatError(ex) : e.ExceptionObject?.ToString() ?? "Unknown fatal error.";
        MessageBox.Show(msg, "Fatal Error", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private static void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        e.SetObserved();
        Current?.Dispatcher.BeginInvoke(() =>
            MessageBox.Show(DbHelper.FormatError(e.Exception), "Background Task Error", MessageBoxButton.OK, MessageBoxImage.Error));
    }
}
