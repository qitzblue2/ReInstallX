using System.Diagnostics;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Scanning;

/// <summary>
/// Finds programs that were never installed. Only layouts that are portable by design (PortableApps.com format, or a
/// known marker file) are called portable; anything else is offered as a plain folder copy with no promise.
/// </summary>
public sealed class PortableScanner : IScanner
{
    public string Name => "Portable applications";
    private static readonly string[] Markers = ["portable.txt", "portable.dat", "portable.ini", "portable_mode.txt", ".portable", "portable", "doLocalConf.xml"];
    private static readonly string[] SkipDirs = ["Windows", "Program Files", "Program Files (x86)", "ProgramData", "Users", "PerfLogs", "Recovery", "$*", "System Volume Information", "MSOCache", "Intel", "AMD", "NVIDIA", "Drivers", "SteamLibrary", "Epic Games", "Games", "XboxGames", "WindowsApps", "node_modules", "bin", ".*", "ReInstallX_Backup"];

    public Task ScanAsync(ScanContext ctx, CancellationToken ct)
    {
        var known = ctx.Items.Select(i => i.InstallLocation).OfType<string>().Where(l => l.Length > 3).ToList();
        var roots = new List<(string Path, int Depth)>();
        var p = ctx.Paths;
        foreach (var n in new[] { "PortableApps", "Tools", "Apps", "Portable", "Programs" })
        {
            roots.Add((Path.Combine(p.SystemDrive, n), 2));
            roots.Add((Path.Combine(p.UserProfile, n), 2));
        }
        roots.AddRange(ctx.Options.PortableFolders.Select(f => (f, 3)));
        if (ctx.Options.ScanSecondaryDrives)
            roots.AddRange(ctx.Platform.Drives.List().Where(d => d.Kind == "Internal" && !KnownPaths.Same(d.Root, p.SystemDrive)).Select(d => (d.Root, 2)));

        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (root, depth) in roots.Where(r => Directory.Exists(r.Path)))
            Visit(root, depth, true);
        return Task.CompletedTask;

        void Visit(string dir, int depth, bool isRoot)
        {
            ct.ThrowIfCancellationRequested();
            if (!isRoot)
            {
                if (known.Any(k => KnownPaths.IsUnder(dir, k) || KnownPaths.IsUnder(k, dir))) return;
                if (Identify(dir, ctx.Paths) is { } item)
                {
                    if (found.Add(dir)) ctx.Items.Add(item);
                    return;
                }
            }
            if (depth == 0) return;
            foreach (var d in ScanContext.Dirs(dir))
                if (!Glob.Any(Path.GetFileName(d), SkipDirs)) Visit(d, depth - 1, false);
        }
    }

    public static AppItem? Identify(string dir, KnownPaths paths)
    {
        try
        {
            var name = Path.GetFileName(dir);
            string? version = null, publisher = null;
            var info = Path.Combine(dir, "App", "AppInfo", "appinfo.ini");
            var genuine = File.Exists(info);
            if (genuine)
                foreach (var line in File.ReadLines(info))
                {
                    var kv = line.Split('=', 2);
                    if (kv.Length != 2) continue;
                    if (kv[0] == "Name") name = kv[1].Trim();
                    else if (kv[0] == "Publisher") publisher = kv[1].Trim();
                    else if (kv[0] == "DisplayVersion") version = kv[1].Trim();
                }
            var exes = Directory.EnumerateFiles(dir, "*.exe").Where(e => !RegistryScanner.LooksLikeUninstaller(e)).ToList();
            // Many tools are unpacked with their programs in "bin" and supporting files next to it.
            var nested = exes.Count == 0 && new[] { "lib", "conf", "share", "include", "etc", "modules" }.Any(d => Directory.Exists(Path.Combine(dir, d))) && Directory.Exists(Path.Combine(dir, "bin"));
            if (nested) exes = Directory.EnumerateFiles(Path.Combine(dir, "bin"), "*.exe").ToList();
            if (exes.Count == 0) return null;
            // A folder with an uninstaller was installed, not unpacked.
            if (Directory.EnumerateFiles(dir, "unins*.exe").Any()) return null;
            var folder = Text.NormalizeName(Path.GetFileName(dir));
            var main = exes.OrderByDescending(e => Shared(Text.NormalizeName(Path.GetFileNameWithoutExtension(e)), folder)).ThenByDescending(e => new FileInfo(e).Length).First();
            var marker = Markers.FirstOrDefault(m => File.Exists(Path.Combine(dir, m)));
            genuine |= marker is not null;
            var v = FileVersionInfo.GetVersionInfo(main);
            if (!nested && version is null && !string.IsNullOrWhiteSpace(v.ProductName)) name = v.ProductName.Trim();
            return new AppItem
            {
                Name = name, Publisher = publisher ?? (nested ? null : v.CompanyName?.Trim()), Version = version ?? (nested ? null : v.ProductVersion?.Split('+')[0].Trim()), InstallLocation = dir, ExecutablePath = main,
                Method = InstallMethod.Portable, Category = ItemCategory.Utilities, Sources = ["Portable application folder"],
                InstallDate = ScanContext.CreatedOn(dir),
                Compatibility = genuine ? Compatibility.FullyPortable : Compatibility.ManualRestore,
                Data =
                {
                    new DataSet
                    {
                        Id = "program-folder", Label = "Complete application folder", Kind = DataKind.ProgramFiles, SelectedByDefault = genuine, Confident = genuine,
                        Roots = [new() { Path = paths.Tokenize(dir) }],
                        Note = genuine ? "This application is designed to run from its own folder." : "Copies the folder. ReInstallX cannot confirm this program is portable, so it may need extra components."
                    }
                }
            };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static int Shared(string a, string b) { var i = 0; while (i < a.Length && i < b.Length && a[i] == b[i]) i++; return i; }
}
