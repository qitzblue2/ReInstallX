using System.IO;
using System.Windows;
using ReInstallX.App.Services;
using ReInstallX.Windows;

namespace ReInstallX.App;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string? Arg(string name) { var i = Array.IndexOf(e.Args, name); return i >= 0 && i + 1 < e.Args.Length ? e.Args[i + 1] : null; }
        var headless = e.Args.Length > 0;
        AppServices? services = null;
        try
        {
            if (e.Args is [ElevatedOperations.Switch, ..]) { ShutdownMode = ShutdownMode.OnExplicitShutdown; Shutdown(await ElevatedOperations.HelperMain(e.Args)); return; }
            services = new AppServices(Arg("--data"));
            if (e.Args.Contains(BackupSchedule.Switch)) { ShutdownMode = ShutdownMode.OnExplicitShutdown; Shutdown(await ScheduledRun.RunAsync(services)); return; }
            DispatcherUnhandledException += (_, x) =>
            {
                Log(services, x.Exception);
                x.Handled = true;
                Dialogs.Tell("Something went wrong", $"{x.Exception.Message}\n\nThe details were written to the log folder. Your files were not changed by this error.");
            };
            var window = new MainWindow(services);
            MainWindow = window;
            window.Show();
            if (Arg("--screenshots") is { } shots) { await Screenshots.CaptureAsync(window, services, shots, Arg("--walkthrough")); Shutdown(); }
        }
        catch (Exception x)
        {
            Log(services, x);
            if (!headless) MessageBox.Show("ReInstallX could not start.\n\n" + x.Message, "ReInstallX", MessageBoxButton.OK, MessageBoxImage.Error);
            else Console.Error.WriteLine(x);
            Shutdown(1);
        }
    }

    private static void Log(AppServices? s, Exception e)
    {
        try { File.AppendAllText(Path.Combine(s?.DataFolder ?? Path.GetTempPath(), "errors.log"), $"{DateTime.Now:s} {e}\n\n"); } catch (IOException) { }
    }
}
