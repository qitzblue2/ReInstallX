using System.Diagnostics;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Backup;
using ReInstallX.Core.Handlers;
using ReInstallX.Core.Model;
using ReInstallX.Core.Restore;
using ReInstallX.Core.Scanning;
using ReInstallX.Windows;
using Xunit.Abstractions;

namespace ReInstallX.Windows.Tests;

/// <summary>
/// Installs, backs up, removes and restores real software. Changes the machine, so it only runs where RIX_E2E is set
/// (the disposable CI machine).
/// </summary>
public sealed class EndToEndTests(ITestOutputHelper log)
{
    private sealed class Yes : IRestoreInteraction
    {
        public Task<bool> InstallOtherVersionAsync(string a, string w, string v) => Task.FromResult(true);
        public Task<bool> RunUnsignedInstallerAsync(string a, string f) => Task.FromResult(true);
        public Task<bool> InstallPackageManagerAsync(string n, string s) => Task.FromResult(true);
    }

    [Theory]
    [InlineData(null, false)] [InlineData("secret password", true)]
    public async Task Notepad_plus_plus_and_a_python_environment_survive_a_reset(string? password, bool offline)
    {
        if (Environment.GetEnvironmentVariable("RIX_E2E") is null) return;
        var p = WindowsPlatform.Create();
        var handlers = HandlerCatalog.Load();
        var winget = p.Processes.Which("winget")!;
        async Task<ProcessResult> W(params string[] a) => await p.Processes.RunAsync(new() { File = winget, Args = a, Timeout = TimeSpan.FromMinutes(5) });
        var root = Directory.CreateTempSubdirectory("rix-e2e").FullName;
        var project = Path.Combine(p.Paths.UserProfile, "rix-e2e-project");
        try
        {
            // ---- the old PC
            await W("install", "--id", "Notepad++.Notepad++", "--exact", "--source", "winget", "--silent", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity");
            var settings = Path.Combine(p.Paths.AppData, "Notepad++", "shortcuts.xml");
            Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
            File.WriteAllText(settings, "<NotepadPlus><!-- my shortcuts --></NotepadPlus>");
            var py = Directory.EnumerateDirectories(@"C:\hostedtoolcache\windows\Python").Select(d => Path.Combine(d, "x64", "python.exe")).First(File.Exists);
            await Exec(py, "-m", "venv", Path.Combine(project, ".venv"));
            await Exec(Path.Combine(project, ".venv", "Scripts", "python.exe"), "-m", "pip", "install", "six==1.16.0");
            p.Environment.SetUser("RIX_E2E_HOME", project, false);
            p.Environment.SetUser("Path", (p.Registry.GetString(new(RegHive.CurrentUser, "Environment"), "Path") ?? "") + ";" + project, true);

            var scan = await new PcScanner(p, handlers).ScanAsync(new() { MeasureSizes = false });
            var npp = scan.Items.Single(i => i.HandlerId == "notepad-plus-plus");
            var python = scan.Items.Single(i => i.PackageLists.Any(l => l.Target?.Contains("rix-e2e-project") == true));
            log.WriteLine($"{npp.Name} {npp.Version} {string.Join(',', npp.Packages)}; environment belongs to {python.Name}");
            ItemSelection[] sel = [ItemSelection.Default(npp), new() { ItemId = python.Id, Reinstall = true }];
            sel[0].SaveInstaller = offline;
            var backup = await new BackupEngine(p, handlers).RunAsync(scan, sel, new() { Destination = root, Password = password });
            foreach (var w in backup.Warnings) log.WriteLine("Warning: " + w);
            Assert.Equal(offline ? 1 : 0, backup.Manifest.Items[0].Artifacts.Count);

            // ---- the reset
            Assert.True((await W("uninstall", "--id", "Notepad++.Notepad++", "--exact", "--silent", "--disable-interactivity")).Ok);
            for (var i = 0; i < 30 && File.Exists(@"C:\Program Files\Notepad++\notepad++.exe"); i++) await Task.Delay(1000);
            Assert.False(File.Exists(@"C:\Program Files\Notepad++\notepad++.exe"));
            if (Directory.Exists(Path.GetDirectoryName(settings))) Directory.Delete(Path.GetDirectoryName(settings)!, true); // some uninstallers remove it
            Directory.Delete(project, true);
            using (var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Environment", true)!)
            {
                k.DeleteValue("RIX_E2E_HOME");
                k.SetValue("Path", ((string)k.GetValue("Path", "", Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames)!).Replace(";" + project, ""), Microsoft.Win32.RegistryValueKind.ExpandString);
            }

            // ---- the new PC
            var found = Assert.Single(BackupStore.Find([root]));
            using var store = BackupStore.Open(found.Folder, password);
            var m = store.ReadManifest();
            Assert.Empty(BackupVerifier.Verify(store, m));
            var engine = new RestoreEngine(p, handlers, store, m, m.Items.Select(RestoreSelection.Default), new() { StateFolder = Path.Combine(root, "state"), PreferSavedInstallers = offline }, new Yes());
            await engine.RunAsync();
            foreach (var s in engine.Steps) log.WriteLine($"{s.Phase} | {s.ItemName} | {s.Title} | {s.State} | {s.Message}");

            Assert.DoesNotContain(engine.Steps, s => s.State is StepState.Failed or StepState.NeedsAction);
            Assert.True(File.Exists(@"C:\Program Files\Notepad++\notepad++.exe"));
            Assert.Contains("my shortcuts", File.ReadAllText(settings));
            var six = await Exec(Path.Combine(project, ".venv", "Scripts", "python.exe"), "-c", "import six; print(six.__version__)");
            Assert.Contains("1.16.0", six);
            Assert.Equal(project, p.Registry.GetString(new(RegHive.CurrentUser, "Environment"), "RIX_E2E_HOME"));
            Assert.Contains(project, p.Registry.GetString(new(RegHive.CurrentUser, "Environment"), "Path"));
        }
        finally { if (Directory.Exists(project)) Directory.Delete(project, true); }

        async Task<string> Exec(string file, params string[] args)
        {
            var r = await p.Processes.RunAsync(new() { File = file, Args = args, Timeout = TimeSpan.FromMinutes(5) });
            Assert.True(r.Ok, file + ": " + r.Error + r.Output);
            return r.Output;
        }
    }
}
