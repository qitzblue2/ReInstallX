using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ReInstallX.App.Services;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Backup;
using ReInstallX.Core.Model;
using ReInstallX.Core.Scanning;
using ReInstallX.Core.Util;
using ReInstallX.Windows;

namespace ReInstallX.App.ViewModels;

public abstract class PageVm : ObservableObject
{
    public virtual void Shown() { }
}

public sealed partial class DashboardVm : PageVm
{
    private readonly MainVm _main;
    public DashboardVm(MainVm main) { _main = main; main.Services.ScanChanged += Refresh; main.Services.DrivesChanged += Refresh; main.Services.HistoryChanged += Refresh; main.Selection.Changed += Refresh; }
    private ScanResult? Scan => _main.Services.Scan;
    public bool IsNew => Scan is null;
    public bool HasScan => Scan is not null;
    public string LastScan => Scan is null ? "Never" : Display.When(Scan.CompletedUtc);
    public string Applications => (Scan?.Items.Count(i => !i.IsDevelopment && i.Category is not (ItemCategory.UserData or ItemCategory.SystemConfigurations or ItemCategory.WindowsComponents or ItemCategory.DriversAndHardware)) ?? 0).ToString();
    public string DevTools => (Scan?.Items.Count(i => i.IsDevelopment) ?? 0).ToString();
    public string BackupSize => Text.Size(_main.Selection.BackupBytes);
    public string Selected => $"{_main.Selection.Chosen.Count()} items selected";
    public string BackupStatus { get; private set; } = "";
    public string BackupDetail { get; private set; } = "";
    public Brush BackupBrush { get; private set; } = Brushes.Transparent;
    public string UsbStatus { get; private set; } = "";
    public string UsbDetail { get; private set; } = "";
    public string? Schedule => _main.Services.Settings.Schedule is { Enabled: true } s ? $"Scheduled {(s.Weekly ? "every " + s.Day : "every day")} at {s.Time}. {s.LastResult ?? "Has not run yet."}" : null;
    public override void Shown() => Refresh();

    private void Refresh()
    {
        var last = _main.Services.Database.Backups().FirstOrDefault();
        var age = last is null ? TimeSpan.MaxValue : DateTime.UtcNow - last.CreatedUtc;
        (BackupStatus, BackupDetail, var key) = last is null ? ("No backup yet", "Create one before you reset Windows.", "Warn")
            : (age.TotalDays < 1 ? "Backed up today" : age.TotalDays < 30 ? $"Backed up {(int)age.TotalDays} day(s) ago" : $"Last backup is {(int)age.TotalDays} days old", $"{last.DriveName}, {Text.Size(last.Summary.TotalBytes)}", age.TotalDays < 30 ? "Good" : "Warn");
        BackupBrush = Display.Brush(key);
        var usb = _main.Services.Platform.Drives.List().Where(d => d.Removable).ToList();
        UsbStatus = usb.Count == 0 ? "Not connected" : "Connected";
        UsbDetail = usb.Count == 0 ? "Connect a USB or external drive." : string.Join(", ", usb.Select(d => $"{d.Label} {d.Root.TrimEnd('\\')} ({Text.Size(d.FreeBytes)} free)"));
        OnPropertyChanged(string.Empty);
    }

    [RelayCommand] private void ScanPc() { _main.Go("Scan PC"); _main.ScanPage.StartCommand.Execute(null); }
    [RelayCommand] private void LoadBackup() => _main.Go("Restore");
    [RelayCommand] private void Backup() => _main.Go("Backup");
    [RelayCommand] private void Review() => _main.Go("Applications");
}

public sealed partial class ScanVm(MainVm main) : PageVm
{
    private CancellationTokenSource? _cts;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StartCommand))] public partial bool Running { get; set; }
    [ObservableProperty] public partial string Stage { get; set; } = "";
    [ObservableProperty] public partial double Percent { get; set; }
    [ObservableProperty] public partial int Found { get; set; }
    [ObservableProperty] public partial string? Error { get; set; }
    public bool HasResult => main.Services.Scan is not null && !Running;
    public string Summary => main.Services.Scan is { } s ? $"{s.Items.Count} items found on {Display.When(s.CompletedUtc)}." : "";
    public IEnumerable<KeyValuePair<string, string>> Counts => main.Services.Scan?.Items.GroupBy(i => i.Category).OrderBy(g => g.Key).Select(g => KeyValuePair.Create(Display.Category(g.Key), g.Count().ToString())).Append(KeyValuePair.Create("Environment Variables", main.Services.Scan.Environment.Count(e => !e.WindowsDefault).ToString())) ?? [];
    public IReadOnlyList<string> Warnings => main.Services.Scan?.Warnings ?? [];
    public bool HasWarnings => Warnings.Count > 0 && !Running;
    public override void Shown() => OnPropertyChanged(string.Empty);

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        Running = true; Error = null; Percent = 0; _cts = new();
        OnPropertyChanged(string.Empty);
        try { await main.Services.RunScanAsync(new Progress<ScanProgress>(p => { Stage = p.Stage; Percent = 100.0 * p.Step / p.Total; Found = p.ItemsFound; }), _cts.Token); }
        catch (OperationCanceledException) { Stage = "Scan stopped."; }
        catch (Exception e) { Error = "The scan could not be completed. " + e.Message; }
        finally { Running = false; _cts.Dispose(); _cts = null; OnPropertyChanged(string.Empty); }
    }
    private bool CanStart() => !Running;
    [RelayCommand] private void Stop() => _cts?.Cancel();
    [RelayCommand] private void Continue() => main.Go("Applications");
}

public sealed record CategoryFilter(string Label, string Icon, ItemCategory? Category, string Count);

public sealed partial class AppsVm : PageVm
{
    private readonly MainVm _main;
    public ICollectionView? View { get; private set; }
    public ObservableCollection<CategoryFilter> Categories { get; } = [];
    public string[] Filters { get; } = ["All compatibility levels", .. Enum.GetValues<Compatibility>().Select(Display.Compatibility)];
    public string[] Sorts { get; } = ["Sort by name", "Sort by size"];
    [ObservableProperty] public partial CategoryFilter? Category { get; set; }
    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial int Filter { get; set; }
    [ObservableProperty] public partial int Sort { get; set; }
    [ObservableProperty] public partial ItemVm? Current { get; set; }
    public string Totals => $"{_main.Selection.Chosen.Count()} items selected, about {Text.Size(_main.Selection.BackupBytes)} to copy";
    public bool Empty => _main.Services.Scan is null;

    public AppsVm(MainVm main) { _main = main; main.Selection.Rebuilt += Rebuild; main.Selection.Changed += () => OnPropertyChanged(nameof(Totals)); Rebuild(); }

    private void Rebuild()
    {
        var items = _main.Selection.Items;
        View = new ListCollectionView(items) { Filter = o => Match((ItemVm)o) };
        Categories.Clear();
        Categories.Add(new("Everything", "\uE71D", null, items.Count.ToString()));
        foreach (var c in Enum.GetValues<ItemCategory>()) Categories.Add(new(Display.Category(c), Display.CategoryIcon(c), c, items.Count(i => i.App.Category == c).ToString()));
        Category = Categories[0];
        OnSortChanged(Sort);
        OnPropertyChanged(string.Empty);
        View.MoveCurrentToFirst();
        Current = View.CurrentItem as ItemVm;
    }

    private bool Match(ItemVm i) => (Category?.Category is null || i.App.Category == Category.Category) && (Filter <= 0 || !i.IsVariable && (int)i.App.Compatibility == Filter - 1)
        && (Search.Length == 0 || i.Name.Contains(Search, StringComparison.CurrentCultureIgnoreCase) || i.Subtitle.Contains(Search, StringComparison.CurrentCultureIgnoreCase));

    partial void OnCategoryChanged(CategoryFilter? value) => View?.Refresh();
    partial void OnSearchChanged(string value) => View?.Refresh();
    partial void OnFilterChanged(int value) => View?.Refresh();
    partial void OnSortChanged(int value)
    {
        if (View is null) return;
        View.SortDescriptions.Clear();
        if (value == 1) View.SortDescriptions.Add(new("App.SizeBytes", ListSortDirection.Descending));
        View.SortDescriptions.Add(new(nameof(ItemVm.Name), ListSortDirection.Ascending));
    }

    [RelayCommand] private void SelectShown() => _main.Selection.SetAll(View!.Cast<ItemVm>().ToList(), true);
    [RelayCommand] private void ClearShown() => _main.Selection.SetAll(View!.Cast<ItemVm>().ToList(), false);
    [RelayCommand] private void Next() => _main.Go("Backup");
    [RelayCommand] private void Scan() => _main.Go("Scan PC");
}

public sealed record DevGroup(string Title, string Summary, List<ItemVm> Items);

public sealed partial class DevVm : PageVm
{
    private readonly MainVm _main;
    public List<DevGroup> Groups { get; private set; } = [];
    public bool Empty => Groups.Count == 0;
    public DevVm(MainVm main) { _main = main; main.Selection.Rebuilt += Rebuild; Rebuild(); }

    private void Rebuild()
    {
        static string Family(AppItem a) => a.HandlerId switch { "java" or "maven" or "gradle" => "Java", "python" => "Python", "nodejs" or "nvm-windows" or "bun" or "pnpm" => "Node.js and JavaScript", "dotnet" or "visual-studio" => ".NET and Visual Studio", "wsl" => "Linux on Windows (WSL)", _ => a.Category == ItemCategory.ProgrammingLanguages ? "Other languages" : "Development tools" };
        var order = new[] { "Java", "Python", "Node.js and JavaScript", ".NET and Visual Studio", "Other languages", "Linux on Windows (WSL)", "Development tools" };
        var variables = _main.Services.Scan?.Environment.Where(e => e.Development && !e.Sensitive).ToList() ?? [];
        Groups = _main.Selection.Items.Where(i => i.App.IsDevelopment || i.App.HandlerId == "dotnet").GroupBy(i => Family(i.App)).OrderBy(g => Array.IndexOf(order, g.Key))
            .Select(g => new DevGroup(g.Key, string.Join("  ·  ", variables.Where(v => g.Key switch { "Java" => v.Name.StartsWith("JAVA") || v.Name.StartsWith("M2") || v.Name.StartsWith("MAVEN") || v.Name.StartsWith("GRADLE"), "Python" => v.Name.StartsWith("PYTHON") || v.Name.StartsWith("CONDA"), "Node.js and JavaScript" => v.Name.StartsWith("NODE") || v.Name.StartsWith("NVM") || v.Name.StartsWith("NPM") || v.Name.StartsWith("PNPM"), ".NET and Visual Studio" => v.Name.StartsWith("DOTNET"), _ => false }).Select(v => $"{v.Name} = {v.Value}")), g.ToList())).ToList();
        OnPropertyChanged(string.Empty);
    }

    [RelayCommand] private void SelectGroup(DevGroup g) => _main.Selection.SetAll(g.Items, true);
    [RelayCommand] private void ClearGroup(DevGroup g) => _main.Selection.SetAll(g.Items, false);
    [RelayCommand] private void Details(ItemVm i) { _main.Go("Applications"); _main.AppsPage.Category = _main.AppsPage.Categories[0]; _main.AppsPage.Search = ""; _main.AppsPage.Current = i; }
    [RelayCommand] private void Scan() => _main.Go("Scan PC");
}

public sealed record DestinationVm(string Path, string Name, string Detail, string Icon, double UsedPercent, DriveDetails? Drive);

public sealed partial class BackupVm : PageVm
{
    private readonly MainVm _main;
    private CancellationTokenSource? _cts;
    public ObservableCollection<DestinationVm> Destinations { get; } = [];
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CreateCommand))] public partial DestinationVm? Destination { get; set; }
    [ObservableProperty] public partial bool Encrypt { get; set; }
    [ObservableProperty] public partial bool Credentials { get; set; }
    public string Password { get; set; } = "";
    public string Repeat { get; set; } = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(CreateCommand))] public partial bool Running { get; set; }
    [ObservableProperty] public partial string Phase { get; set; } = "";
    [ObservableProperty] public partial string CurrentFile { get; set; } = "";
    [ObservableProperty] public partial double Percent { get; set; }
    [ObservableProperty] public partial string Amount { get; set; } = "";
    [ObservableProperty] public partial string? Message { get; set; }
    [ObservableProperty] public partial Brush MessageBrush { get; set; } = Brushes.Transparent;
    [ObservableProperty] public partial string? Preview { get; set; }
    public string Totals => $"{_main.Selection.Chosen.Count()} items, about {Text.Size(_main.Selection.BackupBytes)} of files" + (_main.Selection.Chosen.Count(i => i.SaveInstaller) is > 0 and var n ? $", plus {n} installer(s)" : "");
    public string? LauncherNote => _main.Services.LauncherPath is null ? "This is a development build, so ReInstallX.exe itself is not copied to the drive." : null;

    public BackupVm(MainVm main) { _main = main; main.Services.DrivesChanged += LoadDrives; main.Selection.Changed += () => OnPropertyChanged(nameof(Totals)); LoadDrives(); }
    public override void Shown() { LoadDrives(); OnPropertyChanged(nameof(Totals)); }

    private void LoadDrives()
    {
        if (Running) return;
        var old = Destination?.Path;
        var custom = Destinations.Where(d => d.Drive is null).ToList();
        Destinations.Clear();
        foreach (var d in _main.Services.Platform.Drives.List().OrderByDescending(d => d.Removable))
            Destinations.Add(new(d.Root, $"{(d.Label.Length > 0 ? d.Label : d.Kind)} ({d.Root.TrimEnd('\\')})", $"{d.Kind}, {d.Format}. {Text.Size(d.FreeBytes)} free of {Text.Size(d.TotalBytes)}" + (KnownPaths.Same(d.Root, _main.Services.Platform.Paths.SystemDrive) ? ". Windows is on this drive and a reset may erase it." : d.Format is "FAT32" or "FAT" ? ". Files over 4 GB do not fit on FAT32." : ""),
                d.Kind == "Network" ? "\uE968" : d.Removable ? "\uE88E" : "\uEDA2", 100.0 * (d.TotalBytes - d.FreeBytes) / Math.Max(1, d.TotalBytes), d));
        foreach (var c in custom) Destinations.Add(c);
        Destination = Destinations.FirstOrDefault(d => d.Path == old) ?? Destinations.FirstOrDefault(d => d.Drive?.Removable == true);
    }

    [RelayCommand] private void PickFolder() { if (Dialogs.PickFolder("Choose a folder or network location") is { } f) { var d = new DestinationVm(f, f, "Chosen folder", "\uE8B7", 0, null); Destinations.Add(d); Destination = d; } }

    private bool Ready(out string? password)
    {
        password = Encrypt ? Password : null;
        var problem = _main.Services.Scan is null ? "Scan this PC first." : !_main.Selection.Chosen.Any() ? "Nothing is selected yet. Choose what to keep on the Applications page." : Destination is null ? "Choose where to save the backup."
            : Encrypt && Password.Length < 8 ? "Choose a password with at least 8 characters." : Encrypt && Password != Repeat ? "The two passwords are not the same." : Credentials && !Encrypt ? "Credentials can only be saved in an encrypted backup." : null;
        Show(problem, "Warn");
        return problem is null;
    }

    private void Show(string? text, string brush) { Message = text; MessageBrush = Display.Brush(brush); }

    [RelayCommand]
    private async Task PreviewAsync()
    {
        if (!Ready(out var pw)) return;
        var sel = _main.Selection.Save();
        var o = _main.Services.BackupOptions(Destination!.Path, pw, Credentials);
        Preview = "Making the list…";
        var plan = await Task.Run(() => BackupPlanner.Plan(_main.Services.Scan!, sel, o, _main.Services.Platform.Paths));
        var groups = plan.Files.GroupBy(f => $"{f.Item.Name}: {f.Set.Label}").Select(g => (g.Key, N: g.Count(), Size: g.Sum(f => f.Size))).OrderByDescending(g => g.Size).ToList();
        Preview = $"{plan.Files.Count:N0} files, {Text.Size(plan.TotalBytes)} before compression\n\n" + string.Join("\n", groups.Take(200).Select(g => $"{Text.Size(g.Size),10}   {g.N,7:N0} files   {g.Key}"))
            + (plan.Skipped.Count == 0 ? "" : $"\n\nLeft out ({plan.Skipped.Count:N0}):\n" + string.Join("\n", plan.Skipped.Take(300).Select(s => $"{s.Path}\n      {s.Reason}")));
    }
    [RelayCommand] private void ClosePreview() => Preview = null;

    [RelayCommand(CanExecute = nameof(CanCreate))]
    private async Task CreateAsync()
    {
        if (!Ready(out var pw)) return;
        var running = _main.Services.Platform.System.RunningProcesses();
        var open = _main.Selection.Chosen.Where(i => i.Data.Any(d => d.Selected) && i.App.Processes.Any(running.Contains)).Select(i => i.Name).ToList();
        if (open.Count > 0 && !Dialogs.Ask("Close these programs first", $"{string.Join(", ", open)}\n\nFiles of a running program can be incomplete or locked. Close them for a reliable copy, or continue anyway. Files that cannot be read are listed at the end.", "Continue")) return;
        if (Credentials && !Dialogs.Ask("Include passwords and keys?", "Saved logins, SSH keys and tokens will be part of this backup. Anyone who has the drive and the password can use them.\n\nPasswords saved in Chrome and Edge are never included, because Windows locks them to this PC.", "Include them")) return;
        var sel = _main.Selection.Save();
        var o = _main.Services.BackupOptions(Destination!.Path, pw, Credentials);
        Running = true; _cts = new(); Percent = 0; Preview = null;
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var progress = new Progress<BackupProgress>(p => { Phase = p.Phase; CurrentFile = p.Current; Percent = p.BytesTotal > 0 ? 100.0 * p.BytesDone / p.BytesTotal : 0; Amount = p.BytesTotal > 0 ? $"{Text.Size(p.BytesDone)} of {Text.Size(p.BytesTotal)}, {p.FilesDone:N0} of {p.FilesTotal:N0} files" : ""; });
            var r = await Task.Run(() => new BackupEngine(_main.Services.Platform, _main.Services.Handlers).RunAsync(_main.Services.Scan!, sel, o, progress, _cts.Token));
            Phase = "Checking the backup";
            var problems = await Task.Run(() => { using var store = BackupStore.Open(r.Folder, pw); return BackupVerifier.Verify(store, r.Manifest, new Progress<VerifyProgress>(p => { CurrentFile = p.Current; Percent = 100.0 * p.Done / Math.Max(1, p.Total); }), _cts.Token); });
            _main.Services.RecordBackup(r);
            Show(problems.Count == 0 ? $"Backup complete and checked. {r.Summary.Files:N0} files, {Text.Size(r.Summary.TotalBytes)} ({Text.Size(r.Summary.AddedBytes)} newly written) in {watch.Elapsed.TotalMinutes:0.#} minutes.\nSaved in {r.Folder}." + (r.Summary.Skipped > 0 ? $"\n{r.Summary.Skipped:N0} item(s) were left out. The reasons are listed under Backup History." : "") + (r.Warnings.Count > 0 ? "\n" + string.Join("\n", r.Warnings) : "")
                : $"The backup was written, but {problems.Count} file(s) could not be read back correctly. The drive may be failing. Use another drive before you reset Windows.\n{string.Join("\n", problems.Take(5).Select(p => p.Path))}", problems.Count == 0 ? "Good" : "Bad");
        }
        catch (OperationCanceledException) { Show("Backup stopped. Finished parts are kept, so the next backup continues from here.", "Warn"); }
        catch (WrongPasswordException) { Show("This drive already holds an encrypted backup of this PC with a different password. Enter that password to add to it.", "Bad"); }
        catch (Exception e) { Show(e.Message, "Bad"); }
        finally { Running = false; _cts.Dispose(); _cts = null; LoadDrives(); }
    }
    private bool CanCreate() => !Running && Destination is not null;
    [RelayCommand] private void Stop() => _cts?.Cancel();
}

public sealed partial class SnapshotVm(FoundBackup backup, SnapshotSummary s, string drive) : ObservableObject
{
    public FoundBackup Backup { get; } = backup;
    public SnapshotSummary Summary { get; } = s;
    public string Title => Display.When(Summary.CreatedUtc);
    public string Detail => $"{drive}  ·  {Backup.Info.MachineName}  ·  {Summary.Applications} applications, {Summary.DevelopmentEnvironments} development tools, {Summary.Files:N0} files  ·  {Text.Size(Summary.TotalBytes)} ({Text.Size(Summary.AddedBytes)} new)" + (Backup.Info.Encryption is null ? "" : "  ·  Encrypted");
    [ObservableProperty] public partial string? Status { get; set; }
    [ObservableProperty] public partial bool Busy { get; set; }
}

public sealed partial class HistoryVm : PageVm
{
    private readonly MainVm _main;
    public ObservableCollection<SnapshotVm> Snapshots { get; } = [];
    public ObservableCollection<string> Offline { get; } = [];
    public bool Empty => Snapshots.Count == 0 && Offline.Count == 0;
    public bool HasOffline => Offline.Count > 0;
    [ObservableProperty] public partial string? Report { get; set; }
    public HistoryVm(MainVm main) { _main = main; main.Services.HistoryChanged += Shown; main.Services.DrivesChanged += Shown; }

    public override async void Shown()
    {
        var (found, drives, past) = await Task.Run(() => (_main.Services.FindBackups(), _main.Services.Platform.Drives.List(), _main.Services.Database.Backups()));
        Snapshots.Clear(); Offline.Clear();
        foreach (var (b, s) in found.SelectMany(b => b.Info.Snapshots.Select(s => (b, s))).OrderByDescending(x => x.s.CreatedUtc)) Snapshots.Add(new(b, s, drives.FirstOrDefault(d => b.Folder.StartsWith(d.Root)) is { } d ? $"{(d.Label.Length > 0 ? d.Label : d.Kind)} ({d.Root.TrimEnd('\\')})" : b.Folder));
        foreach (var p in past.Where(p => Snapshots.All(s => s.Summary.Id != p.SnapshotId))) Offline.Add($"{Display.When(p.CreatedUtc)} on {p.DriveName}, {Text.Size(p.Summary.TotalBytes)}");
        OnPropertyChanged(string.Empty);
    }

    private BackupStore? Open(SnapshotVm s)
    {
        if (s.Backup.Info.Encryption is null) return BackupStore.Open(s.Backup.Folder);
        while (Views.PasswordWindow.Ask() is { } pw)
            try { return BackupStore.Open(s.Backup.Folder, pw); } catch (WrongPasswordException) { Dialogs.Tell("Wrong password", "The password is not correct. Please try again."); }
        return null;
    }

    private async Task Work(SnapshotVm s, string start, Func<BackupStore, Task> action)
    {
        if (s.Busy) return;
        s.Busy = true;
        try { using var store = Open(s); if (store is null) return; s.Status = start; await action(store); }
        catch (Exception e) { s.Status = e.Message; }
        finally { s.Busy = false; }
    }

    [RelayCommand] private Task Verify(SnapshotVm s) => Work(s, "Checking every file…", async store =>
    {
        var progress = new Progress<VerifyProgress>(p => { if (p.Done < p.Total) s.Status = $"Checked {p.Done:N0} of {p.Total:N0} files"; });
        var bad = await Task.Run(() => BackupVerifier.Verify(store, store.ReadManifest(s.Summary.Id), progress));
        await Task.Delay(50);
        s.Status = bad.Count == 0 ? "Every file is intact." : $"{bad.Count} file(s) are damaged or missing.";
        if (bad.Count > 0) Report = "Damaged or missing\n\n" + string.Join("\n", bad.Select(b => $"{b.Path}\n      {b.Message}"));
    });

    [RelayCommand] private Task Compare(SnapshotVm s) => Work(s, "Comparing with this PC…", async store =>
    {
        if (_main.Services.Scan is not { } scan) { s.Status = "Scan this PC first, then compare."; return; }
        var c = await Task.Run(() => BackupComparer.Compare(scan, store.ReadManifest(s.Summary.Id), _main.Services.Platform.Paths));
        string List(string title, IEnumerable<string> l) { var a = l.ToList(); return $"{title} ({a.Count})\n" + (a.Count == 0 ? "   none\n" : string.Concat(a.Select(x => "   " + x + "\n"))) + "\n"; }
        string Change(ChangedData d) => $"{d.Application}, {d.Label}: {d.Changed} changed, {d.Added} new, {d.Removed} removed";
        Report = $"This PC (scanned {Display.When(scan.CompletedUtc)}) compared with the backup from {s.Title}\n\n" + List("New applications", c.NewApplications.Select(a => $"{a.Name} {a.Version}")) + List("Removed applications", c.RemovedApplications.Select(a => $"{a.Name} {a.Version}")) + List("Updated applications", c.UpdatedApplications.Select(a => $"{a.Now.Name}: {a.Then.Version} → {a.Now.Version}")) + List("Changed configurations", c.ChangedConfigurations.Select(Change)) + List("Changed application data", c.ChangedData.Select(Change));
        s.Status = null;
    });

    [RelayCommand] private Task Skipped(SnapshotVm s) => Work(s, "Reading…", async store =>
    {
        var m = await Task.Run(() => store.ReadManifest(s.Summary.Id));
        Report = $"Left out of the backup from {s.Title} ({m.Skipped.Count:N0})\n\n" + (m.Skipped.Count == 0 ? "Nothing was left out." : string.Join("\n", m.Skipped.Select(x => $"{x.Path}\n      {x.Reason}")));
        s.Status = null;
    });

    [RelayCommand] private Task Delete(SnapshotVm s) => Work(s, "Removing…", async store =>
    {
        if (!Dialogs.Ask("Delete this version?", $"The backup version from {s.Title} is removed from the drive. Files that other versions still need are kept.", "Delete version")) { s.Status = null; return; }
        await Task.Run(() => store.DeleteSnapshot(s.Summary.Id));
        _main.Services.Database.RemoveBackup(s.Summary.Id);
        _main.Services.NotifyHistory();
    });

    [RelayCommand] private void Restore(SnapshotVm s) { _main.Go("Restore"); _main.RestorePage.Load(s.Backup, s.Summary.Id); }
    [RelayCommand] private void CloseReport() => Report = null;
}

public sealed partial class SettingsVm : PageVm
{
    private readonly MainVm _main;
    private ReInstallX.Core.Storage.AppSettings S => _main.Services.Settings;
    public SettingsVm(MainVm main) => _main = main;
    public string PortableFolders { get => string.Join(Environment.NewLine, S.PortableFolders); set { S.PortableFolders = Lines(value); Save(); } }
    public string ProjectFolders { get => string.Join(Environment.NewLine, S.ProjectFolders); set { S.ProjectFolders = Lines(value); Save(); } }
    public string Exclusions { get => string.Join(Environment.NewLine, S.Exclusions); set { S.Exclusions = Lines(value); Save(); } }
    public bool ScanSecondaryDrives { get => S.ScanSecondaryDrives; set { S.ScanSecondaryDrives = value; Save(); } }
    public bool IncludeCaches { get => S.IncludeCaches; set { S.IncludeCaches = value; Save(); } }
    public int[] KeepOptions { get; } = [1, 2, 3, 5, 10, 20, 0];
    public int KeepVersions { get => S.KeepVersions; set { S.KeepVersions = value; Save(); } }
    public string Version => "ReInstallX " + typeof(SettingsVm).Assembly.GetName().Version?.ToString(3);
    public string HandlerText => $"{_main.Services.Handlers.All.Count} application rules are loaded. Add your own as JSON files; the format is described in the README.";

    public bool Scheduled { get => S.Schedule.Enabled; set { S.Schedule.Enabled = value; OnPropertyChanged(); } }
    public int Frequency { get => S.Schedule.Weekly ? 1 : 0; set { S.Schedule.Weekly = value == 1; OnPropertyChanged(); OnPropertyChanged(nameof(IsWeekly)); } }
    public bool IsWeekly => S.Schedule.Weekly;
    public DayOfWeek[] Days { get; } = Enum.GetValues<DayOfWeek>();
    public DayOfWeek Day { get => S.Schedule.Day; set => S.Schedule.Day = value; }
    public string Time { get => S.Schedule.Time; set => S.Schedule.Time = value; }
    public List<DestinationVm> Drives { get; private set; } = [];
    [ObservableProperty] public partial DestinationVm? Drive { get; set; }
    public string SchedulePassword { get; set; } = "";
    [ObservableProperty] public partial string? ScheduleMessage { get; set; }

    public override void Shown()
    {
        Drives = _main.Services.Platform.Drives.List().Where(d => !KnownPaths.Same(d.Root, _main.Services.Platform.Paths.SystemDrive)).Select(d => new DestinationVm(d.Root, $"{(d.Label.Length > 0 ? d.Label : d.Kind)} ({d.Root.TrimEnd('\\')})", d.Kind, "", 0, d)).ToList();
        Drive = Drives.FirstOrDefault(d => d.Drive!.Serial is not null && d.Drive.Serial == S.Schedule.DriveSerial);
        ScheduleMessage = S.Schedule.LastResult;
        OnPropertyChanged(string.Empty);
    }

    private static List<string> Lines(string s) => s.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
    private void Save() { _main.Services.SaveSettings(); OnPropertyChanged(string.Empty); }

    [RelayCommand]
    private async Task ApplyScheduleAsync()
    {
        try
        {
            if (S.Schedule.Enabled)
            {
                if (!TimeOnly.TryParse(Time, System.Globalization.CultureInfo.InvariantCulture, out var t)) { ScheduleMessage = "Enter the time as hours and minutes, for example 18:30."; return; }
                S.Schedule.Time = t.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                if (Drive is null) { ScheduleMessage = "Connect and choose the backup drive first."; return; }
                if (_main.Services.LauncherPath is not { } exe) { ScheduleMessage = "Scheduling needs the published ReInstallX.exe, not a development build."; return; }
                if (_main.Services.Platform.Drives.List().Any(d => d.Removable && exe.StartsWith(d.Root, StringComparison.OrdinalIgnoreCase))) { ScheduleMessage = "ReInstallX is running from an external drive. Install or copy it to this PC first, then set the schedule."; return; }
                if (_main.Selection.Save().Count == 0) { ScheduleMessage = "Choose what to back up on the Applications page first."; return; }
                (S.Schedule.DriveSerial, S.Schedule.Destination) = (Drive.Drive!.Serial, Drive.Path);
                S.Schedule.ProtectedPassword = SchedulePassword.Length > 0 ? WindowsSecret.Protect(SchedulePassword) : null;
                await BackupSchedule.ApplyAsync(S.Schedule, exe, _main.Services.Platform.Processes);
                ScheduleMessage = $"Scheduled {(IsWeekly ? "every " + Day : "every day")} at {Time}. It uses your current selection and only runs while you are signed in.";
            }
            else { await BackupSchedule.ApplyAsync(S.Schedule, "", _main.Services.Platform.Processes); ScheduleMessage = "Scheduled backups are off."; }
            _main.Services.SaveSettings();
        }
        catch (Exception e) { ScheduleMessage = e.Message; }
    }

    [RelayCommand] private void OpenHandlers() => Dialogs.Open(_main.Services.HandlerFolder);
    [RelayCommand] private void OpenData() => Dialogs.Open(_main.Services.DataFolder);
}
