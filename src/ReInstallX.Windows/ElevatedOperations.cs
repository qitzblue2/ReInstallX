using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Model;
using ReInstallX.Core.Scanning;
using ReInstallX.Core.Util;

namespace ReInstallX.Windows;

/// <summary>
/// Runs the few steps that need administrator rights in a short-lived copy of ReInstallX started with "runas".
/// The request is a file; its hash travels on the command line, so changing the file after the user approved has no effect.
/// </summary>
public sealed class ElevatedOperations(ISystemInfo system, IProcessRunner processes) : IElevatedOperations
{
    public const string Switch = "--elevated-helper";

    public async Task<ElevatedResult> RunAsync(ElevatedRequest request, CancellationToken ct = default)
    {
        if (system.IsAdministrator) return await ElevatedWorker.ExecuteAsync(request, processes, ct);
        var dir = Path.Combine(Path.GetTempPath(), "ReInstallX-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(request, Text.Json);
            var file = Path.Combine(dir, "request.json");
            var result = Path.Combine(dir, "result.json");
            await File.WriteAllBytesAsync(file, bytes, ct);
            var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden };
            foreach (var a in new[] { Switch, file, Convert.ToHexString(SHA256.HashData(bytes)), result }) psi.ArgumentList.Add(a);
            try
            {
                using var p = Process.Start(psi)!;
                await p.WaitForExitAsync(ct);
            }
            catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223) { return new() { Declined = true }; }
            return File.Exists(result) ? JsonSerializer.Deserialize<ElevatedResult>(await File.ReadAllTextAsync(result, ct), Text.Json)! : new() { Failed = { ["helper"] = "The administrator helper did not finish." } };
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }

    /// <summary>Entry point of the elevated copy.</summary>
    public static async Task<int> HelperMain(string[] args)
    {
        if (args.Length < 4) return 2;
        var bytes = await File.ReadAllBytesAsync(args[1]);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(args[2], StringComparison.OrdinalIgnoreCase)) return 3;
        var result = await ElevatedWorker.ExecuteAsync(JsonSerializer.Deserialize<ElevatedRequest>(bytes, Text.Json)!, new WindowsProcessRunner(new WindowsRegistry()), default);
        await File.WriteAllTextAsync(args[3], JsonSerializer.Serialize(result, Text.Json));
        return 0;
    }
}

public static partial class ElevatedWorker
{
    private static readonly string System32 = Environment.GetFolderPath(Environment.SpecialFolder.System);

    public static async Task<ElevatedResult> ExecuteAsync(ElevatedRequest r, IProcessRunner run, CancellationToken ct)
    {
        var result = new ElevatedResult();
        async Task Step(string name, Func<Task> action)
        {
            try { await action(); result.Succeeded.Add(name); }
            catch (Exception e) when (e is not OperationCanceledException) { result.Failed[name] = e.Message; }
        }
        async Task Run(string file, int[] ok, params string[] args)
        {
            var p = await run.RunAsync(new() { File = file, Args = args, Timeout = TimeSpan.FromMinutes(30) }, ct);
            if (p.ExitCode is 3010 or 1641) result.RebootRequired = true;
            else if (p.ExitCode != 0 && !ok.Contains(p.ExitCode)) throw new IOException($"{Path.GetFileName(file)} ended with code {p.ExitCode}. {(p.Output + p.Error).Trim().Split('\n').LastOrDefault()?.Trim()}");
        }

        var registry = new WindowsRegistry();
        foreach (var v in r.SetMachineVariables)
            await Step("env:" + v.Name, () =>
            {
                if (!VariableName().IsMatch(v.Name) || EnvironmentPolicy.Protected.Contains(v.Name)) throw new InvalidOperationException("This variable belongs to Windows and is not changed.");
                registry.SetValue(WindowsEnvironmentStore.Key(EnvScope.Machine), v.Name, new(v.Expandable ? RegKind.ExpandString : RegKind.String, v.Value));
                return Task.CompletedTask;
            });
        foreach (var f in r.EnableFeatures)
            await Step("feature:" + f, () => WindowsScanner.Features.Contains(f, StringComparer.OrdinalIgnoreCase)
                ? Run(Path.Combine(System32, "dism.exe"), [], "/Online", "/Enable-Feature", "/FeatureName:" + f, "/All", "/NoRestart", "/Quiet") : throw new InvalidOperationException("Unknown feature."));
        foreach (var d in r.ExportDrivers)
            await Step("driver-export:" + d.Inf, () =>
            {
                if (!OemInf().IsMatch(d.Inf)) throw new InvalidOperationException("Not a driver package.");
                Directory.CreateDirectory(d.TargetDirectory);
                return Run(Path.Combine(System32, "pnputil.exe"), [], "/export-driver", d.Inf, d.TargetDirectory);
            });
        foreach (var inf in r.AddDriverInfs)
            await Step("driver-add:" + inf, () => Run(Path.Combine(System32, "pnputil.exe"), [259 /* already up to date */], "/add-driver", inf, "/install"));
        foreach (var c in r.ChocolateyPackages)
            await Step("chocolatey:" + c.Id, () =>
            {
                if (!WingetScanner.PackageId().IsMatch(c.Id) || c.Version is not null && !PackageVersion().IsMatch(c.Version)) throw new InvalidOperationException("Invalid package name.");
                var choco = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"chocolatey\bin\choco.exe");
                if (!File.Exists(choco)) throw new IOException("Chocolatey is not installed.");
                return c.Version is null ? Run(choco, [], "install", c.Id, "-y", "--no-progress") : Run(choco, [], "install", c.Id, "--version", c.Version, "-y", "--no-progress");
            });
        foreach (var f in r.CopyFiles)
            await Step("copy:" + f.Destination, async () =>
            {
                RestoreGuard.EnsureAllowed(f.Destination, WindowsPlatform.KnownFolders());
                Directory.CreateDirectory(Path.GetDirectoryName(f.Destination)!);
                var temp = f.Destination + ".reinstallx-tmp";
                try
                {
                    File.Copy(f.Source, temp, true);
                    await using (var s = File.OpenRead(temp))
                        if (!Convert.ToHexString(await SHA256.HashDataAsync(s, ct)).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase)) throw new IOException("The file changed while it was being restored.");
                    File.Move(temp, f.Destination, true);
                }
                finally { File.Delete(temp); }
            });
        if (r.SetMachineVariables.Count > 0) new WindowsEnvironmentStore(registry).NotifyChanged();
        return result;
    }

    [GeneratedRegex(@"^[A-Za-z_][\w()]*$")] private static partial Regex VariableName();
    [GeneratedRegex(@"^oem\d+\.inf$", RegexOptions.IgnoreCase)] private static partial Regex OemInf();
    [GeneratedRegex(@"^[\w][\w.+\-]*$")] private static partial Regex PackageVersion();
}
