using ReInstallX.Core.Cleanup;
using ReInstallX.Core.Handlers;
using ReInstallX.Core.Restore;
using ReInstallX.Core.Scanning;
using Xunit.Abstractions;

namespace ReInstallX.Windows.Tests;

public sealed class CleanupTests(ITestOutputHelper log)
{
    private static bool Disposable => Environment.GetEnvironmentVariable("RIX_E2E") == "1";

    [Fact]
    public void Finding_things_to_clean_reads_real_windows()
    {
        var p = WindowsPlatform.Create();
        var cleaner = new FileCleaner(p);
        foreach (var g in cleaner.Find(DateTime.UtcNow)) log.WriteLine($"{g.Label}: {g.Count} files, {g.Bytes:N0} bytes");
        log.WriteLine($"{cleaner.OldDownloads(TimeSpan.FromDays(30), DateTime.UtcNow).Count} old downloads; usage records: {new AppUsage(p).HasRecords}");
    }

    [Fact]
    public void Recycled_files_arrive_in_the_real_recycle_bin()
    {
        if (!Disposable) return;
        var bin = new WindowsRecycleBin();
        var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "rix recycle ä.txt");
        File.WriteAllText(file, new string('x', 5000));
        var before = bin.Measure();
        Assert.True(bin.Recycle(file));
        Assert.False(File.Exists(file));
        Assert.Equal(before.Count + 1, bin.Measure().Count);
        bin.Empty();
        Assert.Equal(0, bin.Measure().Count);
        Assert.False(bin.Recycle(file)); // no longer there
    }

    [Theory]
    [InlineData("Notepad++.Notepad++", "Notepad++")] // its own uninstaller
    [InlineData("PuTTY.PuTTY", "PuTTY")] // Windows Installer
    public async Task Real_programs_are_uninstalled(string package, string name)
    {
        if (!Disposable) return;
        var p = WindowsPlatform.Create();
        var r = await Winget.RunAsync(p.Processes, new() { File = p.Processes.Which("winget")!, Args = ["install", "--id", package, "--exact", "--source", "winget", "--silent", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity"], Timeout = TimeSpan.FromMinutes(5) }, default);
        log.WriteLine($"winget {r.ExitCode:X8}");
        async Task<List<Core.Model.AppItem>> Installed() => (await new PcScanner(p, HandlerCatalog.Load()) { Scanners = [new RegistryScanner()] }.ScanAsync(new() { MeasureSizes = false })).Items.Where(i => i.Name.StartsWith(name)).ToList();
        var app = Assert.Single(await Installed());
        log.WriteLine($"{app.Name} {app.Method} {app.UninstallCommand}");
        var result = await new AppRemover(p) { WaitForUser = TimeSpan.FromMinutes(1) }.RemoveAsync(app);
        log.WriteLine($"{result.State}: {result.Message}");
        Assert.Equal(StepState.Done, result.State);
        Assert.Empty(await Installed());
    }
}
