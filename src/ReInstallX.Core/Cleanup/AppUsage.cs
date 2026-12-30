using System.Buffers.Binary;
using System.Text.RegularExpressions;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Model;
using ReInstallX.Core.Restore;
using ReInstallX.Core.Scanning;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Cleanup;

/// <param name="LastUsed">Null when Windows has no record at all. That is not the same as "unused".</param>
/// <param name="Suggested">Proven unused for the chosen time and safe to preselect.</param>
/// <param name="Caution">Why it is listed but not preselected.</param>
public sealed record UnusedApp(AppItem App, DateTime? LastUsed, bool Suggested, string? Caution);

/// <summary>
/// Finds out when applications were last used, from the records Windows keeps: programs started from the Start menu,
/// desktop or taskbar (UserAssist), recently active programs (BAM), prefetch files, Steam's own record, and changes in
/// the application's data. The newest trace always wins, so a mistake makes a program look used, never unused.
/// </summary>
public sealed partial class AppUsage
{
    private readonly Platform _p;
    private readonly List<(string Name, DateTime Utc)> _started = [];
    private readonly Dictionary<string, DateTime> _prefetch = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _background = [];
    private readonly IReadOnlySet<string> _running;

    /// <summary>False when Windows is set not to record started programs.</summary>
    public bool HasRecords => _started.Count > 0;

    public AppUsage(Platform platform)
    {
        _p = platform;
        _running = platform.System.RunningProcesses();
        ReadUserAssist();
        ReadBam();
        ReadPrefetch();
        ReadBackground();
    }

    public List<UnusedApp> FindUnused(IReadOnlyCollection<AppItem> items, TimeSpan unusedFor, DateTime nowUtc)
    {
        var limit = nowUtc - unusedFor;
        var result = new List<UnusedApp>();
        foreach (var a in items)
        {
            if (!CanRemove(a) || IsNeeded(a, items) || IsRunning(a)) continue;
            if (a.InstallDate is { } d && d.ToDateTime(TimeOnly.MinValue) > limit) continue;
            var used = LastUsed(a);
            if (used > limit) continue;
            var caution = used is null ? "Windows has no record of when this was used."
                : RunsInBackground(a) ? "Part of it runs in the background, so it may be working without being opened."
                : a.IsDevelopment ? "Development tools are often started by other tools, which Windows does not record." : null;
            result.Add(new(a, used, caution is null, caution));
        }
        return result.OrderByDescending(u => u.Suggested).ThenByDescending(u => u.App.SizeBytes).ThenBy(u => u.App.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Only ordinary applications. Windows parts, drivers, runtimes and shared components are never offered.</summary>
    public static bool CanRemove(AppItem a)
    {
        if (a.Runtime is not null || a.Category is not (ItemCategory.Applications or ItemCategory.Utilities or ItemCategory.Games or ItemCategory.DevelopmentTools)) return false;
        if (a.HandlerId is "microsoft-edge" or "wsl" || a.Name.StartsWith("ReInstallX", StringComparison.OrdinalIgnoreCase) || Shared().IsMatch(a.Name)) return false;
        return a.Method switch
        {
            InstallMethod.Msi or InstallMethod.Exe => a.RegistryKey is not null && a.UninstallCommand is not null,
            InstallMethod.Msix => a.Details.ContainsKey("PackageFamilyName"),
            InstallMethod.Steam => a.Package("steam") is not null,
            _ => false
        };
    }

    /// <summary>Removing a launcher or platform would break, or delete, what depends on it.</summary>
    private static bool IsNeeded(AppItem a, IEnumerable<AppItem> items) => items.Any(i => i != a && (
        i.Dependencies.Contains(a.Id) || a.HandlerId is not null && i.Dependencies.Contains(a.HandlerId)
        || i.Method == InstallMethod.Steam && a.HandlerId == "steam" || i.Method == InstallMethod.Epic && a.HandlerId == "epic-games"
        || a.InstallLocation is { Length: > 3 } l && i.InstallLocation is { } o && !KnownPaths.Same(o, l) && KnownPaths.IsUnder(o, l)));

    public bool IsRunning(AppItem a) => a.Processes.Concat(ExeNames(a)).Any(_running.Contains);

    private static IEnumerable<string> ExeNames(AppItem a)
    {
        if (a.ExecutablePath is { } e) yield return NameOf(e);
    }

    private static string NameOf(string path) => Path.GetFileNameWithoutExtension(path.Replace('\\', '/'));

    public DateTime? LastUsed(AppItem a)
    {
        DateTime? best = null;
        void Seen(DateTime? t) { if (t is { } v && (best is null || v > best)) best = v; }

        var name = Text.NormalizeName(a.Name);
        a.Details.TryGetValue("PackageFamilyName", out var family);
        foreach (var (what, utc) in _started)
        {
            if (family is not null) { if (what.StartsWith(family + "!", StringComparison.OrdinalIgnoreCase)) Seen(utc); }
            else if (what.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) { if (Text.NormalizeName(NameOf(what)) == name) Seen(utc); }
            else if (KnownPaths.Same(what, a.ExecutablePath) || a.InstallLocation is { Length: > 3 } l && KnownPaths.IsUnder(what, l)) Seen(utc);
        }
        if (a.Details.TryGetValue("LastPlayed", out var played) && long.TryParse(played, out var unix) && unix > 0) Seen(DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime);
        if (best is null) return null;
        // Weaker traces only move the date forward. Alone they prove nothing: another program can have the same file name,
        // and an old settings file does not mean "not used since".
        foreach (var e in ExeNames(a).Concat(a.Processes)) if (_prefetch.TryGetValue(e, out var t)) Seen(t);
        Seen(DataChanged(a));
        return best;
    }

    private DateTime? DataChanged(AppItem a)
    {
        DateTime? newest = null;
        var n = 0;
        foreach (var root in a.Data.Where(d => d.Confident && d.Kind is not (DataKind.ProgramFiles or DataKind.Cache)).SelectMany(d => d.Roots))
            foreach (var f in FileWalker.Walk(_p.Paths.Expand(root.Path), root.Include, root.Exclude))
            {
                if (newest is null || f.ModifiedUtc > newest) newest = f.ModifiedUtc;
                if (++n >= 20_000) return newest;
            }
        return newest;
    }

    private bool RunsInBackground(AppItem a) => a.Services.Count > 0
        || a.InstallLocation is { Length: > 3 } l && _background.Any(b => b.Contains(l.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
        || a.ExecutablePath is { } e && _background.Any(b => b.Contains(e, StringComparison.OrdinalIgnoreCase));

    // ---- what Windows records -------------------------------------------------------------------------------------

    private void ReadUserAssist()
    {
        var root = new RegPath(RegHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist");
        foreach (var id in _p.Registry.SubKeys(root))
            foreach (var (name, value) in _p.Registry.Values(root.Sub(id).Sub("Count")))
            {
                if (value.Kind != RegKind.Binary) continue;
                var data = Convert.FromBase64String(value.Data);
                if (data.Length >= 68 && Time(data.AsSpan(60)) is { } t) _started.Add((KnownFolder(Rot13(name)), t));
            }
    }

    private void ReadBam()
    {
        var root = new RegPath(RegHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services\bam\State\UserSettings");
        foreach (var user in _p.Registry.SubKeys(root))
            foreach (var (name, value) in _p.Registry.Values(root.Sub(user)))
            {
                if (value.Kind != RegKind.Binary || Convert.FromBase64String(value.Data) is not { Length: >= 8 } data || Time(data) is not { } t) continue;
                // \Device\HarddiskVolume3\Program Files\... has no drive letter; every drive is a candidate.
                if (Device().Match(name) is { Success: true } m)
                    foreach (var d in _p.Drives.List().Select(d => d.Root.TrimEnd('\\')).DefaultIfEmpty("C:")) _bamAdd(d + m.Groups[1].Value, t);
                else _bamAdd(name + "!", t); // Store packages are listed by family name
            }
        void _bamAdd(string n, DateTime t) => _started.Add((n, t));
    }

    /// <summary>Readable only for administrators; skipped otherwise.</summary>
    private void ReadPrefetch()
    {
        try
        {
            foreach (var f in new DirectoryInfo(Path.Combine(_p.Paths.Windows, "Prefetch")).EnumerateFiles("*.pf"))
                if (Prefetch().Match(f.Name) is { Success: true } m && (!_prefetch.TryGetValue(m.Groups[1].Value, out var t) || f.LastWriteTimeUtc > t)) _prefetch[m.Groups[1].Value] = f.LastWriteTimeUtc;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private void ReadBackground()
    {
        var services = new RegPath(RegHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services");
        foreach (var s in _p.Registry.SubKeys(services))
            if (_p.Registry.GetString(services.Sub(s), "ImagePath") is { } image) _background.Add(Plain(image));
        const string run = @"Software\Microsoft\Windows\CurrentVersion\Run";
        foreach (var k in new RegPath[] { new(RegHive.CurrentUser, run), new(RegHive.LocalMachine, run), new(RegHive.LocalMachine, run, RegView.Reg32) })
            _background.AddRange(_p.Registry.Values(k).Values.Select(v => Plain(v.Data)));
    }

    private string Plain(string command) => command.Trim('"') is var c && c.StartsWith('%') ? _p.Paths.Expand(c) : c;

    private static DateTime? Time(ReadOnlySpan<byte> b)
    {
        var t = BinaryPrimitives.ReadInt64LittleEndian(b);
        return t > 0 && t < DateTime.MaxValue.ToFileTimeUtc() ? DateTime.FromFileTimeUtc(t) : null;
    }

    public static string Rot13(string s) => string.Concat(s.Select(c => c is >= 'a' and <= 'z' ? (char)((c - 'a' + 13) % 26 + 'a') : c is >= 'A' and <= 'Z' ? (char)((c - 'A' + 13) % 26 + 'A') : c));

    private string KnownFolder(string s)
    {
        if (s.Length < 38 || s[0] != '{') return s;
        var folder = s[..38].ToUpperInvariant() switch
        {
            "{6D809377-6AF0-444B-8957-A3773F02200E}" or "{905E63B6-C1BF-494E-B29C-65B732D3D21A}" => _p.Paths.ProgramFiles,
            "{7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E}" => _p.Paths.ProgramFilesX86,
            _ => null
        };
        return folder is null ? s : folder + s[38..];
    }

    [GeneratedRegex(@"^\\Device\\HarddiskVolume\d+(\\.+)$", RegexOptions.IgnoreCase)] private static partial Regex Device();
    [GeneratedRegex(@"^(.+)\.EXE-[0-9A-F]{8}\.pf$", RegexOptions.IgnoreCase)] private static partial Regex Prefetch();
    [GeneratedRegex(@"\b(driver|runtime|redistributable|framework|codec|sdk|antivirus|security|defender|update helper|webview2)\b", RegexOptions.IgnoreCase)] private static partial Regex Shared();
}
