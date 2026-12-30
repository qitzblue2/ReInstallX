using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ReInstallX.App.ViewModels;
using ReInstallX.Core.Backup;
using ReInstallX.Core.Restore;

namespace ReInstallX.App.Services;

/// <summary>Diagnostic mode (<c>--screenshots dir [--walkthrough dir]</c>): renders every page to PNG. Used by CI.</summary>
internal static class Screenshots
{
    public static async Task CaptureAsync(MainWindow window, AppServices services, string directory, string? work)
    {
        Dialogs.Silent = true;
        Directory.CreateDirectory(directory);
        window.Width = 1280; window.Height = 840;
        foreach (var page in window.Vm.Nav.Select(n => n.Name)) { window.Vm.Go(page); await Save(window, directory, page); }
        if (services.StartedFromBackup)
        {
            window.Vm.Go("Restore");
            await Until(() => window.Vm.RestorePage.IsOverview || window.Vm.RestorePage.Message is not null, 60);
            await Save(window, directory, "Started from the drive");
        }
        if (work is not null) await Walkthrough(window, services, directory, work);
    }

    /// <summary>Uses the real pages and commands: scan, choose Notepad++, back it up to the folder, restore it.</summary>
    private static async Task Walkthrough(MainWindow window, AppServices services, string directory, string work)
    {
        var vm = window.Vm;
        Directory.CreateDirectory(work);
        vm.Go("Scan PC");
        await vm.ScanPage.StartCommand.ExecuteAsync(null);
        if (vm.ScanPage.Error is { } scanError) throw new InvalidOperationException(scanError);
        await Save(window, directory, "Walk 1 scan");
        vm.Selection.SetAll(vm.Selection.Items, false);
        var app = vm.Selection.Items.First(i => i.App.HandlerId == "notepad-plus-plus");
        app.CompleteCommand.Execute(null);
        vm.Go("Applications");
        vm.AppsPage.Search = "notepad"; vm.AppsPage.Current = app;
        await Save(window, directory, "Walk 2 applications");
        vm.Go("Backup");
        var backup = (BackupVm)vm.Page!;
        backup.Destination = new(work, work, "Test folder", "\uE8B7", 0, null);
        await backup.PreviewCommand.ExecuteAsync(null);
        await Save(window, directory, "Walk 3 preview");
        await backup.CreateCommand.ExecuteAsync(null);
        await Save(window, directory, "Walk 4 backup");
        var made = BackupStore.Find([work]).FirstOrDefault() ?? throw new InvalidOperationException("No backup was made: " + backup.Message);
        vm.Go("Backup History");
        await Until(() => ((HistoryVm)vm.Page!).Snapshots.Count > 0, 30);
        await Save(window, directory, "Walk 5 history");
        vm.Go("Restore");
        var restore = vm.RestorePage;
        restore.Load(made);
        await Until(() => restore.IsOverview || restore.Message is not null, 120);
        await Save(window, directory, "Walk 6 welcome back");
        restore.ChooseCommand.Execute(null);
        await Save(window, directory, "Walk 7 choose");
        restore.ReinstallCommand.Execute(null);
        await Until(() => restore.Message is not null || restore.IsProgress && !restore.Working && restore.ReportPath is not null, 300);
        if (restore.Message is { } problem) throw new InvalidOperationException(problem);
        await Save(window, directory, "Walk 8 restored");
        File.Copy(restore.ReportPath!, Path.Combine(directory, "report.html"), true);
        if (restore.Steps.Count == 0 || restore.Steps.Any(s => s.Step.State is StepState.Failed)) throw new InvalidOperationException("Restoration failed: " + string.Join("; ", restore.Steps.Select(s => s.Title + " " + s.Message)));

        // Only looks. Removing anything needs a confirmation, which nobody can give here.
        vm.Go("Cleanup");
        await vm.CleanupPage.LookCommand.ExecuteAsync(null);
        await Save(window, directory, "Walk 9 cleanup");
        if (!vm.CleanupPage.ShowResults) throw new InvalidOperationException("Cleanup found nothing to show: " + vm.CleanupPage.Message);
    }

    private static async Task Until(Func<bool> done, int seconds)
    {
        for (var i = 0; i < seconds * 10 && !done(); i++) await Task.Delay(100);
        if (!done()) throw new TimeoutException("The page did not reach the expected state.");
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
