using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using ReInstallX.Core.Abstractions;

namespace ReInstallX.Windows;

public sealed class WindowsProcessRunner(IRegistry registry) : IProcessRunner
{
    /// <summary>PATH as a new process would see it. Installers change the registry, not our own environment block.</summary>
    public string CurrentPath()
    {
        string Read(RegHive h, string key) => Environment.ExpandEnvironmentVariables(registry.GetString(new(h, key), "Path") ?? "");
        return string.Join(';', Read(RegHive.LocalMachine, @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment"), Read(RegHive.CurrentUser, "Environment"), Environment.GetEnvironmentVariable("PATH") ?? "");
    }

    public string? Which(string command)
    {
        string[] names = Path.HasExtension(command) ? [command] : [command + ".exe", command + ".cmd", command + ".bat"];
        var folders = CurrentPath().Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(f => f.Trim('"')).Distinct(StringComparer.OrdinalIgnoreCase)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps"));
        foreach (var f in folders)
            foreach (var n in names)
            {
                try
                {
                    var p = Path.Combine(f, n);
                    if (!File.Exists(p)) continue;
                    // The Store's zero-byte python.exe stub only opens the Store.
                    if (n.StartsWith("python", StringComparison.OrdinalIgnoreCase) && f.EndsWith("WindowsApps", StringComparison.OrdinalIgnoreCase)) continue;
                    return p;
                }
                catch (ArgumentException) { }
            }
        return null;
    }

    public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct = default)
    {
        var script = request.File.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || request.File.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);
        // Batch files are re-parsed by cmd.exe, where these characters could start a second command.
        if (script && (request.RawArgs is not null || request.Args.Any(a => a.IndexOfAny(['"', '%', '&', '|', '<', '>', '^', '!', '\r', '\n']) >= 0)))
            throw new ArgumentException("Unsafe argument for a batch file.");
        var psi = new ProcessStartInfo(request.File)
        {
            UseShellExecute = request.UseShell, CreateNoWindow = true, WorkingDirectory = request.WorkingDirectory ?? Path.GetTempPath()
        };
        if (request.RawArgs is not null) psi.Arguments = request.RawArgs;
        else foreach (var a in request.Args) psi.ArgumentList.Add(a);
        if (!request.UseShell)
        {
            psi.RedirectStandardOutput = psi.RedirectStandardError = psi.RedirectStandardInput = true;
            psi.StandardOutputEncoding = psi.StandardErrorEncoding = request.Encoding ?? Encoding.UTF8;
            psi.Environment["PATH"] = CurrentPath();
            foreach (var (k, v) in request.Environment ?? new Dictionary<string, string>()) psi.Environment[k] = v;
        }
        using var p = new Process { StartInfo = psi };
        var output = new StringBuilder();
        var error = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data is null) return; lock (output) output.AppendLine(e.Data); request.OnOutput?.Invoke(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is null) return; lock (error) error.AppendLine(e.Data); request.OnOutput?.Invoke(e.Data); };
        try { p.Start(); }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223) { return new(1223, "", "The administrator prompt was declined."); }
        catch (Win32Exception e) when (e.NativeErrorCode == 740) { return new(740, "", "This program needs administrator rights."); }
        if (!request.UseShell) { p.StandardInput.Close(); p.BeginOutputReadLine(); p.BeginErrorReadLine(); }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(request.Timeout);
        try
        {
            // WaitForExitAsync also waits for the output to end, and a program that an installer leaves running keeps it
            // open. Once the process itself is gone, the rest of the output gets a few seconds.
            var all = p.WaitForExitAsync(limit.Token);
            while (!all.IsCompleted && !p.HasExited) await Task.WhenAny(all, Task.Delay(250, CancellationToken.None));
            if (await Task.WhenAny(all, Task.Delay(5000, CancellationToken.None)) == all) await all;
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException) { }
            ct.ThrowIfCancellationRequested();
            return new(-1, output.ToString(), $"Stopped after {request.Timeout.TotalMinutes:0.#} minutes without finishing.");
        }
        lock (output) lock (error) return new(p.ExitCode, output.ToString(), error.ToString());
    }
}
