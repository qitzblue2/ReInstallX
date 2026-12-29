using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace ReInstallX.App.Services;

/// <summary>Diagnostic mode (<c>--screenshots dir</c>): renders every page to PNG. Used by CI.</summary>
internal static class Screenshots
{
    public static async Task CaptureAsync(MainWindow window, string directory)
    {
        Directory.CreateDirectory(directory);
        foreach (var page in window.PageNames)
        {
            window.Navigate(page);
            await Task.Delay(400);
            await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            Save(window, Path.Combine(directory, page + ".png"));
        }
    }

    public static void Save(Window window, string file)
    {
        var root = (FrameworkElement)window.Content;
        var bmp = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(root);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(file);
        enc.Save(fs);
    }
}
