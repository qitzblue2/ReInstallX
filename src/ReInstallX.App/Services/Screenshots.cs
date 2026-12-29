using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ReInstallX.App.ViewModels;
using ReInstallX.Core.Backup;

namespace ReInstallX.App.Services;

/// <summary>Diagnostic mode (<c>--screenshots dir [--backup dir]</c>): renders every page to PNG. Used by CI.</summary>
internal static class Screenshots
{
    public static async Task CaptureAsync(MainWindow window, AppServices services, string directory, string? backup)
    {
        Dialogs.Silent = true;
        Directory.CreateDirectory(directory);
        window.Width = 1280; window.Height = 840;
        foreach (var page in window.Vm.Nav.Select(n => n.Name)) { window.Vm.Go(page); await Save(window, directory, page); }
        if (backup is null || BackupStore.Find([backup]).FirstOrDefault() is not { } found) return;
        window.Vm.Go("Restore");
        var restore = window.Vm.RestorePage;
        restore.Load(found);
        for (var i = 0; i < 300 && !restore.IsOverview && restore.Message is null; i++) await Task.Delay(100);
        await Save(window, directory, "Restore overview");
        restore.ChooseCommand.Execute(null);
        await Save(window, directory, "Restore choose");
    }

    private static async Task Save(Window window, string directory, string name)
    {
        await Task.Delay(700);
        await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        var root = (FrameworkElement)window.Content;
        var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(Path.Combine(directory, name + ".png"));
        enc.Save(fs);
    }
}
