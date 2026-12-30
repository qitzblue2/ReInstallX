using System.Buffers.Binary;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Cleanup;
using ReInstallX.Core.Model;
using ReInstallX.Core.Restore;
using ReInstallX.Core.Scanning;

namespace ReInstallX.Core.Tests;

public sealed class CleanupTests : IDisposable
{
    private readonly TestPc _pc = new();
    private static readonly DateTime Now = DateTime.UtcNow;
    private static readonly TimeSpan Month = TimeSpan.FromDays(30);
    public void Dispose() => _pc.Dispose();

    private static AppItem App(string name, Action<AppItem>? change = null)
    {
        var a = new AppItem { Id = name, Name = name, Method = InstallMethod.Exe, InstallLocation = @"C:\Program Files\" + name, ExecutablePath = $@"C:\Program Files\{name}\{name}.exe", RegistryKey = $@"HKLM\{RegistryScanner.UninstallKey}\{name}", UninstallCommand = $@"""C:\Program Files\{name}\unins000.exe"" /SILENT" };
        change?.Invoke(a);
        return a;
    }

    private void Started(string what, int daysAgo)
    {
        var data = new byte[72];
        BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(60), Now.AddDays(-daysAgo).ToFileTimeUtc());
        _pc.Registry.Add(new(RegHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist\{X}\Count"), (AppUsage.Rot13(what), new RegValue(RegKind.Binary, Convert.ToBase64String(data))));
    }

    private List<UnusedApp> Unused(params AppItem[] apps) => new AppUsage(_pc.Platform).FindUnused(apps, Month, Now);

    [Fact]
    public void Only_applications_proven_unused_are_suggested()
    {
        Started(@"C:\Program Files\Old\Old.exe", 90);
        Started(@"C:\Program Files\New\New.exe", 3);
        Started(@"C:\Program Files\Both\Both.exe", 90);
        Started(@"{0139D44E-6AFE-49F2-8690-3DAFCAE6FFB8}\Both.lnk", 2);
        var r = Unused(App("Old"), App("New"), App("Both"), App("Never seen"));
        Assert.Equal([("Old", true), ("Never seen", false)], r.Select(u => (u.App.Name, u.Suggested)));
        Assert.Null(r[1].LastUsed);
    }

    [Fact]
    public void Recently_changed_settings_background_parts_and_new_installs_count_as_use()
    {
        foreach (var n in new[] { "Data", "Service", "Fresh", "Running", "Dev" }) Started($@"C:\Program Files\{n}\{n}.exe", 90);
        _pc.Write(@"%APPDATA%\Data\settings.json");
        _pc.Registry.Add(new(RegHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\svc"), ("ImagePath", @"""C:\Program Files\Service\svc.exe"" -k"));
        _pc.System.Running.Add("Running");
        var r = Unused(App("Data", a => a.Data.Add(new() { Id = "s", Kind = DataKind.Settings, Roots = [new() { Path = @"%APPDATA%\Data" }] })), App("Service"), App("Fresh", a => a.InstallDate = DateOnly.FromDateTime(Now)), App("Running"), App("Dev", a => a.Category = ItemCategory.DevelopmentTools));
        Assert.Equal(["Dev", "Service"], r.Select(u => u.App.Name));
        Assert.DoesNotContain(r, u => u.Suggested);
    }

    [Fact]
    public void Windows_parts_drivers_runtimes_and_needed_programs_are_never_listed()
    {
        Started(@"C:\Program Files\Steam\Steam.exe", 90);
        var steam = App("Steam", a => a.HandlerId = "steam");
        var game = App("Game", a => { a.Method = InstallMethod.Steam; a.Category = ItemCategory.Games; a.Packages.Add(new("steam", "10")); a.Details["LastPlayed"] = DateTimeOffset.UtcNow.AddDays(-60).ToUnixTimeSeconds().ToString(); });
        var r = Unused(steam, game, App("Part", a => a.Category = ItemCategory.WindowsComponents), App("Driver", a => a.Category = ItemCategory.DriversAndHardware), App("Java", a => a.Runtime = new()), App("ReInstallX"), App("Foo Runtime"), App("Portable", a => a.Method = InstallMethod.Portable));
        Assert.Equal([("Game", true)], r.Select(u => (u.App.Name, u.Suggested)));
    }

    private AppRemover Remover => new(_pc.Platform) { WaitForSilent = TimeSpan.Zero, WaitForUser = TimeSpan.Zero };
    private RegPath Installed(AppItem a, params (string, RegValue)[] more)
    {
        var k = RegPath.Parse(a.RegistryKey!);
        _pc.Registry.Add(k, [("DisplayName", a.Name), .. more]);
        return k;
    }

    [Fact]
    public async Task Programs_are_removed_by_the_uninstaller_registered_now_and_the_result_is_checked()
    {
        var a = App("Old");
        var key = Installed(a, ("QuietUninstallString", @"""C:\Program Files\Old\now.exe"" /VERYSILENT"));
        Assert.Equal(StepState.Failed, (await Remover.RemoveAsync(a)).State); // still registered afterwards
        _pc.Processes.Handler = (_, _) => { _pc.Registry.Data.Remove(key); return new(0, "", ""); };
        Assert.Equal(StepState.Done, (await Remover.RemoveAsync(a)).State);
        Assert.All(_pc.Processes.Log, l => Assert.Equal("now /VERYSILENT", l));
        Assert.Equal(StepState.AlreadyPresent, (await Remover.RemoveAsync(a)).State);
    }

    [Fact]
    public async Task Msi_store_and_steam_use_their_own_ways()
    {
        var msi = App("Msi", a => { a.Method = InstallMethod.Msi; a.ProductCode = "{11111111-2222-3333-4444-555555555555}"; });
        var key = Installed(msi);
        _pc.Processes.Handler = (_, _) => { _pc.Registry.Data.Remove(key); return new(3010, "", ""); };
        Assert.Contains("Restart", (await Remover.RemoveAsync(msi)).Message);
        Assert.Equal("msiexec /x {11111111-2222-3333-4444-555555555555} /passive /norestart", _pc.Processes.Log[^1]);

        var bad = App("Store", a => { a.Method = InstallMethod.Msix; a.Details["PackageFamilyName"] = "x' ; evil"; });
        var before = _pc.Processes.Log.Count;
        Assert.Equal(StepState.Failed, (await Remover.RemoveAsync(bad)).State);
        Assert.Equal(before, _pc.Processes.Log.Count);
    }

    [Fact]
    public async Task Cancelled_running_or_changed_programs_stay()
    {
        var a = App("Old");
        Installed(a, ("UninstallString", @"C:\Program Files\Old\unins000.exe"));
        _pc.Processes.Handler = (_, _) => new(1223, "", "");
        Assert.Equal(StepState.Skipped, (await Remover.RemoveAsync(a)).State);
        _pc.System.Running.Add("Old");
        Assert.Equal(StepState.Skipped, (await Remover.RemoveAsync(a)).State);
        _pc.System.Running.Clear();
        _pc.Registry.Add(RegPath.Parse(a.RegistryKey!), ("DisplayName", "Something else"));
        Assert.Equal(StepState.Failed, (await Remover.RemoveAsync(a)).State);
        Assert.Single(_pc.Processes.Log);
    }

    private string Aged(string token, int days, string text = "12345")
    {
        var p = _pc.Write(token, text);
        File.SetCreationTimeUtc(p, Now.AddDays(-days)); File.SetLastWriteTimeUtc(p, Now.AddDays(-days));
        return p;
    }

    [Fact]
    public void Cleaning_removes_only_what_belongs_to_the_group()
    {
        // Linux has no creation time to set, so "now" is moved instead of the files.
        var later = Now.AddDays(20);
        Aged(@"%LOCALAPPDATA%\Temp\a\old.tmp", 0);
        Aged(@"%LOCALAPPDATA%\Temp\.net\ReInstallX\x.dll", 0);
        _pc.Write(@"%LOCALAPPDATA%\Google\Chrome\User Data\Default\Cache\f_1");
        _pc.Write(@"%LOCALAPPDATA%\Google\Chrome\User Data\Default\Login Data");
        _pc.Write(@"%LOCALAPPDATA%\Google\Chrome\User Data\Default\Bookmarks");
        _pc.Write(@"%LOCALAPPDATA%\Microsoft\Windows\Explorer\thumbcache_96.db");
        _pc.Write(@"%APPDATA%\Microsoft\Windows\Recent\doc.lnk");
        _pc.Write(@"%APPDATA%\Microsoft\Windows\Recent\AutomaticDestinations\f01b4d95cf55d32a.automaticDestinations-ms");
        _pc.Bin.Files.Add("x");
        var cleaner = new FileCleaner(_pc.Platform);
        Assert.DoesNotContain(cleaner.Find(Now), g => g.Id == "temp"); // too new
        var groups = cleaner.Find(later);
        Assert.Equal(["temp", "thumbnails", "recent", "chrome", "recycle-bin"], groups.Select(g => g.Id));
        Assert.Equal(["temp", "thumbnails", "chrome"], groups.Where(g => g.Selected).Select(g => g.Id));

        _pc.System.Running.Add("chrome");
        Assert.NotNull(cleaner.Clean(groups.Single(g => g.Id == "chrome")).Note);
        Assert.True(_pc.Exists(@"%LOCALAPPDATA%\Google\Chrome\User Data\Default\Cache\f_1"));
        _pc.System.Running.Clear();

        foreach (var g in groups) Assert.Equal(g.Count, cleaner.Clean(g).Removed);
        Assert.Empty(cleaner.Find(later));
        Assert.False(Directory.Exists(_pc.Path_(@"%LOCALAPPDATA%\Temp\a")));
        foreach (var kept in new[] { @"%LOCALAPPDATA%\Temp\.net\ReInstallX\x.dll", @"%LOCALAPPDATA%\Google\Chrome\User Data\Default\Login Data", @"%LOCALAPPDATA%\Google\Chrome\User Data\Default\Bookmarks", @"%APPDATA%\Microsoft\Windows\Recent\AutomaticDestinations\f01b4d95cf55d32a.automaticDestinations-ms" })
            Assert.True(_pc.Exists(kept), kept);
    }

    [Fact]
    public void Old_downloads_go_to_the_recycle_bin_and_changed_files_stay()
    {
        _pc.Write(@"%DOWNLOADS%\a.zip"); _pc.Write(@"%DOWNLOADS%\b.zip"); _pc.Write(@"%DOWNLOADS%\folder\c.zip");
        var cleaner = new FileCleaner(_pc.Platform);
        Assert.Empty(cleaner.OldDownloads(Month, Now));
        var old = cleaner.OldDownloads(Month, Now.AddDays(40));
        Assert.Equal(["a.zip", "b.zip"], old.Select(f => Path.GetFileName(f.Path)).Order());
        File.SetLastWriteTimeUtc(_pc.Path_(@"%DOWNLOADS%\b.zip"), Now.AddDays(1));
        var r = cleaner.Recycle(old);
        Assert.Equal((1, 1), (r.Removed, r.InUse));
        Assert.Equal("a.zip", Path.GetFileName(_pc.Bin.Files.Single()));
        Assert.True(_pc.Exists(@"%DOWNLOADS%\b.zip"));
    }
}
