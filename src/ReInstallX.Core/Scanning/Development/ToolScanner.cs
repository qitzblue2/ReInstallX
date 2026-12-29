using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Scanning.Development;

/// <summary>Rust, Go, PHP, Ruby, CMake, GCC/MinGW, Android, Flutter, Unity, WSL and PowerShell modules.</summary>
public sealed partial class ToolScanner : IScanner
{
    public string Name => "Other development tools";

    public async Task ScanAsync(ScanContext ctx, CancellationToken ct)
    {
        var p = ctx.Paths;
        AppItem Add(string id, string name, string? version, string dir, string exe, string? winget, string absorb, ItemCategory cat = ItemCategory.DevelopmentTools)
        {
            var i = NodeScanner.Tool(id, name, version, dir, exe, winget is null ? null : new("winget", winget, null, "winget"), absorb, p);
            i.Category = cat;
            ctx.Items.Add(i);
            return i;
        }

        // Rust
        var cargo = ctx.Env("CARGO_HOME") ?? Path.Combine(p.UserProfile, ".cargo");
        var rustup = Path.Combine(cargo, "bin", "rustup.exe");
        if (File.Exists(rustup))
        {
            var chains = ScanContext.Dirs(Path.Combine(ctx.Env("RUSTUP_HOME") ?? Path.Combine(p.UserProfile, ".rustup"), "toolchains")).Select(d => new PackageEntry(Path.GetFileName(d))).ToList();
            var i = Add("rust", "Rust (rustup)", null, Path.Combine(cargo, "bin"), rustup, "Rustlang.Rustup", "^rustup", ItemCategory.ProgrammingLanguages);
            if (chains.Count > 0) i.PackageLists.Add(new() { Kind = "rustup-toolchain", Label = "Rust toolchains", Items = chains });
            var crates = CrateLine().Matches(ScanContext.ReadText(Path.Combine(cargo, ".crates.toml")) ?? "").Where(m => m.Groups[3].Value.StartsWith("registry")).Select(m => new PackageEntry(m.Groups[1].Value, m.Groups[2].Value)).ToList();
            if (crates.Count > 0) i.PackageLists.Add(new() { Kind = "cargo-crate", Label = "Cargo installed programs", Items = crates });
            i.Data.Add(new() { Id = "config", Label = "Cargo configuration", Kind = DataKind.Settings, Roots = [new() { Path = p.Tokenize(cargo), Include = ["/config.toml", "/config"] }] });
        }

        // Go
        var goExe = ctx.OnPath("go.exe") ?? Path.Combine(p.ProgramFiles, "Go", "bin", "go.exe");
        if (File.Exists(goExe))
        {
            var root = Path.GetDirectoryName(Path.GetDirectoryName(goExe))!;
            var v = (ScanContext.ReadText(Path.Combine(root, "VERSION")) ?? "").Split('\n')[0].Trim();
            var i = Add("go", "Go", v.StartsWith("go") ? v[2..] : v, root, goExe, "GoLang.Go", "^Go Programming Language", ItemCategory.ProgrammingLanguages);
            if (File.Exists(Path.Combine(p.AppData, "go", "env"))) i.Data.Add(new() { Id = "config", Label = "Go configuration", Kind = DataKind.Settings, Roots = [new() { Path = @"%APPDATA%\go\env" }] });
        }

        if (ctx.OnPath("php.exe") is { } php && !php.Contains("scoop", StringComparison.OrdinalIgnoreCase))
        {
            var dir = Path.GetDirectoryName(php)!;
            var i = Add("php", "PHP", FileVersion(php), dir, php, null, "^PHP \\d", ItemCategory.ProgrammingLanguages);
            i.Method = InstallMethod.Archive;
            i.Data.Add(new() { Id = "program-folder", Label = "PHP folder including php.ini and extensions", Kind = DataKind.ProgramFiles, Roots = [new() { Path = p.Tokenize(dir) }], Note = "PHP for Windows is distributed as a self-contained folder. It needs the Visual C++ runtime." });
            i.Dependencies.Add("vcredist-x64");
        }

        foreach (var ruby in ScanContext.Dirs(p.SystemDrive).Where(d => RubyDir().IsMatch(Path.GetFileName(d)) && File.Exists(Path.Combine(d, "bin", "ruby.exe"))))
        {
            var mm = RubyDir().Match(Path.GetFileName(ruby));
            var v = $"{mm.Groups[1].Value}.{mm.Groups[2].Value}";
            var i = Add($"ruby-{v}", $"Ruby {v}", v, ruby, Path.Combine(ruby, "bin", "ruby.exe"), $"RubyInstallerTeam.RubyWithDevKit.{v}", $@"^Ruby {Regex.Escape(v)}", ItemCategory.ProgrammingLanguages);
            i.Runtime = new() { Family = "ruby", Version = v, Major = v, Home = p.Tokenize(ruby) };
            var gems = ScanContext.Dirs(Path.Combine(ruby, "lib", "ruby", "gems")).SelectMany(g => ScanContext.Dirs(Path.Combine(g, "gems"))).Select(g => GemDir().Match(Path.GetFileName(g))).Where(m => m.Success).Select(m => new PackageEntry(m.Groups[1].Value, m.Groups[2].Value)).ToList();
            if (gems.Count > 0) i.PackageLists.Add(new() { Kind = "gem", Label = $"Ruby {v} gems", Runtime = v, Items = gems });
        }

        if ((ctx.OnPath("cmake.exe") ?? Path.Combine(p.ProgramFiles, "CMake", "bin", "cmake.exe")) is var cmake && File.Exists(cmake) && !cmake.Contains("Visual Studio"))
            Add("cmake", "CMake", null, Path.GetDirectoryName(Path.GetDirectoryName(cmake))!, cmake, "Kitware.CMake", "^CMake$");

        if (Directory.Exists(Path.Combine(p.SystemDrive, "msys64")))
        {
            var dir = Path.Combine(p.SystemDrive, "msys64");
            var i = Add("msys2", "MSYS2 (GCC / MinGW-w64)", null, dir, Path.Combine(dir, "msys2.exe"), "MSYS2.MSYS2", "^MSYS2");
            // Only packages the user asked for; pacman resolves their dependencies again.
            var pk = ScanContext.Dirs(Path.Combine(dir, "var", "lib", "pacman", "local")).Where(d => ScanContext.ReadText(Path.Combine(d, "desc")) is { } t && !Dependency().IsMatch(t.Replace("\r", "")))
                .Select(d => PacmanDir().Match(Path.GetFileName(d))).Where(m => m.Success).Select(m => new PackageEntry(m.Groups[1].Value, m.Groups[2].Value)).ToList();
            if (pk.Count > 0) i.PackageLists.Add(new() { Kind = "pacman", Label = "MSYS2 packages", Items = pk });
        }
        else if (ctx.OnPath("gcc.exe") is { } gcc && !gcc.Contains("scoop", StringComparison.OrdinalIgnoreCase))
        {
            var dir = Path.GetDirectoryName(Path.GetDirectoryName(gcc))!;
            var i = Add("mingw", "GCC (MinGW)", FileVersion(gcc), dir, gcc, null, "^MinGW");
            i.Method = InstallMethod.Archive;
            i.Data.Add(new() { Id = "program-folder", Label = "MinGW folder", Kind = DataKind.ProgramFiles, Roots = [new() { Path = p.Tokenize(dir) }], Note = "MinGW toolchains are self-contained folders." });
        }

        // Android SDK
        var sdk = ctx.Env("ANDROID_HOME") ?? ctx.Env("ANDROID_SDK_ROOT") ?? Path.Combine(p.LocalAppData, "Android", "Sdk");
        if (Directory.Exists(sdk))
        {
            var pk = new List<PackageEntry>();
            foreach (var (folder, depth) in new[] { ("platforms", 1), ("build-tools", 1), ("ndk", 1), ("cmake", 1), ("system-images", 3), ("platform-tools", 0), ("emulator", 0), ("extras", 2) })
                Collect(Path.Combine(sdk, folder), folder, depth);
            void Collect(string dir, string id, int depth)
            {
                if (!Directory.Exists(dir)) return;
                if (depth == 0) { pk.Add(new(id)); return; }
                foreach (var d in ScanContext.Dirs(dir)) Collect(d, id + ";" + Path.GetFileName(d), depth - 1);
            }
            var i = new AppItem { Id = "android-sdk", Name = "Android SDK", Publisher = "Google", Category = ItemCategory.DevelopmentTools, InstallLocation = sdk, HandlerId = "android-sdk", Sources = ["Development tool detection"], Dependencies = ["java"], Runtime = new() { Family = "android-sdk", Home = p.Tokenize(sdk), Version = "" } };
            if (pk.Count > 0) i.PackageLists.Add(new() { Kind = "android-sdk", Label = "Android SDK packages", Target = p.Tokenize(sdk), Items = pk });
            i.Data.Add(new() { Id = "avd", Label = "Android virtual devices", Kind = DataKind.UserData, SelectedByDefault = false, Roots = [new() { Path = @"%USERPROFILE%\.android\avd", Exclude = ["*.lock", "cache.img*"] }] });
            ctx.Items.Add(i);
        }

        if (ctx.OnPath("flutter.bat") is { } flutter)
        {
            var dir = Path.GetDirectoryName(Path.GetDirectoryName(flutter))!;
            var v = ScanContext.ReadText(Path.Combine(dir, "version"))?.Trim();
            var i = Add("flutter", "Flutter SDK (includes Dart)", v, dir, flutter, null, "^Flutter$");
            i.Method = InstallMethod.Archive;
            i.Runtime = new() { Family = "flutter", Version = v ?? "", Home = p.Tokenize(dir) };
            i.Data.Add(new() { Id = "program-folder", Label = "Flutter SDK folder", Kind = DataKind.ProgramFiles, Roots = [new() { Path = p.Tokenize(dir), Exclude = ["/bin/cache/**"] }], Note = "Flutter is a Git checkout and runs from any folder. Its tool cache is downloaded again on first use." });
            i.Dependencies.Add("git");
        }
        else if (ctx.OnPath("dart.exe") is { } dart) Add("dart", "Dart SDK", ScanContext.ReadText(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(dart))!, "version"))?.Trim(), Path.GetDirectoryName(Path.GetDirectoryName(dart))!, dart, "Google.DartSDK", "^Dart");

        foreach (var editor in ScanContext.Dirs(Path.Combine(p.ProgramFiles, "Unity", "Hub", "Editor")).Where(d => File.Exists(Path.Combine(d, "Editor", "Unity.exe"))))
        {
            var v = Path.GetFileName(editor);
            var i = Add("unity-" + Text.Slug(v), "Unity " + v, v, editor, Path.Combine(editor, "Editor", "Unity.exe"), null, $"^Unity {Regex.Escape(v)}$");
            i.Dependencies.Add("unity-hub");
            i.Packages.Add(new("unityhub", v));
            var modules = ScanContext.Dirs(Path.Combine(editor, "Editor", "Data", "PlaybackEngines")).Select(d => new PackageEntry(Path.GetFileName(d))).ToList();
            if (modules.Count > 0) i.Details["Build modules"] = string.Join(", ", modules.Select(m => m.Name));
        }

        // WSL distributions are registered per user.
        var lxss = new RegPath(RegHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Lxss");
        foreach (var id in ctx.Registry.SubKeys(lxss).Where(k => k.StartsWith('{')))
        {
            var v = ctx.Registry.Values(lxss.Sub(id));
            if (v.GetString("DistributionName") is not { } name || name.StartsWith("docker-desktop")) continue;
            var dir = v.GetString("BasePath")?.Replace(@"\\?\", "");
            var disk = dir is null ? null : Path.Combine(dir, "ext4.vhdx");
            ctx.Items.Add(new AppItem
            {
                Id = "wsl-" + Text.Slug(name), Name = $"WSL: {name}", Category = ItemCategory.DevelopmentTools, InstallLocation = dir, HandlerId = "wsl", Sources = ["Windows Subsystem for Linux"],
                Version = v.GetString("Version") is { } w ? "WSL " + w : null, SizeBytes = disk is not null && File.Exists(disk) ? new FileInfo(disk).Length : 0,
                Details = { ["Distribution"] = name }, RequiresSpecialHandling = true,
                Notes = ["The whole Linux system is exported with 'wsl --export' and brought back with 'wsl --import'. This can take a while. Running distributions are stopped during the export."]
            });
        }

        var modulesFound = new[] { "PowerShell", "WindowsPowerShell" }.SelectMany(n => ScanContext.Dirs(Path.Combine(p["DOCUMENTS"] ?? p.UserProfile, n, "Modules"))
            .Select(d => (Host: n, Name: Path.GetFileName(d), Version: ScanContext.Dirs(d).Select(x => Path.GetFileName(x)!).Where(x => char.IsDigit(x[0])).OrderByDescending(x => x, Comparer<string>.Create(Text.CompareVersions)).FirstOrDefault(),
                Gallery: Directory.EnumerateFiles(d, "PSGetModuleInfo.xml", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 1, AttributesToSkip = 0 }).Any()))).ToList();
        var profileRoots = new[] { @"%DOCUMENTS%\PowerShell", @"%DOCUMENTS%\WindowsPowerShell" }.Where(r => Directory.Exists(p.Expand(r))).Select(r => new DataRoot { Path = r, Include = ["*profile.ps1", "/Scripts/**"] }).ToList();
        if (modulesFound.Count > 0 || profileRoots.Count > 0)
        {
            var i = new AppItem { Id = "powershell-user", Name = "PowerShell modules and profile", Category = ItemCategory.DevelopmentTools, Compatibility = Compatibility.DataOnly, HandlerId = "powershell-user", Sources = ["Development tool detection"] };
            var gallery = modulesFound.Where(m => m.Gallery).Select(m => new PackageEntry(m.Name, m.Version)).DistinctBy(m => m.Name).ToList();
            if (gallery.Count > 0) i.PackageLists.Add(new() { Kind = "powershell-module", Label = "PowerShell Gallery modules", Items = gallery });
            if (profileRoots.Count > 0) i.Data.Add(new() { Id = "profile", Label = "PowerShell profile and scripts", Kind = DataKind.Settings, Roots = profileRoots });
            var own = modulesFound.Where(m => !m.Gallery).Select(m => new DataRoot { Path = $@"%DOCUMENTS%\{m.Host}\Modules\{m.Name}" }).ToList();
            if (own.Count > 0) i.Data.Add(new() { Id = "own-modules", Label = "Modules that are not from the PowerShell Gallery", Kind = DataKind.UserData, Roots = own });
            ctx.Items.Add(i);
        }
        await Task.CompletedTask;
    }

    private static string? FileVersion(string exe) => System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).ProductVersion;

    [GeneratedRegex(@"^""([\w-]+) (\S+) \(([^)]*)\)""", RegexOptions.Multiline)] private static partial Regex CrateLine();
    [GeneratedRegex(@"^Ruby(\d)(\d)(-x64)?$", RegexOptions.IgnoreCase)] private static partial Regex RubyDir();
    [GeneratedRegex(@"^(.+?)-(\d[\w.]*?)(-x64-mingw.*)?$")] private static partial Regex GemDir();
    [GeneratedRegex(@"^(.+)-([^-]+-[^-]+)$")] private static partial Regex PacmanDir();
    [GeneratedRegex(@"%REASON%\n1")] private static partial Regex Dependency();
}
