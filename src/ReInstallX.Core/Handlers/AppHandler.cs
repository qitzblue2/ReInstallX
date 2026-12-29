using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Handlers;

/// <summary>Everything ReInstallX knows about one application. Loaded from JSON, see handler.schema.json.</summary>
public sealed class AppHandler
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public ItemCategory Category { get; set; } = ItemCategory.Applications;
    public MatchRules Match { get; set; } = new();
    public string? Winget { get; set; }
    public List<DataSet> Data { get; set; } = [];
    public List<string> Registry { get; set; } = [];
    public List<string> Processes { get; set; } = [];
    public List<string> Dependencies { get; set; } = [];
    public List<string> PackageLists { get; set; } = [];
    public List<string> Notes { get; set; } = [];
    public List<string> Verify { get; set; } = [];
    public List<string> VersionCommand { get; set; } = [];
    public bool RequiresSpecialHandling { get; set; }
    public bool IgnoreVersion { get; set; }
    public string Phase { get; set; } = "Application";
    public string? BackupFolder { get; set; }
    public string? SilentArgs { get; set; }

    public sealed class MatchRules
    {
        public List<string> Names { get; set; } = [];
        public List<string> WingetIds { get; set; } = [];
        public List<string> AppxNames { get; set; } = [];
    }

    public bool Matches(AppItem item) =>
        item.HandlerId == Id
        || Match.WingetIds.Any(id => item.Packages.Any(p => p.Manager == "winget" && p.Id.Equals(id, StringComparison.OrdinalIgnoreCase)))
        || (item.Details.TryGetValue("PackageName", out var appx) && Match.AppxNames.Contains(appx, StringComparer.OrdinalIgnoreCase))
        || (item.Runtime is null && item.Method is not (InstallMethod.Steam or InstallMethod.Epic) && Match.Names.Any(n => Regex.IsMatch(item.Name, n, RegexOptions.IgnoreCase)));
}

public sealed class HandlerCatalog
{
    private readonly Dictionary<string, AppHandler> _handlers = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyCollection<AppHandler> All => _handlers.Values;
    public List<string> Errors { get; } = [];
    public AppHandler? Get(string? id) => id is null ? null : _handlers.GetValueOrDefault(id);
    public AppHandler? Find(AppItem item) => Get(item.HandlerId) ?? _handlers.Values.FirstOrDefault(h => h.Matches(item));

    /// <summary>Loads the built-in handlers, then any the user added. Handlers are never loaded from a backup.</summary>
    public static HandlerCatalog Load(string? userFolder = null)
    {
        var c = new HandlerCatalog();
        var asm = Assembly.GetExecutingAssembly();
        foreach (var n in asm.GetManifestResourceNames().Where(n => n.StartsWith("handler/")))
        {
            using var s = asm.GetManifestResourceStream(n)!;
            c.Add(JsonSerializer.Deserialize<AppHandler>(s, Text.Json)!);
        }
        if (userFolder is not null && Directory.Exists(userFolder))
            foreach (var f in Directory.EnumerateFiles(userFolder, "*.json"))
            {
                try { c.Add(JsonSerializer.Deserialize<AppHandler>(File.ReadAllText(f), Text.Json)!); }
                catch (Exception e) when (e is JsonException or FormatException or ArgumentException or IOException) { c.Errors.Add($"{Path.GetFileName(f)}: {e.Message}"); }
            }
        return c;
    }

    private void Add(AppHandler h)
    {
        if (string.IsNullOrWhiteSpace(h.Id)) throw new FormatException("The handler has no id.");
        foreach (var n in h.Match.Names) _ = new Regex(n);
        if (h.Registry.Any(r => !r.StartsWith(@"HKCU\Software\", StringComparison.OrdinalIgnoreCase))) throw new FormatException("Only HKCU\\Software keys are allowed.");
        if (h.Data.SelectMany(d => d.Roots).Any(r => !r.Path.StartsWith('%'))) throw new FormatException("Data paths must start with a known folder such as %APPDATA%.");
        _handlers[h.Id] = h;
    }

    public void Apply(AppItem item, KnownPaths paths)
    {
        if (Find(item) is not { } h) return;
        item.HandlerId = h.Id;
        if (item.Runtime is null) item.Category = h.Category;
        if (item.Method == InstallMethod.Msix) item.Name = h.Name; // Store packages often have odd short names
        item.RequiresSpecialHandling |= h.RequiresSpecialHandling;
        if (h.Winget is not null && item.Runtime is null && item.Package("winget") is null && item.Method is not InstallMethod.Portable)
            item.Packages.Add(new("winget", h.Winget, item.Method == InstallMethod.Msix ? null : item.Version, "winget"));
        foreach (var d in h.Data)
        {
            var roots = d.Roots.Where(r => Path.Exists(paths.Expand(r.Path))).ToList();
            if (roots.Count == 0 || item.Data.Any(x => x.Id == d.Id)) continue;
            item.Data.Add(new DataSet { Id = d.Id, Label = d.Label, Kind = d.Kind, Note = d.Note, SelectedByDefault = d.SelectedByDefault && d.Kind != DataKind.Credentials, Roots = roots.Select(r => new DataRoot { Path = r.Path, Include = [.. r.Include], Exclude = [.. r.Exclude] }).ToList() });
        }
        item.RegistrySettings.AddRange(h.Registry.Except(item.RegistrySettings));
        item.Processes.AddRange(h.Processes.Except(item.Processes));
        item.Dependencies.AddRange(h.Dependencies.Except(item.Dependencies));
        item.Notes.AddRange(h.Notes.Except(item.Notes));
        if (h.PackageLists.Contains("vscode-extension") && VsCodeExtensions(Path.Combine(paths.UserProfile, ".vscode", "extensions")) is { Count: > 0 } ext)
            item.PackageLists.Add(new() { Kind = "vscode-extension", Label = "Extensions", Items = ext });
    }

    public static List<PackageEntry> VsCodeExtensions(string folder)
    {
        try
        {
            if (Scanning.ScanContext.ReadText(Path.Combine(folder, "extensions.json")) is { } json)
                return JsonDocument.Parse(json).RootElement.EnumerateArray()
                    .Select(e => new PackageEntry(e.GetProperty("identifier").GetProperty("id").GetString()!, e.TryGetProperty("version", out var v) ? v.GetString() : null)).DistinctBy(p => p.Name).OrderBy(p => p.Name).ToList();
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { }
        return [];
    }
}
