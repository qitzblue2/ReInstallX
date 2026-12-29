using System.Text.Json;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Scanning;

/// <summary>Third-party driver packages. Handled separately from applications.</summary>
public sealed class DriverScanner : IScanner
{
    public string Name => "Hardware drivers";
    private const string Script = """
        $d = Get-CimInstance Win32_PnPSignedDriver | Where-Object { $_.InfName -like 'oem*.inf' -and $_.DriverProviderName -ne 'Microsoft' } |
          ForEach-Object { [pscustomobject]@{ Inf=$_.InfName; Device=$_.DeviceName; Provider=$_.DriverProviderName; Version=$_.DriverVersion; Class=$_.DeviceClass; Hwid=$_.HardWareID } }
        ConvertTo-Json -InputObject @($d) -Compress
        """;

    public async Task ScanAsync(ScanContext ctx, CancellationToken ct)
    {
        if (await ctx.PowerShellAsync(Script, ct) is { } json) ctx.Items.AddRange(Parse(json));
        else ctx.Warnings.Add("Hardware drivers could not be listed.");
    }

    public static IEnumerable<AppItem> Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        using var doc = JsonDocument.Parse(json);
        static string S(JsonElement e, string n) => e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()! : "";
        return doc.RootElement.EnumerateArray().Select(e => (Inf: S(e, "Inf"), Device: S(e, "Device"), Provider: S(e, "Provider"), Version: S(e, "Version"), Class: S(e, "Class"), Hw: S(e, "Hwid")))
            .Where(d => d.Inf.Length > 0).GroupBy(d => d.Inf.ToLowerInvariant()).Select(g =>
            {
                var f = g.First();
                return new AppItem
                {
                    Id = "driver-" + Text.Slug($"{f.Provider}-{f.Device}-{f.Version}"), Name = f.Device.Length > 0 ? f.Device : $"{f.Provider} driver", Publisher = f.Provider, Version = f.Version,
                    Category = ItemCategory.DriversAndHardware, Method = InstallMethod.Driver, Sources = ["Windows driver store"], RequiresSpecialHandling = true,
                    Compatibility = Compatibility.ManualRestore, CompatibilityReason = "The driver package can be saved (needs administrator rights) and is only installed on a PC with the same device.",
                    Details = { ["Inf"] = f.Inf, ["DeviceClass"] = f.Class, ["HardwareIds"] = string.Join('|', g.Select(d => d.Hw).Where(h => h.Length > 0).Distinct()) }
                };
            }).ToList();
    }
}

/// <summary>Optional Windows features that are switched on, and a short list of documented personal preferences.</summary>
public sealed class WindowsScanner : IScanner
{
    public string Name => "Windows features and personal folders";
    /// <summary>Features people switch on deliberately. Everything else is left to the new Windows installation.</summary>
    public static readonly string[] Features =
    [
        "Microsoft-Windows-Subsystem-Linux", "VirtualMachinePlatform", "HypervisorPlatform", "Microsoft-Hyper-V-All", "Microsoft-Hyper-V", "Containers", "Containers-DisposableClientVM",
        "NetFx3", "IIS-WebServerRole", "IIS-WebServer", "IIS-ManagementConsole", "IIS-ASPNET45", "TelnetClient", "TFTP", "ServicesForNFS-ClientOnly", "ClientForNFS-Infrastructure", "DirectPlay", "LegacyComponents"
    ];

    /// <summary>Per-user values with documented meaning. No registry snapshots are taken.</summary>
    public static readonly (string Key, string Value, string Label)[] Preferences =
    [
        (@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "HideFileExt", "Show or hide file extensions"),
        (@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "Hidden", "Show or hide hidden files"),
        (@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "LaunchTo", "Explorer start folder"),
        (@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarAl", "Taskbar alignment"),
        (@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowTaskViewButton", "Task view button"),
        (@"HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", "Light or dark apps"),
        (@"HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "SystemUsesLightTheme", "Light or dark taskbar and Start"),
        (@"HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", "Transparency effects"),
        (@"HKCU\Control Panel\Mouse", "MouseSensitivity", "Mouse speed"),
        (@"HKCU\Control Panel\Keyboard", "KeyboardDelay", "Keyboard repeat delay"),
        (@"HKCU\Control Panel\Keyboard", "KeyboardSpeed", "Keyboard repeat rate")
    ];

    public async Task ScanAsync(ScanContext ctx, CancellationToken ct)
    {
        var output = await ctx.PowerShellAsync("(Get-CimInstance Win32_OptionalFeature -Filter 'InstallState=1').Name -join \"`n\"", ct);
        var on = (output ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Intersect(Features, StringComparer.OrdinalIgnoreCase).ToList();
        if (on.Count > 0)
            ctx.Items.Add(new AppItem
            {
                Id = "windows-features", Name = "Optional Windows features", Publisher = "Microsoft", Category = ItemCategory.WindowsComponents, Method = InstallMethod.BuiltIn, Sources = ["Windows"],
                Compatibility = Compatibility.PackageManagerReinstall, CompatibilityReason = "Windows can switch these features on again. Needs administrator rights and usually a restart.",
                PackageLists = [new() { Kind = "windows-feature", Label = "Features", Items = on.Select(f => new PackageEntry(f)).ToList() }]
            });
        var prefs = Preferences.Where(p => ctx.Registry.Values(RegPath.Parse(p.Key)).ContainsKey(p.Value)).ToList();
        if (prefs.Count > 0)
            ctx.Items.Add(new AppItem
            {
                Id = "windows-preferences", Name = "Windows personal preferences", Publisher = "Microsoft", Category = ItemCategory.SystemConfigurations, Method = InstallMethod.BuiltIn, Sources = ["Windows"],
                Compatibility = Compatibility.DataOnly, CompatibilityReason = "A short list of documented settings is saved. The registry is not copied.",
                RegistrySettings = prefs.Select(p => p.Key + "|" + p.Value).ToList(), Notes = [string.Join(", ", prefs.Select(p => p.Label)) + "."]
            });
        var fonts = @"%LOCALAPPDATA%\Microsoft\Windows\Fonts";
        if (Directory.Exists(ctx.Paths.Expand(fonts)) && Directory.EnumerateFiles(ctx.Paths.Expand(fonts)).Any())
            ctx.Items.Add(new AppItem
            {
                Id = "user-fonts", Name = "Fonts you installed", Category = ItemCategory.SystemConfigurations, Method = InstallMethod.BuiltIn, Sources = ["Windows"], Compatibility = Compatibility.DataOnly,
                CompatibilityReason = "Font files and their registration for your account are saved.", RegistrySettings = [@"HKCU\Software\Microsoft\Windows NT\CurrentVersion\Fonts"],
                Data = [new() { Id = "fonts", Label = "Font files", Kind = DataKind.UserData, Roots = [new() { Path = fonts }] }]
            });
        foreach (var (token, label) in new[] { ("DOCUMENTS", "Documents"), ("DESKTOP", "Desktop"), ("PICTURES", "Pictures"), ("MUSIC", "Music"), ("VIDEOS", "Videos"), ("DOWNLOADS", "Downloads"), ("SAVEDGAMES", "Saved Games") })
        {
            if (ctx.Paths[token] is not { } dir || !Directory.Exists(dir)) continue;
            ctx.Items.Add(new AppItem
            {
                Id = "folder-" + token.ToLowerInvariant(), Name = label, Category = ItemCategory.UserData, InstallLocation = dir, Method = InstallMethod.BuiltIn, Sources = ["Personal folders"],
                Compatibility = Compatibility.DataOnly, CompatibilityReason = "Your files are copied back to the same folder.",
                Data = [new() { Id = "files", Label = "All files in " + label, Kind = DataKind.UserData, SelectedByDefault = token is not ("DOWNLOADS" or "VIDEOS"), Roots = [new() { Path = $"%{token}%", Exclude = ["ReInstallX_Backup"] }] }]
            });
        }
    }
}
