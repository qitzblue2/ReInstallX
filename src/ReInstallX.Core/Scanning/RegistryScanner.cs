using System.Globalization;
using System.Text.RegularExpressions;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Model;

namespace ReInstallX.Core.Scanning;

/// <summary>Reads the documented "Uninstall" registry keys (per machine 64/32-bit, and per user).</summary>
public sealed partial class RegistryScanner : IScanner
{
    public const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    public string Name => "Installed programs";

    public Task ScanAsync(ScanContext ctx, CancellationToken ct)
    {
        ctx.Items.AddRange(Read(ctx.Registry));
        return Task.CompletedTask;
    }

    public static List<AppItem> Read(IRegistry registry)
    {
        var result = new List<AppItem>();
        RegPath[] roots =
        [
            new(RegHive.LocalMachine, UninstallKey), new(RegHive.LocalMachine, UninstallKey, RegView.Reg32), new(RegHive.CurrentUser, UninstallKey)
        ];
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
            foreach (var sub in registry.SubKeys(root))
            {
                var item = Parse(root, sub, registry.Values(root.Sub(sub)));
                if (item is not null && seen.Add(item.Name + "|" + item.Version + "|" + item.InstallLocation)) result.Add(item);
            }
        return result;
    }

    private static AppItem? Parse(RegPath root, string sub, IReadOnlyDictionary<string, RegValue> v)
    {
        var name = v.GetString("DisplayName");
        if (name is null || v.GetString("SystemComponent") == "1" || v.GetString("ParentKeyName") is not null) return null;
        if (v.GetString("ReleaseType") is { } rt && rt.Contains("Update", StringComparison.OrdinalIgnoreCase)) return null;
        if (Kb().IsMatch(sub) || Kb().IsMatch(name)) return null;

        var uninstall = v.GetString("QuietUninstallString") ?? v.GetString("UninstallString");
        var isMsi = v.GetString("WindowsInstaller") == "1" || (Guid.TryParse(sub, out _) && uninstall?.Contains("msiexec", StringComparison.OrdinalIgnoreCase) == true);
        var icon = CleanIcon(v.GetString("DisplayIcon"));
        var location = v.GetString("InstallLocation")?.Trim('"').TrimEnd('\\', '/');
        var uninstallExe = ExeFromCommand(uninstall);
        if (string.IsNullOrEmpty(location))
        {
            location = icon is not null && !icon.Contains(@"\Installer\", StringComparison.OrdinalIgnoreCase) ? Dir(icon)
                : !isMsi && uninstallExe is not null && !uninstallExe.Contains(@"\Package Cache\", StringComparison.OrdinalIgnoreCase) ? Dir(uninstallExe) : null;
            if (location is not null && IsSharedFolder(location)) location = null;
        }
        return new AppItem
        {
            Name = name,
            Publisher = v.GetString("Publisher"),
            Version = v.GetString("DisplayVersion"),
            InstallLocation = location,
            ExecutablePath = icon is not null && icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !LooksLikeUninstaller(icon) ? icon : null,
            InstallDate = ParseDate(v.GetString("InstallDate")),
            SizeBytes = long.TryParse(v.GetString("EstimatedSize"), out var kb) ? kb * 1024 : 0,
            Method = isMsi ? InstallMethod.Msi : InstallMethod.Exe,
            ProductCode = Guid.TryParse(sub, out _) ? sub : null,
            RegistryKey = root.Sub(sub).ToString(),
            UninstallCommand = uninstall,
            Sources = ["Windows installed programs"]
        };
    }

    public static bool LooksLikeUninstaller(string path) =>
        Uninst().IsMatch(System.IO.Path.GetFileNameWithoutExtension(path.Replace('\\', '/')));

    private static string? Dir(string p) => p.LastIndexOf('\\') is > 2 and var i ? p[..i] : null;

    private static bool IsSharedFolder(string p) =>
        Shared().IsMatch(p);

    private static string? CleanIcon(string? icon)
    {
        if (icon is null) return null;
        var s = icon.Trim().Trim('"');
        s = Index().Replace(s, "").Trim('"');
        return s.Length > 3 && s[1] == ':' ? s : null;
    }

    public static string? ExeFromCommand(string? command)
    {
        if (command is null) return null;
        var m = Exe().Match(command);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static DateOnly? ParseDate(string? s) =>
        DateOnly.TryParseExact(s, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    [GeneratedRegex(@"^KB\d{6,}|\(KB\d{6,}\)$", RegexOptions.IgnoreCase)] private static partial Regex Kb();
    [GeneratedRegex(@",\s*-?\d+$")] private static partial Regex Index();
    [GeneratedRegex(@"^\s*""?([a-z]:\\[^""]+?\.exe)", RegexOptions.IgnoreCase)] private static partial Regex Exe();
    [GeneratedRegex(@"^(unins|uninst|setup|install|maintenance|update)", RegexOptions.IgnoreCase)] private static partial Regex Uninst();
    [GeneratedRegex(@"^[a-z]:\\?$|\\Windows(\\|$)|^[a-z]:\\Program Files( \(x86\))?$|\\Common Files(\\|$)|\\Package Cache(\\|$)|\\ProgramData$", RegexOptions.IgnoreCase)] private static partial Regex Shared();
}
