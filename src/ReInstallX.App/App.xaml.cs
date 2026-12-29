using System.Windows;
using ReInstallX.App.Services;

namespace ReInstallX.App;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
        var i = Array.IndexOf(e.Args, "--screenshots");
        if (i >= 0 && i + 1 < e.Args.Length)
        {
            await Screenshots.CaptureAsync(window, e.Args[i + 1]);
            Shutdown();
        }
    }
}
