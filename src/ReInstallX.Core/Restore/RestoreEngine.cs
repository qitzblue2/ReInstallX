using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Backup;
using ReInstallX.Core.Handlers;
using ReInstallX.Core.Model;
using ReInstallX.Core.Scanning;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Restore;

/// <summary>Compatibility scan shown before anything is changed.</summary>
public static class CompatibilityScan
{
    public static List<CompatibilityCheck> Run(Platform p, BackupManifest m, InstalledSoftware installed, HandlerCatalog handlers)
    {
        var now = p.System.Capture();
        var r = new List<CompatibilityCheck>();
        void Add(string n, CheckLevel l, string t) => r.Add(new(n, l, t));
        Add("Windows version", now.Build < 17763 ? CheckLevel.Warning : now.Build < m.System.Build - 3000 ? CheckLevel.Warning : CheckLevel.Ok,
            now.Build < 17763 ? $"{now.WindowsName} is older than Windows 10 version 1809. winget does not work on it." : $"{now.WindowsName} {now.WindowsVersion}. The backup is from {m.System.WindowsName} {m.System.WindowsVersion}.");
        Add("Processor type", now.Architecture == m.System.Architecture ? CheckLevel.Ok : CheckLevel.Warning, now.Architecture == m.System.Architecture ? now.Architecture : $"This PC is {now.Architecture}, the backup is from {m.System.Architecture}. Some programs and all drivers may not fit.");
        var need = m.Items.Sum(i => i.DataBytes + (i.Reinstall && i.App.Method is not (InstallMethod.Steam or InstallMethod.Epic or InstallMethod.BuiltIn) ? i.App.SizeBytes : 0));
        var free = p.Drives.List().FirstOrDefault(d => KnownPaths.Same(d.Root, p.Paths.SystemDrive))?.FreeBytes;
        if (free is { } f) Add("Free space", f > need ? CheckLevel.Ok : CheckLevel.Warning, $"{Text.Size(f)} free. Restoring everything needs about {Text.Size(need)}, without games.");
        var present = m.Items.Count(i => i.Reinstall && i.App.Method is not (InstallMethod.BuiltIn or InstallMethod.Driver) && installed.Find(i.App, handlers) is not null);
        Add("Existing applications", CheckLevel.Ok, present == 0 ? "None of the saved applications is installed yet." : $"{present} saved application(s) are already installed and will be left as they are.");
        var winget = p.Processes.Which("winget") is not null;
        Add("Package manager", winget ? CheckLevel.Ok : CheckLevel.Warning, winget ? "winget is available." : "winget was not found. ReInstallX tries to activate it; otherwise install \"App Installer\" from the Microsoft Store.");
        var runtimes = m.Items.Where(i => i.App.Runtime is not null || i.App.Category == ItemCategory.WindowsComponents && i.App.Packages.Count > 0).Where(i => installed.Find(i.App, handlers) is null).Select(i => i.App.Name).ToList();
        Add("Required runtimes", CheckLevel.Ok, runtimes.Count == 0 ? "Everything needed is present." : "Will be installed first: " + string.Join(", ", runtimes.Take(8)) + (runtimes.Count > 8 ? " and more." : "."));
        Add("Administrator rights", CheckLevel.Ok, p.System.IsAdministrator ? "ReInstallX runs as administrator. A few programs, such as Spotify, refuse to install that way." : "Windows will ask for permission when a step needs it.");
        if (!string.IsNullOrEmpty(m.System.HardwareModel) && m.System.HardwareModel != now.HardwareModel) Add("Hardware", CheckLevel.Warning, $"This is a different PC ({now.HardwareModel}). Drivers are only installed for devices that are present here.");
        return r;
    }
}

/// <summary>
/// Carries out a restoration step by step. Progress is saved after every step, so it can continue after a crash or a
/// restart. A failed step never stops the others.
/// </summary>
public sealed class RestoreEngine
{
    private readonly Platform _p;
    private readonly HandlerCatalog _handlers;
    private readonly BackupStore _store;
    private readonly BackupManifest _m;
    private readonly RestoreOptions _o;
    private readonly IRestoreInteraction _ask;
    private readonly InstalledSoftware _installed;
    private readonly Dictionary<string, RestoreSelection> _sel;
    private readonly Dictionary<string, ManifestItem> _items;
    private readonly RestoreState _state;
    private CancellationTokenSource? _current;
    private RestoreStep? _running;

    public IReadOnlyList<RestoreStep> Steps => _state.Steps;
    public event Action<RestoreStep>? StepChanged;
    public event Action<string>? Output;
    public bool Resumed { get; }

    public RestoreEngine(Platform platform, HandlerCatalog handlers, BackupStore store, BackupManifest manifest, IEnumerable<RestoreSelection> selection, RestoreOptions options, IRestoreInteraction interaction)
    {
        (_p, _handlers, _store, _m, _o, _ask) = (platform, handlers, store, manifest, options, interaction);
        _installed = new(platform);
        _items = manifest.Items.ToDictionary(i => i.App.Id, StringComparer.OrdinalIgnoreCase);
        _sel = selection.Where(s => _items.ContainsKey(s.ItemId)).ToDictionary(s => s.ItemId, StringComparer.OrdinalIgnoreCase);
        _state = new() { SnapshotId = manifest.SnapshotId, StartedUtc = DateTime.UtcNow, Steps = BuildSteps() };
        if (LoadState(StateFile(options, manifest)) is { } old && old.SnapshotId == manifest.SnapshotId)
        {
            var before = old.Steps.ToDictionary(s => s.Id);
            foreach (var s in _state.Steps)
                if (before.TryGetValue(s.Id, out var b) && b.State is StepState.Done or StepState.AlreadyPresent) { s.State = b.State; s.Message = b.Message; Resumed = true; }
            _state.Moved = old.Moved;
            _state.StartedUtc = old.StartedUtc;
        }
    }

    // ---- planning -------------------------------------------------------------------------------------------------

    private List<RestoreStep> BuildSteps()
    {
        var steps = new List<(int Order, RestoreStep Step)>();
        var order = 0;
        void Add(ManifestItem i, StepKind kind, RestorePhase phase, int sub, string title, string? target = null) =>
            steps.Add(((int)phase * 1000 + sub * 100, new() { Id = $"{i.App.Id}|{kind}|{target}", ItemId = i.App.Id, ItemName = i.App.Name, Kind = kind, Phase = phase, Title = title, Target = target }));

        foreach (var i in Ordered())
        {
            var s = _sel[i.App.Id];
            var dev = i.App.IsDevelopment;
            var phase = InstallPhase(i.App);
            var program = i.App.Data.Where(d => d.Kind == DataKind.ProgramFiles && s.DataSets.Contains(d.Id) && i.Files.Any(f => f.DataSet == d.Id)).ToList();
            if (s.Install && i.App.Method != InstallMethod.BuiltIn && !(i.App.Compatibility == Compatibility.DataOnly && i.App.Packages.Count == 0 && i.App.Method == InstallMethod.Unknown) && program.Count == 0 && i.App.HandlerId != "powershell-user" || s.Install && i.App.Id == "windows-features")
                Add(i, StepKind.Install, phase, 0, i.App.Id == "windows-features" ? "Switch on Windows features" : "Install " + i.App.Name);
            foreach (var d in program) Add(i, StepKind.Files, phase, 0, "Copy " + i.App.Name, d.Id);
            foreach (var d in i.App.Data.Where(d => d.Kind != DataKind.ProgramFiles && s.DataSets.Contains(d.Id) && i.Files.Any(f => f.DataSet == d.Id)))
            {
                var config = d.Kind is DataKind.Settings or DataKind.Extensions;
                // Tool configuration (registries, proxies) must be in place before packages are downloaded.
                if (config && dev) Add(i, StepKind.Files, RestorePhase.DevelopmentEnvironments, 1, d.Label, d.Id);
                else Add(i, StepKind.Files, i.App.Category == ItemCategory.SystemConfigurations ? RestorePhase.Preferences : config ? RestorePhase.Configurations : RestorePhase.Data, 0, d.Label, d.Id);
            }
            if (s.Packages)
                for (var n = 0; n < i.App.PackageLists.Count; n++)
                {
                    var l = i.App.PackageLists[n];
                    if (l.Kind is "vs-components" or "windows-feature") continue;
                    // Virtual environments live in project folders, which are restored with the user's data.
                    Add(i, StepKind.Packages, l.Kind == "vscode-extension" ? RestorePhase.Configurations : l.Kind is "python-venv" ? RestorePhase.Data : RestorePhase.DevelopmentEnvironments, l.Kind == "python-venv" ? 5 : 2, $"{l.Label} ({l.Items.Count})", n.ToString());
                }
            if (s.Settings && i.Registry.Count > 0) Add(i, StepKind.Registry, i.App.Category == ItemCategory.SystemConfigurations ? RestorePhase.Preferences : RestorePhase.Configurations, 1, i.App.Id == "windows-preferences" ? "Windows preferences" : "Saved settings in the registry");
        }
        if (_o.RestoreEnvironment && (_m.Environment.Count > 0 || _m.PathEntries.Count > 0))
        {
            var pseudo = new ManifestItem { App = new() { Id = "environment", Name = "Environment variables" } };
            if (_m.Environment.Count > 0) Add(pseudo, StepKind.Variables, RestorePhase.Environment, 0, $"Variables ({_m.Environment.Count})");
            if (_m.PathEntries.Count > 0) Add(pseudo, StepKind.Path, RestorePhase.Environment, 1, $"PATH entries ({_m.PathEntries.Count})");
        }
        return steps.Select(s => (s.Order, N: order++, s.Step)).OrderBy(s => s.Order).ThenBy(s => s.N).Select(s => s.Step).ToList();
    }

    /// <summary>Dependencies first; within one language the default version last, so it ends up first on PATH.</summary>
    private List<ManifestItem> Ordered()
    {
        var result = new List<ManifestItem>();
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Visit(ManifestItem i)
        {
            if (!visiting.Add(i.App.Id)) return;
            var deps = i.App.Dependencies.Concat(i.App.Method switch { InstallMethod.Steam => ["steam"], InstallMethod.Epic => ["epic-games"], _ => Array.Empty<string>() });
            foreach (var d in deps)
                foreach (var x in _items.Values.Where(x => _sel.ContainsKey(x.App.Id) && x != i && (x.App.Id == d || x.App.HandlerId == d) && !(x.App.HandlerId == i.App.HandlerId)).OrderBy(x => x.App.Runtime?.IsDefault == true)) Visit(x);
            result.Add(i);
        }
        foreach (var i in _items.Values.Where(i => _sel.ContainsKey(i.App.Id)).OrderBy(i => i.App.Runtime?.IsDefault == true).ThenBy(i => i.App.Name, StringComparer.OrdinalIgnoreCase)) Visit(i);
        return result;
    }

    private RestorePhase InstallPhase(AppItem a)
    {
        if (a.Id == "windows-features" || a.Method == InstallMethod.Driver) return RestorePhase.Prerequisites;
        if (a.Category == ItemCategory.WindowsComponents || _handlers.Get(a.HandlerId)?.Phase == "Runtime") return RestorePhase.Runtimes;
        // Node versions managed by nvm can only follow nvm itself.
        if (a.Category == ItemCategory.ProgrammingLanguages) return a.Dependencies.Contains("nvm-windows") || a.Dependencies.Contains("git") ? RestorePhase.DevelopmentEnvironments : RestorePhase.Runtimes;
        if (a.IsDevelopment) return RestorePhase.DevelopmentEnvironments;
        return _items.Values.Any(i => i.App != a && _sel.ContainsKey(i.App.Id) && (i.App.Dependencies.Contains(a.Id) || a.HandlerId is not null && i.App.Dependencies.Contains(a.HandlerId))) ? RestorePhase.Dependencies : RestorePhase.Applications;
    }

    // ---- execution ------------------------------------------------------------------------------------------------

    public async Task RunAsync(CancellationToken ct = default)
    {
        await _installed.RefreshAsync(ct);
        var moved = false;
        // Looked up again each time, so a step that is retried while others still run gets its turn as well.
        while (_state.Steps.FirstOrDefault(s => s.State == StepState.Waiting) is { } step)
        {
            ct.ThrowIfCancellationRequested();
            if (step.Phase >= RestorePhase.Environment && !moved) { FindMovedRuntimes(); moved = true; }
            _current = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _running = step;
            Set(step, StepState.Running, "");
            StepResult r;
            try { r = await Task.Run(() => Execute(step, _current.Token), CancellationToken.None); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { r = new(StepState.Skipped, "You skipped this step."); }
            catch (OperationCanceledException) { Set(step, StepState.Waiting, "Stopped before it finished."); throw; }
            catch (Exception e) { r = new(StepState.Failed, e.Message); }
            finally { _running = null; _current.Dispose(); _current = null; }
            Set(step, r.State, r.Message);
        }
    }

    /// <summary>Marks a step to be tried again; call RunAsync afterwards.</summary>
    public void Retry(RestoreStep step) { if (step.State is StepState.Failed or StepState.Skipped or StepState.NeedsAction) Set(step, StepState.Waiting, ""); }

    public void Skip(RestoreStep step)
    {
        if (step == _running) _current?.Cancel();
        else if (step.State == StepState.Waiting) Set(step, StepState.Skipped, "You skipped this step.");
    }

    private void Set(RestoreStep s, StepState state, string message)
    {
        try
        {
            // Retry and Skip come from the window while the restoration runs in the background.
            lock (_state) { s.State = state; s.Message = message; BackupStore.WriteAtomic(StateFile(_o, _m), JsonSerializer.SerializeToUtf8Bytes(_state, Text.Json)); }
        }
        catch (IOException e) { Output?.Invoke("Progress could not be saved: " + e.Message); }
        StepChanged?.Invoke(s);
    }

    private static string StateFile(RestoreOptions o, BackupManifest m) => Path.Combine(o.StateFolder, "restore-" + Text.Slug(m.SnapshotId) + ".json");

    private static RestoreState? LoadState(string file)
    {
        try { return File.Exists(file) ? JsonSerializer.Deserialize<RestoreState>(File.ReadAllText(file), Text.Json) : null; }
        catch (Exception e) when (e is JsonException or IOException) { return null; }
    }

    public static bool HasUnfinished(RestoreOptions o, BackupManifest m) => LoadState(StateFile(o, m)) is { } s && s.Steps.Any(x => x.Finished) && s.Steps.Any(x => !x.Finished);
    public static void Forget(RestoreOptions o, BackupManifest m)
    {
        // On a freshly reset PC the folder does not exist yet, and File.Delete throws for that.
        if (File.Exists(StateFile(o, m))) File.Delete(StateFile(o, m));
    }

    private async Task<StepResult> Execute(RestoreStep step, CancellationToken ct)
    {
        void Out(string s) => Output?.Invoke(s);
        var item = _items.GetValueOrDefault(step.ItemId);
        switch (step.Kind)
        {
            case StepKind.Install:
                return await new InstallService(_p, _handlers, _store, _installed, _ask, _o, Out).InstallAsync(item!, ct);
            case StepKind.Files:
            {
                var set = item!.App.Data.First(d => d.Id == step.Target);
                if (item.App.Processes.FirstOrDefault(_p.System.RunningProcesses().Contains) is { } open) return new(StepState.Failed, $"{item.App.Name} is running ({open}). Close it, then press Retry, so it does not overwrite the restored files.");
                var r = await RestoreFiles(item, set, ct);
                if (set.Kind == DataKind.ProgramFiles && r.State == StepState.Done && item.App.ExecutablePath is { } exe)
                {
                    var target = Locate(exe);
                    if (!File.Exists(target)) return new(StepState.Failed, r.Message + " The program file is missing after copying.");
                    await _installed.RefreshAsync(ct);
                }
                return r;
            }
            case StepKind.Registry:
            {
                foreach (var k in item!.Registry)
                {
                    var key = RegPath.Parse(k.Key);
                    if (!AllowedKey(item.App, key)) return new(StepState.Failed, "The backup contains a registry key that ReInstallX does not restore: " + k.Key);
                    foreach (var (name, v) in k.Values) _p.Registry.SetValue(key, name, v.Kind is RegKind.String or RegKind.ExpandString ? v with { Data = Planner().Translate(v.Data) } : v);
                }
                return new(StepState.Done, $"{item.Registry.Sum(k => k.Values.Count)} settings restored." + (step.Phase == RestorePhase.Preferences ? " Sign out and in again to see all of them." : ""));
            }
            case StepKind.Packages:
            {
                await _installed.RefreshAsync(ct);
                var list = item!.App.PackageLists[int.Parse(step.Target!)];
                var o = await new PackageCommands(_p, Out).RestoreAsync(item.App, list, _installed.Items, Locate, ct);
                if (o.Problem is not null) return new(StepState.Failed, o.Problem);
                if (o.Failed.Count == 0) return new(StepState.Done, $"{o.Installed} of {o.Total} restored.");
                return new(StepState.Failed, $"{o.Installed} of {o.Total} restored. Not restored: {string.Join("; ", o.Failed.Take(10))}{(o.Failed.Count > 10 ? $" and {o.Failed.Count - 10} more" : "")}");
            }
            default: return await RestoreEnvironment(step.Kind, ct);
        }
    }

    /// <summary>Only the per-user keys named by a built-in rule are written, whatever the manifest contains.</summary>
    private bool AllowedKey(AppItem app, RegPath key)
    {
        if (key.Hive != RegHive.CurrentUser) return false;
        IEnumerable<string> allowed = app.Id switch
        {
            "windows-preferences" => WindowsScanner.Preferences.Select(p => p.Key),
            "user-fonts" => [@"HKCU\Software\Microsoft\Windows NT\CurrentVersion\Fonts"],
            _ => _handlers.Get(app.HandlerId)?.Registry ?? []
        };
        return allowed.Any(a => KnownPaths.IsUnder(key.ToString(), a)) || app.HandlerId is null && !key.Path.StartsWith(@"Software\Microsoft\", StringComparison.OrdinalIgnoreCase) && !key.Path.StartsWith(@"Software\Classes", StringComparison.OrdinalIgnoreCase) && !key.Path.StartsWith(@"Software\Policies", StringComparison.OrdinalIgnoreCase) && key.Path.StartsWith(@"Software\", StringComparison.OrdinalIgnoreCase);
    }

    private EnvironmentPlanner Planner() => new(_p.Paths, _state.Moved, Directory.Exists);

    /// <summary>Where a saved path belongs on this PC.</summary>
    private string Locate(string token)
    {
        foreach (var (from, to) in _state.Moved.OrderByDescending(m => m.Key.Length))
            if (KnownPaths.IsUnder(token, from)) return _p.Paths.Expand(to + token[from.Length..]);
        return _p.Paths.Expand(token);
    }

    private async Task<StepResult> RestoreFiles(ManifestItem item, DataSet set, CancellationToken ct)
    {
        var only = _sel[item.App.Id].OnlyFiles;
        var files = item.Files.Where(f => f.DataSet == set.Id && (only is null || only.Contains(f.Path))).ToList();
        if (set.Kind == DataKind.ProgramFiles)
            foreach (var root in set.Roots)
            {
                var original = _p.Paths.Expand(root.Path);
                var drive = Path.GetPathRoot(original);
                if (_o.PortableTarget is not null && !_state.Moved.ContainsKey(root.Path) && (string.IsNullOrEmpty(drive) || !Directory.Exists(drive) || !Directory.Exists(Path.GetDirectoryName(original)))) _state.Moved[root.Path] = Path.Combine(_o.PortableTarget, root.Path.Split('\\')[^1]);
            }
        int restored = 0, same = 0, kept = 0, copies = 0;
        string? moved = null;
        var errors = new List<string>();
        var protectedFiles = new List<ElevatedRequest.FileCopy>();
        var staging = Path.Combine(Path.GetTempPath(), "ReInstallX-" + Guid.NewGuid().ToString("N"));
        var safety = Path.Combine(_o.StateFolder, "Replaced files", _state.StartedUtc.ToString("yyyyMMdd-HHmmss"));
        try
        {
            for (var n = 0; n < files.Count; n++)
            {
                ct.ThrowIfCancellationRequested();
                var f = files[n];
                if (n % 50 == 0) Output?.Invoke($"{item.App.Name}: file {n + 1} of {files.Count}");
                try
                {
                    var target = Locate(f.Path);
                    if (Path.GetPathRoot(target) is { Length: > 0 } drive && !Directory.Exists(drive))
                    {
                        // The original drive does not exist here; keep the data where the user can find it.
                        moved = Path.Combine(_p.Paths.UserProfile, "ReInstallX restored files", drive[..1]);
                        target = Path.Combine(moved, target[drive.Length..]);
                    }
                    RestoreGuard.EnsureAllowed(target, _p.Paths);
                    if (File.Exists(target))
                    {
                        var info = new FileInfo(target);
                        if (info.Length == f.Size && Hash(target) == f.Sha256) { same++; continue; }
                        if (_o.Existing == ExistingFiles.KeepExisting || _o.Existing == ExistingFiles.KeepNewer && info.LastWriteTimeUtc > f.Modified) { kept++; continue; }
                        var copy = Path.Combine(safety, _p.Paths.Tokenize(target).Replace("%", "").Replace(":", "").Replace('\\', Path.DirectorySeparatorChar));
                        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                        File.Copy(target, copy, true);
                        copies++;
                    }
                    try { Write(f, target); restored++; }
                    catch (UnauthorizedAccessException)
                    {
                        var staged = Path.Combine(staging, protectedFiles.Count.ToString());
                        Write(f, staged);
                        protectedFiles.Add(new(staged, target, f.Sha256));
                    }
                }
                catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException) { errors.Add($"{f.Path}: {e.Message}"); }
            }
            if (protectedFiles.Count > 0)
            {
                var e = await _p.Elevated.RunAsync(new() { CopyFiles = protectedFiles }, ct);
                if (e.Declined) return new(StepState.Failed, $"{protectedFiles.Count} file(s) belong in a protected folder, but administrator permission was declined. Press Retry to be asked again.");
                restored += e.Succeeded.Count;
                errors.AddRange(e.Failed.Select(x => $"{x.Key[5..]}: {x.Value}"));
            }
        }
        finally { try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch (IOException) { } }
        var text = $"{restored} file(s) restored" + (same > 0 ? $", {same} already identical" : "") + (kept > 0 ? $", {kept} existing kept" : "") + "." + (copies > 0 ? $" {copies} replaced file(s) were copied to {safety}." : "") + (moved is null ? "" : $" The original drive does not exist here, so files were placed in {moved}.");
        return errors.Count == 0 ? new(StepState.Done, text) : new(StepState.Failed, $"{text} {errors.Count} failed: {string.Join("; ", errors.Take(5))}");
    }

    /// <summary>Writes beside the target, checks the hash, then swaps, so a half-written file never replaces a good one.</summary>
    private void Write(BackedUpFile f, string target)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var temp = target + ".reinstallx-tmp";
        try
        {
            using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write)) _store.Extract(f, fs);
            File.SetLastWriteTimeUtc(temp, f.Modified);
            File.Move(temp, target, true);
        }
        finally { try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    private static string Hash(string file) { using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); return Convert.ToHexString(SHA256.HashData(s)); }

    /// <summary>JDK folders carry their full version, so JAVA_HOME usually has to follow the runtime to a new folder.</summary>
    private void FindMovedRuntimes()
    {
        foreach (var i in _m.Items.Where(i => i.App.Runtime is { Home.Length: > 0 }))
            if (!Directory.Exists(_p.Paths.Expand(i.App.Runtime!.Home)) && _installed.Find(i.App, _handlers)?.InstallLocation is { } now) _state.Moved[i.App.Runtime.Home] = now;
    }

    private async Task<StepResult> RestoreEnvironment(StepKind kind, CancellationToken ct)
    {
        await _installed.RefreshAsync(ct);
        FindMovedRuntimes();
        var current = _p.Environment.Read(EnvScope.User).Concat(_p.Environment.Read(EnvScope.Machine)).ToList();
        var plan = kind == StepKind.Path ? Planner().Path(_m, current) : Planner().Variables(_m, current);
        // A record of the old values makes every change reversible by hand.
        if (plan.Set.Count > 0) BackupStore.WriteAtomic(Path.Combine(_o.StateFolder, $"environment-before-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.json"), JsonSerializer.SerializeToUtf8Bytes(current.Where(c => plan.Set.Any(s => s.Scope == c.Scope && s.Name.Equals(c.Name, StringComparison.OrdinalIgnoreCase))), Text.Json));
        foreach (var v in plan.Set.Where(v => v.Scope == EnvScope.User)) _p.Environment.SetUser(v.Name, v.Value, v.Expandable);
        var problem = "";
        if (plan.Set.Where(v => v.Scope == EnvScope.Machine).ToList() is { Count: > 0 } machine)
        {
            var e = await _p.Elevated.RunAsync(new() { SetMachineVariables = machine }, ct);
            if (e.Declined) problem = " System-wide entries were not changed because administrator permission was declined.";
            else if (e.Failed.Count > 0) problem = " " + string.Join(" ", e.Failed.Select(f => $"{f.Key[4..]}: {f.Value}."));
        }
        _p.Environment.NotifyChanged();
        var text = (kind == StepKind.Path ? $"PATH updated in {plan.Set.Count} place(s), {plan.Unchanged.Count} entries were already there." : $"{plan.Set.Count} variable(s) set, {plan.Unchanged.Count} already correct.") +
            (plan.NotRestored.Count > 0 ? " Left out: " + string.Join("; ", plan.NotRestored.Select(n => $"{n.Name} ({n.Reason})")) + "." : "");
        return new(problem.Length > 0 ? StepState.Failed : StepState.Done, text + problem);
    }

    // ---- report ---------------------------------------------------------------------------------------------------

    /// <summary>Writes the restoration report as a web page and as JSON. Returns the path of the page.</summary>
    public string WriteReport()
    {
        var name = $"restore-report-{DateTime.Now:yyyyMMdd-HHmmss}";
        var folder = Path.Combine(_o.StateFolder, "Reports");
        Directory.CreateDirectory(folder);
        string H(string s) => WebUtility.HtmlEncode(s);
        var sb = new StringBuilder("<!doctype html><html lang=\"en\"><meta charset=\"utf-8\"><title>ReInstallX restoration report</title><style>body{font:15px Segoe UI,sans-serif;max-width:960px;margin:40px auto;padding:0 16px;color:#1b1d22}h1{font-size:26px}h2{font-size:17px;margin-top:28px}table{border-collapse:collapse;width:100%}td{border-top:1px solid #ddd;padding:8px;vertical-align:top}td:first-child{width:32%}td:nth-child(2){width:130px;white-space:nowrap}.Failed{color:#b3261e}.NeedsAction{color:#8a5a00}.Done,.AlreadyPresent{color:#1a7f4b}</style>");
        sb.Append($"<h1>ReInstallX restoration report</h1><p>{DateTime.Now:f} on {H(System.Environment.MachineName)}. Backup of {H(_m.System.MachineName)} from {_m.CreatedUtc.ToLocalTime():f}.</p><p>");
        sb.Append(string.Join(", ", _state.Steps.GroupBy(s => s.State).OrderBy(g => g.Key).Select(g => $"{g.Count()} {Label(g.Key).ToLowerInvariant()}"))).Append("</p>");
        foreach (var g in _state.Steps.GroupBy(s => s.ItemName))
        {
            sb.Append($"<h2>{H(g.Key)}</h2><table>");
            foreach (var s in g) sb.Append($"<tr><td>{H(s.Title)}</td><td class=\"{s.State}\">{Label(s.State)}</td><td>{H(s.Message)}</td></tr>");
            sb.Append("</table>");
        }
        var html = Path.Combine(folder, name + ".html");
        File.WriteAllText(html, sb.ToString());
        File.WriteAllText(Path.Combine(folder, name + ".json"), JsonSerializer.Serialize(_state, Text.Json));
        return html;
    }

    public static string Label(StepState s) => s switch { StepState.AlreadyPresent => "Already there", StepState.NeedsAction => "Needs you", StepState.Done => "Restored", _ => s.ToString() };
}
