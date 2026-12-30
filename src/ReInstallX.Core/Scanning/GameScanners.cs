using System.Text.Json;
using System.Text.RegularExpressions;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Model;

namespace ReInstallX.Core.Scanning;

/// <summary>Valve's KeyValues text format.</summary>
public static partial class Vdf
{
    public sealed class Node : Dictionary<string, object>
    {
        public Node() : base(StringComparer.OrdinalIgnoreCase) { }
        public string? Str(string k) => TryGetValue(k, out var v) ? v as string : null;
        public Node? Sub(string k) => TryGetValue(k, out var v) ? v as Node : null;
    }

    public static Node Parse(string text)
    {
        var root = new Node();
        var stack = new Stack<Node>([root]);
        string? key = null;
        foreach (Match m in Token().Matches(text))
        {
            if (m.Value.StartsWith("//")) continue;
            if (m.Value == "{") { var n = new Node(); if (key is not null) stack.Peek()[key] = n; stack.Push(n); key = null; }
            else if (m.Value == "}") { if (stack.Count > 1) stack.Pop(); key = null; }
            else
            {
                var s = m.Groups[1].Value.Replace("\\\\", "\\").Replace("\\\"", "\"");
                if (key is null) key = s; else { stack.Peek()[key] = s; key = null; }
            }
        }
        return root;
    }

    [GeneratedRegex(@"//[^\n]*|\{|\}|""((?:[^""\\]|\\.)*)""")] private static partial Regex Token();
}

public sealed class SteamScanner : IScanner
{
    public string Name => "Steam games";

    public Task ScanAsync(ScanContext ctx, CancellationToken ct)
    {
        var steam = ctx.Registry.GetString(new(RegHive.CurrentUser, @"Software\Valve\Steam"), "SteamPath")
            ?? ctx.Registry.GetString(new(RegHive.LocalMachine, @"SOFTWARE\Valve\Steam", RegView.Reg32), "InstallPath");
        if (steam is null) return Task.CompletedTask;
        var libraries = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { steam.Replace('/', Path.DirectorySeparatorChar) };
        if (ScanContext.ReadText(Path.Combine(steam, "steamapps", "libraryfolders.vdf")) is { } lf && Vdf.Parse(lf).Sub("libraryfolders") is { } node)
            foreach (var l in node.Values.OfType<Vdf.Node>())
                if (l.Str("path") is { } p) libraries.Add(p);
        foreach (var apps in libraries.Select(l => Path.Combine(l, "steamapps")).Where(Directory.Exists))
            foreach (var acf in Directory.EnumerateFiles(apps, "appmanifest_*.acf"))
            {
                var s = Vdf.Parse(ScanContext.ReadText(acf) ?? "").Sub("AppState");
                if (s?.Str("appid") is not { } id || s.Str("name") is not { } name || name == "Steamworks Common Redistributables") continue;
                ctx.Items.Add(new AppItem
                {
                    Details = { ["LastPlayed"] = s.Str("LastPlayed") ?? "" },
                    Name = name, Method = InstallMethod.Steam, Category = ItemCategory.Games, Sources = ["Steam"],
                    Packages = [new("steam", id)], SizeBytes = long.TryParse(s.Str("SizeOnDisk"), out var b) ? b : 0,
                    Version = s.Str("buildid") is { } build ? "build " + build : null,
                    InstallLocation = s.Str("installdir") is { } d ? Path.Combine(apps, "common", d) : null
                });
            }
        return Task.CompletedTask;
    }
}

public sealed class EpicScanner : IScanner
{
    public string Name => "Epic Games";

    public Task ScanAsync(ScanContext ctx, CancellationToken ct)
    {
        var dir = Path.Combine(ctx.Paths.ProgramData, "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(dir)) return Task.CompletedTask;
        foreach (var file in Directory.EnumerateFiles(dir, "*.item"))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                string? S(string n) => doc.RootElement.TryGetProperty(n, out var p) ? p.ToString() : null;
                if (S("AppName") is not { } app || S("DisplayName") is not { } name) continue;
                var engine = app.StartsWith("UE_", StringComparison.Ordinal);
                var item = new AppItem
                {
                    Name = engine ? "Unreal Engine " + app[3..] : name, Method = InstallMethod.Epic, Sources = ["Epic Games"],
                    Category = engine ? ItemCategory.DevelopmentTools : ItemCategory.Games, Packages = [new("epic", app)],
                    Version = S("AppVersionString"), InstallLocation = S("InstallLocation"), SizeBytes = long.TryParse(S("InstallSize"), out var b) ? b : 0
                };
                if (item.InstallLocation is not null && S("LaunchExecutable") is { Length: > 0 } exe) item.ExecutablePath = Path.Combine(item.InstallLocation, exe);
                ctx.Items.Add(item);
            }
            catch (Exception e) when (e is JsonException or IOException) { ctx.Warnings.Add($"Epic Games manifest {Path.GetFileName(file)} could not be read."); }
        }
        return Task.CompletedTask;
    }
}
