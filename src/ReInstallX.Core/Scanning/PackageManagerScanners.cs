using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Scanning;

public sealed record WingetRow(string Name, string Id, string Version, string Source);

/// <summary>Maps installed programs to winget identifiers.</summary>
public sealed partial class WingetScanner : IScanner
{
    public string Name => "winget packages";

    public async Task ScanAsync(ScanContext ctx, CancellationToken ct)
    {
        if (ctx.Platform.Processes.Which("winget") is null)
        {
            ctx.Warnings.Add("winget is not available, so package identifiers could not be matched.");
            return;
        }
        var list = await ctx.TryRunAsync("winget", ["list", "--accept-source-agreements", "--disable-interactivity"], ct, 120, System.Text.Encoding.UTF8);
        // 'winget export' gives full identifiers in JSON, which repairs the ones 'list' cuts off with an ellipsis.
        var export = Path.Combine(Path.GetTempPath(), $"reinstallx-{Guid.NewGuid():N}.json");
        var ids = new List<PackageRef>();
        try
        {
            await ctx.TryRunAsync("winget", ["export", "-o", export, "--include-versions", "--accept-source-agreements", "--disable-interactivity"], ct, 120);
            if (ScanContext.ReadText(export) is { } json) ids = ParseExport(json);
        }
        finally { File.Delete(export); }

        var rows = ParseTable(list?.Output ?? "", ids).ToList();
        if (rows.Count == 0) ctx.Warnings.Add($"winget returned no packages (code {list?.ExitCode}). Applications without a built-in rule cannot be matched to a package.");
        foreach (var row in rows)
            ctx.Items.Add(new AppItem
            {
                Name = row.Name, Version = row.Version, Method = InstallMethod.Winget, Sources = ["winget"],
                Packages = [new(row.Source, row.Id, row.Version, row.Source)],
                Details = { ["NameTruncated"] = row.Name.EndsWith('…') ? "1" : "" }
            });
    }

    public static List<PackageRef> ParseExport(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = new List<PackageRef>();
        if (!doc.RootElement.TryGetProperty("Sources", out var sources)) return r;
        foreach (var s in sources.EnumerateArray())
        {
            var source = s.GetProperty("SourceDetails").GetProperty("Name").GetString()!;
            foreach (var p in s.GetProperty("Packages").EnumerateArray())
                r.Add(new(source, p.GetProperty("PackageIdentifier").GetString()!, p.TryGetProperty("Version", out var v) ? v.GetString() : null, source));
        }
        return r;
    }

    /// <summary>Parses the fixed-width table by column position, so it works in every display language.</summary>
    public static IEnumerable<WingetRow> ParseTable(string output, IReadOnlyList<PackageRef> known)
    {
        var lines = output.Split('\n').Select(l => l.TrimEnd('\r')).Select(l => l[(l.LastIndexOf('\r') + 1)..]).ToList();
        var rule = lines.FindIndex(l => l.Trim() is { Length: > 20 } t && t.All(c => c == '-'));
        if (rule < 1) yield break;
        var starts = Column().Matches(lines[rule - 1]).Select(m => lines[rule - 1][..m.Index].Sum(Cells)).ToArray();
        if (starts.Length < 4) yield break;
        foreach (var line in lines.Skip(rule + 1))
        {
            // CJK characters occupy two cells, so shift the character offsets accordingly.
            string Cell(int i)
            {
                var from = CharIndex(line, starts[i]);
                var to = i + 1 < starts.Length ? CharIndex(line, starts[i + 1]) : line.Length;
                return from >= line.Length ? "" : line[from..Math.Min(to, line.Length)].Trim();
            }
            var source = Cell(starts.Length - 1);
            if (source is not ("winget" or "msstore")) continue;
            var id = Cell(1);
            if (id.EndsWith('…'))
            {
                var matches = known.Where(k => k.Manager == source && k.Id.StartsWith(id.TrimEnd('…'), StringComparison.OrdinalIgnoreCase)).ToList();
                if (matches.Count != 1) continue;
                id = matches[0].Id;
            }
            if (!PackageId().IsMatch(id)) continue;
            yield return new(Cell(0), id, Cell(2).TrimStart('<', '>', ' '), source);
        }
    }

    private static int Cells(char c) => c >= 0x1100 && (c <= 0x115F || c is >= '\u2E80' and <= '\uD7A3' or >= '\uF900' and <= '\uFAFF' or >= '\uFF00' and <= '\uFF60') ? 2 : 1;

    private static int CharIndex(string s, int cell)
    {
        int c = 0, i = 0;
        for (; i < s.Length && c < cell; i++) c += Cells(s[i]);
        return i;
    }

    [GeneratedRegex(@"\S+")] private static partial Regex Column();
    [GeneratedRegex(@"^[\w][\w.+\-]*$")] public static partial Regex PackageId();
}

/// <summary>Chocolatey packages, read from their .nuspec files.</summary>
public sealed class ChocolateyScanner : IScanner
{
    public string Name => "Chocolatey packages";

    public Task ScanAsync(ScanContext ctx, CancellationToken ct)
    {
        var root = ctx.Env("ChocolateyInstall") ?? Path.Combine(ctx.Paths.ProgramData, "chocolatey");
        foreach (var dir in ScanContext.Dirs(Path.Combine(root, "lib")))
        {
            // "x.install" is the working half of "x"; list it only when it was installed on its own.
            if (Path.GetExtension(dir) is ".install" or ".portable" or ".app" && Directory.Exists(Path.ChangeExtension(dir, null))) continue;
            var spec = Directory.EnumerateFiles(dir, "*.nuspec").FirstOrDefault();
            if (spec is null || Parse(File.ReadAllText(spec)) is not { } item) continue;
            item.Details["PackageFolder"] = dir;
            ctx.Items.Add(item);
        }
        return Task.CompletedTask;
    }

    public static AppItem? Parse(string nuspec)
    {
        try
        {
            var meta = XDocument.Parse(nuspec).Root!.Elements().First(e => e.Name.LocalName == "metadata");
            string? V(string n) => meta.Elements().FirstOrDefault(e => e.Name.LocalName == n)?.Value.Trim();
            var id = V("id")!;
            // ".install" and ".portable" packages are pulled in by their parent; extensions are helper scripts.
            if (id.EndsWith(".extension", StringComparison.OrdinalIgnoreCase) || id.StartsWith("KB", StringComparison.Ordinal)) return null;
            var title = System.Text.RegularExpressions.Regex.Replace(V("title") is { Length: > 0 } t ? t : id, @"\s*\((install|portable)\)$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return new AppItem
            {
                Name = title, Publisher = V("authors"), Version = V("version"), Method = InstallMethod.Chocolatey, Sources = ["Chocolatey"],
                Packages = [new("chocolatey", id, V("version"), "chocolatey")]
            };
        }
        catch (Exception e) when (e is System.Xml.XmlException or InvalidOperationException or NullReferenceException) { return null; }
    }
}

/// <summary>Scoop apps (per user and global).</summary>
public sealed class ScoopScanner : IScanner
{
    public string Name => "Scoop packages";

    public Task ScanAsync(ScanContext ctx, CancellationToken ct)
    {
        string[] roots = [ctx.Env("SCOOP") ?? Path.Combine(ctx.Paths.UserProfile, "scoop"), ctx.Env("SCOOP_GLOBAL") ?? Path.Combine(ctx.Paths.ProgramData, "scoop")];
        foreach (var root in roots)
            foreach (var dir in ScanContext.Dirs(Path.Combine(root, "apps")))
            {
                var name = Path.GetFileName(dir);
                var current = Path.Combine(dir, "current");
                if (name == "scoop" || !Directory.Exists(current)) continue;
                string? version = null, bucket = null, exe = null;
                try
                {
                    if (ScanContext.ReadText(Path.Combine(current, "manifest.json")) is { } m)
                        version = JsonDocument.Parse(m).RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
                    if (ScanContext.ReadText(Path.Combine(current, "install.json")) is { } i)
                        bucket = JsonDocument.Parse(i).RootElement.TryGetProperty("bucket", out var b) ? b.GetString() : null;
                    exe = Directory.EnumerateFiles(current, "*.exe").FirstOrDefault();
                }
                catch (JsonException) { ctx.Warnings.Add($"Scoop manifest for {name} is damaged."); }
                var persist = Path.Combine(root, "persist", name);
                var item = new AppItem
                {
                    Name = name, Version = version, InstallLocation = current, ExecutablePath = exe, Method = InstallMethod.Scoop,
                    Sources = ["Scoop"], Packages = [new("scoop", name, version, bucket ?? "main")], InstallDate = ScanContext.CreatedOn(dir)
                };
                if (Directory.Exists(persist))
                    item.Data.Add(new DataSet { Id = "scoop-persist", Label = "Scoop persisted data", Kind = DataKind.Settings, Roots = [new() { Path = ctx.Paths.Tokenize(persist) }], Note = "Scoop keeps this app's settings here." });
                ctx.Items.Add(item);
            }
        return Task.CompletedTask;
    }
}
