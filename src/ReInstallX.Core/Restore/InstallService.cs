using System.Text;
using System.Text.RegularExpressions;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Backup;
using ReInstallX.Core.Handlers;
using ReInstallX.Core.Model;
using ReInstallX.Core.Scanning;
using ReInstallX.Core.Scanning.Development;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Restore;

public sealed record StepResult(StepState State, string Message);

/// <summary>What is installed right now. Refreshed after every installation.</summary>
public sealed class InstalledSoftware(Platform platform)
{
    public List<AppItem> Items { get; private set; } = [];

    public async Task RefreshAsync(CancellationToken ct)
    {
        var ctx = new ScanContext(platform, new() { MeasureSizes = false });
        IScanner[] quick = [new EnvironmentScanner(), new RegistryScanner(), new ScoopScanner(), new ChocolateyScanner(), new JavaScanner(), new RuntimeOnlyPython(), new NodeScanner(), new DotNetScanner()];
        foreach (var s in quick)
            try { await s.ScanAsync(ctx, ct); } catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        Items = ctx.Items;
    }

    /// <summary>The full Python scan also searches for projects, which is not needed here.</summary>
    private sealed class RuntimeOnlyPython : IScanner
    {
        public string Name => "Python";
        public Task ScanAsync(ScanContext ctx, CancellationToken ct) => new PythonScanner { RuntimesOnly = true }.ScanAsync(ctx, ct);
    }

    public AppItem? Find(AppItem wanted, HandlerCatalog handlers)
    {
        if (wanted.Runtime is { } r && r.Family.Length > 0)
        {
            var same = Items.Where(i => i.Runtime?.Family == r.Family).ToList();
            if (r.Vendor == "nvm") return same.FirstOrDefault(i => i.Version == wanted.Version);
            // A JRE does not replace a JDK.
            if (r.Family == "java" && wanted.Details.GetValueOrDefault("Compiler (javac)") == "Available") same = same.Where(i => i.Details.GetValueOrDefault("Compiler (javac)") == "Available").ToList();
            return same.FirstOrDefault(i => i.Runtime!.Major == r.Major && i.Runtime.Vendor == r.Vendor) ?? (r.Family == "java" ? null : same.FirstOrDefault(i => i.Runtime!.Major == r.Major && IsConda(i) == IsConda(wanted)));
        }
        if (handlers.Get(wanted.HandlerId) is { } h)
        {
            if (Items.FirstOrDefault(h.Matches) is { } m) return m;
            if (h.Verify.Select(platform.Paths.Expand).FirstOrDefault(File.Exists) is { } exe) return new() { Name = wanted.Name, ExecutablePath = exe, InstallLocation = Path.GetDirectoryName(exe) };
        }
        var name = Text.NormalizeName(wanted.Name);
        return Items.FirstOrDefault(i => i.Runtime is null && (Text.NormalizeName(i.Name) == name || wanted.Packages.Any(p => i.Packages.Any(x => x.Manager == p.Manager && x.Id.Equals(p.Id, StringComparison.OrdinalIgnoreCase)))));
    }

    private static bool IsConda(AppItem i) => i.Runtime?.Vendor is "Anaconda" or "Miniconda" or "Miniforge";
}

/// <summary>winget's documented exit codes, and the one way it is started for installations and downloads.</summary>
public static class Winget
{
    private const int InternalError = unchecked((int)0x8A150001), DownloadFailed = unchecked((int)0x8A150008), SourceDataMissing = unchecked((int)0x8A15000F);
    public static TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(8);

    /// <summary>Runs winget, trying again after errors that usually pass by themselves.</summary>
    public static async Task<ProcessResult> RunAsync(IProcessRunner run, ProcessRequest request, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var r = await run.RunAsync(request, ct);
            if (attempt == 3 || r.ExitCode is not (InternalError or DownloadFailed or SourceDataMissing or InstallInProgress)) return r;
            await Task.Delay(RetryDelay * attempt, ct);
        }
    }

    public const int NoApplicationsFound = unchecked((int)0x8A150014), NoManifest = unchecked((int)0x8A150017), NoApplicableInstaller = unchecked((int)0x8A150010),
        UpdateNotApplicable = unchecked((int)0x8A15002B), AlreadyInstalled = unchecked((int)0x8A150061), HashMismatch = unchecked((int)0x8A150011), ProhibitsElevation = unchecked((int)0x8A150056),
        InUse = unchecked((int)0x8A150101), InstallInProgress = unchecked((int)0x8A150102), FileInUse = unchecked((int)0x8A150103), DiskFull = unchecked((int)0x8A150105), NoNetwork = unchecked((int)0x8A150107),
        RebootToFinish = unchecked((int)0x8A150109), RebootForInstall = unchecked((int)0x8A15010A), RebootInitiated = unchecked((int)0x8A15010B), Cancelled = unchecked((int)0x8A15010C),
        AlreadyInstalled2 = unchecked((int)0x8A15010D), Downgrade = unchecked((int)0x8A15010E), BlockedByPolicy = unchecked((int)0x8A15010F), BlockedByPolicy2 = unchecked((int)0x8A15003A), PackageInUseByApp = unchecked((int)0x8A150111);
}

public sealed partial class InstallService(Platform platform, HandlerCatalog handlers, BackupStore store, InstalledSoftware installed, IRestoreInteraction ask, RestoreOptions options, Action<string> output)
{
    public async Task<StepResult> InstallAsync(ManifestItem item, CancellationToken ct)
    {
        var app = item.App;
        if (app.Method == InstallMethod.Driver) return await Driver(item, ct);
        if (app.Id == "windows-features") return await Features(app, ct);
        if (app.HandlerId == "wsl" && app.Details.TryGetValue("Distribution", out var distro)) return await Wsl(item, distro, ct);

        if (installed.Find(app, handlers) is { } have)
        {
            var newer = have.Version is not null && app.Version is not null ? Text.CompareVersions(have.Version, app.Version) : 0;
            return new(StepState.AlreadyPresent, newer == 0 ? "Already installed." : $"Already installed (version {have.Version}; your backup had {app.Version}). It was left unchanged.");
        }

        var installer = item.Artifacts.FirstOrDefault(a => a.Kind == "installer");
        StepResult result;
        if (installer is not null && (options.PreferSavedInstallers || app.Packages.Count == 0)) result = await RunInstaller(app, installer, ct);
        else result = await FromPackageManager(app, ct);
        if (result.State == StepState.Failed && installer is not null && !options.PreferSavedInstallers && app.Packages.Count > 0)
        {
            output("Trying the installer saved in the backup.");
            result = await RunInstaller(app, installer, ct);
        }
        if (result.State != StepState.Done) return result;
        await installed.RefreshAsync(ct);
        return await VerifyAsync(app, result.Message, ct);
    }

    /// <summary>Checks that the program really arrived. An exit code of zero alone is not accepted as success.</summary>
    public async Task<StepResult> VerifyAsync(AppItem app, string message, CancellationToken ct)
    {
        var h = handlers.Get(app.HandlerId);
        var found = installed.Find(app, handlers);
        var exe = h?.Verify.Select(platform.Paths.Expand).FirstOrDefault(File.Exists) ?? (found?.ExecutablePath is { } e && File.Exists(e) ? e : null) ?? (app.ExecutablePath is { } old && File.Exists(platform.Paths.Expand(old)) ? platform.Paths.Expand(old) : null);
        if (exe is null && found is null)
        {
            // Store apps and command-line packages are not listed among the installed programs.
            if (app.Package("winget") is { } p && platform.Processes.Which("winget") is { } w && (await platform.Processes.RunAsync(new() { File = w, Args = ["list", "--id", p.Id, "--exact", "--accept-source-agreements", "--disable-interactivity"] }, ct)).Ok) return new(StepState.Done, message + " winget confirms that it is installed.");
            return new(StepState.Failed, "The installer finished, but the program could not be found afterwards.");
        }
        if (exe is not null && h?.VersionCommand.Count > 0)
        {
            var r = await platform.Processes.RunAsync(new() { File = exe, Args = h.VersionCommand, Timeout = TimeSpan.FromSeconds(30) }, ct);
            if (!r.Ok) return new(StepState.Failed, $"Installed, but {Path.GetFileName(exe)} does not start (code {r.ExitCode}).");
            return new(StepState.Done, $"{message} It starts correctly.");
        }
        return new(StepState.Done, exe is null ? message + " Windows lists it as installed." : $"{message} Its program file is in place.");
    }

    private async Task<StepResult> FromPackageManager(AppItem app, CancellationToken ct)
    {
        foreach (var manager in new[] { "nvm", "steam", "epic", "unityhub" })
            if (app.Package(manager) is { } p) return manager switch { "nvm" => await Nvm(app, p, ct), "steam" => await Launch($"steam://install/{p.Id}", "steam", app, "Steam", p.Id.All(char.IsAsciiDigit), ct), "epic" => await Launch($"com.epicgames.launcher://apps/{p.Id}?action=install", "epic-games", app, "the Epic Games Launcher", WingetScanner.PackageId().IsMatch(p.Id), ct), _ => new(StepState.NeedsAction, $"Open Unity Hub, choose Installs, and add version {app.Version}.") };
        // Use the manager the program came from; winget is the common ground otherwise.
        if (app.Method == InstallMethod.Scoop && app.Package("scoop") is { } s) return await Scoop(app, s, ct);
        if (app.Package("winget") is { } w) return await WingetInstall(app, w, ct);
        if (app.Package("msstore") is { } m) return await WingetInstall(app, m, ct);
        if (app.Package("chocolatey") is { } c) return await Chocolatey(app, c, ct);
        if (app.Package("scoop") is { } s2) return await Scoop(app, s2, ct);
        return new(StepState.NeedsAction, $"Install {app.Name} {app.Version} yourself{(app.Publisher is null ? "" : $" from {app.Publisher}'s website")}. {app.CompatibilityReason}");
    }

    private async Task<StepResult> WingetInstall(AppItem app, PackageRef p, CancellationToken ct)
    {
        if (!WingetScanner.PackageId().IsMatch(p.Id)) return new(StepState.Failed, "The package name in the backup is not valid.");
        var winget = platform.Processes.Which("winget");
        if (winget is null)
        {
            // On a brand-new Windows account the preinstalled App Installer may not be registered yet.
            await PowerShell("Add-AppxPackage -RegisterByFamilyName -MainPackage Microsoft.DesktopAppInstaller_8wekyb3d8bbwe", ct);
            winget = platform.Processes.Which("winget");
        }
        if (winget is null) return new(StepState.Failed, "winget is missing. Install \"App Installer\" from the Microsoft Store, then press Retry.");
        var handler = handlers.Get(app.HandlerId);
        List<string> common = ["--id", p.Id, "--exact", "--source", p.Manager, "--accept-source-agreements", "--disable-interactivity"];
        string? version = null;
        if (p.Manager == "winget" && p.Version is { Length: > 0 } want && want != "Unknown" && handler?.IgnoreVersion != true)
        {
            var list = await Winget.RunAsync(platform.Processes, new() { File = winget, Args = ["show", .. common, "--versions"], Encoding = Encoding.UTF8 }, ct);
            if (!list.Ok) return new(StepState.Failed, Explain(list, app));
            var versions = Versions(list.Output);
            version = versions.FirstOrDefault(v => v == want) ?? versions.FirstOrDefault(v => Text.CompareVersions(v, want) == 0);
            if (version is null && versions.Count > 0 && !await ask.InstallOtherVersionAsync(app.Name, want, versions[0])) return new(StepState.Skipped, $"Version {want} is no longer available and you chose not to install {versions[0]}.");
        }
        List<string> args = ["install", .. common, "--accept-package-agreements", "--silent"];
        if (version is not null) args.AddRange(["--version", version]);
        var vs = app.PackageLists.FirstOrDefault(l => l.Kind == "vs-components");
        if (vs is not null)
        {
            args.Remove("--silent");
            args.AddRange(["--override", "--passive --wait --norestart " + string.Join(' ', vs.Items.Where(i => PackageCommands.PackageName().IsMatch(i.Name)).Select(i => "--add " + i.Name))]);
        }
        var r = await Winget.RunAsync(platform.Processes, new() { File = winget, Args = args, Timeout = TimeSpan.FromMinutes(vs is null ? 45 : 180), OnOutput = output, Encoding = Encoding.UTF8 }, ct);
        var label = $"Installed {(version is null ? "the current version" : "version " + version)} with {Analyzer.Label(p.Manager)}.";
        return r.ExitCode switch
        {
            0 => new(StepState.Done, label),
            Winget.RebootToFinish or Winget.RebootInitiated => new(StepState.Done, label + " Restart Windows to finish."),
            Winget.AlreadyInstalled or Winget.AlreadyInstalled2 or Winget.UpdateNotApplicable or Winget.Downgrade => new(StepState.AlreadyPresent, "Already installed."),
            _ => new(StepState.Failed, Explain(r, app))
        };
    }

    /// <summary>The version list is one version per line below a dashed line, newest first.</summary>
    public static List<string> Versions(string output)
    {
        var lines = output.Split('\n').Select(l => l[(l.TrimEnd('\r').LastIndexOf('\r') + 1)..].Trim()).ToList();
        var rule = lines.FindIndex(l => l.Length > 3 && l.All(c => c == '-'));
        return rule < 0 ? [] : lines.Skip(rule + 1).Where(l => PackageCommands.VersionText().IsMatch(l) || l.Length > 0 && char.IsDigit(l[0])).ToList();
    }

    private static string Explain(ProcessResult r, AppItem app) => r.ExitCode switch
    {
        Winget.NoApplicationsFound or Winget.NoManifest => $"The package is no longer offered. Get {app.Name} from its publisher.",
        Winget.NoApplicableInstaller => "There is no installer for this version of Windows.",
        Winget.HashMismatch => "The download did not match its published checksum, so it was not run. Try again later.",
        Winget.ProhibitsElevation => "This installer refuses to run as administrator. Start ReInstallX normally and press Retry.",
        Winget.InUse or Winget.FileInUse or Winget.PackageInUseByApp => "The program is running. Close it and press Retry.",
        Winget.InstallInProgress => "Another installation is running. Wait for it to finish and press Retry.",
        Winget.DiskFull => "There is not enough disk space.",
        Winget.NoNetwork => "There is no internet connection.",
        Winget.RebootForInstall => "Windows has to be restarted first. Restart, open ReInstallX again and continue.",
        Winget.Cancelled => "The installation was cancelled.",
        Winget.BlockedByPolicy or Winget.BlockedByPolicy2 => "Your organisation's policy blocks this installation.",
        _ => $"winget ended with code 0x{r.ExitCode:X8}. {PackageCommands.Last(r)}"
    };

    private async Task<StepResult> RunInstaller(AppItem app, Artifact a, CancellationToken ct)
    {
        BackupVerifier.CheckArtifact(store, a);
        // Run from this PC, so removing the drive cannot break an installation half-way.
        var dir = Path.Combine(Path.GetTempPath(), "ReInstallX-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, Path.GetFileName(a.Path));
            File.Copy(store.Full(a.Path), file);
            var sig = platform.Signatures.Verify(file);
            if (sig.State == SignatureState.Invalid) return new(StepState.Failed, "The saved installer has an invalid digital signature, so it was not run.");
            if (sig.State == SignatureState.Unsigned && !await ask.RunUnsignedInstallerAsync(app.Name, Path.GetFileName(file))) return new(StepState.Skipped, "You chose not to run the unsigned installer.");
            // The switches are derived from the installer itself, not read from the backup.
            var type = InstallerInspector.Detect(file);
            var silent = InstallerInspector.SilentArguments(type) ?? handlers.Get(app.HandlerId)?.SilentArgs;
            var version = a.Info.GetValueOrDefault("Version");
            if (type == "msix")
            {
                var m = await PowerShell($"Add-AppxPackage -Path '{file.Replace("'", "''")}' -ErrorAction Stop", ct);
                return m.Ok ? new(StepState.Done, $"Installed version {version} from the backup.") : new(StepState.Failed, PackageCommands.Last(m));
            }
            if (silent is null) output("This installer has no known silent mode. Please follow its window.");
            var msi = type == "msi";
            var r = await platform.Processes.RunAsync(new()
            {
                File = msi ? Path.Combine(platform.Paths.Windows, "System32", "msiexec.exe") : file, RawArgs = msi ? $"/i \"{file}\" {silent}" : silent ?? "", UseShell = true, Timeout = TimeSpan.FromHours(1), WorkingDirectory = dir
            }, ct);
            return r.ExitCode switch
            {
                0 => new(StepState.Done, $"Installed version {version} from the backup."),
                3010 or 1641 => new(StepState.Done, $"Installed version {version} from the backup. Restart Windows to finish."),
                1638 => new(StepState.AlreadyPresent, "Another version is already installed."),
                1223 or 1602 => new(StepState.Failed, "The installation was cancelled or administrator permission was declined."),
                1618 => new(StepState.Failed, "Another installation is running. Wait for it to finish and press Retry."),
                _ => new(StepState.Failed, $"The installer ended with code {r.ExitCode}. {r.Error}".Trim())
            };
        }
        finally { try { Directory.Delete(dir, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    private async Task<StepResult> Chocolatey(AppItem app, PackageRef p, CancellationToken ct)
    {
        var choco = Path.Combine(platform.Paths.ProgramData, "chocolatey", "bin", "choco.exe");
        if (!File.Exists(choco))
        {
            if (!await ask.InstallPackageManagerAsync("Chocolatey", "the winget package Chocolatey.Chocolatey")) return new(StepState.Skipped, "Chocolatey is not installed.");
            var r = await WingetInstall(new() { Name = "Chocolatey" }, new("winget", "Chocolatey.Chocolatey"), ct);
            if (r.State == StepState.Failed) return new(StepState.Failed, "Chocolatey could not be installed: " + r.Message);
        }
        var e = await platform.Elevated.RunAsync(new() { ChocolateyPackages = [p] }, ct);
        if (e.Failed.Count > 0 && p.Version is not null && await ask.InstallOtherVersionAsync(app.Name, p.Version, "the current version")) e = await platform.Elevated.RunAsync(new() { ChocolateyPackages = [p with { Version = null }] }, ct);
        return From(e, "Installed with Chocolatey.");
    }

    private async Task<StepResult> Scoop(AppItem app, PackageRef p, CancellationToken ct)
    {
        if (!WingetScanner.PackageId().IsMatch(p.Id) || p.Source is not null && !WingetScanner.PackageId().IsMatch(p.Source)) return new(StepState.Failed, "The package name in the backup is not valid.");
        string? Find() => platform.Processes.Which("scoop") ?? (File.Exists(Path.Combine(platform.Paths.UserProfile, "scoop", "shims", "scoop.cmd")) ? Path.Combine(platform.Paths.UserProfile, "scoop", "shims", "scoop.cmd") : null);
        if (Find() is null)
        {
            if (!await ask.InstallPackageManagerAsync("Scoop", "the official installer at https://get.scoop.sh")) return new(StepState.Skipped, "Scoop is not installed.");
            await PowerShell("[Net.ServicePointManager]::SecurityProtocol='Tls12'; Invoke-RestMethod -Uri https://get.scoop.sh | Invoke-Expression", ct);
        }
        if (Find() is not { } scoop) return new(StepState.Failed, "Scoop could not be installed.");
        Task<ProcessResult> Run(params string[] a) => platform.Processes.RunAsync(new() { File = scoop, Args = a, Timeout = TimeSpan.FromMinutes(30), OnOutput = output }, ct);
        var bucket = p.Source ?? "main";
        if (bucket is "extras" or "versions" or "java" or "games" or "nerd-fonts" or "nirsoft" or "sysinternals" or "php" or "nonportable")
        {
            // Buckets other than "main" are Git repositories.
            if (platform.Processes.Which("git") is null) await Run("install", "git");
            await Run("bucket", "add", bucket);
        }
        else if (bucket != "main") return new(StepState.NeedsAction, $"This app comes from the custom Scoop bucket \"{bucket}\". Add that bucket, then run: scoop install {bucket}/{p.Id}");
        // Scoop reports many failures with exit code 0, so look for the result on disk.
        bool There() => Directory.Exists(Path.Combine(platform.Paths.UserProfile, "scoop", "apps", p.Id, "current"));
        var last = await Run("install", $"{bucket}/{p.Id}" + (p.Version is not null && PackageCommands.VersionText().IsMatch(p.Version) ? "@" + p.Version : ""));
        if (There()) return new(StepState.Done, $"Installed version {p.Version} with Scoop.");
        if (p.Version is not null && await ask.InstallOtherVersionAsync(app.Name, p.Version, "the current version")) last = await Run("install", $"{bucket}/{p.Id}");
        return There() ? new(StepState.Done, "Installed the current version with Scoop.") : new(StepState.Failed, PackageCommands.Last(last));
    }

    private async Task<StepResult> Nvm(AppItem app, PackageRef p, CancellationToken ct)
    {
        if (!PackageCommands.VersionText().IsMatch(p.Id)) return new(StepState.Failed, "The version in the backup is not valid.");
        // nvm-windows has moved its default folder between releases; ask the registry rather than assume.
        var env = platform.Environment.Read(EnvScope.User).Concat(platform.Environment.Read(EnvScope.Machine)).Where(v => v.Name is "NVM_HOME" or "NVM_SYMLINK").GroupBy(v => v.Name).ToDictionary(g => g.Key, g => platform.Paths.Expand(g.First().Value));
        var nvm = env.TryGetValue("NVM_HOME", out var home) && File.Exists(Path.Combine(home, "nvm.exe")) ? Path.Combine(home, "nvm.exe") : platform.Processes.Which("nvm");
        if (nvm is null) return new(StepState.Failed, "NVM for Windows is not installed. Restore it first, then press Retry.");
        var r = await platform.Processes.RunAsync(new() { File = nvm, Args = ["install", p.Id], Timeout = TimeSpan.FromMinutes(20), OnOutput = output, Environment = env }, ct);
        if (app.Runtime?.IsDefault == true) await platform.Processes.RunAsync(new() { File = nvm, Args = ["use", p.Id], Environment = env }, ct);
        return r.Ok ? new(StepState.Done, $"Installed Node.js {p.Id} with nvm.") : new(StepState.Failed, PackageCommands.Last(r));
    }

    private async Task<StepResult> Launch(string uri, string launcher, AppItem app, string name, bool valid, CancellationToken ct)
    {
        if (!valid) return new(StepState.Failed, "The game's identifier in the backup is not valid.");
        if (installed.Find(new() { Name = name, HandlerId = launcher }, handlers) is null) return new(StepState.NeedsAction, $"Install and sign in to {name}, then press Retry.");
        await platform.Processes.RunAsync(new() { File = uri, UseShell = true, Timeout = TimeSpan.FromSeconds(10) }, ct).ContinueWith(_ => { }, ct, TaskContinuationOptions.None, TaskScheduler.Default);
        return new(StepState.NeedsAction, $"{name} was asked to download {app.Name}. Sign in and confirm there.");
    }

    private async Task<StepResult> Driver(ManifestItem item, CancellationToken ct)
    {
        var ids = item.App.Details.GetValueOrDefault("HardwareIds", "").Split('|', StringSplitOptions.RemoveEmptyEntries);
        if (item.Artifacts.Count == 0) return new(StepState.NeedsAction, "The driver files were not saved. Get the current driver from the manufacturer or Windows Update.");
        if (!ids.Any(platform.System.HardwareIds().Contains)) return new(StepState.Skipped, "This PC does not have the device, so the driver was not installed.");
        foreach (var a in item.Artifacts) BackupVerifier.CheckArtifact(store, a);
        var inf = item.Artifacts.FirstOrDefault(a => a.Path.EndsWith(".inf", StringComparison.OrdinalIgnoreCase));
        if (inf is null) return new(StepState.Failed, "The driver package has no setup information file.");
        // Windows itself checks the driver's signature and whether it suits this version of Windows.
        return From(await platform.Elevated.RunAsync(new() { AddDriverInfs = [store.Full(inf.Path)] }, ct), "Driver installed.");
    }

    private async Task<StepResult> Features(AppItem app, CancellationToken ct)
    {
        var names = app.PackageLists.SelectMany(l => l.Items).Select(i => i.Name).ToList();
        var r = await PowerShell("(Get-CimInstance Win32_OptionalFeature -Filter 'InstallState=2').Name -join \"`n\"", ct);
        var off = r.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var todo = names.Where(off.Contains).ToList();
        if (todo.Count == 0) return new(StepState.AlreadyPresent, "All features that exist on this edition of Windows are already on.");
        var e = await platform.Elevated.RunAsync(new() { EnableFeatures = todo }, ct);
        return From(e, $"Switched on: {string.Join(", ", todo)}." + (e.RebootRequired ? " Restart Windows to finish." : ""));
    }

    private async Task<StepResult> Wsl(ManifestItem item, string distro, CancellationToken ct)
    {
        if (item.Artifacts.FirstOrDefault(a => a.Kind == "wsl") is not { } a) return new(StepState.NeedsAction, "The Linux system was not exported. Install it again from the Microsoft Store.");
        if (!DistroName().IsMatch(distro)) return new(StepState.Failed, "The name of the Linux system in the backup is not valid.");
        var lxss = new RegPath(RegHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Lxss");
        if (platform.Registry.SubKeys(lxss).Any(k => distro.Equals(platform.Registry.GetString(lxss.Sub(k), "DistributionName"), StringComparison.OrdinalIgnoreCase))) return new(StepState.AlreadyPresent, "A Linux system with this name already exists. It was left unchanged.");
        if (platform.Processes.Which("wsl") is not { } wsl) return new(StepState.Failed, "WSL is not available. Switch on the Windows feature first, restart, then press Retry.");
        BackupVerifier.CheckArtifact(store, a);
        var tar = a.Encrypted ? Path.Combine(Path.GetTempPath(), $"reinstallx-{Guid.NewGuid():N}.tar") : store.Full(a.Path);
        try
        {
            if (a.Encrypted) { using var s = store.OpenRead(store.Full(a.Path), true); using var d = File.Create(tar); await s.CopyToAsync(d, ct); }
            var target = Path.Combine(platform.Paths.LocalAppData, "WSL", distro);
            Directory.CreateDirectory(target);
            var r = await platform.Processes.RunAsync(new() { File = wsl, Args = ["--import", distro, target, tar], Timeout = TimeSpan.FromHours(3), Encoding = Encoding.Unicode, OnOutput = output }, ct);
            return r.Ok ? new(StepState.Done, "Linux system imported. It signs in as root until you set a default user in /etc/wsl.conf.") : new(StepState.Failed, "WSL could not import the system. If WSL was only just switched on, restart Windows and press Retry. " + PackageCommands.Last(r));
        }
        finally { if (a.Encrypted) File.Delete(tar); }
    }

    private static StepResult From(ElevatedResult e, string ok) =>
        e.Declined ? new(StepState.Failed, "Administrator permission was declined. Press Retry to be asked again.") : e.Failed.Count > 0 ? new(StepState.Failed, string.Join(" ", e.Failed.Select(f => $"{f.Key[(f.Key.IndexOf(':') + 1)..]}: {f.Value}"))) : new(StepState.Done, ok);

    private Task<ProcessResult> PowerShell(string script, CancellationToken ct) => platform.Processes.RunAsync(new()
    {
        File = platform.Processes.Which("powershell") ?? "powershell.exe", Timeout = TimeSpan.FromMinutes(10), OnOutput = output,
        Args = ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes("$ProgressPreference='SilentlyContinue';" + script))]
    }, ct);

    [GeneratedRegex(@"^[\w][\w.\-]*$")] private static partial Regex DistroName();
}
