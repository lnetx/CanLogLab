using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace CanLogLab.Wpf;

public partial class App : Application
{
    public App()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            Log(e.Exception);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log(e.Exception);
            e.SetObserved();
        };
    }

    private static void Log(Exception? exception)
    {
        try
        {
            string path = Path.Combine(Path.GetTempPath(), "canloglab_crash.log");
            File.WriteAllText(path, DateTime.Now.ToString("O") + Environment.NewLine + exception);
        }
        catch
        {
        }

        MessageBox.Show(exception?.ToString() ?? "unknown error", "CanLogLab crashed", MessageBoxButton.OK, MessageBoxImage.Error);
    }
}
