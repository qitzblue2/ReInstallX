using System.Text.Json;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Scanning.Development;

public sealed class DotNetScanner : IScanner
{
    public string Name => ".NET and Visual Studio";

    public async Task ScanAsync(ScanContext ctx, CancellationToken ct)
    {
        var paths = ctx.Paths;
        var root = ctx.Env("DOTNET_ROOT") is { } r && Directory.Exists(r) ? r : Path.Combine(paths.ProgramFiles, "dotnet");
        AppItem? first = null;
        // Feature bands of one major share a winget package, so keep the newest SDK per major.
        foreach (var g in ScanContext.Dirs(Path.Combine(root, "sdk")).Select(d => (Dir: d, Version: Path.GetFileName(d))).Where(x => char.IsDigit(x.Version[0])).GroupBy(x => x.Version.Split('.')[0]))
        {
            var newest = g.OrderByDescending(x => x.Version, Comparer<string>.Create(Text.CompareVersions)).First();
            var item = new AppItem
            {
                Id = $"dotnet-sdk-{g.Key}", Name = $".NET SDK {g.Key}", Publisher = "Microsoft", Version = newest.Version, Category = ItemCategory.ProgrammingLanguages, InstallLocation = newest.Dir,
                ExecutablePath = Path.Combine(root, "dotnet.exe"), HandlerId = "dotnet", Sources = [".NET detection"], InstallDate = ScanContext.CreatedOn(newest.Dir),
                Packages = [new("winget", int.Parse(g.Key) >= 5 ? $"Microsoft.DotNet.SDK.{g.Key}" : $"Microsoft.DotNet.SDK.{string.Join('_', newest.Version.Split('.').Take(2))}", null, "winget")],
                Runtime = new() { Family = "dotnet-sdk", Vendor = "Microsoft", Version = newest.Version, Major = g.Key, Home = paths.Tokenize(newest.Dir) },
                Details = { ["Installed SDK versions"] = string.Join(", ", g.Select(x => x.Version)) }
            };
            item.AbsorbNames.Add($@"^Microsoft \.NET (Core )?SDK {g.Key}\.");
            ctx.Items.Add(item);
            first ??= item;
        }
        var sdkMajors = ctx.Items.Where(i => i.Runtime?.Family == "dotnet-sdk").Select(i => i.Runtime!.Major).ToHashSet();
        foreach (var (folder, label, package, arp) in new[] {
            ("Microsoft.NETCore.App", ".NET Runtime", "Microsoft.DotNet.Runtime", @"Microsoft \.NET (Core )?Runtime -"),
            ("Microsoft.WindowsDesktop.App", ".NET Desktop Runtime", "Microsoft.DotNet.DesktopRuntime", @"Microsoft Windows Desktop Runtime -"),
            ("Microsoft.AspNetCore.App", "ASP.NET Core Runtime", "Microsoft.DotNet.AspNetCore", @"Microsoft ASP\.NET Core") })
            foreach (var g in ScanContext.Dirs(Path.Combine(root, "shared", folder)).GroupBy(d => Path.GetFileName(d).Split('.')[0]))
            {
                var newest = g.OrderByDescending(d => Path.GetFileName(d), Comparer<string>.Create(Text.CompareVersions)).First();
                var major = g.Key;
                var id = int.Parse(major) >= 5 ? major : string.Join('_', Path.GetFileName(newest).Split('.').Take(2));
                var item = new AppItem
                {
                    Id = $"{Text.Slug(label)}-{major}", Name = $"{label} {major}", Publisher = "Microsoft", Version = Path.GetFileName(newest), Category = ItemCategory.WindowsComponents, InstallLocation = newest,
                    HandlerId = "dotnet", Sources = [".NET detection"], InstallDate = ScanContext.CreatedOn(newest), Packages = [new("winget", $"{package}.{id}", null, "winget")],
                    Runtime = new() { Family = Text.Slug(label), Vendor = "Microsoft", Version = Path.GetFileName(newest), Major = major, Home = paths.Tokenize(newest) }
                };
                item.AbsorbNames.Add($@"^{arp}\D*{major}\.");
                if (sdkMajors.Contains(major)) item.Details["Included in SDK"] = "Yes";
                ctx.Items.Add(item);
            }

        var tools = ScanContext.Dirs(Path.Combine(paths.UserProfile, ".dotnet", "tools", ".store")).Where(d => !Path.GetFileName(d).StartsWith('.'))
            .Select(d => new PackageEntry(Path.GetFileName(d), ScanContext.Dirs(d).Select(Path.GetFileName).FirstOrDefault())).ToList();
        if (first is not null)
        {
            if (tools.Count > 0) first.PackageLists.Add(new() { Kind = "dotnet-tool", Label = ".NET global tools", Items = tools });
            var nuget = Path.Combine(paths.AppData, "NuGet", "NuGet.Config");
            if (File.Exists(nuget)) first.Data.Add(new() { Id = "nuget", Label = "NuGet configuration", Kind = DataKind.Settings, Roots = [new() { Path = @"%APPDATA%\NuGet", Include = ["NuGet.Config"] }] });
        }
        await VisualStudio(ctx, ct);
    }

    private static async Task VisualStudio(ScanContext ctx, CancellationToken ct)
    {
        var vswhere = Path.Combine(ctx.Paths.ProgramFilesX86, "Microsoft Visual Studio", "Installer", "vswhere.exe");
        if (!File.Exists(vswhere)) return;
        var r = await ctx.TryRunAsync(vswhere, ["-all", "-products", "*", "-format", "json", "-utf8", "-include", "packages"], ct, 60, System.Text.Encoding.UTF8);
        if (r is not { Ok: true }) return;
        foreach (var i in ParseVsWhere(r.Output)) ctx.Items.Add(i);
    }

    public static IEnumerable<AppItem> ParseVsWhere(string json)
    {
        using var doc = JsonDocument.Parse(json);
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            string? S(string n) => e.TryGetProperty(n, out var p) ? p.ToString() : null;
            var product = S("productId")?.Split('.')[^1] ?? "Community";
            var line = e.TryGetProperty("catalog", out var c) && c.TryGetProperty("productLineVersion", out var y) ? y.GetString() : null;
            var item = new AppItem
            {
                Id = Text.Slug($"visual-studio-{line}-{product}"), Name = S("displayName") ?? "Visual Studio", Publisher = "Microsoft", Version = S("installationVersion"), Category = ItemCategory.DevelopmentTools,
                InstallLocation = S("installationPath"), ExecutablePath = S("productPath"), HandlerId = "visual-studio", Sources = ["Visual Studio Installer"], Method = InstallMethod.Exe,
                InstallDate = DateTime.TryParse(S("installDate"), out var d) ? DateOnly.FromDateTime(d) : null,
                Packages = [new("winget", line is "2019" or "2022" ? $"Microsoft.VisualStudio.{line}.{product}" : $"Microsoft.VisualStudio.{product}", null, "winget")]
            };
            // Workloads and components are what a .vsconfig holds; the installer resolves the rest.
            if (e.TryGetProperty("packages", out var pk))
            {
                var parts = pk.EnumerateArray().Where(p => p.TryGetProperty("type", out var t) && t.GetString() is "Workload" or "Component").Select(p => new PackageEntry(p.GetProperty("id").GetString()!)).DistinctBy(p => p.Name).OrderBy(p => p.Name).ToList();
                if (parts.Count > 0) item.PackageLists.Add(new() { Kind = "vs-components", Label = "Visual Studio workloads and components", Items = parts });
            }
            item.AbsorbNames.Add($"^{System.Text.RegularExpressions.Regex.Escape(item.Name)}( \\(\\d+\\))?$");
            yield return item;
        }
    }
}
