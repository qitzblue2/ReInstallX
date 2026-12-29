using System.Text.RegularExpressions;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Scanning;

/// <summary>Looks for services, drivers and runtimes an application depends on, finds local installers, and decides what can be promised.</summary>
public static partial class Analyzer
{
    public static void Analyze(ScanContext ctx, IReadOnlyList<AppItem> items)
    {
        var services = ReadServices(ctx.Registry);
        var installers = FindInstallers(ctx.Paths);
        foreach (var i in items)
        {
            if (i.InstallLocation is { Length: > 3 } dir && i.Method is InstallMethod.Exe or InstallMethod.Msi)
                i.Services.AddRange(services.Where(s => KnownPaths.IsUnder(s.Path, i.InstallLocation!)).Select(s => (s.Kernel ? "driver:" : "service:") + s.Name));
            if (i.Method is InstallMethod.Exe or InstallMethod.Msi && i.Runtime is null) i.InstallerPath ??= MatchInstaller(i, installers);
            Categorize(i);
            Assess(i);
        }
    }

    private static List<(string Name, string Path, bool Kernel)> ReadServices(IRegistry reg)
    {
        var root = new RegPath(RegHive.LocalMachine, @"SYSTEM\CurrentControlSet\Services");
        var r = new List<(string, string, bool)>();
        foreach (var s in reg.SubKeys(root))
        {
            var v = reg.Values(root.Sub(s));
            if (v.GetString("ImagePath") is not { } p) continue;
            var path = p.Replace(@"\??\", "").Trim('"');
            if (path.Length > 3 && path[1] == ':') r.Add((s, path, v.GetString("Type") is "1" or "2"));
        }
        return r;
    }

    private static List<string> FindInstallers(KnownPaths paths)
    {
        var r = new List<string>();
        foreach (var d in new[] { paths["DOWNLOADS"], paths["DESKTOP"] }.OfType<string>())
            try { r.AddRange(Directory.EnumerateFiles(d).Where(f => f.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return r;
    }

    /// <summary>A file counts as this application's installer only when both its name and its version agree.</summary>
    public static string? MatchInstaller(AppItem item, IEnumerable<string> files)
    {
        var app = Text.NormalizeName(item.Name);
        if (app.Length < 4 || item.Version is null) return null;
        foreach (var f in files)
        {
            var file = Path.GetFileNameWithoutExtension(f);
            var plain = new string(file.ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c is '+').ToArray());
            if (!plain.StartsWith(app)) continue;
            var digits = new string(item.Version.Where(char.IsDigit).ToArray()).TrimEnd('0');
            if (digits.Length >= 2 && new string(plain[app.Length..].Where(char.IsDigit).ToArray()).StartsWith(digits)) return f;
            if (OperatingSystem.IsWindows() && System.Diagnostics.FileVersionInfo.GetVersionInfo(f) is { ProductVersion: { } v } && Text.CompareVersions(v, item.Version) == 0) return f;
        }
        return null;
    }

    public static void Categorize(AppItem i)
    {
        if (i.Category != ItemCategory.Applications || i.HandlerId is not null) return;
        var n = i.Name;
        if (Component().IsMatch(n)) i.Category = ItemCategory.WindowsComponents;
        else if (Hardware().IsMatch(n) || i.Services.Any(s => s.StartsWith("driver:")) && HardwareVendor().IsMatch(i.Publisher ?? "")) i.Category = ItemCategory.DriversAndHardware;
        else if (Dev().IsMatch(n)) i.Category = ItemCategory.DevelopmentTools;
        else if (Utility().IsMatch(n)) i.Category = ItemCategory.Utilities;
    }

    public static void Assess(AppItem i)
    {
        if (i.CompatibilityReason.Length > 0) return;
        void Set(Compatibility c, string why) { i.Compatibility = c; i.CompatibilityReason = why; }
        var data = i.Data.Count > 0;
        if (i.Method == InstallMethod.Portable)
        {
            if (i.Data.Any(d => d.Kind == DataKind.ProgramFiles && d.Confident)) Set(Compatibility.FullyPortable, "Runs from its own folder. The whole folder is saved and copied back.");
            else { i.RequiresSpecialHandling = true; Set(Compatibility.ManualRestore, "The folder can be copied, but ReInstallX cannot confirm that the program works without being installed."); }
        }
        else if (i.HandlerId == "wsl" && i.Details.ContainsKey("Distribution")) Set(Compatibility.FullyPortable, "Exported and imported with the official WSL commands.");
        else if (i.Method == InstallMethod.Archive && i.Data.Any(d => d.Kind == DataKind.ProgramFiles)) Set(Compatibility.FullyPortable, "Distributed as a self-contained folder, which is saved and copied back.");
        else if (i.Method == InstallMethod.Steam) Set(Compatibility.PackageManagerReinstall, "Downloaded again by Steam after you sign in. Local saves are only included if they are listed below.");
        else if (i.Method == InstallMethod.Epic) Set(Compatibility.PackageManagerReinstall, "Downloaded again by the Epic Games Launcher after you sign in.");
        else if (i.Packages.FirstOrDefault(p => p.Manager is "winget" or "msstore" or "chocolatey" or "scoop" or "nvm") is { } p)
        {
            Set(Compatibility.PackageManagerReinstall, $"Installed again with {Label(p.Manager)} ({p.Id}).");
            if (i.Services.Count > 0) i.Notes.Add("Installs Windows services or drivers. The official installer sets them up again.");
        }
        else if (i.PackageLists.Any(l => l.Kind == "android-sdk")) Set(Compatibility.PackageManagerReinstall, "SDK packages are downloaded again with Google's sdkmanager.");
        else if (i.InstallerPath is not null) Set(Compatibility.InstallerReinstall, $"Its installer was found on this PC: {Path.GetFileName(i.InstallerPath)}.");
        else if (i.Compatibility == Compatibility.DataOnly) Set(Compatibility.DataOnly, "Only settings and lists are saved.");
        else if (i.Method == InstallMethod.Msix && i.Category == ItemCategory.WindowsComponents) Set(Compatibility.Unsupported, "A Store component without its own window. Windows or its app installs it when needed.");
        else if (i.Method == InstallMethod.Msix) Set(data ? Compatibility.DataOnly : Compatibility.ManualRestore, "No package identifier was found. Install it again from the Microsoft Store" + (data ? "; its data can be saved." : "."));
        else if (i.Category == ItemCategory.DriversAndHardware) Set(Compatibility.ManualRestore, "Hardware software depends on the exact device. Get the current version from the manufacturer.");
        else if (i.Category == ItemCategory.WindowsComponents) Set(Compatibility.Unsupported, "A component that other programs or Windows install when they need it.");
        else if (data) Set(Compatibility.DataOnly, "No official installer or package was found. Settings and data can be saved, but you have to install the program yourself.");
        else { i.RequiresSpecialHandling = true; Set(Compatibility.ManualRestore, "No installer, package or data folder was found. ReInstallX keeps its name, version and publisher so you know what to install."); }
        if (i.Services.Count > 0 && i.Compatibility is Compatibility.ManualRestore or Compatibility.DataOnly)
        {
            i.RequiresSpecialHandling = true;
            i.Notes.Add($"Uses {i.Services.Count} Windows service(s) or driver(s): {string.Join(", ", i.Services.Select(s => s[(s.IndexOf(':') + 1)..]).Take(5))}. Copying its files would not make it work.");
        }
    }

    public static string Label(string manager) => manager switch { "msstore" => "the Microsoft Store", "chocolatey" => "Chocolatey", "scoop" => "Scoop", "nvm" => "NVM for Windows", "steam" => "Steam", "epic" => "Epic Games", _ => manager };

    [GeneratedRegex(@"redistributable|odbc driver|ole db driver|\bruntime\b|vulkan runtime|webview2|windows sdk|\.net framework|directx|update health|windows software development kit|^vs_|^icecap|^windows (app|desktop)|language pack|targeting pack", RegexOptions.IgnoreCase)] private static partial Regex Component();
    [GeneratedRegex(@"\bdrivers?\b|graphics driver|chipset|realtek|synaptics|geforce|radeon|nvidia|armoury|logitech|razer|corsair|bluetooth|touchpad", RegexOptions.IgnoreCase)] private static partial Regex Hardware();
    [GeneratedRegex(@"nvidia|advanced micro|amd|intel|realtek|asus|msi|gigabyte|logitech|razer|corsair|elgato|synaptics", RegexOptions.IgnoreCase)] private static partial Regex HardwareVendor();
    [GeneratedRegex(@"\b(sdk|ide|studio code|compiler|debugger|postman|insomnia|dbeaver|mysql|postgresql|mongodb|sql server|github|gitkraken|sourcetree|tortoise|wireshark|cmake|terraform|kubectl|helm|vagrant|virtualbox|jetbrains|toolbox)\b", RegexOptions.IgnoreCase)] private static partial Regex Dev();
    [GeneratedRegex(@"\b(zip|rar|archiver|cleaner|monitor|backup|utility|utilities|everything|sharex|greenshot|autohotkey|cpu-z|gpu-z|hwinfo|crystaldisk\w*|treesize|windirstat|rufus|etcher|keepass\w*|bitwarden|putty|winscp|teamviewer|anydesk|powertoys)\b", RegexOptions.IgnoreCase)] private static partial Regex Utility();
}
