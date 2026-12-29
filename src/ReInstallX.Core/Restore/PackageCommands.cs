using System.Text.RegularExpressions;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Model;
using ReInstallX.Core.Scanning;
using ReInstallX.Core.Scanning.Development;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Restore;

/// <summary>
/// Rebuilds package lists. Each kind has a fixed command here; names and versions from the backup are checked first,
/// so a tampered manifest cannot smuggle in extra arguments.
/// </summary>
public sealed partial class PackageCommands(Platform platform, Action<string> output)
{
    public sealed record Outcome(int Installed, int Total, List<string> Failed, string? Problem = null);

    public async Task<Outcome> RestoreAsync(AppItem item, PackageList list, IReadOnlyList<AppItem> installed, Func<string, string> locate, CancellationToken ct)
    {
        var items = list.Items.Where(p => PackageName().IsMatch(p.Name) && (p.Version is null || VersionText().IsMatch(p.Version))).ToList();
        var rejected = list.Items.Except(items).Select(p => p.Name + " (invalid name)").ToList();
        Outcome Missing(string tool) => new(0, list.Items.Count, [], $"{tool} was not found. Install it first, then press Retry.");
        string At(PackageEntry p, string sep) => p.Version is null ? p.Name : p.Name + sep + p.Version;

        switch (list.Kind)
        {
            case "pip":
            {
                if (Python(installed, list.Runtime) is not { } py) return Missing("Python " + list.Runtime);
                return await Requirements(py, items, rejected, ct);
            }
            case "python-venv":
            {
                if (Python(installed, list.Runtime) is not { } py) return Missing("Python " + list.Runtime);
                var dir = locate(list.Target!);
                RestoreGuard.EnsureAllowed(dir, platform.Paths);
                var exe = Path.Combine(dir, "Scripts", "python.exe");
                if (!File.Exists(exe))
                {
                    // Folders restored from the backup may hold project files, but never an old environment.
                    var r = await Run(py, ["-m", "venv", dir], ct, 10);
                    if (!r.Ok) return new(0, list.Items.Count, [], "The virtual environment could not be created: " + Last(r));
                }
                return items.Count == 0 ? new(0, 0, []) : await Requirements(exe, items, rejected, ct);
            }
            case "conda-env":
            {
                var conda = installed.Where(i => i.Runtime?.Vendor is "Anaconda" or "Miniconda" or "Miniforge").Select(i => Path.Combine(i.InstallLocation!, "Scripts", "conda.exe")).FirstOrDefault(File.Exists);
                if (conda is null) return Missing("Conda");
                if (list.Target is null || !SimpleName().IsMatch(list.Target) || list.Text is null) return new(0, items.Count, [], "The environment definition is not valid.");
                var file = Path.Combine(Path.GetTempPath(), $"reinstallx-{Guid.NewGuid():N}.yml");
                try
                {
                    await File.WriteAllTextAsync(file, list.Text, ct);
                    var r = await Run(conda, ["env", "create", "-n", list.Target, "-f", file], ct, 60);
                    return r.Ok || (r.Output + r.Error).Contains("already exists") ? new(items.Count, items.Count, []) : new(0, items.Count, [], Last(r));
                }
                finally { File.Delete(file); }
            }
            case "npm-global":
            {
                var node = installed.FirstOrDefault(i => i.Runtime?.Family == "nodejs" && i.Version == list.Runtime) ?? installed.Where(i => i.Runtime?.Family == "nodejs").OrderByDescending(i => i.Runtime!.Major == list.Runtime?.Split('.')[0]).ThenByDescending(i => i.Runtime!.IsDefault).FirstOrDefault();
                var npm = node is null ? null : Path.Combine(node.InstallLocation!, "npm.cmd");
                if (npm is null || !File.Exists(npm)) return Missing("npm");
                var env = new Dictionary<string, string> { ["PATH"] = node!.InstallLocation + ";" + System.Environment.GetEnvironmentVariable("PATH") };
                return await Each(items, rejected, p => Run(npm, ["install", "-g", At(p, "@")], ct, 10, env), ct);
            }
            case "pnpm-global": return await Tool("pnpm", p => ["add", "-g", At(p, "@")]);
            case "yarn-global": return await Tool("yarn", p => ["global", "add", At(p, "@")]);
            case "bun-global": return await Tool("bun", p => ["add", "-g", At(p, "@")]);
            case "dotnet-tool": return await Tool("dotnet", p => p.Version is null ? ["tool", "install", "--global", p.Name] : ["tool", "install", "--global", p.Name, "--version", p.Version], r => (r.Output + r.Error).Contains("already installed"));
            case "vscode-extension":
            {
                var code = platform.Processes.Which("code") ?? new[] { @"%LOCALAPPDATA%\Programs\Microsoft VS Code\bin\code.cmd", @"%PROGRAMFILES%\Microsoft VS Code\bin\code.cmd" }.Select(platform.Paths.Expand).FirstOrDefault(File.Exists);
                // The newest version is installed on purpose: extensions update themselves anyway and must match the editor.
                return code is null ? Missing("Visual Studio Code") : await Each(items, rejected, p => Run(code, ["--install-extension", p.Name, "--force"], ct, 5), ct);
            }
            case "rustup-toolchain": return await Tool("rustup", p => ["toolchain", "install", p.Name, "--no-self-update"]);
            case "cargo-crate": return await Tool("cargo", p => p.Version is null ? ["install", p.Name] : ["install", p.Name, "--version", p.Version], minutes: 45);
            case "gem": return await Tool("gem", p => p.Version is null ? ["install", p.Name, "--no-document"] : ["install", p.Name, "-v", p.Version, "--no-document"]);
            case "powershell-module":
                return await Each(items, rejected, p => Run(platform.Processes.Which("pwsh") ?? platform.Processes.Which("powershell") ?? "powershell.exe",
                    // Name and version were validated above and cannot contain quotes.
                    ["-NoProfile", "-NonInteractive", "-Command", $"Install-Module -Name '{p.Name}'{(p.Version is null ? "" : $" -RequiredVersion '{p.Version}'")} -Repository PSGallery -Scope CurrentUser -Force -AllowClobber -ErrorAction Stop"], ct, 10), ct);
            case "pacman":
            {
                var pacman = Path.Combine(platform.Paths.SystemDrive, "msys64", "usr", "bin", "pacman.exe");
                if (!File.Exists(pacman)) return Missing("MSYS2");
                var r = await Run(pacman, ["-Sy", "--needed", "--noconfirm", .. items.Select(p => p.Name)], ct, 60);
                return r.Ok ? new(items.Count, list.Items.Count, rejected) : new(0, items.Count, [], Last(r));
            }
            case "android-sdk":
            {
                var sdk = locate(list.Target!);
                var manager = new[] { Path.Combine(sdk, "cmdline-tools", "latest", "bin", "sdkmanager.bat") }.FirstOrDefault(File.Exists) ?? platform.Processes.Which("sdkmanager");
                if (manager is null) return new(0, items.Count, [], "Open Android Studio once (or install Google's command-line tools) so that sdkmanager is available, accept its licences, then press Retry.");
                var java = installed.FirstOrDefault(i => i.Runtime is { Family: "java", IsDefault: true }) ?? installed.FirstOrDefault(i => i.Runtime?.Family == "java");
                var env = java is null ? null : new Dictionary<string, string> { ["JAVA_HOME"] = java.InstallLocation! };
                return await Each(items, rejected, p => Run(manager, ["--sdk_root=" + sdk, p.Name], ct, 60, env), ct);
            }
            // Installed together with their application.
            case "vs-components" or "windows-feature": return new(items.Count, items.Count, []);
            default: return new(0, items.Count, [], $"This version of ReInstallX cannot restore \"{list.Kind}\" lists. The list itself is in your backup.");
        }

        async Task<Outcome> Tool(string name, Func<PackageEntry, string[]> args, Func<ProcessResult, bool>? fine = null, int minutes = 10) =>
            platform.Processes.Which(name) is { } exe ? await Each(items, rejected, p => Run(exe, args(p), ct, minutes), ct, fine) : Missing(name);
    }

    private async Task<Outcome> Requirements(string python, List<PackageEntry> items, List<string> failed, CancellationToken ct)
    {
        var file = Path.Combine(Path.GetTempPath(), $"reinstallx-{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllLinesAsync(file, items.Select(p => p.Version is null ? p.Name : $"{p.Name}=={p.Version}"), ct);
            // All at once lets pip resolve the set as a whole; one by one is the fallback that saves what it can.
            var all = await Run(python, ["-m", "pip", "install", "--disable-pip-version-check", "--no-input", "-r", file], ct, 60);
            if (all.Ok) return new(items.Count, items.Count + failed.Count, failed);
            return await Each(items, failed, p => Run(python, ["-m", "pip", "install", "--disable-pip-version-check", "--no-input", p.Version is null ? p.Name : $"{p.Name}=={p.Version}"], ct, 15), ct);
        }
        finally { File.Delete(file); }
    }

    private async Task<Outcome> Each(List<PackageEntry> items, List<string> failed, Func<PackageEntry, Task<ProcessResult>> run, CancellationToken ct, Func<ProcessResult, bool>? fine = null)
    {
        var ok = 0;
        var bad = new List<string>(failed);
        foreach (var p in items)
        {
            ct.ThrowIfCancellationRequested();
            output($"{p.Name} {p.Version}".Trim());
            var r = await run(p);
            if (r.Ok || fine?.Invoke(r) == true) ok++; else bad.Add($"{p.Name}: {Last(r)}");
        }
        return new(ok, items.Count + failed.Count, bad);
    }

    private Task<ProcessResult> Run(string file, string[] args, CancellationToken ct, int minutes, IReadOnlyDictionary<string, string>? env = null) =>
        platform.Processes.RunAsync(new() { File = file, Args = args, Timeout = TimeSpan.FromMinutes(minutes), OnOutput = output, Environment = env }, ct);

    internal static string Last(ProcessResult r) => (r.Error + "\n" + r.Output).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } l
        ? l.LastOrDefault(x => x.Contains("error", StringComparison.OrdinalIgnoreCase)) ?? l[^1] : $"code {r.ExitCode}";

    private static string? Python(IReadOnlyList<AppItem> installed, string? version) => installed.Where(i => i.Runtime is { Family: "python", Vendor: not ("Anaconda" or "Miniconda" or "Miniforge") } && i.Runtime.Major == version).Select(i => i.ExecutablePath).FirstOrDefault(File.Exists);

    [GeneratedRegex(@"^@?[A-Za-z0-9][\w.+\-]*([/;][\w.+\-]+)*$")] public static partial Regex PackageName();
    [GeneratedRegex(@"^[\w][\w.+\-!~]*$")] public static partial Regex VersionText();
    [GeneratedRegex(@"^[\w][\w.\-]*$")] private static partial Regex SimpleName();
}
