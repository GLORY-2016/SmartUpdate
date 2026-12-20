using System.Diagnostics;
using System.IO;
using System.Windows;

namespace SmartUpdate.Gui;

internal static class PackageSelfTest
{
    // Run the actual published EXE from an otherwise empty directory. A successful
    // check proves that WPF loads and the separate worker can run after extraction.
    internal static int Run()
    {
        try
        {
            var directory = AppContext.BaseDirectory;
            foreach (var name in new[] { "SmartUpdate.WuaWorker.exe",
                "SmartUpdate.Engine.dll", "System.Management.dll", "PresentationFramework.dll" })
                if (!File.Exists(Path.Combine(directory, name))) return 11;
            foreach (var name in new[] { "MIT.txt", "THIRD-PARTY-NOTICES.md", "Runtime-License.txt",
                "Runtime-Notices.txt", "Desktop-License.txt", "Management-Notices.txt" })
                if (!File.Exists(Path.Combine(directory, "Notices", name))) return 12;

            var window = new MainWindow();
            var root = (FrameworkElement)window.Content;
            root.Measure(new Size(1100, 700));
            root.Arrange(new Rect(0, 0, 1100, 700));
            root.UpdateLayout();
            if (window.FindName("ScanButton") is null || window.FindName("DriverTab") is null) return 13;
            if (window.FindName("MaintenanceButton") != null || window.FindName("HealthTab") is null) return 18;
            window.Close();
            var maintenance = new MaintenanceWindow();
            var content = (FrameworkElement)maintenance.Content;
            content.Measure(new Size(1100, 700));
            content.Arrange(new Rect(0, 0, 1100, 700));
            content.UpdateLayout();
            if (!maintenance.ViewModel.LocalScanCommand.CanExecute(null)) return 19;
            maintenance.Close();

            var info = new ProcessStartInfo(Path.Combine(directory, "SmartUpdate.WuaWorker.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                WorkingDirectory = directory, ArgumentList = { "--verify-package" }
            };
            using var child = Process.Start(info);
            if (child is null) return 14;
            if (!child.WaitForExit(20000))
            {
                child.Kill();
                return 15;
            }
            return child.ExitCode == 0 && child.StandardOutput.ReadToEnd() == "SmartUpdate.Worker.Ready" ? 0 : 16;
        }
        catch (Exception) { return 17; }
    }
}
