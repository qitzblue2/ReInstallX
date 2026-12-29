using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Scanning;

/// <summary>
/// Works out which data folders belong to an application that has no handler, by comparing folder names with the
/// application, publisher and executable names. Each match records its reason. Weak matches are shown but not selected.
/// </summary>
public static class DataAssociator
{
    /// <summary>Folders shared by many programs or owned by Windows. Never attributed to a single application.</summary>
    private static readonly HashSet<string> Shared = new(StringComparer.OrdinalIgnoreCase)
    {
        "microsoft", "packages", "temp", "programs", "history", "temporaryinternetfiles", "applicationdata", "comms", "connecteddevicesplatform", "d3dscache", "virtualstore",
        "windows", "packagecache", "softwaredistribution", "ssh", "desktop", "documents", "startmenu", "templates", "regid1991-06com.microsoft", "placeholdertilelogofolder",
        "peerdistrepub", "publishers", "squirreltemp", "electron", "crashdumps", "default", "public", "users", "sun", "oracle", "adobe", "google", "mozilla", "data", "app", "launcher", "update", "setup", "tools", "server", "client", "player", "studio", "manager", "service"
    };

    private sealed record Candidate(string Path, string Token, string Name, string? Parent, DataKind Kind, string Area);

    public static void Associate(IEnumerable<AppItem> items, KnownPaths paths)
    {
        var candidates = Collect(paths).ToList();
        var claimed = items.SelectMany(i => i.Data).SelectMany(d => d.Roots).Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (item.HandlerId is not null || item.Runtime is not null || item.Category is ItemCategory.WindowsComponents or ItemCategory.DriversAndHardware or ItemCategory.UserData) continue;
            if (item.Details.TryGetValue("PackageFamilyName", out var family)) { AddStoreData(item, family, paths); continue; }
            foreach (var c in candidates)
            {
                if (claimed.Contains(c.Token) || Score(item, c.Name, c.Parent) is not { } hit) continue;
                claimed.Add(c.Token);
                var confident = hit.Score >= 0.9;
                item.Data.Add(new DataSet
                {
                    Id = "data-" + Text.Slug(c.Token), Label = $"{c.Area}: {(c.Parent is null ? "" : c.Parent + "\\")}{Path.GetFileName(c.Path)}", Kind = c.Kind, Confident = confident, SelectedByDefault = confident && c.Area != "Shared settings",
                    Roots = [new() { Path = c.Token }], Note = (confident ? "" : "Possible match, please check: ") + hit.Reason
                });
            }
        }
    }

    private static void AddStoreData(AppItem item, string family, KnownPaths paths)
    {
        var token = $@"%LOCALAPPDATA%\Packages\{family}";
        var roots = new[] { "LocalState", "RoamingState", "Settings" }.Select(s => token + "\\" + s).Where(p => Directory.Exists(paths.Expand(p))).Select(p => new DataRoot { Path = p, Exclude = ["settings.dat.LOG*"] }).ToList();
        if (roots.Count > 0) item.Data.Add(new DataSet { Id = "store-state", Label = "App settings and local data", Kind = DataKind.Settings, Roots = roots, Note = "Private storage of this Store app. Some apps ignore data restored on another PC." });
    }

    private static IEnumerable<Candidate> Collect(KnownPaths paths)
    {
        (string Token, DataKind Kind, string Area, bool Nested)[] roots =
        [
            ("%APPDATA%", DataKind.Settings, "Settings", true), ("%LOCALAPPDATA%", DataKind.Settings, "Local data", true), ("%LOCALAPPDATA%\\..\\LocalLow", DataKind.UserData, "Low-privilege data", true),
            ("%PROGRAMDATA%", DataKind.Settings, "Shared settings", true), ("%DOCUMENTS%", DataKind.UserData, "Documents", false), ("%DOCUMENTS%\\My Games", DataKind.UserData, "Game data", false),
            ("%SAVEDGAMES%", DataKind.UserData, "Saved games", false), ("%PUBLIC%\\Documents", DataKind.UserData, "Public documents", false), ("%USERPROFILE%", DataKind.Settings, "Profile", false)
        ];
        foreach (var (token, kind, area, nested) in roots)
        {
            var root = Path.GetFullPath(paths.Expand(token));
            foreach (var dir in ScanContext.Dirs(root))
            {
                var name = Path.GetFileName(dir);
                // Directly inside the profile only dot-folders are application data.
                if (token == "%USERPROFILE%" && !name.StartsWith('.')) continue;
                yield return new(dir, paths.Tokenize(dir), name, null, kind, area);
                if (!nested || Shared.Contains(Text.NormalizeName(name)) && Text.NormalizeName(name) is "microsoft" or "packages" or "temp" or "programs" or "packagecache") continue;
                foreach (var sub in ScanContext.Dirs(dir)) yield return new(sub, paths.Tokenize(sub), Path.GetFileName(sub), name, kind, area);
            }
        }
    }

    public static (double Score, string Reason)? Score(AppItem item, string folder, string? parent)
    {
        var app = Text.NormalizeName(item.Name);
        var pub = Text.NormalizePublisher(item.Publisher);
        var exe = item.ExecutablePath is null ? "" : Text.NormalizeName(item.ExecutablePath.Replace('\\', '/').Split('/')[^1].Replace(".exe", "", StringComparison.OrdinalIgnoreCase));
        var name = Text.NormalizeName(folder.TrimStart('.'));
        if (name.Length < 3 || app.Length < 3) return null;
        // "Mozilla Firefox" by "Mozilla" stores its data in Mozilla\Firefox.
        var shortName = pub.Length > 2 && app.StartsWith(pub) && app.Length > pub.Length + 2 ? app[pub.Length..] : app;
        var exact = name == app || name == shortName || (exe.Length > 3 && name == exe);
        if (parent is not null)
        {
            var par = Text.NormalizePublisher(parent);
            var samePublisher = par.Length > 2 && (par == pub || pub.StartsWith(par) || par.StartsWith(pub) && pub.Length > 3);
            return exact && samePublisher ? (1, $"The folder is named after this application inside its publisher's folder \"{parent}\".") : null;
        }
        if (Shared.Contains(name)) return null;
        if (exact) return name.Length > 3 ? (0.95, "The folder has the same name as the application.") : (0.6, "The folder has the same short name as the application.");
        // A folder named only after the publisher may belong to any of its programs.
        if (name.Length > 5 && name != pub && app.StartsWith(name)) return (0.6, $"The application name starts with \"{folder}\".");
        return null;
    }
}
