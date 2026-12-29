using System.Text.Json;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Handlers;
using ReInstallX.Core.Model;
using ReInstallX.Core.Scanning;
using ReInstallX.Core.Util;
using ReInstallX.Windows;
using Xunit.Abstractions;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace ReInstallX.Windows.Tests;

/// <summary>These run against the actual Windows installation of the build machine.</summary>
public sealed class RealMachineTests(ITestOutputHelper log)
{
    private sealed class Stages(Action<ScanProgress> a) : IProgress<ScanProgress> { public void Report(ScanProgress p) => a(p); }
    private readonly Platform _p = WindowsPlatform.Create();

    [Fact]
    public async Task Scan_finds_real_software()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var r = await new PcScanner(_p, HandlerCatalog.Load()).ScanAsync(new(), new Stages(s => log.WriteLine($"{clock.Elapsed.TotalSeconds,6:0.0}s {s.Stage}")));
        log.WriteLine($"{clock.Elapsed.TotalSeconds,6:0.0}s finished");
        if (Environment.GetEnvironmentVariable("RIX_OUT") is { } dir)
        {
            Directory.CreateDirectory(dir);
            await File.WriteAllTextAsync(Path.Combine(dir, "scan.json"), JsonSerializer.Serialize(r, Text.Json));
        }
        if (Environment.GetEnvironmentVariable("RIX_OUT") is { } o && _p.Processes.Which("winget") is { } wg)
        {
            var l = await _p.Processes.RunAsync(new() { File = wg, Args = ["list", "--accept-source-agreements", "--disable-interactivity"], Encoding = System.Text.Encoding.UTF8 });
            await File.WriteAllTextAsync(Path.Combine(o, "winget.txt"), $"{l.ExitCode}\n{l.Output}\n{l.Error}");
        }
        log.WriteLine($"{r.Items.Count} items, warnings: {string.Join(" | ", r.Warnings)}");
        Assert.True(r.Items.Count > 20);
        Assert.Contains(r.Items, i => i.HandlerId == "git");
        Assert.Contains(r.Items, i => i.Runtime?.Family == "java");
        Assert.Contains(r.Items, i => i.Runtime?.Family == "nodejs");
        Assert.Contains(r.Items, i => i.Runtime?.Family == "dotnet-sdk");
        Assert.Contains(r.Items, i => i.HandlerId == "visual-studio");
        Assert.All(r.Items, i => Assert.False(string.IsNullOrEmpty(i.CompatibilityReason)));
        Assert.Equal(r.Items.Count, r.Items.Select(i => i.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.DoesNotContain(r.Warnings, w => w.Contains("could not be listed"));
    }

    [Fact]
    public void Signatures_are_verified()
    {
        var git = _p.Processes.Which("git")!;
        Assert.Equal(SignatureState.Valid, _p.Signatures.Verify(git).State);
        var f = Path.GetTempFileName();
        File.WriteAllText(f, "hello");
        Assert.NotEqual(SignatureState.Valid, _p.Signatures.Verify(f).State);
        var tampered = Path.Combine(Path.GetTempPath(), "tampered.exe");
        var bytes = File.ReadAllBytes(git);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(tampered, bytes);
        Assert.Equal(SignatureState.Invalid, _p.Signatures.Verify(tampered).State);
    }

    [Fact]
    public void Drives_and_folders_are_reported()
    {
        Assert.Contains(_p.Drives.List(), d => d.Root.StartsWith('C') && d.TotalBytes > 0 && d.Serial is { Length: 8 });
        Assert.EndsWith("Downloads", _p.Paths["DOWNLOADS"]);
        Assert.NotEmpty(_p.System.HardwareIds());
        Assert.True(_p.System.Capture().Build > 17000);
    }

    [Fact]
    public async Task Batch_files_reject_command_injection()
    {
        var bat = Path.Combine(Path.GetTempPath(), "rix.cmd");
        File.WriteAllText(bat, "@echo %1");
        Assert.Contains("ok", (await _p.Processes.RunAsync(new() { File = bat, Args = ["ok"] })).Output);
        await Assert.ThrowsAsync<ArgumentException>(() => _p.Processes.RunAsync(new() { File = bat, Args = ["a&calc"] }));
    }

    [Fact]
    public async Task A_program_left_running_does_not_hold_up_the_step()
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var r = await WindowsPlatform.Create().Processes.RunAsync(new() { File = Path.Combine(Environment.SystemDirectory, "cmd.exe"), RawArgs = "/c echo done & start /b ping -n 60 127.0.0.1", Timeout = TimeSpan.FromSeconds(50) });
        Assert.True(r.Ok, r.Error);
        Assert.Contains("done", r.Output);
        Assert.True(clock.Elapsed.TotalSeconds < 30, clock.Elapsed.ToString());
    }

    [Fact]
    public void Dpapi_round_trip() => Assert.Equal("pä$$", WindowsSecret.Unprotect(WindowsSecret.Protect("pä$$")));

    [Fact]
    public async Task Every_package_id_in_the_handlers_exists_in_winget()
    {
        if (_p.Processes.Which("winget") is not { } winget) { log.WriteLine("winget is not available"); return; }
        var ids = HandlerCatalog.Load().All.Select(h => h.Winget).OfType<string>()
            .Concat(["EclipseAdoptium.Temurin.21.JDK", "EclipseAdoptium.Temurin.17.JRE", "Microsoft.OpenJDK.21", "Amazon.Corretto.21.JDK", "Azul.Zulu.21.JDK", "Oracle.JDK.21", "Python.Python.3.12", 
                "Anaconda.Anaconda3", "Anaconda.Miniconda3", "CondaForge.Miniforge3", "OpenJS.NodeJS", "OpenJS.NodeJS.22", "Oven-sh.Bun", "pnpm.pnpm", "Microsoft.DotNet.SDK.8", "Microsoft.DotNet.SDK.3_1", "Microsoft.DotNet.Runtime.8",
                "Microsoft.DotNet.DesktopRuntime.8", "Microsoft.DotNet.AspNetCore.8", "Microsoft.VisualStudio.2022.Community", "Microsoft.VisualStudio.Community", "Microsoft.VisualStudio.BuildTools", "Rustlang.Rustup", "GoLang.Go", "Kitware.CMake", "MSYS2.MSYS2",
                "Google.DartSDK", "RubyInstallerTeam.RubyWithDevKit.3.3", "Chocolatey.Chocolatey"]).Distinct().ToList();
        await _p.Processes.RunAsync(new() { File = winget, Args = ["source", "update", "--disable-interactivity"] });
        var missing = new List<string>();
        await Parallel.ForEachAsync(ids, new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (id, ct) =>
        {
            var r = await ReInstallX.Core.Restore.Winget.RunAsync(_p.Processes, new() { File = winget, Args = ["show", "--id", id, "--exact", "--source", "winget", "--accept-source-agreements", "--disable-interactivity"] }, ct);
            if (!r.Ok) lock (missing) missing.Add($"{id} (0x{r.ExitCode:X8})");
        });
        Assert.True(missing.Count == 0, "Missing: " + string.Join(", ", missing.Order()));
    }
}
