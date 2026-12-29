using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Backup;
using ReInstallX.Core.Handlers;
using ReInstallX.Core.Model;
using ReInstallX.Core.Restore;
using ReInstallX.Core.Scanning;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Tests;

public sealed class Answers : IRestoreInteraction
{
    public bool OtherVersion = true, Unsigned, Manager = true;
    public List<string> Asked { get; } = [];
    public Task<bool> InstallOtherVersionAsync(string a, string w, string v) { Asked.Add($"{a} {w}->{v}"); return Task.FromResult(OtherVersion); }
    public Task<bool> RunUnsignedInstallerAsync(string a, string f) { Asked.Add("unsigned " + a); return Task.FromResult(Unsigned); }
    public Task<bool> InstallPackageManagerAsync(string n, string s) { Asked.Add("manager " + n); return Task.FromResult(Manager); }
}

public sealed class RestoreTests : IDisposable
{
    private readonly TestPc _old = new("alice"), _new = new("bob");
    private readonly string _usb = Directory.CreateTempSubdirectory("rix-usb").FullName;
    private readonly HandlerCatalog _handlers = HandlerCatalog.Load();
    private readonly Answers _ask = new();
    private BackupStore? _store;

    public RestoreTests()
    {
        _new.Processes.Commands["winget"] = "winget.exe";
        _new.Processes.Handler = (file, args) =>
        {
            if (args.Contains("--versions")) return new(0, "Found X\nVersion\n-------\n2.0\n1.0\n", "");
            if (args[0] == "install") _new.Registry.Add(new(RegHive.LocalMachine, RegistryScanner.UninstallKey + "\\" + args[2]), ("DisplayName", args[2].Split('.')[^1]), ("DisplayVersion", args.Contains("--version") ? args[args.ToList().IndexOf("--version") + 1] : "2.0"));
            return new(0, "", "");
        };
    }

    public void Dispose() { _store?.Dispose(); _old.Dispose(); _new.Dispose(); Directory.Delete(_usb, true); }

    private async Task<BackupManifest> Backup(ScanResult scan, string? password = null, Action<BackupOptions, List<ItemSelection>>? change = null)
    {
        var o = new BackupOptions { Destination = _usb, Password = password, KdfIterations = 1000 };
        var sel = scan.Items.Select(ItemSelection.Default).ToList();
        change?.Invoke(o, sel);
        var r = await new BackupEngine(_old.Platform, _handlers).RunAsync(scan, sel, o);
        _store = BackupStore.Open(r.Folder, password);
        return _store.ReadManifest();
    }

    private RestoreEngine Engine(BackupManifest m, Action<List<RestoreSelection>>? change = null, Action<RestoreOptions>? options = null)
    {
        var sel = m.Items.Select(RestoreSelection.Default).ToList();
        change?.Invoke(sel);
        var o = new RestoreOptions { StateFolder = Path.Combine(_new.Root, "state") };
        options?.Invoke(o);
        return new(_new.Platform, _handlers, _store!, m, sel, o, _ask);
    }

    [Fact]
    public async Task Starting_over_works_on_a_pc_that_never_restored_anything()
    {
        var m = await Backup(BackupTests.Sample(_old));
        var o = new RestoreOptions { StateFolder = Path.Combine(_new.Root, "never", "created") };
        RestoreEngine.Forget(o, m);
        Assert.False(RestoreEngine.HasUnfinished(o, m));
    }

    [Theory]
    [InlineData(0x8A150001, 3, StepState.Done)] // internal error: passes by itself
    [InlineData(0x8A150014, 1, StepState.Failed)] // no such package: trying again is pointless
    public async Task Passing_winget_errors_are_tried_again(uint code, int calls, StepState expected)
    {
        var m = await Backup(BackupTests.Sample(_old));
        var works = _new.Processes.Handler;
        var n = 0;
        _new.Processes.Handler = (f, a) => a[0] == "install" && ++n < 3 ? new(unchecked((int)code), "", "") : works(f, a);
        var delay = Winget.RetryDelay;
        Winget.RetryDelay = TimeSpan.Zero;
        try
        {
            var e = Engine(m);
            await e.RunAsync();
            Assert.Equal((expected, calls), (e.Steps[0].State, n));
        }
        finally { Winget.RetryDelay = delay; }
    }

    [Fact]
    public async Task A_step_retried_while_others_still_run_gets_its_turn()
    {
        var m = await Backup(BackupTests.Sample(_old));
        var works = _new.Processes.Handler;
        var broken = true;
        _new.Processes.Handler = (f, a) => broken && a[0] == "install" ? new(1, "", "no network") : works(f, a);
        var e = Engine(m);
        e.StepChanged += s =>
        {
            if (!broken || s.State != StepState.Done) return;
            broken = false;
            e.Retry(e.Steps[0]);
        };
        await e.RunAsync();
        Assert.False(broken);
        Assert.DoesNotContain(e.Steps, s => s.State is StepState.Waiting or StepState.Running);
        Assert.Equal(StepState.Done, e.Steps[0].State);
    }

    [Theory]
    [InlineData(null)] [InlineData("pw")]
    public async Task Application_settings_and_environment_arrive_under_the_new_user_name(string? password)
    {
        var m = await Backup(BackupTests.Sample(_old), password);
        Directory.CreateDirectory(_new.Path_(@"%USERPROFILE%\go\bin"));
        var e = Engine(m);
        await e.RunAsync();

        Assert.All(e.Steps, s => Assert.True(s.State == StepState.Done, $"{s.Title}: {s.State} {s.Message}"));
        Assert.Equal("{\"a\":1}", _new.Read(@"%APPDATA%\Foo\settings.json"));
        Assert.Contains(_new.Processes.Log, l => l.StartsWith("winget install --id Vendor.Foo") && l.EndsWith("--version 1.0"));
        Assert.Equal("dark", _new.Registry.Values(new(RegHive.CurrentUser, @"Software\Foo"))["Theme"].Data);
        Assert.Equal(_new.Path_(@"%USERPROFILE%\go"), _new.Env.Vars.Single(v => v.Name == "GOPATH").Value);
        Assert.Equal(_new.Path_(@"%USERPROFILE%\go\bin"), _new.Env.Vars.Single(v => v.Name == "Path").Value);
        Assert.Equal([StepKind.Install, StepKind.Files, StepKind.Registry, StepKind.Variables, StepKind.Path], e.Steps.Select(s => s.Kind));
        var report = File.ReadAllText(e.WriteReport());
        Assert.Contains("Foo", report);
    }

    [Fact]
    public async Task Existing_files_are_copied_aside_or_kept()
    {
        var m = await Backup(BackupTests.Sample(_old));
        _new.Write(@"%APPDATA%\Foo\settings.json", "mine");
        await Engine(m, options: o => o.Existing = ExistingFiles.KeepExisting).RunAsync();
        Assert.Equal("mine", _new.Read(@"%APPDATA%\Foo\settings.json"));
        await Engine(m, options: o => o.StateFolder = Path.Combine(_new.Root, "state2")).RunAsync();
        Assert.Equal("{\"a\":1}", _new.Read(@"%APPDATA%\Foo\settings.json"));
        Assert.Equal("mine", File.ReadAllText(Directory.EnumerateFiles(Path.Combine(_new.Root, "state2", "Replaced files"), "settings.json", SearchOption.AllDirectories).Single()));
    }

    [Fact]
    public async Task Missing_version_is_only_replaced_with_permission()
    {
        var scan = BackupTests.Sample(_old);
        scan.Items[0].Packages[0] = scan.Items[0].Packages[0] with { Version = "0.9" };
        var m = await Backup(scan);
        _ask.OtherVersion = false;
        var e = Engine(m);
        await e.RunAsync();
        Assert.Equal(["Foo 0.9->2.0"], _ask.Asked);
        Assert.Equal(StepState.Skipped, e.Steps[0].State);
        Assert.DoesNotContain(_new.Processes.Log, l => l.StartsWith("winget install"));
        _ask.OtherVersion = true;
        e.Retry(e.Steps[0]);
        await e.RunAsync();
        Assert.Equal(StepState.Done, e.Steps[0].State);
    }

    [Fact]
    public async Task Installer_success_without_an_installed_program_is_a_failure_and_other_steps_continue()
    {
        var m = await Backup(BackupTests.Sample(_old));
        _new.Processes.Handler = (_, a) => a.Contains("--versions") ? new(0, "Version\n-----\n1.0\n", "") : new(a[0] == "list" ? 1 : 0, "", "");
        var e = Engine(m);
        await e.RunAsync();
        Assert.Equal(StepState.Failed, e.Steps[0].State);
        Assert.Contains("could not be found", e.Steps[0].Message);
        Assert.Equal(StepState.Done, e.Steps.Single(s => s.Kind == StepKind.Files).State);
    }

    [Fact]
    public async Task Restore_continues_after_the_program_was_closed()
    {
        var m = await Backup(BackupTests.Sample(_old));
        using var cts = new CancellationTokenSource();
        var first = Engine(m);
        first.StepChanged += s => { if (s.Kind == StepKind.Install && s.State == StepState.Done) cts.Cancel(); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first.RunAsync(cts.Token));
        var second = Engine(m);
        Assert.True(second.Resumed);
        Assert.Equal(StepState.Done, second.Steps[0].State);
        await second.RunAsync();
        Assert.Single(_new.Processes.Log, l => l.StartsWith("winget install"));
        Assert.True(_new.Exists(@"%APPDATA%\Foo\settings.json"));
    }

    [Fact]
    public async Task Single_file_can_be_restored_alone()
    {
        var m = await Backup(BackupTests.Sample(_old));
        var e = Engine(m, s => { s[0].Install = s[0].Settings = s[0].Packages = false; s[0].OnlyFiles = [@"%APPDATA%\Foo\themes\dark.json"]; }, o => o.RestoreEnvironment = false);
        await e.RunAsync();
        Assert.Single(e.Steps);
        Assert.True(_new.Exists(@"%APPDATA%\Foo\themes\dark.json"));
        Assert.False(_new.Exists(@"%APPDATA%\Foo\settings.json"));
    }

    [Fact]
    public async Task Damaged_file_is_reported_and_does_not_replace_the_existing_one()
    {
        var m = await Backup(BackupTests.Sample(_old));
        m.Items[0].Files.Single(f => f.Path.EndsWith("settings.json")).Sha256 = new string('0', 64);
        _new.Write(@"%APPDATA%\Foo\settings.json", "good");
        var e = Engine(m);
        await e.RunAsync();
        Assert.Equal("good", _new.Read(@"%APPDATA%\Foo\settings.json"));
        Assert.Contains("damaged", e.Steps.Single(s => s.Kind == StepKind.Files).Message);
        Assert.True(_new.Exists(@"%APPDATA%\Foo\themes\dark.json"));
    }

    [Theory]
    [InlineData(@"%WINDIR%\System32\evil.dll")]
    [InlineData(@"%APPDATA%\..\..\evil.txt")]
    [InlineData(@"%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\evil.bat")]
    [InlineData(@"evil.txt")]
    public async Task Tampered_paths_are_refused(string path)
    {
        var m = await Backup(BackupTests.Sample(_old));
        m.Items[0].Files[0].Path = path;
        var e = Engine(m);
        await e.RunAsync();
        Assert.Equal(StepState.Failed, e.Steps.Single(s => s.Kind == StepKind.Files).State);
        Assert.False(_new.Exists(path));
    }

    [Fact]
    public async Task Tampered_registry_keys_and_package_names_are_refused()
    {
        var scan = BackupTests.Sample(_old);
        scan.Items[0].PackageLists.Add(new() { Kind = "dotnet-tool", Label = "t", Items = [new("ok-tool", "1.0"), new("--evil", null), new("a&calc", null)] });
        var m = await Backup(scan);
        m.Items[0].Registry[0].Key = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
        _new.Processes.Commands["dotnet"] = "dotnet.exe";
        var e = Engine(m);
        await e.RunAsync();
        Assert.Equal(StepState.Failed, e.Steps.Single(s => s.Kind == StepKind.Registry).State);
        Assert.Equal(["dotnet tool install --global ok-tool --version 1.0"], _new.Processes.Log.Where(l => l.StartsWith("dotnet")));
        Assert.Contains("1 of 3", e.Steps.Single(s => s.Kind == StepKind.Packages).Message);
    }

    [Fact]
    public async Task Running_application_blocks_its_data_until_closed()
    {
        var scan = BackupTests.Sample(_old);
        scan.Items[0].Processes.Add("foo");
        var m = await Backup(scan);
        _new.System.Running.Add("foo");
        var e = Engine(m);
        await e.RunAsync();
        var files = e.Steps.Single(s => s.Kind == StepKind.Files);
        Assert.Contains("Close it", files.Message);
        _new.System.Running.Clear();
        e.Retry(files);
        await e.RunAsync();
        Assert.Equal(StepState.Done, files.State);
    }

    [Fact]
    public async Task Java_home_follows_the_runtime_and_dependencies_come_first()
    {
        const string oldHome = @"%PROGRAMFILES%\Eclipse Adoptium\jdk-21.0.1", newHome = @"%PROGRAMFILES%\Eclipse Adoptium\jdk-21.0.9";
        AppItem Java(string major, bool isDefault) => new() { Id = "java-" + major, Name = "Temurin " + major, Version = major + ".0.1", HandlerId = "java", Category = ItemCategory.ProgrammingLanguages, Compatibility = Compatibility.PackageManagerReinstall, Packages = [new("winget", $"EclipseAdoptium.Temurin.{major}.JDK")], Details = { ["Compiler (javac)"] = "Available" }, Runtime = new() { Family = "java", Vendor = "Eclipse Temurin", Major = major, Version = major + ".0.1", Home = $@"%PROGRAMFILES%\Eclipse Adoptium\jdk-{major}.0.1", IsDefault = isDefault } };
        _old.Write(@"%PROGRAMFILES%\apache-maven\bin\mvn.cmd"); _old.Write(@"%USERPROFILE%\.m2\settings.xml", "<s/>");
        var scan = new ScanResult
        {
            System = _old.System.Capture(),
            Items = [new() { Id = "maven", Name = "Apache Maven", HandlerId = "maven", Category = ItemCategory.DevelopmentTools, Method = InstallMethod.Archive, Compatibility = Compatibility.FullyPortable, Dependencies = ["java"], ExecutablePath = _old.Path_(@"%PROGRAMFILES%\apache-maven\bin\mvn.cmd"),
                        Data = [new() { Id = "program-folder", Label = "Maven", Kind = DataKind.ProgramFiles, Roots = [new() { Path = @"%PROGRAMFILES%\apache-maven" }] }, new() { Id = "config", Label = "Config", Kind = DataKind.Settings, Roots = [new() { Path = @"%USERPROFILE%\.m2" }] }] }, Java("21", true), Java("17", false)],
            Environment = [new("JAVA_HOME", _old.Path_(oldHome), EnvScope.Machine) { Development = true }, new("GONE_HOME", @"%PROGRAMFILES%\Nowhere", EnvScope.User)],
            PathEntries = [new(@"%JAVA_HOME%\bin", EnvScope.Machine, 0), new(_old.Path_(oldHome + @"\bin"), EnvScope.Machine, 1)]
        };
        var m = await Backup(scan);
        _new.Processes.Handler = (f, a) =>
        {
            if (f == "winget" && a[0] == "install")
            {
                var home = a[2].Contains("21") ? newHome : @"%PROGRAMFILES%\Eclipse Adoptium\jdk-17.0.9";
                foreach (var x in new[] { "java.exe", "javac.exe" }) _new.Write(home + @"\bin\" + x);
                _new.Write(home + @"\release", $"IMPLEMENTOR=\"Eclipse Adoptium\"\nJAVA_VERSION=\"{(a[2].Contains("21") ? "21.0.9" : "17.0.9")}\"");
            }
            return new(0, "", "");
        };
        _new.Env.Set(new("Path", @"C:\Windows\system32", EnvScope.Machine, true));
        var e = Engine(m);
        await e.RunAsync();

        Assert.Equal(["java-17", "java-21", "maven", "maven", "environment", "environment"], e.Steps.Select(s => s.ItemId));
        Assert.All(e.Steps, s => Assert.True(s.State == StepState.Done, s.Title + ": " + s.Message));
        Assert.Equal(_new.Path_(newHome), _new.Env.Vars.Single(v => v.Name == "JAVA_HOME").Value.Replace('\\', Path.DirectorySeparatorChar));
        Assert.Contains("GONE_HOME", e.Steps.Single(s => s.Kind == StepKind.Variables).Message);
        var path = _new.Env.Vars.Single(v => v.Name == "Path").Value.Split(';');
        Assert.Equal(@"C:\Windows\system32", path[0]);
        Assert.Contains(path, p => p.Replace('\\', '/').EndsWith("jdk-21.0.9/bin"));
        Assert.True(_new.Exists(@"%PROGRAMFILES%\apache-maven\bin\mvn.cmd"));
    }

    [Fact]
    public async Task Driver_is_only_installed_when_the_device_is_present()
    {
        var scan = new ScanResult { System = _old.System.Capture(), Items = [new() { Id = "drv", Name = "Card", Method = InstallMethod.Driver, Category = ItemCategory.DriversAndHardware, Details = { ["Inf"] = "oem5.inf", ["HardwareIds"] = @"PCI\VEN_1&DEV_2" } }] };
        var m = await Backup(scan);
        var e = Engine(m, s => s[0].Install = true);
        await e.RunAsync();
        Assert.Equal(StepState.Skipped, e.Steps[0].State);
        _new.System.Hardware.Add(@"PCI\VEN_1&DEV_2");
        e.Retry(e.Steps[0]);
        await e.RunAsync();
        Assert.Equal(StepState.Done, e.Steps[0].State);
        Assert.Single(_new.Elevated.Requests.Last().AddDriverInfs);
    }

    [Fact]
    public async Task Saved_installer_is_checked_and_run_silently_when_it_is_the_only_way()
    {
        var scan = BackupTests.Sample(_old);
        scan.Items[0].Packages.Clear();
        scan.Items[0].Compatibility = Compatibility.InstallerReinstall;
        scan.Items[0].InstallerPath = _old.Write(@"%DOWNLOADS%\foo-1.0.exe", "xx Inno Setup xx");
        var m = await Backup(scan, null, (_, s) => s[0].SaveInstaller = true);
        _new.Signatures.State = SignatureState.Unsigned;
        var e = Engine(m);
        await e.RunAsync();
        Assert.Equal((StepState.Skipped, "unsigned Foo"), (e.Steps[0].State, _ask.Asked.Single()));
        _new.Signatures.State = SignatureState.Valid;
        _new.Processes.Handler = (f, _) => { _new.Registry.Add(new(RegHive.LocalMachine, RegistryScanner.UninstallKey + "\\Foo"), ("DisplayName", "Foo"), ("DisplayVersion", "1.0")); return new(0, "", ""); };
        e.Retry(e.Steps[0]);
        await e.RunAsync();
        Assert.Equal(StepState.Done, e.Steps[0].State);
        Assert.Contains(_new.Processes.Log, l => l.StartsWith("foo-1.0 /VERYSILENT"));
        File.AppendAllText(_store!.Full(m.Items[0].Artifacts[0].Path), "tampered");
        _new.Registry.Data.Clear();
        var again = Engine(m, options: o => o.StateFolder = Path.Combine(_new.Root, "s2"));
        await again.RunAsync();
        Assert.Contains("checksum", again.Steps[0].Message);
    }

    [Fact]
    public void Path_merge_keeps_order_and_skips_duplicates_and_missing_folders()
    {
        var plan = new EnvironmentPlanner(_new.Paths, new Dictionary<string, string>(), d => !d.Contains("missing")).Path(
            new() { PathEntries = [new(@"C:\Tools\", EnvScope.User, 0), new(@"c:\already", EnvScope.User, 1), new(@"C:\missing", EnvScope.User, 2), new(@"C:\tools", EnvScope.User, 3)] },
            [new("Path", @"C:\Windows;C:\Already\", EnvScope.Machine), new("PATH", @"C:\Mine", EnvScope.User)]);
        Assert.Equal(@"C:\Mine;C:\Tools\", Assert.Single(plan.Set).Value.Replace('/', '\\'));
        Assert.Equal(@"C:\missing", Assert.Single(plan.NotRestored).Name.Replace('/', '\\'));
        Assert.Equal(2, plan.Unchanged.Count);
    }
}
