using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Backup;
using ReInstallX.Core.Handlers;
using ReInstallX.Core.Model;
using ReInstallX.Core.Scanning;
using ReInstallX.Core.Storage;

namespace ReInstallX.Core.Tests;

public sealed class StorageTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("rix-db").FullName;
    private string File_ => Path.Combine(_dir, "sub", "test.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    [Fact]
    public void Settings_history_and_the_last_scan_survive_a_restart()
    {
        var db = new LocalDatabase(File_);
        db.Set("settings", new AppSettings { KeepVersions = 9 });
        db.Set("settings", new AppSettings { KeepVersions = 7, Exclusions = ["*.iso"] });
        db.AddBackup(new() { SnapshotId = "old", CreatedUtc = new(2026, 1, 1), Folder = "E:\\x" });
        db.AddBackup(new() { SnapshotId = "new", CreatedUtc = new(2026, 2, 1) });
        for (var i = 0; i < 5; i++) db.SaveScan(new() { Items = [new() { Id = "app" + i, Name = "App" }] });

        db = new(File_);
        Assert.Equal((7, "*.iso"), (db.Get<AppSettings>("settings")!.KeepVersions, db.Get<AppSettings>("settings")!.Exclusions.Single()));
        Assert.Null(db.Get<AppSettings>("missing"));
        Assert.Equal(["new", "old"], db.Backups().Select(b => b.SnapshotId));
        db.RemoveBackup("old");
        Assert.Single(db.Backups());
        Assert.Equal("app4", db.LastScan()!.Items.Single().Id);
    }

    [Fact]
    public void Secret_variables_are_not_written_to_disk()
    {
        var db = new LocalDatabase(File_);
        var scan = new ScanResult { Environment = [new("API_TOKEN", "hunter2-secret", EnvScope.User, false) { Sensitive = true }] };
        db.SaveScan(scan);
        Assert.Equal("", db.LastScan()!.Environment.Single().Value);
        Assert.Equal("hunter2-secret", scan.Environment.Single().Value);
    }

    [Fact]
    public void A_damaged_database_is_replaced_and_kept_aside()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
        File.WriteAllText(File_, new string('x', 5000));
        var db = new LocalDatabase(File_);
        db.Set("a", 1);
        Assert.Equal(1, db.Get<int>("a"));
        Assert.True(File.Exists(File_ + ".damaged"));
    }

    [Fact]
    public async Task The_program_itself_is_placed_on_the_drive()
    {
        using var pc = new TestPc("alice");
        var exe = Path.Combine(_dir, "whatever.exe");
        File.WriteAllText(exe, "v1");
        var usb = Directory.CreateDirectory(Path.Combine(_dir, "usb")).FullName;
        var scan = BackupTests.Sample(pc);
        var sel = scan.Items.Select(ItemSelection.Default).ToList();
        async Task<string> Run() => (await new BackupEngine(pc.Platform, HandlerCatalog.Load()).RunAsync(scan, sel, new() { Destination = usb, LauncherPath = exe })).Folder;
        var folder = await Run();
        Assert.Equal("v1", File.ReadAllText(Path.Combine(folder, "ReInstallX.exe")));
        File.WriteAllText(exe, "v2 longer");
        await Run();
        Assert.Equal("v2 longer", File.ReadAllText(Path.Combine(folder, "ReInstallX.exe")));
    }
}
