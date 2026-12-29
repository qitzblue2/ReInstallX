using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ReInstallX.App.Services;
using ReInstallX.Core.Backup;
using ReInstallX.Core.Model;
using ReInstallX.Core.Restore;
using ReInstallX.Core.Util;

namespace ReInstallX.App.ViewModels;

public sealed partial class RestoreItemVm : ObservableObject
{
    public ManifestItem Item { get; }
    public List<DataSetVm> Data { get; }
    [ObservableProperty] public partial bool Selected { get; set; }
    [ObservableProperty] public partial bool Install { get; set; }
    [ObservableProperty] public partial bool Packages { get; set; } = true;
    [ObservableProperty] public partial string? FileChoice { get; set; }
    public HashSet<string>? OnlyFiles { get; private set; }

    public RestoreItemVm(ManifestItem i, bool present)
    {
        Item = i;
        Present = present;
        Selected = i.App.Method != InstallMethod.Driver;
        Install = i.Reinstall;
        Data = i.App.Data.Where(d => i.Files.Any(f => f.DataSet == d.Id)).Select(d =>
        {
            var files = i.Files.Where(f => f.DataSet == d.Id).ToList();
            return new DataSetVm(new() { Id = d.Id, Label = d.Label, Kind = d.Kind, Note = d.Note, Roots = d.Roots, FileCount = files.Count, SizeBytes = files.Sum(f => f.Size) }) { Selected = true };
        }).ToList();
    }

    public bool Present { get; }
    public string Name => Item.App.Name;
    public string Icon => Display.CategoryIcon(Item.App.Category);
    public string Group => Display.Category(Item.App.Category);
    public bool CanInstall => Item.Reinstall;
    public string InstallLabel => Item.App.Compatibility == Compatibility.ManualRestore && Item.App.Method != InstallMethod.Driver ? "Remind me to install it (no automatic way exists)" : Present ? "Install the program (already installed here, will be left alone)" : "Install the program";
    public bool HasPackages => Item.App.PackageLists.Any(l => l.Kind is not ("vs-components" or "windows-feature"));
    public string PackagesLabel => "Rebuild: " + string.Join(", ", Item.App.PackageLists.Where(l => l.Kind is not ("vs-components" or "windows-feature")).Take(6).Select(l => $"{l.Label} ({l.Items.Count})"));
    public string Subtitle => string.Join("  ·  ", new[] { Item.App.Version, Item.DataBytes > 0 ? Text.Size(Item.DataBytes) : null, Present ? "Already installed" : null }.Where(s => !string.IsNullOrEmpty(s)));
    public string Kind => !Item.Reinstall && Data.Count > 0 ? "Data and settings only" : Display.Compatibility(Item.App.Compatibility);
    public Brush KindBrush => Display.CompatibilityBrush(Item.Reinstall ? Item.App.Compatibility : Compatibility.DataOnly);
    public bool HasFiles => Item.Files.Count > 0;

    [RelayCommand]
    private void ChooseFiles()
    {
        if (Views.FilesWindow.Choose(Item, OnlyFiles) is not { } r) return;
        OnlyFiles = r.Count == Item.Files.Count ? null : r;
        FileChoice = OnlyFiles is null ? null : $"{r.Count:N0} of {Item.Files.Count:N0} files chosen";
        Selected = true;
    }

    public RestoreSelection ToSelection() => new() { ItemId = Item.App.Id, Install = Install && Item.Reinstall, Packages = Packages, Settings = OnlyFiles is null, DataSets = Data.Where(d => d.Selected).Select(d => d.Set.Id).ToList(), OnlyFiles = OnlyFiles };
}

public sealed partial class StepVm(RestoreStep s) : ObservableObject
{
    public RestoreStep Step { get; } = s;
    public string Title => $"{Step.ItemName}: {Step.Title}";
    public string Phase => Step.Phase switch { RestorePhase.DevelopmentEnvironments => "Development environments", RestorePhase.Data => "Your data", RestorePhase.Environment => "Environment variables", _ => Step.Phase.ToString() };
    public string Message => Step.Message;
    public bool HasMessage => Step.Message.Length > 0;
    public string Icon => Step.State switch { StepState.Done or StepState.AlreadyPresent => "\uE73E", StepState.Failed => "\uE711", StepState.NeedsAction => "\uE7BA", StepState.Skipped => "\uE72A", StepState.Running => "\uE895", _ => "\uE823" };
    public Brush Brush => Display.Brush(Step.State switch { StepState.Done or StepState.AlreadyPresent => "Good", StepState.Failed => "Bad", StepState.NeedsAction => "Warn", StepState.Running => "AccentHover", _ => "TextDim" });
    public string State => RestoreEngine.Label(Step.State);
    public bool CanRetry => Step.State is StepState.Failed or StepState.Skipped or StepState.NeedsAction;
    public bool CanSkip => Step.State is StepState.Waiting or StepState.Running;
    public void Update() => OnPropertyChanged(string.Empty);
}

public enum RestoreStage { Find, Locked, Overview, Choose, Progress }

public sealed partial class RestoreVm : PageVm, IRestoreInteraction
{
    private readonly MainVm _main;
    private BackupStore? _store;
    private BackupManifest? _manifest;
    private RestoreEngine? _engine;
    private CancellationTokenSource? _cts;
    private string? _snapshot;
    private FoundBackup? _backup;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsFind), nameof(IsLocked), nameof(IsOverview), nameof(IsChoose), nameof(IsProgress))] public partial RestoreStage Stage { get; set; }
    public bool IsFind => Stage == RestoreStage.Find;
    public bool IsLocked => Stage == RestoreStage.Locked;
    public bool IsOverview => Stage == RestoreStage.Overview;
    public bool IsChoose => Stage == RestoreStage.Choose;
    public bool IsProgress => Stage == RestoreStage.Progress;

    public ObservableCollection<FoundBackup> Found { get; } = [];
    [ObservableProperty] public partial string? Message { get; set; }
    [ObservableProperty] public partial bool Busy { get; set; }
    [ObservableProperty] public partial string BusyText { get; set; } = "";
    public string Password { get; set; } = "";

    public ObservableCollection<KeyValuePair<string, string>> Facts { get; } = [];
    public ObservableCollection<CompatibilityCheck> Checks { get; } = [];
    public ObservableCollection<RestoreItemVm> Items { get; } = [];
    [ObservableProperty] public partial bool Environment { get; set; } = true;
    [ObservableProperty] public partial int Existing { get; set; }
    [ObservableProperty] public partial bool PreferSaved { get; set; }
    public string[] ExistingOptions { get; } = ["Replace existing files and keep a copy of them", "Keep files that are newer on this PC", "Never replace existing files"];
    [ObservableProperty] public partial bool HasUnfinished { get; set; }

    public ObservableCollection<StepVm> Steps { get; } = [];
    [ObservableProperty] public partial double Percent { get; set; }
    [ObservableProperty] public partial string Output { get; set; } = "";
    [ObservableProperty] public partial string Headline { get; set; } = "";
    [ObservableProperty] public partial bool Working { get; set; }
    [ObservableProperty] public partial string? ReportPath { get; set; }
    public bool HasFailed => Steps.Any(s => s.Step.State == StepState.Failed);

    public RestoreVm(MainVm main) { _main = main; main.Services.DrivesChanged += () => { if (Stage == RestoreStage.Find) Shown(); }; }

    public override async void Shown()
    {
        if (Stage != RestoreStage.Find) return;
        var l = await Task.Run(_main.Services.FindBackups);
        Found.Clear();
        foreach (var b in l) Found.Add(b);
        OnPropertyChanged(nameof(NoneFound));
        // Started from the USB drive, or only one backup around: go straight to it.
        if (_main.Services.StartedFromBackup && _manifest is null && l.FirstOrDefault(b => KnownPaths.Same(b.Folder, _main.Services.ProgramFolder)) is { } own) Load(own);
    }
    public bool NoneFound => Found.Count == 0;

    [RelayCommand] private void Browse()
    {
        if (Dialogs.PickFolder("Choose the drive or folder that contains ReInstallX_Backup") is not { } f) return;
        if (BackupStore.Find([f]).FirstOrDefault() is { } b) Load(b); else Message = "There is no finished ReInstallX backup in that folder.";
    }

    [RelayCommand] private void Open(FoundBackup b) => Load(b);

    public async void Load(FoundBackup b, string? snapshot = null)
    {
        if (Working) return;
        _store?.Dispose(); _store = null; _manifest = null; _backup = b; _snapshot = snapshot; Message = null;
        try { _store = BackupStore.Open(b.Folder); } catch (Exception e) { Message = e.Message; Stage = RestoreStage.Find; return; }
        if (_store.IsEncrypted) { Stage = RestoreStage.Locked; return; }
        await ReadAsync();
    }

    [RelayCommand] private async Task Unlock()
    {
        try { var pw = Password; Busy = true; BusyText = "Unlocking…"; await Task.Run(() => _store!.Unlock(pw)); Message = null; await ReadAsync(); }
        catch (WrongPasswordException) { Message = "The password is not correct."; }
        finally { Busy = false; }
    }

    private RestoreOptions Options => new() { StateFolder = _main.Services.RestoreFolder, Existing = (ExistingFiles)Existing, PreferSavedInstallers = PreferSaved, RestoreEnvironment = Environment, PortableTarget = Path.Combine(_main.Services.Platform.Paths.UserProfile, "Apps") };

    private async Task ReadAsync()
    {
        Busy = true; BusyText = "Reading the backup and checking this PC…";
        try
        {
            var store = _store!;
            var (m, checks, present) = await Task.Run(async () =>
            {
                var manifest = store.ReadManifest(_snapshot);
                var installed = new InstalledSoftware(_main.Services.Platform);
                await installed.RefreshAsync(default);
                return (manifest, CompatibilityScan.Run(_main.Services.Platform, manifest, installed, _main.Services.Handlers), manifest.Items.Where(i => installed.Find(i.App, _main.Services.Handlers) is not null).Select(i => i.App.Id).ToHashSet());
            });
            _manifest = m;
            var s = store.Info.Snapshots.First(x => x.Id == m.SnapshotId);
            Facts.Clear(); Checks.Clear(); Items.Clear();
            foreach (var (k, v) in new[] { ("Applications", s.Applications.ToString()), ("Development environments", s.DevelopmentEnvironments.ToString()), ("Backed-up data", Text.Size(s.TotalBytes)), ("Configurations", s.Configurations.ToString()), ("Created", m.CreatedUtc.ToLocalTime().ToString("g")), ("Previous Windows", $"{m.System.WindowsName} {m.System.WindowsVersion}") }) Facts.Add(new(k, v));
            foreach (var c in checks) Checks.Add(c);
            foreach (var i in m.Items.OrderBy(i => i.App.Category).ThenBy(i => i.App.Name)) Items.Add(new(i, present.Contains(i.App.Id)));
            HasUnfinished = RestoreEngine.HasUnfinished(Options, m);
            Stage = RestoreStage.Overview;
        }
        catch (Exception e) { Message = e.Message; Stage = RestoreStage.Find; }
        finally { Busy = false; }
    }

    [RelayCommand] private async Task VerifyAsync()
    {
        Busy = true;
        try
        {
            var bad = await Task.Run(() => BackupVerifier.Verify(_store!, _manifest!, new Progress<VerifyProgress>(p => BusyText = $"Checked {p.Done:N0} of {p.Total:N0} files")));
            for (var i = Checks.Count - 1; i >= 0; i--) if (Checks[i].Name == "Backup integrity") Checks.RemoveAt(i);
            Checks.Insert(0, new("Backup integrity", bad.Count == 0 ? CheckLevel.Ok : CheckLevel.Warning, bad.Count == 0 ? "Every file is intact." : $"{bad.Count} file(s) are damaged and will be reported during restoration: {string.Join(", ", bad.Take(5).Select(b => b.Path))}"));
        }
        catch (Exception e) { Message = e.Message; }
        finally { Busy = false; }
    }

    [RelayCommand] private void Choose() => Stage = RestoreStage.Choose;
    [RelayCommand] private void Back() { Stage = Stage == RestoreStage.Choose ? RestoreStage.Overview : RestoreStage.Find; if (Stage == RestoreStage.Find) { _store?.Dispose(); _store = null; _manifest ??= new(); Shown(); } }
    [RelayCommand] private void SelectAll() { foreach (var i in Items) i.Selected = true; }
    [RelayCommand] private void SelectNone() { foreach (var i in Items) i.Selected = false; }
    [RelayCommand] private void SelectDevelopment() { foreach (var i in Items) i.Selected = i.Item.App.IsDevelopment; }

    [RelayCommand] private async Task Reinstall()
    {
        try { await StartAsync(); }
        catch (Exception e) { Message = "The restoration could not start: " + e.Message; }
    }

    /// <summary>The backup is checked before anything is changed on this PC.</summary>
    private async Task StartAsync()
    {
        if (Working || Busy || _manifest is null) return;
        Message = null;
        var chosen = Items.Where(i => i.Selected).ToList();
        if (chosen.Count == 0 && !Environment) { Message = "Nothing is selected."; Stage = RestoreStage.Choose; return; }
        if (Checks.All(c => c.Name != "Backup integrity")) await VerifyAsync();
        if (Checks.FirstOrDefault(c => c.Name == "Backup integrity") is { Level: not CheckLevel.Ok } damaged && !Dialogs.Ask("Part of the backup is damaged", damaged.Message + "\n\nEverything else can still be restored. Damaged files are skipped and never replace existing ones.", "Restore the rest")) return;
        if (!HasUnfinished) RestoreEngine.Forget(Options, _manifest);
        _engine = new(_main.Services.Platform, _main.Services.Handlers, _store!, _manifest, chosen.Select(i => i.ToSelection()), Options, this);
        Steps.Clear();
        foreach (var s in _engine.Steps) Steps.Add(new(s));
        _engine.StepChanged += s => Application.Current.Dispatcher.BeginInvoke(() => { Steps.FirstOrDefault(v => v.Step == s)?.Update(); Count(); });
        _engine.Output += t => Application.Current.Dispatcher.BeginInvoke(() => Output = t.Trim());
        Stage = RestoreStage.Progress;
        await RunAsync();
    }

    private void Count() => Percent = Steps.Count == 0 ? 100 : 100.0 * Steps.Count(s => s.Step.Finished) / Steps.Count;

    private async Task RunAsync()
    {
        if (Working) return;
        Working = true; ReportPath = null; Headline = "Reinstalling your apps…"; _cts = new(); Count();
        try
        {
            await Task.Run(() => _engine!.RunAsync(_cts.Token));
            var bad = Steps.Count(s => s.Step.State == StepState.Failed);
            var todo = Steps.Count(s => s.Step.State == StepState.NeedsAction);
            Headline = bad + todo == 0 ? "Everything you selected has been restored." : $"Finished. {(bad > 0 ? $"{bad} step(s) failed. " : "")}{(todo > 0 ? $"{todo} need(s) you." : "")}";
            HasUnfinished = false;
        }
        catch (OperationCanceledException) { Headline = "Paused. You can continue at any time, even after a restart."; HasUnfinished = true; }
        catch (Exception e) { Headline = e.Message; }
        finally
        {
            Working = false; Output = ""; _cts.Dispose(); _cts = null;
            foreach (var s in Steps) s.Update();
            Count();
            OnPropertyChanged(nameof(HasFailed));
            try { ReportPath = _engine!.WriteReport(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Headline += " The report could not be written: " + e.Message; }
        }
    }

    [RelayCommand] private void Pause() => _cts?.Cancel();
    [RelayCommand] private Task Resume() => RunAsync();
    [RelayCommand] private Task Retry(StepVm s) { _engine!.Retry(s.Step); return RunAsync(); }
    [RelayCommand] private Task RetryFailed() { foreach (var s in Steps.Where(s => s.Step.State == StepState.Failed)) _engine!.Retry(s.Step); return RunAsync(); }
    [RelayCommand] private void Skip(StepVm s) => _engine!.Skip(s.Step);
    [RelayCommand] private void OpenReport() { if (ReportPath is not null) Dialogs.Open(ReportPath); }
    [RelayCommand] private void Done() { if (!Working) { Stage = RestoreStage.Overview; } }

    private static Task<bool> OnUi(Func<bool> f) => Application.Current.Dispatcher.InvokeAsync(f).Task;
    public Task<bool> InstallOtherVersionAsync(string a, string wanted, string available) => OnUi(() => Dialogs.Ask($"{a}: another version?", $"Your backup had version {wanted}, which can no longer be downloaded. Install {available} instead?", "Install " + (available.Length < 20 ? available : "current version"), "Skip"));
    public Task<bool> RunUnsignedInstallerAsync(string a, string file) => OnUi(() => Dialogs.Ask($"{a}: unsigned installer", $"{file} has no digital signature, so its publisher cannot be confirmed. It is unchanged since your backup was made. Run it only if you trust where it came from.", "Run it", "Skip"));
    public Task<bool> InstallPackageManagerAsync(string name, string source) => OnUi(() => Dialogs.Ask($"Install {name}?", $"Some of your programs came from {name}, which is not on this PC. ReInstallX can install it from {source}.", "Install " + name, "Skip"));
}
