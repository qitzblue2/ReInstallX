using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ReInstallX.App.Services;
using ReInstallX.Core.Backup;

namespace ReInstallX.App.ViewModels;

public sealed partial class NavItem(string name, string icon, PageVm page) : ObservableObject
{
    public string Name { get; } = name;
    public string Icon { get; } = icon;
    public PageVm Page { get; } = page;
    [ObservableProperty] public partial bool Active { get; set; }
}

public sealed partial class MainVm : ObservableObject
{
    public AppServices Services { get; }
    public SelectionModel Selection { get; }
    public IReadOnlyList<NavItem> Nav { get; }
    [ObservableProperty] public partial PageVm? Page { get; set; }
    [ObservableProperty] public partial FoundBackup? Detected { get; set; }
    public ScanVm ScanPage { get; }
    public AppsVm AppsPage { get; }
    public RestoreVm RestorePage { get; }
    public CleanupVm CleanupPage { get; }
    private HashSet<string> _seen = [];

    public MainVm(AppServices s)
    {
        Services = s;
        Selection = new(s);
        ScanPage = new(this); AppsPage = new(this); RestorePage = new(this); CleanupPage = new(this);
        Nav = [new("Dashboard", "\uE80F", new DashboardVm(this)), new("Scan PC", "\uE721", ScanPage), new("Applications", "\uE71D", AppsPage), new("Development Environments", "\uE943", new DevVm(this)),
            new("Backup", "\uE74E", new BackupVm(this)), new("Restore", "\uE777", RestorePage), new("Backup History", "\uE81C", new HistoryVm(this)), new("Cleanup", "\uE74D", CleanupPage), new("Settings", "\uE713", new SettingsVm(this))];
        _seen = Services.FindBackups().Select(b => b.Folder).ToHashSet();
        Go(s.StartedFromBackup ? "Restore" : "Dashboard");
    }

    [RelayCommand] public void Go(string name)
    {
        var n = Nav.First(x => x.Name == name);
        foreach (var x in Nav) x.Active = x == n;
        Page = n.Page;
        n.Page.Shown();
    }

    /// <summary>Called when Windows reports that a drive was connected or removed.</summary>
    public async Task DrivesChangedAsync()
    {
        Services.NotifyDrives();
        var now = await Task.Run(Services.FindBackups);
        var fresh = now.FirstOrDefault(b => !_seen.Contains(b.Folder));
        _seen = now.Select(b => b.Folder).ToHashSet();
        if (fresh is not null) Detected = fresh; else if (Detected is not null && !_seen.Contains(Detected.Folder)) Detected = null;
    }

    [RelayCommand] private void OpenDetected() { var b = Detected!; Detected = null; Go("Restore"); RestorePage.Load(b); }
    [RelayCommand] private void DismissDetected() => Detected = null;
}
