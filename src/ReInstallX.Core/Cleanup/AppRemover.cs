using System.Text;
using System.Text.RegularExpressions;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Model;
using ReInstallX.Core.Restore;
using ReInstallX.Core.Scanning;

namespace ReInstallX.Core.Cleanup;

/// <summary>Removes applications with their own uninstaller. Folders are never simply deleted, and settings are left in place.</summary>
public sealed partial class AppRemover(Platform platform)
{
    /// <summary>Many uninstallers hand over to a copy of themselves and return at once, so the result is watched for.</summary>
    public TimeSpan WaitForSilent { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan WaitForUser { get; init; } = TimeSpan.FromMinutes(5);

    public async Task<StepResult> RemoveAsync(AppItem a, CancellationToken ct = default)
    {
        if (!AppUsage.CanRemove(a)) return new(StepState.Failed, "ReInstallX does not remove this kind of program.");
        if (new AppUsage(platform).IsRunning(a)) return new(StepState.Skipped, "It is running now, so it was left alone.");
        return a.Method switch { InstallMethod.Msix => await Store(a, ct), InstallMethod.Steam => await Steam(a, ct), _ => await Program(a, ct) };
    }

    private async Task<StepResult> Program(AppItem a, CancellationToken ct)
    {
        // The registry is read again: the scan may be old, and only what is registered now may be started.
        var key = Key(a.RegistryKey!);
        var v = platform.Registry.Values(key);
        if (v.GetString("DisplayName") is not { } name) return new(StepState.AlreadyPresent, "It was already removed.");
        if (name != a.Name) return new(StepState.Failed, "The installed program has changed since the scan. Scan again.");
        ProcessRequest request;
        var silent = true;
        if (a.Method == InstallMethod.Msi)
        {
            if (!Guid.TryParse(a.ProductCode, out var code)) return new(StepState.Failed, "Its uninstaller could not be identified. Remove it in Windows Settings.");
            request = Start(Path.Combine(platform.Paths.Windows, "System32", "msiexec.exe"), $"/x {code:B} /passive /norestart");
        }
        else
        {
            var quiet = v.GetString("QuietUninstallString");
            silent = quiet is not null;
            var command = quiet ?? v.GetString("UninstallString") ?? "";
            if (command.TrimStart('"').StartsWith('%')) command = platform.Paths.Expand(command.Replace("\"%", "%"));
            if (Command().Match(command) is not { Success: true } m) return new(StepState.Failed, "Its uninstaller could not be identified. Remove it in Windows Settings.");
            request = Start(m.Groups[1].Value, m.Groups[2].Value.Trim());
        }
        ProcessResult r;
        try { r = await platform.Processes.RunAsync(request, ct); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException) { return new(StepState.Failed, "Its uninstaller could not be started: " + e.Message); }
        if (r.ExitCode is 1223 or 1602) return new(StepState.Skipped, "You cancelled it.");
        var until = DateTime.UtcNow + (silent ? WaitForSilent : WaitForUser);
        while (platform.Registry.GetString(key, "DisplayName") is not null)
        {
            if (DateTime.UtcNow >= until || a.Method == InstallMethod.Msi && r.ExitCode is not (0 or 3010 or 1641))
                return new(StepState.Failed, $"Windows still lists it as installed (code {r.ExitCode}). Finish its uninstaller if it is open, or remove it in Windows Settings.");
            await Task.Delay(500, ct);
        }
        return new(StepState.Done, "Removed." + (r.ExitCode is 3010 or 1641 ? " Restart Windows to finish." : ""));
    }

    private static ProcessRequest Start(string file, string args) => new() { File = file, RawArgs = args, UseShell = true, Timeout = TimeSpan.FromMinutes(30) };

    private async Task<StepResult> Store(AppItem a, CancellationToken ct)
    {
        var family = a.Details["PackageFamilyName"];
        if (!Family().IsMatch(family)) return new(StepState.Failed, "The package name is not valid.");
        var script = $"$ProgressPreference='SilentlyContinue';$ErrorActionPreference='Stop';Get-AppxPackage | Where-Object PackageFamilyName -eq '{family}' | Remove-AppxPackage; if (Get-AppxPackage | Where-Object PackageFamilyName -eq '{family}') {{ exit 5 }}";
        var r = await platform.Processes.RunAsync(new() { File = platform.Processes.Which("powershell") ?? "powershell.exe", Timeout = TimeSpan.FromMinutes(10), Args = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script))] }, ct);
        return r.Ok ? new(StepState.Done, "Removed. Its settings were removed with it, as Windows always does for Store apps.") : new(StepState.Failed, "Windows could not remove it. Remove it in Windows Settings.");
    }

    private async Task<StepResult> Steam(AppItem a, CancellationToken ct)
    {
        var id = a.Package("steam")!.Id;
        if (!Digits().IsMatch(id)) return new(StepState.Failed, "The game number is not valid.");
        await platform.Processes.RunAsync(new() { File = "steam://uninstall/" + id, UseShell = true }, ct);
        return new(StepState.NeedsAction, "Confirm the removal in Steam.");
    }

    private static RegPath Key(string text) => text.EndsWith(" (32-bit)") ? RegPath.Parse(text[..^9]) with { View = RegView.Reg32 } : RegPath.Parse(text);

    [GeneratedRegex(@"^\s*""?([a-z]:\\[^""]+?\.exe)""?(?:\s+(.*))?$", RegexOptions.IgnoreCase | RegexOptions.Singleline)] private static partial Regex Command();
    [GeneratedRegex(@"^[\w.\-]+_[a-z0-9]{13}$", RegexOptions.IgnoreCase)] private static partial Regex Family();
    [GeneratedRegex(@"^\d{1,12}$")] private static partial Regex Digits();
}
