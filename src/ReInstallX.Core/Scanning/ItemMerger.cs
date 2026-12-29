using System.Text.RegularExpressions;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Scanning;

/// <summary>Combines entries for the same application found through several sources.</summary>
public static class ItemMerger
{
    public static List<AppItem> Merge(IEnumerable<AppItem> items)
    {
        // Richest sources first, so they become the surviving record.
        var ordered = items.OrderBy(i => i.Runtime is not null || i.AbsorbNames.Count > 0 ? 0 : i.Method switch
        {
            InstallMethod.Steam or InstallMethod.Epic or InstallMethod.Scoop => 1,
            InstallMethod.Msi or InstallMethod.Exe => 2,
            InstallMethod.Msix => 3,
            InstallMethod.Portable => 4,
            InstallMethod.Chocolatey => 5,
            _ => 6
        }).ToList();
        var result = new List<AppItem>();
        foreach (var item in ordered)
        {
            var target = result.FirstOrDefault(r => IsSame(r, item));
            if (target is null)
            {
                // winget rows that match no installed program carry no usable detail beyond the package itself.
                item.Details.Remove("NameTruncated");
                result.Add(item);
            }
            else Combine(target, item);
        }
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var i in result)
        {
            var baseId = i.Id.Length > 0 ? i.Id : Text.Slug(i.Name);
            i.Id = baseId;
            for (var n = 2; !ids.Add(i.Id); n++) i.Id = $"{baseId}-{n}";
        }
        return result;
    }

    public static bool IsSame(AppItem a, AppItem b)
    {
        if (a.AbsorbNames.Any(p => Regex.IsMatch(b.Name, p, RegexOptions.IgnoreCase))) return true;
        if (b.Details.TryGetValue("PackageFolder", out var folder) && a.InstallLocation is not null && KnownPaths.IsUnder(a.InstallLocation, folder)) return true;
        if (a.Runtime is not null || b.Runtime is not null)
            return a.Runtime?.Family == b.Runtime?.Family && KnownPaths.Same(a.InstallLocation, b.InstallLocation)
                || (b.Runtime is null && b.InstallLocation is { Length: > 3 } && KnownPaths.Same(a.InstallLocation, b.InstallLocation));
        // The same package found twice (x64 and x86 of one runtime are different packages).
        if (a.Packages.Count > 0 && b.Packages.Count > 0)
        {
            if (a.Packages.Any(x => b.Packages.Any(y => x.Manager == y.Manager && x.Id.Equals(y.Id, StringComparison.OrdinalIgnoreCase)))) return SameVersion(a.Version, b.Version);
            if (a.Packages.Any(x => b.Packages.Any(y => x.Manager == y.Manager))) return false;
        }
        if (a.Details.TryGetValue("PackageFamilyName", out var fa) && b.Details.TryGetValue("PackageFamilyName", out var fb)) return fa == fb;
        var (na, nb) = (Text.NormalizeName(a.Name), Text.NormalizeName(b.Name));
        if (b.Method == InstallMethod.Winget)
        {
            if (b.Name.EndsWith('…')) return a.Name.StartsWith(b.Name.TrimEnd('…'), StringComparison.OrdinalIgnoreCase) && SameVersion(a.Version, b.Version);
            return na == nb && ArchOf(a.Name) == ArchOf(b.Name) && SameVersion(a.Version, b.Version);
        }
        if (KnownPaths.Same(a.InstallLocation, b.InstallLocation) && a.InstallLocation!.Length > 3)
            return na == nb || na.Contains(nb) || nb.Contains(na);
        if (b.Method == InstallMethod.Chocolatey && nb.Length > 4 && na.StartsWith(nb) && a.Version is not null && b.Version is not null && SameVersion(a.Version, b.Version)) return true;
        if (na != nb) return false;
        if (b.Method == InstallMethod.Chocolatey) return true;
        // 32-bit and 64-bit builds, or side-by-side versions, are genuinely separate installations.
        return ArchOf(a.Name) == ArchOf(b.Name) && SameVersion(a.Version, b.Version) && (a.InstallLocation is null || b.InstallLocation is null);
    }

    private static string ArchOf(string n) => Regex.IsMatch(n, @"x86|32[- ]?bit|win32", RegexOptions.IgnoreCase) && !n.Contains("x86_64") ? "x86" : Regex.IsMatch(n, "arm64", RegexOptions.IgnoreCase) ? "arm64" : "x64";

    private static bool SameVersion(string? a, string? b) =>
        string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || a == "Unknown" || b == "Unknown" || Text.CompareVersions(a, b) == 0 ||
        a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase);

    private static void Combine(AppItem t, AppItem o)
    {
        t.Publisher ??= o.Publisher;
        t.Version ??= o.Version;
        t.InstallLocation ??= o.InstallLocation;
        t.ExecutablePath ??= o.ExecutablePath;
        t.InstallDate ??= o.InstallDate;
        if (t.SizeBytes == 0) t.SizeBytes = o.SizeBytes;
        t.RegistryKey ??= o.RegistryKey;
        t.ProductCode ??= o.ProductCode;
        t.UninstallCommand ??= o.UninstallCommand;
        if (t.Method == InstallMethod.Unknown) t.Method = o.Method;
        foreach (var s in o.Sources.Where(s => !t.Sources.Contains(s))) t.Sources.Add(s);
        foreach (var p in o.Packages.Where(p => !t.Packages.Any(x => x.Manager == p.Manager && x.Id == p.Id))) t.Packages.Add(p);
        foreach (var d in o.Data.Where(d => t.Data.All(x => x.Id != d.Id))) t.Data.Add(d);
        foreach (var (k, v) in o.Details) if (k != "NameTruncated") t.Details.TryAdd(k, v);
        foreach (var n in o.Notes.Where(n => !t.Notes.Contains(n))) t.Notes.Add(n);
    }
}
