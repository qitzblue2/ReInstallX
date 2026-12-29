using System.Text.Json;
using System.Text.RegularExpressions;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Scanning.Development;

public sealed partial class NodeScanner : IScanner
{
    public string Name => "Node.js";

    public Task ScanAsync(ScanContext ctx, CancellationToken ct)
    {
        var paths = ctx.Paths;
        var onPath = ctx.OnPath("node.exe");
        var nvmHome = ctx.Env("NVM_HOME");
        var nvmLink = ctx.Env("NVM_SYMLINK");
        var versions = new List<(string Dir, bool Nvm)>();
        if (nvmHome is not null) versions.AddRange(ScanContext.Dirs(nvmHome).Where(d => File.Exists(Path.Combine(d, "node.exe"))).Select(d => (d, true)));
        foreach (var d in new[] { Path.Combine(paths.ProgramFiles, "nodejs"), Path.Combine(paths.ProgramFilesX86, "nodejs"), onPath is null ? null : Path.GetDirectoryName(onPath) }.OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
            if (File.Exists(Path.Combine(d, "node.exe")) && !KnownPaths.Same(d, nvmLink) && !versions.Any(v => KnownPaths.Same(v.Dir, d))) versions.Add((d, false));

        var activeTarget = nvmLink is not null && Directory.Exists(nvmLink) ? new DirectoryInfo(nvmLink).ResolveLinkTarget(true)?.FullName : null;
        AppItem? primary = null;
        foreach (var (dir, nvm) in versions)
        {
            var version = nvm ? Path.GetFileName(dir).TrimStart('v') : NodeVersion(dir) ?? "";
            var major = version.Split('.')[0];
            var isDefault = nvm ? KnownPaths.Same(activeTarget, dir) : onPath is not null && KnownPaths.Same(Path.GetDirectoryName(onPath), dir);
            var item = new AppItem
            {
                Id = Text.Slug($"nodejs-{version}{(nvm ? "-nvm" : "")}"), Name = $"Node.js {major}", Publisher = "OpenJS Foundation", Version = version,
                Category = ItemCategory.ProgrammingLanguages, InstallLocation = dir, ExecutablePath = Path.Combine(dir, "node.exe"), HandlerId = "nodejs",
                Sources = [nvm ? "nvm-windows" : "Node.js detection"], InstallDate = ScanContext.CreatedOn(dir),
                Runtime = new() { Family = "nodejs", Vendor = nvm ? "nvm" : "Node.js", Version = version, Major = major, Home = paths.Tokenize(dir), IsDefault = isDefault }
            };
            if (nvm) { item.Dependencies.Add("nvm-windows"); item.Packages.Add(new("nvm", version)); }
            // Even-numbered majors are LTS lines with their own winget package; the plain package tracks the current release.
            else item.Packages.Add(new("winget", int.TryParse(major, out var m) && m % 2 == 0 ? $"OpenJS.NodeJS.{major}" : "OpenJS.NodeJS", version, "winget"));
            if (!nvm) item.AbsorbNames.Add(@"^Node\.js$");
            if (isDefault) item.Details["Default Node.js"] = "Yes";
            var globals = Globals(nvm ? Path.Combine(dir, "node_modules") : NpmPrefix(ctx));
            if (globals.Count > 0) item.PackageLists.Add(new() { Kind = "npm-global", Label = $"npm global packages (Node {major})", Runtime = version, Items = globals });
            ctx.Items.Add(item);
            if (primary is null || isDefault) primary = item;
        }

        if (nvmHome is not null && File.Exists(Path.Combine(nvmHome, "nvm.exe")))
            ctx.Items.Add(Tool("nvm-windows", "NVM for Windows", null, nvmHome, Path.Combine(nvmHome, "nvm.exe"), new("winget", "CoreyButler.NVMforWindows", null, "winget"), @"^NVM for Windows", paths));
        var bun = Path.Combine(paths.UserProfile, ".bun", "bin", "bun.exe");
        if (File.Exists(bun))
        {
            var b = Tool("bun", "Bun", null, Path.GetDirectoryName(bun)!, bun, new("winget", "Oven-sh.Bun", null, "winget"), "^Bun$", paths);
            var g = FromPackageJson(Path.Combine(paths.UserProfile, ".bun", "install", "global", "package.json"));
            if (g.Count > 0) b.PackageLists.Add(new() { Kind = "bun-global", Label = "Bun global packages", Items = g });
            ctx.Items.Add(b);
        }
        var pnpmHome = ctx.Env("PNPM_HOME") ?? Path.Combine(paths.LocalAppData, "pnpm");
        if (ctx.OnPath("pnpm.exe", "pnpm.cmd") is { } pnpm)
        {
            // pnpm installed through npm is already part of the npm list.
            if (primary?.PackageLists.Any(l => l.Items.Any(p => p.Name == "pnpm")) != true)
            {
                var p = Tool("pnpm", "pnpm", null, Path.GetDirectoryName(pnpm)!, pnpm, new("winget", "pnpm.pnpm", null, "winget"), "^pnpm$", paths);
                ctx.Items.Add(p);
            }
            var owner = ctx.Items.FirstOrDefault(i => i.Id == "pnpm") ?? primary;
            var g = ScanContext.Dirs(Path.Combine(pnpmHome, "global")).SelectMany(d => FromPackageJson(Path.Combine(d, "package.json"))).ToList();
            if (g.Count > 0) owner?.PackageLists.Add(new() { Kind = "pnpm-global", Label = "pnpm global packages", Items = g });
        }
        var yarnGlobal = FromPackageJson(Path.Combine(paths.LocalAppData, "Yarn", "Data", "global", "package.json"));
        if (yarnGlobal.Count > 0 && primary is not null) primary.PackageLists.Add(new() { Kind = "yarn-global", Label = "Yarn global packages", Items = yarnGlobal });

        var config = new[] { @"%USERPROFILE%\.npmrc", @"%USERPROFILE%\.yarnrc", @"%USERPROFILE%\.yarnrc.yml", @"%USERPROFILE%\.node_repl_history", @"%LOCALAPPDATA%\pnpm\config\rc", @"%USERPROFILE%\.bunfig.toml" }
            .Where(p => File.Exists(paths.Expand(p))).Select(p => new DataRoot { Path = p }).ToList();
        if (config.Count > 0)
        {
            var owner = primary;
            if (owner is null) ctx.Items.Add(owner = new AppItem { Id = "nodejs-config", Name = "Node.js configuration", Category = ItemCategory.DevelopmentTools, HandlerId = "nodejs", Sources = ["Node.js detection"], Compatibility = Compatibility.DataOnly });
            owner.Data.Add(new() { Id = "config", Label = "npm, Yarn and pnpm configuration", Kind = DataKind.Settings, Roots = config, Note = "Registry logins in these files are only saved with credentials enabled." });
            if (Registry().Match(ScanContext.ReadText(paths.Expand(@"%USERPROFILE%\.npmrc")) ?? "") is { Success: true } r) owner.Details["npm registry"] = r.Groups[1].Value;
        }
        return Task.CompletedTask;
    }

    private static string NpmPrefix(ScanContext ctx)
    {
        var rc = ScanContext.ReadText(Path.Combine(ctx.Paths.UserProfile, ".npmrc")) ?? "";
        var prefix = Prefix().Match(rc) is { Success: true } m ? ctx.Paths.Expand(m.Groups[1].Value.Trim().Trim('"').Replace("${APPDATA}", ctx.Paths.AppData)) : Path.Combine(ctx.Paths.AppData, "npm");
        return Path.Combine(prefix, "node_modules");
    }

    internal static AppItem Tool(string id, string name, string? version, string dir, string exe, PackageRef? package, string absorb, KnownPaths paths)
    {
        var item = new AppItem { Id = id, Name = name, Version = version, Category = ItemCategory.DevelopmentTools, InstallLocation = dir, ExecutablePath = exe, HandlerId = id, Sources = ["Development tool detection"], InstallDate = ScanContext.CreatedOn(dir) };
        if (package is not null) item.Packages.Add(package);
        item.AbsorbNames.Add(absorb);
        return item;
    }

    /// <summary>Reads globally installed packages from their package.json files; npm itself is not started.</summary>
    public static List<PackageEntry> Globals(string nodeModules)
    {
        var r = new List<PackageEntry>();
        foreach (var d in ScanContext.Dirs(nodeModules))
        {
            var n = Path.GetFileName(d);
            if (n.StartsWith('@')) { foreach (var s in ScanContext.Dirs(d)) Add(n + "/" + Path.GetFileName(s), s); }
            else if (!n.StartsWith('.') && n is not ("npm" or "corepack")) Add(n, d);
        }
        return r;

        void Add(string name, string dir)
        {
            if (new DirectoryInfo(dir).LinkTarget is not null) return; // npm link: a local project, not a published package
            if (ScanContext.ReadText(Path.Combine(dir, "package.json")) is not { } json) return;
            try { r.Add(new(name, JsonDocument.Parse(json).RootElement.TryGetProperty("version", out var v) ? v.GetString() : null)); }
            catch (JsonException) { }
        }
    }

    public static List<PackageEntry> FromPackageJson(string file)
    {
        try
        {
            if (ScanContext.ReadText(file) is { } json && JsonDocument.Parse(json).RootElement.TryGetProperty("dependencies", out var d))
                return d.EnumerateObject().Select(p => new PackageEntry(p.Name, p.Value.GetString()?.TrimStart('^', '~'))).ToList();
        }
        catch (JsonException) { }
        return [];
    }

    private static string? NodeVersion(string dir)
    {
        if (ScanContext.ReadText(Path.Combine(dir, "node_modules", "npm", "..", "..", "include", "node", "node_version.h")) is { } h && Header().Match(h) is { Success: true } m)
            return $"{m.Groups[1].Value}.{m.Groups[2].Value}.{m.Groups[3].Value}";
        return System.Diagnostics.FileVersionInfo.GetVersionInfo(Path.Combine(dir, "node.exe")).ProductVersion;
    }

    [GeneratedRegex(@"NODE_MAJOR_VERSION (\d+).*?NODE_MINOR_VERSION (\d+).*?NODE_PATCH_VERSION (\d+)", RegexOptions.Singleline)] private static partial Regex Header();
    [GeneratedRegex(@"^\s*prefix\s*=\s*(.+)$", RegexOptions.Multiline)] private static partial Regex Prefix();
    [GeneratedRegex(@"^\s*registry\s*=\s*(\S+)", RegexOptions.Multiline)] private static partial Regex Registry();
}
