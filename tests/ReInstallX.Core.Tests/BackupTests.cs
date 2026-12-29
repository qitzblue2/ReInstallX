using System.Security.Cryptography;
using System.Text;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Backup;
using ReInstallX.Core.Handlers;
using ReInstallX.Core.Model;

namespace ReInstallX.Core.Tests;

public sealed class CryptoTests
{
    private static readonly BackupKey Key = BackupKey.Create("pw", 1000).Key;

    [Theory]
    [InlineData(0)] [InlineData(1)] [InlineData(65535)] [InlineData(65536)] [InlineData(65537)] [InlineData(200_000)]
    public void Round_trip_and_random_access(int size)
    {
        var data = RandomNumberGenerator.GetBytes(size);
        var sealed_ = Seal(data);
        using var r = new UnsealingStream(new MemoryStream(sealed_), Key);
        Assert.Equal(size, r.Length);
        var all = new MemoryStream();
        r.CopyTo(all);
        Assert.Equal(data, all.ToArray());
        if (size > 70_000) { r.Position = 65_530; var b = new byte[20]; r.ReadExactly(b); Assert.Equal(data[65_530..65_550], b); }
    }

    [Fact]
    public void Tampering_truncation_and_reordering_are_detected()
    {
        var good = Seal(RandomNumberGenerator.GetBytes(150_000));
        void Bad(byte[] b) => Assert.Throws<InvalidDataException>(() => { using var r = new UnsealingStream(new MemoryStream(b), Key); r.CopyTo(Stream.Null); });
        var flipped = (byte[])good.Clone(); flipped[100] ^= 1; Bad(flipped);
        Bad(good[..(40 + 65552)]);  // cut exactly after the first chunk
        Bad(good[..^1]);
        var swapped = (byte[])good.Clone();
        good.AsSpan(40, 65552).CopyTo(swapped.AsSpan(40 + 65552)); good.AsSpan(40 + 65552, 65552).CopyTo(swapped.AsSpan(40)); Bad(swapped);
    }

    [Fact]
    public void Wrong_password_is_reported()
    {
        var (_, info) = BackupKey.Create("right", 1000);
        BackupKey.Unlock("right", info);
        Assert.Throws<WrongPasswordException>(() => BackupKey.Unlock("wrong", info));
    }

    private static byte[] Seal(byte[] data) { var ms = new MemoryStream(); using (var s = new SealingStream(ms, Key)) s.Write(data); return ms.ToArray(); }
}

public sealed class BackupTests : IDisposable
{
    private readonly TestPc _pc = new();
    private readonly string _usb;
    private readonly BackupEngine _engine;
    public BackupTests() { _usb = Path.Combine(_pc.Root, "USB"); Directory.CreateDirectory(_usb); _engine = new(_pc.Platform, HandlerCatalog.Load()); }
    public void Dispose() => _pc.Dispose();

    internal static ScanResult Sample(TestPc pc)
    {
        pc.Write(@"%APPDATA%\Foo\settings.json", "{\"a\":1}");
        pc.Write(@"%APPDATA%\Foo\themes\dark.json", "dark");
        pc.Write(@"%APPDATA%\Foo\Cache\junk", "junk");
        pc.Write(@"%APPDATA%\Foo\Cookies", "secret");
        pc.Write(@"%APPDATA%\Foo\logins.json", "secret");
        pc.Registry.Add(new(RegHive.CurrentUser, @"Software\Foo"), ("Theme", "dark"), ("Size", 12));
        return new ScanResult
        {
            System = pc.System.Capture(),
            Items =
            [
                new() { Id = "foo", Name = "Foo", Version = "1.0", Compatibility = Compatibility.PackageManagerReinstall, Packages = [new("winget", "Vendor.Foo", "1.0", "winget")], RegistrySettings = [@"HKCU\Software\Foo"],
                    Data = [new() { Id = "settings", Label = "Settings", Kind = DataKind.Settings, Roots = [new() { Path = @"%APPDATA%\Foo" }] }, new() { Id = "logins", Label = "Logins", Kind = DataKind.Credentials, SelectedByDefault = false, Roots = [new() { Path = @"%APPDATA%\Foo", Include = ["/logins.json"] }] }] }
            ],
            Environment = [new("GOPATH", pc.Path_(@"%USERPROFILE%\go"), EnvScope.User) { Development = true }, new("API_TOKEN", "x", EnvScope.User) { Sensitive = true }, new("windir", "C:\\Windows", EnvScope.Machine) { WindowsDefault = true }],
            PathEntries = [new(pc.Path_(@"%USERPROFILE%\go\bin"), EnvScope.User, 0), new(@"%SystemRoot%\system32", EnvScope.Machine, 0) { WindowsDefault = true }]
        };
    }

    private BackupOptions Options(string? password = null) => new() { Destination = _usb, Password = password, KdfIterations = 1000 };
    private static List<ItemSelection> All(ScanResult s) => s.Items.Select(ItemSelection.Default).ToList();

    [Fact]
    public async Task Manifest_and_structure_describe_what_was_saved()
    {
        var scan = Sample(_pc);
        var r = await _engine.RunAsync(scan, All(scan), Options());

        Assert.Equal(Path.Combine(_usb, "ReInstallX_Backup"), r.Folder);
        foreach (var f in new[] { "manifest.json", "backup_info.json", "Environment/user_environment.json", "Environment/path_entries.json", "PackageManifests/winget.json", "RegistryExports/foo.json" }) Assert.True(File.Exists(Path.Combine(r.Folder, f)), f);
        using var store = BackupStore.Open(r.Folder);
        var m = store.ReadManifest();
        var item = Assert.Single(m.Items);
        Assert.Equal([@"%APPDATA%\Foo\settings.json", @"%APPDATA%\Foo\themes\dark.json"], item.Files.Select(f => f.Path).Order());
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("dark"))), item.Files.Single(f => f.Path.EndsWith("dark.json")).Sha256);
        Assert.Contains(m.Skipped, s => s.Path.EndsWith("Cookies"));
        Assert.Contains(m.Skipped, s => s.Path.EndsWith("logins.json"));
        Assert.Equal([@"%USERPROFILE%\go"], m.Environment.Select(e => e.Value));
        Assert.Contains(m.Skipped, s => s.Path.Contains("API_TOKEN"));
        Assert.Equal(@"%USERPROFILE%\go\bin", Assert.Single(m.PathEntries).Value);
        Assert.Equal("12", item.Registry.Single().Values["Size"].Data);
        Assert.Empty(BackupVerifier.Verify(store, m));
        Assert.DoesNotContain("secret", string.Concat(Directory.EnumerateFiles(r.Folder, "*", SearchOption.AllDirectories).Select(File.ReadAllText)));
    }

    [Fact]
    public async Task Source_files_are_never_changed()
    {
        var scan = Sample(_pc);
        var before = Snapshot();
        await _engine.RunAsync(scan, All(scan), Options());
        Assert.Equal(before, Snapshot());
        string Snapshot() => string.Join('\n', Directory.EnumerateFiles(_pc.Paths.UserProfile, "*", SearchOption.AllDirectories).Order().Select(f => f + File.GetLastWriteTimeUtc(f).Ticks + File.ReadAllText(f)));
    }

    [Fact]
    public async Task Second_backup_only_stores_changes_and_old_versions_stay_readable()
    {
        var scan = Sample(_pc);
        var first = await _engine.RunAsync(scan, All(scan), Options());
        _pc.Write(@"%APPDATA%\Foo\settings.json", "{\"a\":2222}");
        _pc.Write(@"%APPDATA%\Foo\copy-of-dark.json", "dark"); // same content as an existing file
        var second = await _engine.RunAsync(scan, All(scan), Options());

        Assert.Equal(2, second.ReusedFiles);
        Assert.Equal(first.Folder, second.Folder);
        using var store = BackupStore.Open(second.Folder);
        Assert.Equal(2, store.Info.Snapshots.Count);
        string Content(string snap, string end) { var ms = new MemoryStream(); store.Extract(store.ReadManifest(snap).AllFiles.Single(f => f.Path.EndsWith(end)), ms); return Encoding.UTF8.GetString(ms.ToArray()); }
        Assert.Equal("{\"a\":1}", Content(first.Summary.Id, "settings.json"));
        Assert.Equal("{\"a\":2222}", Content(second.Summary.Id, "settings.json"));
        Assert.Equal("dark", Content(second.Summary.Id, "copy-of-dark.json"));

        store.DeleteSnapshot(first.Summary.Id); // archives still in use must survive
        Assert.Empty(BackupVerifier.Verify(store, store.ReadManifest()));
        Assert.Throws<InvalidOperationException>(() => store.DeleteSnapshot(second.Summary.Id));
    }

    [Fact]
    public async Task Encrypted_backup_reveals_nothing_without_the_password()
    {
        var scan = Sample(_pc);
        var opt = Options("correct horse");
        opt.IncludeCredentials = true;
        var sel = All(scan); sel[0].DataSets.Add("logins");
        var r = await _engine.RunAsync(scan, sel, opt);

        foreach (var f in Directory.EnumerateFiles(r.Folder, "*", SearchOption.AllDirectories))
        {
            var text = Encoding.Latin1.GetString(File.ReadAllBytes(f));
            Assert.False(text.Contains("logins.json") || text.Contains("Vendor.Foo") || text.Contains("GOPATH"), f);
        }
        Assert.Throws<WrongPasswordException>(() => BackupStore.Open(r.Folder, "nope"));
        using var store = BackupStore.Open(r.Folder, "correct horse");
        var m = store.ReadManifest();
        Assert.Contains(m.AllFiles, f => f.Path.EndsWith("logins.json"));
        Assert.DoesNotContain(m.AllFiles, f => f.Path.EndsWith("Cookies")); // useless on another PC, so never saved
        Assert.Empty(BackupVerifier.Verify(store, m));
        // A plain backup of the same PC goes to its own folder.
        Assert.EndsWith("_2", (await _engine.RunAsync(scan, All(scan), Options())).Folder);
    }

    [Fact]
    public async Task Credentials_require_a_password()
    {
        var scan = Sample(_pc);
        var opt = Options(); opt.IncludeCredentials = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.RunAsync(scan, All(scan), opt));
    }

    [Theory]
    [InlineData(null)] [InlineData("pw")]
    public async Task Interrupted_backup_continues_and_never_replaces_the_good_version(string? password)
    {
        var scan = Sample(_pc);
        for (var i = 0; i < 30; i++) _pc.Write($@"%APPDATA%\Foo\d\{i:D2}.bin", new string((char)('a' + i % 26), 3000 + i));
        var opt = Options(password); opt.ArchivePartBytes = 1; // a new archive for every file
        using var cts = new CancellationTokenSource();
        var n = 0;
        // Cancel in the middle of the copy, once several archives are complete.
        var cancelling = new SyncProgress(p => { if (p.FilesDone >= 20 && n++ == 0) cts.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _engine.RunAsync(scan, All(scan), opt, cancelling, cts.Token));

        var folder = Path.Combine(_usb, "ReInstallX_Backup");
        Assert.Empty(BackupStore.ReadInfo(folder)!.Snapshots);
        Assert.Empty(BackupStore.Find([_usb]));
        var done = await _engine.RunAsync(scan, All(scan), opt);
        Assert.True(done.ResumedInterrupted);
        Assert.True(done.ReusedFiles >= 19, $"{done.ReusedFiles} reused");
        Assert.False(Directory.Exists(Path.Combine(folder, "Recovery")));
        using var store = BackupStore.Open(folder, password);
        Assert.Empty(BackupVerifier.Verify(store, store.ReadManifest()));
    }

    [Fact]
    public async Task Damage_is_found_by_verification()
    {
        var scan = Sample(_pc);
        var r = await _engine.RunAsync(scan, All(scan), Options());
        var zip = Directory.EnumerateFiles(r.Folder, "*.zip", SearchOption.AllDirectories).Single();
        var b = File.ReadAllBytes(zip);
        b[60] ^= 0xFF; b[61] ^= 0xFF;
        File.WriteAllBytes(zip, b);
        using var store = BackupStore.Open(r.Folder);
        Assert.NotEmpty(BackupVerifier.Verify(store, store.ReadManifest()));
    }

    [Fact]
    public async Task Manifest_changes_are_detected()
    {
        var scan = Sample(_pc);
        var r = await _engine.RunAsync(scan, All(scan), Options());
        foreach (var f in Directory.EnumerateFiles(r.Folder, "manifest.json", SearchOption.AllDirectories).ToList()) File.WriteAllText(f, File.ReadAllText(f).Replace("Vendor.Foo", "Evil.Foo"));
        using var store = BackupStore.Open(r.Folder);
        Assert.Throws<InvalidDataException>(() => store.ReadManifest());
    }

    [Fact]
    public async Task Locked_file_is_skipped_and_reported()
    {
        if (!OperatingSystem.IsWindows()) return; // file locks are advisory elsewhere
        var scan = Sample(_pc);
        using var held = new FileStream(_pc.Path_(@"%APPDATA%\Foo\settings.json"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var r = await _engine.RunAsync(scan, All(scan), Options());
        Assert.Contains(r.Manifest.Skipped, s => s.Path.EndsWith("settings.json") && s.Reason.Contains("Could not be read"));
        Assert.Single(r.Manifest.AllFiles);
    }

    [Fact]
    public async Task Installer_with_a_broken_signature_is_refused()
    {
        var scan = Sample(_pc);
        scan.Items[0].InstallerPath = _pc.Write(@"%DOWNLOADS%\foo-1.0.exe", "Inno Setup");
        var sel = All(scan); sel[0].SaveInstaller = true;
        _pc.Signatures.State = SignatureState.Invalid;
        var bad = await _engine.RunAsync(scan, sel, Options());
        Assert.Empty(bad.Manifest.Items[0].Artifacts);
        Assert.Contains(bad.Warnings, w => w.Contains("signature"));
        _pc.Signatures.State = SignatureState.Valid;
        var good = await _engine.RunAsync(scan, sel, Options());
        var a = Assert.Single(good.Manifest.Items[0].Artifacts);
        Assert.Equal("inno", a.Info["Type"]);
        Assert.StartsWith("Installers/Applications/foo-", a.Path);
    }

    [Fact]
    public async Task Fat32_limit_is_reported_before_copying()
    {
        var scan = Sample(_pc);
        var opt = Options(); opt.MaxFileBytes = 5;
        var plan = BackupPlanner.Plan(scan, All(scan), opt, _pc.Paths);
        Assert.Contains(plan.Skipped, s => s.Reason.Contains("exFAT"));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Comparison_reports_program_and_file_changes()
    {
        var scan = Sample(_pc);
        scan.Items.Add(new() { Id = "gone", Name = "Gone", Version = "1" });
        var r = await _engine.RunAsync(scan, All(scan), Options());
        _pc.Write(@"%APPDATA%\Foo\settings.json", "{\"a\":22}");
        _pc.Write(@"%APPDATA%\Foo\new.json", "n");
        scan.Items.RemoveAt(1);
        scan.Items[0].Version = "1.1";
        scan.Items.Add(new() { Id = "bar", Name = "Bar" });
        var c = BackupComparer.Compare(scan, r.Manifest, _pc.Paths);
        Assert.Equal("Bar", Assert.Single(c.NewApplications).Name);
        Assert.Equal("Gone", Assert.Single(c.RemovedApplications).Name);
        Assert.Equal("1.1", Assert.Single(c.UpdatedApplications).Now.Version);
        Assert.Equal(new("Foo", "Settings", 1, 1, 0), Assert.Single(c.ChangedConfigurations));
    }

    private sealed class SyncProgress(Action<BackupProgress> a) : IProgress<BackupProgress> { public void Report(BackupProgress v) => a(v); }
}
