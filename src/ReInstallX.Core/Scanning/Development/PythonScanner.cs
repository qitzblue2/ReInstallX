using System.Text.Json;
using System.Text.RegularExpressions;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Scanning.Development;

public sealed partial class PythonScanner : IScanner
{
    public string Name => "Python";
    /// <summary>Skips projects, environments and configuration.</summary>
    public bool RuntimesOnly { get; init; }

    public async Task ScanAsync(ScanContext ctx, CancellationToken ct)
    {
        var homes = new Dictionary<string, (string Dir, string? Company, string? Tag)>(StringComparer.OrdinalIgnoreCase);
        void Add(string? dir, string? company = null, string? tag = null)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            var d = dir.Trim('"').TrimEnd('\\', '/');
            if (Exe(d) is not null && !File.Exists(Path.Combine(Path.GetDirectoryName(d) ?? d, "pyvenv.cfg"))) homes.TryAdd(d.Replace('/', '\\'), (d, company, tag));
        }

        // PEP 514: every well-behaved Python distribution registers itself here.
        foreach (var root in new RegPath[] { new(RegHive.CurrentUser, @"Software\Python"), new(RegHive.LocalMachine, @"SOFTWARE\Python"), new(RegHive.LocalMachine, @"SOFTWARE\Python", RegView.Reg32) })
            foreach (var company in ctx.Registry.SubKeys(root).Where(c => c != "PyLauncher"))
                foreach (var tag in ctx.Registry.SubKeys(root.Sub(company)))
                    Add(ctx.Registry.GetString(root.Sub(company).Sub(tag).Sub("InstallPath"), ""), company, tag);
        foreach (var d in ScanContext.Dirs(Path.Combine(ctx.Paths.LocalAppData, "Programs", "Python"))) Add(d);
        foreach (var d in ScanContext.Dirs(ctx.Paths.ProgramFiles).Concat(ScanContext.Dirs(ctx.Paths.SystemDrive)).Where(d => PyDir().IsMatch(Path.GetFileName(d)))) Add(d);
        foreach (var n in new[] { "anaconda3", "miniconda3", "miniforge3", "mambaforge" })
            foreach (var b in new[] { ctx.Paths.UserProfile, ctx.Paths.ProgramData, ctx.Paths.LocalAppData, ctx.Paths.SystemDrive }) Add(Path.Combine(b, n));
        foreach (var f in ctx.PathFolders.Where(f => !f.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))) Add(f);

        // Conda installers register no PEP 514 entry when they are installed for all users in a custom folder.
        foreach (var i in ctx.Items.Where(i => CondaName().IsMatch(i.Name)).ToList()) Add(i.InstallLocation);

        var defaultExe = ctx.OnPath("python.exe");
        var condaHomes = new List<string>();
        foreach (var (dir, company, tag) in homes.Values)
        {
            ct.ThrowIfCancellationRequested();
            var item = Describe(dir, company, tag, ctx.Paths, defaultExe);
            ctx.Items.Add(item);
            if (item.Runtime!.Vendor is "Anaconda" or "Miniconda" or "Miniforge") { condaHomes.Add(dir); continue; }
            var packages = InstalledPackages(Path.Combine(dir, "Lib", "site-packages"));
            // User-level installs ("pip install --user") live in a separate folder per version.
            packages.AddRange(InstalledPackages(Path.Combine(ctx.Paths.AppData, "Python", "Python" + item.Runtime.Major.Replace(".", ""), "site-packages")));
            packages = packages.DistinctBy(p => p.Name.ToLowerInvariant()).Where(p => p.Name.ToLowerInvariant() is not ("pip" or "setuptools" or "wheel")).ToList();
            if (packages.Count > 0) item.PackageLists.Add(new() { Kind = "pip", Label = $"Python {item.Runtime.Major} packages", Runtime = item.Runtime.Major, Items = packages });
        }

        if (RuntimesOnly) return;
        var shared = ctx.Items.Where(i => i.Runtime?.Family == "python").OrderByDescending(i => i.Runtime!.IsDefault).ThenByDescending(i => i.Runtime!.Version, Comparer<string>.Create(Text.CompareVersions)).FirstOrDefault();
        var venvs = FindVirtualEnvironments(ctx, ct).ToList();
        if (shared is null && venvs.Count == 0) return;
        foreach (var v in venvs)
        {
            var owner = ctx.Items.FirstOrDefault(i => i.Runtime?.Family == "python" && i.Runtime.Major == v.Runtime && i.PackageLists.All(p => p.Kind != "conda-env")) ?? shared;
            if (owner is null)
            {
                owner = shared = new AppItem { Id = "python-virtual-environments", Name = "Python virtual environments", Category = ItemCategory.DevelopmentTools, Compatibility = Compatibility.DataOnly, Sources = ["Python detection"], HandlerId = "python" };
                ctx.Items.Add(owner);
            }
            owner.PackageLists.Add(v);
        }
        foreach (var home in condaHomes) await AddCondaEnvironments(ctx, home, ct);
        if (shared is null) return;

        void Config(string id, string label, params (string Path, string[] Include)[] roots)
        {
            var r = roots.Where(x => Path.Exists(ctx.Paths.Expand(x.Path))).Select(x => new DataRoot { Path = x.Path, Include = [.. x.Include] }).ToList();
            if (r.Count > 0) shared.Data.Add(new() { Id = id, Label = label, Kind = DataKind.Settings, Roots = r });
        }
        Config("pip", "pip configuration", (@"%APPDATA%\pip", ["pip.ini"]), (@"%USERPROFILE%\pip", ["pip.ini"]), (@"%PROGRAMDATA%\pip", ["pip.ini"]));
        Config("jupyter", "Jupyter configuration", (@"%USERPROFILE%\.jupyter", []), (@"%APPDATA%\jupyter", ["/kernels/**", "/nbextensions/**", "/lab/**"]), (@"%USERPROFILE%\.ipython", ["/profile_*/startup/**", "/profile_*/*_config.py"]));
        Config("conda", "Conda configuration", (@"%USERPROFILE%\.condarc", []));
        var requirement = FindProjectFiles(ctx, ct).Take(500).ToList();
        if (requirement.Count > 0)
            shared.Data.Add(new() { Id = "project-definitions", Label = $"Project dependency files ({requirement.Count})", Kind = DataKind.UserData, Note = "requirements.txt, pyproject.toml, Pipfile, setup.cfg and lock files found in your projects.", Roots = requirement.Select(f => new DataRoot { Path = ctx.Paths.Tokenize(f) }).ToList() });
    }

    private static string? Exe(string dir) => new[] { "python.exe", "pypy3.exe", "pypy.exe" }.Select(e => Path.Combine(dir, e)).FirstOrDefault(File.Exists);

    public static AppItem Describe(string dir, string? company, string? tag, KnownPaths paths, string? defaultExe)
    {
        var folder = Path.GetFileName(dir);
        var conda = Directory.Exists(Path.Combine(dir, "conda-meta"));
        var pypy = Exe(dir)!.Contains("pypy", StringComparison.OrdinalIgnoreCase) || File.Exists(Path.Combine(dir, "pypy3.exe"));
        var embedded = Directory.EnumerateFiles(dir, "python3*._pth").Any();
        var version = (conda ? CondaPython(dir) : null) ?? PatchVersion(dir) ?? MajorFrom(tag) ?? MajorFrom(folder) ?? "3";
        var major = string.Join('.', version.Split('.').Take(2));
        var vendor = conda ? (folder.Contains("miniforge", StringComparison.OrdinalIgnoreCase) || folder.Contains("mamba", StringComparison.OrdinalIgnoreCase) ? "Miniforge"
                : Directory.EnumerateFiles(Path.Combine(dir, "conda-meta"), "anaconda-navigator-*.json").Any() || folder.StartsWith("anaconda", StringComparison.OrdinalIgnoreCase) ? "Anaconda" : "Miniconda")
            : pypy ? "PyPy" : embedded ? "Embedded Python" : dir.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase) ? "Microsoft Store" : company is null or "PythonCore" ? "Python.org" : company;
        var item = new AppItem
        {
            Id = Text.Slug($"python-{vendor}-{version}"), Name = vendor switch { "Python.org" => $"Python {major}", "Microsoft Store" => $"Python {major} (Microsoft Store)", "Embedded Python" => $"Python {major} (embedded)", "PyPy" => $"PyPy {major}", _ => vendor },
            Publisher = vendor == "Python.org" ? "Python Software Foundation" : vendor, Version = version, Category = ItemCategory.ProgrammingLanguages,
            InstallLocation = dir, ExecutablePath = Exe(dir), HandlerId = "python", Sources = ["Python detection"], InstallDate = ScanContext.CreatedOn(dir),
            Runtime = new() { Family = "python", Vendor = vendor, Version = version, Major = major, Home = paths.Tokenize(dir), IsDefault = defaultExe is not null && KnownPaths.Same(Path.GetDirectoryName(defaultExe), dir) }
        };
        if (item.Runtime.IsDefault) item.Details["Default Python"] = "Yes";
        var package = vendor switch
        {
            "Python.org" => new PackageRef("winget", $"Python.Python.{major}", version, "winget"),
            "Anaconda" => new("winget", "Anaconda.Anaconda3", null, "winget"),
            "Miniconda" => new("winget", "Anaconda.Miniconda3", null, "winget"),
            "Miniforge" => new("winget", "CondaForge.Miniforge3", null, "winget"),
            _ => null
        };
        if (package is not null) item.Packages.Add(package);
        if (vendor == "Python.org") item.AbsorbNames.Add($@"^Python {Regex.Escape(version)}\b.*bit\)$");
        if (embedded || pypy)
        {
            item.Method = InstallMethod.Archive;
            item.Data.Add(new() { Id = "program-folder", Label = $"{vendor} folder", Kind = DataKind.ProgramFiles, Roots = [new() { Path = paths.Tokenize(dir) }], Note = "This distribution is a self-contained folder." });
        }
        return item;
    }

    /// <summary>Reads package metadata from disk, so no Python code is executed during a scan.</summary>
    public static List<PackageEntry> InstalledPackages(string sitePackages)
    {
        var result = new List<PackageEntry>();
        foreach (var d in ScanContext.Dirs(sitePackages))
        {
            var m = DistInfo().Match(Path.GetFileName(d));
            if (!m.Success) continue;
            var name = m.Groups[1].Value;
            // Editable and local installs cannot be downloaded again.
            if (ScanContext.ReadText(Path.Combine(d, "direct_url.json")) is { } url && url.Contains("file:", StringComparison.Ordinal)) continue;
            if (ScanContext.ReadText(Path.Combine(d, "METADATA")) is { } meta && MetaName().Match(meta) is { Success: true } n) name = n.Groups[1].Value.Trim();
            result.Add(new(name, m.Groups[2].Value));
        }
        return result.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static readonly string[] SkipDirs = ["node_modules", "AppData", ".git", "Windows", "Program Files*", "ProgramData", "$*", "Library", "site-packages", ".cache", ".nuget", ".cargo", ".rustup", ".gradle", ".m2", ".vscode", ".android", "OneDrive*", "Pictures", "Music", "Videos", "Saved Games", "SteamLibrary", "scoop", "anaconda3", "miniconda3", "miniforge3", "ReInstallX_Backup"];

    private static IEnumerable<string> ProjectRoots(ScanContext ctx) => ctx.Options.ProjectFolders.Append(ctx.Paths.UserProfile)
        .Concat(new[] { "dev", "projects", "code", "src", "work", "repos", "source" }.Select(n => Path.Combine(ctx.Paths.SystemDrive, n)))
        .Where(Directory.Exists).DistinctBy(p => p.ToLowerInvariant());

    private static IEnumerable<string> Folders(ScanContext ctx, CancellationToken ct)
    {
        var budget = 60_000;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in ProjectRoots(ctx))
        {
            var queue = new Queue<(string, int)>([(root, 0)]);
            while (queue.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var (dir, depth) = queue.Dequeue();
                if (!seen.Add(dir)) continue;
                if (--budget == 0) { ctx.Warnings.Add("The search for Python projects stopped early because there are very many folders. Add your project folders in Settings to search them directly."); yield break; }
                yield return dir;
                if (depth >= 6 || File.Exists(Path.Combine(dir, "pyvenv.cfg"))) continue;
                foreach (var d in ScanContext.Dirs(dir))
                    if (!Glob.Any(Path.GetFileName(d), SkipDirs) && new DirectoryInfo(d).LinkTarget is null) queue.Enqueue((d, depth + 1));
            }
        }
    }

    public static IEnumerable<PackageList> FindVirtualEnvironments(ScanContext ctx, CancellationToken ct)
    {
        foreach (var dir in Folders(ctx, ct))
        {
            if (ScanContext.ReadText(Path.Combine(dir, "pyvenv.cfg")) is not { } cfg) continue;
            var version = VenvVersion().Match(cfg) is { Success: true } m ? m.Groups[1].Value : "3";
            var name = Path.GetFileName(dir);
            var label = name.TrimStart('.') is "venv" or "env" ? Path.GetFileName(Path.GetDirectoryName(dir)) + "\\" + name : name;
            yield return new PackageList { Kind = "python-venv", Label = "Virtual environment " + label, Runtime = version, Target = ctx.Paths.Tokenize(dir), Items = InstalledPackages(Path.Combine(dir, "Lib", "site-packages")).Where(p => p.Name is not "pip").ToList() };
        }
    }

    private static IEnumerable<string> FindProjectFiles(ScanContext ctx, CancellationToken ct)
    {
        string[] names = ["requirements*.txt", "pyproject.toml", "Pipfile", "Pipfile.lock", "poetry.lock", "uv.lock", "setup.cfg", "environment.y*ml"];
        foreach (var dir in Folders(ctx, ct))
        {
            string[] files;
            try { files = Directory.GetFiles(dir); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var f in files) if (Glob.Any(Path.GetFileName(f), names)) yield return f;
        }
    }

    private static async Task AddCondaEnvironments(ScanContext ctx, string home, CancellationToken ct)
    {
        var item = ctx.Items.First(i => i.InstallLocation == home);
        var conda = Path.Combine(home, "Scripts", "conda.exe");
        var envs = new List<(string Name, string Path)> { ("base", home) };
        envs.AddRange(ScanContext.Dirs(Path.Combine(home, "envs")).Concat(ScanContext.Dirs(Path.Combine(ctx.Paths.UserProfile, ".conda", "envs"))).Where(d => Directory.Exists(Path.Combine(d, "conda-meta"))).Select(d => (Path.GetFileName(d), d)));
        foreach (var (name, path) in envs)
        {
            var packages = CondaPackages(path);
            string? yaml = null;
            if (name != "base")
            {
                var r = File.Exists(conda) ? await ctx.TryRunAsync(conda, ["env", "export", "--no-builds", "-p", path], ct, 90) : null;
                if (r is { Ok: true }) yaml = string.Join('\n', r.Output.Split('\n').Where(l => !l.StartsWith("prefix:")).Select(l => l.TrimEnd('\r')));
                yaml ??= $"name: {name}\nchannels:\n  - defaults\ndependencies:\n" + string.Concat(packages.Select(p => $"  - {p.Name}={p.Version}\n"));
                item.PackageLists.Add(new() { Kind = "conda-env", Label = "Conda environment " + name, Target = name, Items = packages, Text = yaml, Runtime = "conda" });
            }
            else item.Details["Packages in base"] = packages.Count.ToString();
        }
    }

    private static List<PackageEntry> CondaPackages(string env) => Directory.EnumerateFiles(Path.Combine(env, "conda-meta"), "*.json")
        .Select(f => CondaFile().Match(Path.GetFileNameWithoutExtension(f))).Where(m => m.Success).Select(m => new PackageEntry(m.Groups[1].Value, m.Groups[2].Value)).OrderBy(p => p.Name).ToList();
    private static string? CondaPython(string dir) => CondaPackages(dir).FirstOrDefault(p => p.Name == "python")?.Version;

    private static string? PatchVersion(string dir)
    {
        // Lib\..\include\patchlevel.h is present in every full install; the DLL version resource covers the rest.
        if (ScanContext.ReadText(Path.Combine(dir, "include", "patchlevel.h")) is { } h && PatchLevel().Match(h) is { Success: true } m) return m.Groups[1].Value;
        var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(Exe(dir)!);
        return info.ProductVersion is { } v && v.StartsWith('3') ? v : null;
    }

    private static string? MajorFrom(string? s) => s is null ? null : Tag().Match(s) is { Success: true } m ? $"{m.Groups[1].Value}.{m.Groups[2].Value}" : null;

    [GeneratedRegex(@"^(Anaconda|Miniconda|Miniforge|Mambaforge)\d?", RegexOptions.IgnoreCase)] private static partial Regex CondaName();
    [GeneratedRegex(@"^(python|pypy)", RegexOptions.IgnoreCase)] private static partial Regex PyDir();
    [GeneratedRegex(@"([23])\.?(\d{1,2})")] private static partial Regex Tag();
    [GeneratedRegex(@"^(.+?)-([^-]+)\.dist-info$", RegexOptions.IgnoreCase)] private static partial Regex DistInfo();
    [GeneratedRegex(@"^Name:\s*(.+)$", RegexOptions.Multiline)] private static partial Regex MetaName();
    [GeneratedRegex(@"^version(?:_info)?\s*=\s*(\d+\.\d+)", RegexOptions.Multiline)] private static partial Regex VenvVersion();
    [GeneratedRegex(@"#define\s+PY_VERSION\s+""([^""]+)""")] private static partial Regex PatchLevel();
    [GeneratedRegex(@"^(.+)-([^-]+)-[^-]+$")] private static partial Regex CondaFile();
}
