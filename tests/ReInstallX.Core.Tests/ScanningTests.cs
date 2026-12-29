using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Handlers;
using ReInstallX.Core.Model;
using ReInstallX.Core.Scanning;
using ReInstallX.Core.Scanning.Development;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Tests;

public sealed class ScanningTests : IDisposable
{
    private readonly TestPc _pc = new();
    public void Dispose() => _pc.Dispose();

    private static RegPath Uninstall(string key, RegHive hive = RegHive.LocalMachine, RegView view = RegView.Reg64) => new(hive, RegistryScanner.UninstallKey + "\\" + key, view);

    [Fact]
    public void Registry_reads_every_hive_and_skips_updates_and_components()
    {
        _pc.Registry.Add(Uninstall("App1"), ("DisplayName", "First App"), ("DisplayVersion", "1.2"), ("DisplayIcon", @"""C:\Program Files\First\first.exe"",0"), ("EstimatedSize", 2048), ("InstallDate", "20250131"));
        _pc.Registry.Add(Uninstall("{11111111-2222-3333-4444-555555555555}", view: RegView.Reg32), ("DisplayName", "Msi App"), ("WindowsInstaller", 1), ("UninstallString", "MsiExec.exe /I{11111111-2222-3333-4444-555555555555}"));
        _pc.Registry.Add(Uninstall("User", RegHive.CurrentUser), ("DisplayName", "User App"), ("UninstallString", @"C:\Users\a\AppData\Local\UserApp\unins000.exe /x"));
        _pc.Registry.Add(Uninstall("Hidden"), ("DisplayName", "Component"), ("SystemComponent", 1));
        _pc.Registry.Add(Uninstall("KB123456"), ("DisplayName", "Update (KB123456)"));
        _pc.Registry.Add(Uninstall("Child"), ("DisplayName", "Child"), ("ParentKeyName", "App1"));
        _pc.Registry.Add(Uninstall("NoName"), ("Publisher", "x"));

        var items = RegistryScanner.Read(_pc.Registry);

        Assert.Equal(["First App", "Msi App", "User App"], items.Select(i => i.Name).Order());
        var first = items.Single(i => i.Name == "First App");
        Assert.Equal(@"C:\Program Files\First", first.InstallLocation);
        Assert.Equal(@"C:\Program Files\First\first.exe", first.ExecutablePath);
        Assert.Equal(2048 * 1024, first.SizeBytes);
        Assert.Equal(new DateOnly(2025, 1, 31), first.InstallDate);
        Assert.Equal(InstallMethod.Msi, items.Single(i => i.Name == "Msi App").Method);
        Assert.Equal(@"C:\Users\a\AppData\Local\UserApp", items.Single(i => i.Name == "User App").InstallLocation);
    }

    [Fact]
    public void Winget_table_is_parsed_by_position_in_any_language_and_repairs_cut_ids()
    {
        // German headers, a progress spinner before the table, a wide-character name, and a truncated id.
        var text = "   - \r   \\ \r" + new string(' ', 120) + "\n   - \n" +
            "Name                 ID                       Version    Verfügbar Quelle\n" +
            "---------------------------------------------------------------------------\n" +
            "7-Zip 24.09 (x64)    7zip.7zip                24.09      25.00     winget\n" +
            "微信                 Tencent.WeChat           3.9.1                winget\n" +
            "Some Long Package N… Vendor.VeryLongPackageN… 1.0                  winget\n" +
            "Local thing          ARP\\Machine\\X64\\Local    2.0\n" +
            "Store App            9NBLGGH4NNS1             Unknown              msstore\n";
        var rows = WingetScanner.ParseTable(text, [new("winget", "Vendor.VeryLongPackageName", "1.0")]).ToList();
        Assert.Equal(["7zip.7zip", "Tencent.WeChat", "Vendor.VeryLongPackageName", "9NBLGGH4NNS1"], rows.Select(r => r.Id));
        Assert.Equal("24.09", rows[0].Version);
        Assert.Equal("微信", rows[1].Name);
        Assert.Equal("msstore", rows[3].Source);
    }

    [Fact]
    public void Same_application_from_several_sources_is_one_item()
    {
        var merged = ItemMerger.Merge([
            new() { Name = "7-Zip 24.09 (x64)", Version = "24.09", Method = InstallMethod.Exe, InstallLocation = @"C:\Program Files\7-Zip", Sources = ["reg"] },
            new() { Name = "7-Zip 24.09 (x64)", Version = "24.09", Method = InstallMethod.Winget, Packages = [new("winget", "7zip.7zip", "24.09")], Sources = ["winget"] },
            new() { Name = "7-Zip", Version = "24.9.0", Method = InstallMethod.Chocolatey, Packages = [new("chocolatey", "7zip", "24.9.0")], Sources = ["choco"] }
        ]);
        var item = Assert.Single(merged);
        Assert.Equal(["reg", "choco", "winget"], item.Sources);
        Assert.Equal(2, item.Packages.Count);
    }

    [Fact]
    public void Different_architectures_and_versions_stay_separate()
    {
        var merged = ItemMerger.Merge([
            new() { Name = "Runtime 2022 (x64)", Version = "14.4", Method = InstallMethod.Exe }, new() { Name = "Runtime 2022 (x86)", Version = "14.4", Method = InstallMethod.Exe },
            new() { Name = "Tool", Version = "1.0", Method = InstallMethod.Exe, InstallLocation = @"C:\T1" }, new() { Name = "Tool", Version = "2.0", Method = InstallMethod.Exe, InstallLocation = @"C:\T2" }
        ]);
        Assert.Equal(4, merged.Count);
        Assert.Equal(4, merged.Select(m => m.Id).Distinct().Count());
    }

    [Fact]
    public async Task Java_versions_vendor_and_default_are_detected_from_release_files()
    {
        void Jdk(string dir, string version, string implementor, bool jdk = true)
        {
            _pc.Write($@"%PROGRAMFILES%\{dir}\bin\java.exe");
            if (jdk) _pc.Write($@"%PROGRAMFILES%\{dir}\bin\javac.exe");
            _pc.Write($@"%PROGRAMFILES%\{dir}\release", $"IMPLEMENTOR=\"{implementor}\"\nJAVA_VERSION=\"{version}\"\n");
        }
        Jdk(@"Eclipse Adoptium\jdk-21.0.5.11-hotspot", "21.0.5", "Eclipse Adoptium");
        Jdk(@"Eclipse Adoptium\jre-8.0.432.6-hotspot", "1.8.0_432", "Temurin", false);
        Jdk(@"Amazon Corretto\jdk17.0.13_11", "17.0.13", "Amazon.com Inc.");
        _pc.Env.Set(new("JAVA_HOME", _pc.Path_(@"%PROGRAMFILES%\Eclipse Adoptium\jdk-21.0.5.11-hotspot"), EnvScope.Machine));
        _pc.Write(@"%USERPROFILE%\.m2\settings.xml", "<settings/>");
        _pc.Write(@"%USERPROFILE%\.m2\repository\a\b.jar");

        var ctx = await Run(new JavaScanner());

        var java = ctx.Items.Where(i => i.Runtime?.Family == "java").ToDictionary(i => i.Runtime!.Major);
        Assert.Equal(["17", "21", "8"], java.Keys.Order(StringComparer.Ordinal));
        Assert.True(java["21"].Runtime!.IsDefault);
        Assert.Equal("EclipseAdoptium.Temurin.21.JDK", java["21"].Package("winget")!.Id);
        Assert.Equal("EclipseAdoptium.Temurin.8.JRE", java["8"].Package("winget")!.Id);
        Assert.Equal("Amazon.Corretto.17.JDK", java["17"].Package("winget")!.Id);
        Assert.StartsWith("%PROGRAMFILES%", java["21"].Runtime!.Home);
        var maven = ctx.Items.Single(i => i.Id == "maven");
        Assert.False(maven.Data.Single(d => d.Id == "repository").SelectedByDefault);
    }

    [Fact]
    public async Task Python_packages_and_virtual_environments_are_read_without_running_python()
    {
        var home = @"%LOCALAPPDATA%\Programs\Python\Python312";
        _pc.Write(home + @"\python.exe");
        _pc.Write(home + @"\include\patchlevel.h", "#define PY_VERSION \"3.12.7\"\n");
        _pc.Write(home + @"\Lib\site-packages\requests-2.32.3.dist-info\METADATA", "Metadata-Version: 2.1\nName: requests\nVersion: 2.32.3\n");
        _pc.Write(home + @"\Lib\site-packages\pip-24.2.dist-info\METADATA", "Name: pip\n");
        _pc.Write(home + @"\Lib\site-packages\mylocal-1.0.dist-info\METADATA", "Name: mylocal\n");
        _pc.Write(home + @"\Lib\site-packages\mylocal-1.0.dist-info\direct_url.json", "{\"url\":\"file:///C:/work/mylocal\"}");
        _pc.Registry.Add(new(RegHive.CurrentUser, @"Software\Python\PythonCore\3.12\InstallPath"), ("", _pc.Path_(home)));
        _pc.Write(@"%USERPROFILE%\code\web\.venv\pyvenv.cfg", "home = C:\\x\nversion = 3.12.7\n");
        _pc.Write(@"%USERPROFILE%\code\web\.venv\Lib\site-packages\Flask-3.0.3.dist-info\METADATA", "Name: Flask\n");
        _pc.Write(@"%USERPROFILE%\code\web\requirements.txt", "flask\n");

        var ctx = await Run(new PythonScanner());

        var py = Assert.Single(ctx.Items);
        Assert.Equal("3.12.7", py.Version);
        Assert.Equal("Python.Python.3.12", py.Package("winget")!.Id);
        Assert.Equal([new("requests", "2.32.3")], py.PackageLists.Single(l => l.Kind == "pip").Items);
        var venv = py.PackageLists.Single(l => l.Kind == "python-venv");
        Assert.Equal(@"%USERPROFILE%\code\web\.venv", venv.Target);
        Assert.Equal("Virtual environment web\\.venv", venv.Label);
        Assert.Equal([new("Flask", "3.0.3")], venv.Items);
        Assert.Contains(py.Data, d => d.Id == "project-definitions");
        Assert.Empty(_pc.Processes.Log);
        Assert.Contains(py.AbsorbNames, p => System.Text.RegularExpressions.Regex.IsMatch("Python 3.12.7 (64-bit)", p));
    }

    [Fact]
    public async Task Node_nvm_versions_keep_their_own_global_packages()
    {
        _pc.Env.Set(new("NVM_HOME", _pc.Path_(@"%APPDATA%\nvm"), EnvScope.User));
        foreach (var v in new[] { "v20.18.0", "v22.11.0" }) _pc.Write($@"%APPDATA%\nvm\{v}\node.exe");
        _pc.Write(@"%APPDATA%\nvm\nvm.exe");
        _pc.Write(@"%APPDATA%\nvm\v22.11.0\node_modules\typescript\package.json", "{\"version\":\"5.6.3\"}");
        _pc.Write(@"%APPDATA%\nvm\v22.11.0\node_modules\@angular\cli\package.json", "{\"version\":\"19.0.0\"}");
        _pc.Write(@"%APPDATA%\nvm\v22.11.0\node_modules\npm\package.json", "{\"version\":\"10.9.0\"}");

        var ctx = await Run(new NodeScanner());

        Assert.Contains(ctx.Items, i => i.Id == "nvm-windows");
        var n22 = ctx.Items.Single(i => i.Version == "22.11.0");
        Assert.Equal(["@angular/cli", "typescript"], n22.PackageLists.Single().Items.Select(p => p.Name).Order());
        Assert.Contains("nvm-windows", n22.Dependencies);
        Assert.Empty(ctx.Items.Single(i => i.Version == "20.18.0").PackageLists);
    }

    [Fact]
    public async Task Dotnet_collapses_feature_bands_and_lists_tools()
    {
        foreach (var v in new[] { "8.0.100", "8.0.404", "10.0.100" }) _pc.Write($@"%PROGRAMFILES%\dotnet\sdk\{v}\dotnet.dll");
        _pc.Write(@"%PROGRAMFILES%\dotnet\shared\Microsoft.WindowsDesktop.App\8.0.11\x.dll");
        _pc.Write(@"%USERPROFILE%\.dotnet\tools\.store\dotnet-ef\9.0.0\x");
        var ctx = await Run(new DotNetScanner());
        Assert.Equal("8.0.404", ctx.Items.Single(i => i.Id == "dotnet-sdk-8").Version);
        Assert.Equal("Microsoft.DotNet.SDK.10", ctx.Items.Single(i => i.Id == "dotnet-sdk-10").Package("winget")!.Id);
        Assert.Equal("Microsoft.DotNet.DesktopRuntime.8", ctx.Items.Single(i => i.Name.Contains("Desktop")).Package("winget")!.Id);
        Assert.Contains(ctx.Items.SelectMany(i => i.PackageLists), l => l.Kind == "dotnet-tool" && l.Items[0] == new PackageEntry("dotnet-ef", "9.0.0"));
    }

    [Fact]
    public async Task Steam_and_Epic_games_are_found_in_every_library()
    {
        var second = Path.Combine(_pc.Root, "D", "SteamLibrary");
        _pc.Registry.Add(new(RegHive.CurrentUser, @"Software\Valve\Steam"), ("SteamPath", _pc.Path_(@"%PROGRAMFILES(X86)%\Steam")));
        _pc.Write(@"%PROGRAMFILES(X86)%\Steam\steamapps\libraryfolders.vdf", $"\"libraryfolders\"\n{{\n\"0\"\n{{\n\"path\" \"{second.Replace("\\", "\\\\")}\"\n}}\n}}");
        Directory.CreateDirectory(Path.Combine(second, "steamapps"));
        File.WriteAllText(Path.Combine(second, "steamapps", "appmanifest_620.acf"), "\"AppState\"\n{\n\t\"appid\"\t\t\"620\"\n\t\"name\"\t\t\"Portal 2\"\n\t\"installdir\"\t\t\"Portal 2\"\n\t\"SizeOnDisk\"\t\t\"12345\"\n}");
        _pc.Write(@"%PROGRAMDATA%\Epic\EpicGamesLauncher\Data\Manifests\A.item", "{\"AppName\":\"UE_5.4\",\"DisplayName\":\"Unreal Engine\",\"InstallLocation\":\"C:\\\\UE\"}");
        var steam = await Run(new SteamScanner());
        Assert.Equal(("Portal 2", 12345L, "620"), (steam.Items[0].Name, steam.Items[0].SizeBytes, steam.Items[0].Packages[0].Id));
        var epic = await Run(new EpicScanner());
        Assert.Equal(("Unreal Engine 5.4", ItemCategory.DevelopmentTools), (epic.Items[0].Name, epic.Items[0].Category));
    }

    private sealed class Fixed(params AppItem[] items) : IScanner
    {
        public string Name => "Fixed";
        public Task ScanAsync(ScanContext ctx, CancellationToken ct) { ctx.Items.AddRange(items); return Task.CompletedTask; }
    }

    [Fact]
    public async Task Entries_that_turn_out_to_be_the_same_package_are_joined()
    {
        var store = new AppItem { Name = "Terminal", Version = "1.23.1", Method = InstallMethod.Msix, Details = { ["PackageName"] = "Microsoft.WindowsTerminal", ["PackageFamilyName"] = "Microsoft.WindowsTerminal_x" } };
        var winget = new AppItem { Name = "Windows Terminal", Version = "1.23.1", Method = InstallMethod.Winget, Packages = { new("winget", "Microsoft.WindowsTerminal", "1.23.1", "winget") } };
        var r = await new PcScanner(_pc.Platform, HandlerCatalog.Load()) { Scanners = [new Fixed(store, winget)] }.ScanAsync(new());
        Assert.Equal("Windows Terminal", Assert.Single(r.Items).Name);
    }

    [Fact]
    public async Task Unpacked_tools_are_listed_by_their_folder_not_by_a_file_in_bin()
    {
        _pc.Write(@"%USERPROFILE%\Tools\Apache24\bin\brotli.exe");
        _pc.Write(@"%USERPROFILE%\Tools\Apache24\conf\httpd.conf");
        _pc.Write(@"%USERPROFILE%\Tools\bin\loose.exe");
        var ctx = await Run(new PortableScanner());
        var item = Assert.Single(ctx.Items);
        Assert.Equal(("Apache24", _pc.Path_(@"%USERPROFILE%\Tools\Apache24")), (item.Name, item.InstallLocation));
    }

    [Fact]
    public async Task Sizes_that_take_too_long_are_unknown_instead_of_wrong()
    {
        _pc.Write(@"%PROGRAMFILES%\Big\a.bin", new string('x', 1000));
        _pc.Write(@"%PROGRAMFILES%\Big\sub\b.bin", new string('x', 500));
        AppItem App() => new() { Name = "Big", Method = InstallMethod.Exe, InstallLocation = _pc.Path_(@"%PROGRAMFILES%\Big") };
        var scanner = new PcScanner(_pc.Platform, HandlerCatalog.Load()) { Scanners = [new Fixed(App())] };
        Assert.Equal(1500, (await scanner.ScanAsync(new())).Items.Single().SizeBytes);
        var budget = PcScanner.SizeBudget;
        try
        {
            PcScanner.SizeBudget = TimeSpan.Zero;
            var again = new PcScanner(_pc.Platform, HandlerCatalog.Load()) { Scanners = [new Fixed(App())] };
            Assert.Equal(0, (await again.ScanAsync(new())).Items.Single().SizeBytes);
        }
        finally { PcScanner.SizeBudget = budget; }
    }

    [Fact]
    public async Task Portable_detection_only_promises_portability_when_the_layout_proves_it()
    {
        _pc.Write(@"%USERPROFILE%\PortableApps\FooPortable\FooPortable.exe");
        _pc.Write(@"%USERPROFILE%\PortableApps\FooPortable\App\AppInfo\appinfo.ini", "[Details]\nName=Foo, Portable Edition\nPublisher=Foo Org\n[Version]\nDisplayVersion=4.2\n");
        _pc.Write(@"%USERPROFILE%\Tools\Mystery\mystery.exe");
        _pc.Write(@"%USERPROFILE%\Tools\Installed\app.exe");
        _pc.Write(@"%USERPROFILE%\Tools\Installed\unins000.exe");
        var ctx = await Run(new PortableScanner());
        ctx.Items.ForEach(Analyzer.Assess);
        Assert.Equal(2, ctx.Items.Count);
        var foo = ctx.Items.Single(i => i.Version == "4.2");
        Assert.Equal(Compatibility.FullyPortable, foo.Compatibility);
        var mystery = ctx.Items.Single(i => i != foo);
        Assert.Equal(Compatibility.ManualRestore, mystery.Compatibility);
        Assert.False(mystery.Data.Single().SelectedByDefault);
    }

    [Theory]
    [InlineData("Obsidian", "Obsidian", "Obsidian", null, true)]
    [InlineData("Mozilla Thunderbird", "Mozilla", "Thunderbird", "Mozilla", true)]
    [InlineData("Contoso Editor", "Contoso Ltd", "Contoso", null, null)]
    [InlineData("Obsidian", "Obsidian", "Microsoft", null, null)]
    [InlineData("Paint Shop Deluxe", "Acme", "Paint Shop", null, false)]
    public void Data_folders_are_scored_by_name_and_publisher(string app, string publisher, string folder, string? parent, bool? confident)
    {
        var s = DataAssociator.Score(new() { Name = app, Publisher = publisher }, folder, parent);
        Assert.Equal(confident, s is null ? null : s.Value.Score >= 0.9);
    }

    [Fact]
    public async Task Full_scan_combines_handler_data_and_environment_and_survives_a_failing_scanner()
    {
        _pc.Registry.Add(Uninstall("Notepad++"), ("DisplayName", "Notepad++ (64-bit x64)"), ("DisplayVersion", "8.7.1"), ("Publisher", "Notepad++ Team"));
        _pc.Registry.Add(Uninstall("Obsidian"), ("DisplayName", "Obsidian"), ("DisplayVersion", "1.7"), ("Publisher", "Obsidian"));
        _pc.Write(@"%APPDATA%\Notepad++\config.xml", "<c/>");
        _pc.Write(@"%APPDATA%\obsidian\obsidian.json", "{}");
        _pc.Write(@"%APPDATA%\obsidian\Cache\big", new string('x', 5000));
        _pc.Env.Set(new("Path", $@"%SystemRoot%\system32;{_pc.Path_("%PROGRAMFILES%")}", EnvScope.Machine, true));
        _pc.Env.Set(new("MY_API_TOKEN", "abc", EnvScope.User));
        _pc.Env.Set(new("GOPATH", @"C:\go", EnvScope.User));

        var result = await new PcScanner(_pc.Platform, HandlerCatalog.Load()) { Scanners = [new Failing(), new EnvironmentScanner(), new RegistryScanner()] }.ScanAsync(new());

        Assert.Contains(result.Warnings, w => w.Contains("boom"));
        var npp = result.Items.Single(i => i.HandlerId == "notepad-plus-plus");
        Assert.Equal(Compatibility.PackageManagerReinstall, npp.Compatibility);
        Assert.Contains(npp.Data, d => d.Id == "settings" && d.FileCount == 1);
        var obsidian = result.Items.Single(i => i.Name == "Obsidian");
        Assert.Equal(Compatibility.DataOnly, obsidian.Compatibility);
        Assert.Equal(2, obsidian.Data.Single().SizeBytes); // the cache is not counted
        Assert.True(result.Environment.Single(e => e.Name == "MY_API_TOKEN").Sensitive);
        Assert.True(result.Environment.Single(e => e.Name == "GOPATH").Development);
        Assert.Equal([true, false], result.PathEntries.Select(p => p.WindowsDefault));
    }

    private sealed class Failing : IScanner
    {
        public string Name => "Failing";
        public Task ScanAsync(ScanContext ctx, CancellationToken ct) => throw new IOException("boom");
    }

    private async Task<ScanContext> Run(IScanner s)
    {
        var ctx = new ScanContext(_pc.Platform, new());
        await new EnvironmentScanner().ScanAsync(ctx, default);
        await s.ScanAsync(ctx, default);
        return ctx;
    }
}

public sealed class UtilityTests
{
    [Theory]
    [InlineData("a/Cache/b", "Cache", true)]
    [InlineData("a/MyCache/b", "Cache", false)]
    [InlineData("User/settings.json", "/settings.json", false)]
    [InlineData("settings.json", "/settings.json", true)]
    [InlineData("Profiles/x/logins.json", "/Profiles/*/logins.json", true)]
    [InlineData("a/b/c.txt", "/a/**", true)]
    [InlineData("x.TMP", "*.tmp", true)]
    [InlineData("a/b", "*/*", true)]
    [InlineData("b", "*/*", false)]
    public void Globs(string path, string pattern, bool expected) => Assert.Equal(expected, Glob.IsMatch(path, pattern));

    [Theory]
    [InlineData("repository", "/settings.xml", false)]
    [InlineData("Profiles", "/Profiles/*/logins.json", true)]
    [InlineData("Profiles/a/b", "/Profiles/*/logins.json", false)]
    [InlineData("caches/x/y", "/caches/**", true)]
    [InlineData("anything", "*.json", true)]
    [InlineData("Default", "*/Bookmarks", true)]
    public void Folders_that_cannot_match_are_pruned(string dir, string pattern, bool expected) => Assert.Equal(expected, Glob.CouldMatchBelow(dir, pattern));

    [Fact]
    public void Paths_round_trip_between_users()
    {
        KnownPaths Of(string u) => new(new Dictionary<string, string> { ["USERPROFILE"] = $@"C:\Users\{u}", ["APPDATA"] = $@"C:\Users\{u}\AppData\Roaming" });
        var token = Of("old").Tokenize(@"C:\Users\old\AppData\Roaming\Code\User");
        Assert.Equal(@"%APPDATA%\Code\User", token);
        Assert.Equal(@"C:\Users\new\AppData\Roaming\Code\User", Of("new").Expand(token).Replace('/', '\\'));
        Assert.Equal(@"C:\Users\older\x", Of("old").Tokenize(@"C:\Users\older\x"));
    }

    [Theory]
    [InlineData("Microsoft Visual Studio Code (User)", "microsoftvisualstudiocode")]
    [InlineData("7-Zip 24.09 (x64)", "7zip")]
    [InlineData("Notepad++ (64-bit x64)", "notepad++")]
    [InlineData("Python 3.12.7 (64-bit)", "python")]
    public void Names_are_normalised(string name, string expected) => Assert.Equal(expected, Text.NormalizeName(name));

    [Theory]
    [InlineData("1.10", "1.9", 1)]
    [InlineData("24.09", "24.9.0", 0)]
    [InlineData("3.12.7", "3.12.10", -1)]
    public void Versions_compare_numerically(string a, string b, int expected) => Assert.Equal(expected, Math.Sign(Text.CompareVersions(a, b)));

    [Fact]
    public void Built_in_handlers_load_and_cover_the_required_applications()
    {
        var c = HandlerCatalog.Load();
        foreach (var id in new[] { "google-chrome", "mozilla-firefox", "discord", "vscode", "steam", "epic-games", "spotify", "obs-studio", "7zip", "notepad-plus-plus", "java", "python", "nodejs", "git", "visual-studio" })
            Assert.NotNull(c.Get(id));
        Assert.All(c.All.SelectMany(h => h.Data).Where(d => d.Kind == DataKind.Credentials), d => Assert.False(d.SelectedByDefault));
        Assert.Equal("7zip", c.Find(new() { Name = "7-Zip 24.09 (x64)" })!.Id);
        Assert.Equal("vcredist-x64", c.Find(new() { Name = "Microsoft Visual C++ 2015-2022 Redistributable (x64) - 14.42.34433" })!.Id);
        Assert.Equal("vcredist-x86", c.Find(new() { Name = "Microsoft Visual C++ v14 Redistributable (x86) - 14.50.35719" })!.Id);
        Assert.Null(c.Find(new() { Name = "Git Extensions 4.2" }));
    }

    [Fact]
    public void Broken_user_handler_is_reported_and_does_not_break_the_rest()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        File.WriteAllText(Path.Combine(dir, "bad.json"), "{ not json");
        File.WriteAllText(Path.Combine(dir, "evil.json"), """{"id":"x","name":"x","registry":["HKLM\\SYSTEM"]}""");
        File.WriteAllText(Path.Combine(dir, "good.json"), """{"id":"mine","name":"Mine","match":{"names":["^Mine$"]}}""");
        var c = HandlerCatalog.Load(dir);
        Assert.Equal(2, c.Errors.Count);
        Assert.NotNull(c.Get("mine"));
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Secrets_are_recognised_by_name_and_content()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        bool Check(string name, string content) { var f = Path.Combine(dir, name); File.WriteAllText(f, content); return SecretDetector.IsSensitive(f, name); }
        Assert.True(Check("logins.json", "{}"));
        Assert.True(Check(".npmrc", "//registry.npmjs.org/:_authToken=abc"));
        Assert.False(Check(".npmrc", "registry=https://registry.npmjs.org/"));
        Assert.True(Check("settings.xml", "<server><password>hunter2</password></server>"));
        Assert.False(Check("settings.xml", "<server><password>${env.PW}</password></server>"));
        Assert.False(Check("notes.txt", "password"));
        Directory.Delete(dir, true);
    }
}
