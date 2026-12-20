using System.IO;

namespace SmartUpdate.Gui;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        if (e.Args is ["--verify-package"])
        {
            ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown;
            Shutdown(PackageSelfTest.Run());
            return;
        }
        base.OnStartup(e);
        if (e.Args is ["--developer"]) new MaintenanceWindow().Show();
        else new MainWindow().Show();
    }

    public App()
    {
        DispatcherUnhandledException += (_, args) =>
        {
            LogAndShow("Dispatcher", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            LogAndShow("AppDomain", args.ExceptionObject as Exception ??
                new Exception(args.ExceptionObject?.ToString()));
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            LogAndShow("TaskScheduler", args.Exception);
            args.SetObserved();
        };
    }

    private static void LogAndShow(string source, Exception exception)
    {
        try
        {
            var directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SmartUpdate");
            Directory.CreateDirectory(directory);
            File.AppendAllText(Path.Combine(directory, "gui-errors.log"),
                $"{DateTimeOffset.UtcNow:u} [{source}] {exception}\r\n");
        }
        catch
        {
            // Exception reporting must not mask the original startup failure.
        }

        try
        {
            System.Windows.MessageBox.Show(
                $"SmartUpdate could not continue:\r\n\r\n{exception.Message}",
                "SmartUpdate startup error", System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Error);
        }
        catch
        {
            // A message box may be unavailable during process startup/shutdown.
        }
    }
}
