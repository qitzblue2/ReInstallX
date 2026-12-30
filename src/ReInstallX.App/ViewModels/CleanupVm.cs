using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ReInstallX.App.Services;
using ReInstallX.Core.Cleanup;
using ReInstallX.Core.Restore;
using ReInstallX.Core.Scanning;
using ReInstallX.Core.Util;

namespace ReInstallX.App.ViewModels;

/// <summary>One line that can be ticked for removal.</summary>
public sealed partial class CleanupLine(string title, string detail, long bytes, bool selected, object source, Action changed) : ObservableObject
{
    public string Title { get; } = title;
    public string Detail { get; } = detail;
    public long Bytes { get; } = bytes;
    public string Size => Bytes > 0 ? Text.Size(Bytes) : "Size unknown";
    public object Source { get; } = source;
    [ObservableProperty] public partial bool Selected { get; set; } = selected;
    partial void OnSelectedChanged(bool value) => changed();
}

public sealed record CleanupOutcome(string Title, string Message, Brush Brush);

public sealed partial class CleanupVm(MainVm main) : PageVm
{
    private static readonly int[] Days = [30, 90, 180, 365];
    private CancellationTokenSource? _cts;
    private AppUsage? _usage;

    public string[] Periods { get; } = ["1 month", "3 months", "6 months", "1 year"];
    [ObservableProperty] public partial int Period { get; set; }
    public ObservableCollection<CleanupLine> Apps { get; } = [];
    public ObservableCollection<CleanupLine> Uncertain { get; } = [];
    public ObservableCollection<CleanupLine> Files { get; } = [];
    public ObservableCollection<CleanupLine> Downloads { get; } = [];
    public ObservableCollection<CleanupOutcome> Outcomes { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanLook), nameof(ShowResults))] public partial bool Busy { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowResults))] public partial bool Looked { get; set; }
    [ObservableProperty] public partial string Stage { get; set; } = "";
    [ObservableProperty] public partial string? Message { get; set; }
    public bool CanLook => !Busy;
    public bool ShowResults => Looked && !Busy;
    public bool NoApps => Apps.Count == 0;
    public bool HasUncertain => Uncertain.Count > 0;
    public bool NoFiles => Files.Count == 0;
    public bool HasDownloads => Downloads.Count > 0;
    public bool HasOutcomes => Outcomes.Count > 0;
    public string NoAppsText => _usage is { HasRecords: false } ? "Windows is set not to record which programs you start, so unused ones cannot be recognised. They are all listed below." : $"No application was found that you have certainly not used for {Periods[Period]}.";
    public string Total
    {
        get
        {
            var chosen = Chosen.ToList();
            return chosen.Count == 0 ? "Nothing is selected" : $"{chosen.Count} selected, about {Text.Size(chosen.Sum(c => c.Bytes))}";
        }
    }
    private IEnumerable<CleanupLine> Chosen => Apps.Concat(Uncertain).Concat(Files).Concat(Downloads).Where(l => l.Selected);
    private void Changed() => OnPropertyChanged(nameof(Total));

    partial void OnPeriodChanged(int value) { if (Looked && !Busy) _ = Run(FindAsync); }

    [RelayCommand] private Task Look() { Outcomes.Clear(); return Run(FindAsync); }
    [RelayCommand] private void Stop() => _cts?.Cancel();
    [RelayCommand] private void Backup() => main.Go("Applications");
    [RelayCommand] private void Storage() => Dialogs.Open("ms-settings:storagesense");
    [RelayCommand] private void Installed() => Dialogs.Open("ms-settings:appsfeatures");

    private async Task Run(Func<CancellationToken, Task> work)
    {
        if (Busy) return;
        Busy = true; Message = null; _cts = new();
        try { await work(_cts.Token); }
        catch (OperationCanceledException) { Message = "Stopped."; }
        catch (Exception e) { Message = e.Message; }
        finally { Busy = false; _cts.Dispose(); _cts = null; OnPropertyChanged(string.Empty); }
    }

    private async Task FindAsync(CancellationToken ct)
    {
        var s = main.Services;
        if (s.Scan is null || DateTime.UtcNow - s.Scan.CompletedUtc > TimeSpan.FromDays(1))
            await s.RunScanAsync(new Progress<ScanProgress>(p => { if (Busy) Stage = p.Stage; }), ct);
        Stage = "Checking when your applications were last used";
        var age = TimeSpan.FromDays(Days[Period]);
        var now = DateTime.UtcNow;
        var cleaner = new FileCleaner(s.Platform);
        var (usage, apps, groups, downloads) = await Task.Run(() =>
        {
            var u = new AppUsage(s.Platform);
            return (u, u.FindUnused(s.Scan!.Items, age, now), cleaner.Find(now, ct), cleaner.OldDownloads(age, now));
        }, ct);
        _usage = usage;
        foreach (var l in new[] { Apps, Uncertain, Files, Downloads }) l.Clear();
        foreach (var a in apps)
        {
            var used = a.LastUsed is { } t ? "Last used " + t.ToLocalTime().ToString("d MMMM yyyy") : null;
            var line = new CleanupLine(a.App.Name, string.Join("  ·  ", new[] { a.App.Publisher, used, a.Caution }.Where(x => !string.IsNullOrEmpty(x))), a.App.SizeBytes, a.Suggested, a, Changed);
            (a.Suggested ? Apps : Uncertain).Add(line);
        }
        foreach (var g in groups) Files.Add(new(g.Label, $"{g.Count:N0} files  ·  {g.Description}", g.Bytes, g.Selected, g, Changed));
        foreach (var d in downloads) Downloads.Add(new(Path.GetFileName(d.Path), "Last changed " + d.ModifiedUtc.ToLocalTime().ToString("d MMMM yyyy"), d.Size, false, d, Changed));
        Looked = true;
    }

    [RelayCommand]
    private Task Clean()
    {
        var chosen = Chosen.ToList();
        if (chosen.Count == 0) { Message = "Tick what you want to remove first."; return Task.CompletedTask; }
        if (!Dialogs.Ask("Remove what you selected?", Question(chosen), "Remove")) return Task.CompletedTask;
        Outcomes.Clear();
        return Run(ct => CleanAsync(chosen, ct));
    }

    private static string Question(List<CleanupLine> chosen)
    {
        string List(string title, IEnumerable<CleanupLine> l) { var a = l.ToList(); return a.Count == 0 ? "" : $"{title}\n" + string.Concat(a.Select(x => $"   •  {x.Title} ({x.Size})\n")) + "\n"; }
        return List("Applications that will be uninstalled:", chosen.Where(c => c.Source is UnusedApp)) + List("Deleted for good:", chosen.Where(c => c.Source is CleanupGroup)) + List("Moved to the Recycle Bin:", chosen.Where(c => c.Source is CleanupFile))
            + (chosen.Any(c => c.Source is UnusedApp) ? "Uninstalling cannot be undone. Some uninstallers ask you questions or for administrator permission. If you may want an application back, back it up first." : "");
    }

    private async Task CleanAsync(List<CleanupLine> chosen, CancellationToken ct)
    {
        var platform = main.Services.Platform;
        var cleaner = new FileCleaner(platform);
        var remover = new AppRemover(platform);
        var gone = new HashSet<string>();
        long freed = 0;
        void Say(string title, string message, string brush) { Outcomes.Add(new(title, message, Display.Brush(brush))); OnPropertyChanged(nameof(HasOutcomes)); }
        try
        {
            // The bin is emptied before anything new is put into it.
            foreach (var l in chosen.Where(c => c.Source is CleanupGroup))
            {
                ct.ThrowIfCancellationRequested();
                Stage = "Cleaning: " + l.Title;
                try
                {
                    var r = await Task.Run(() => cleaner.Clean((CleanupGroup)l.Source, ct), ct);
                    freed += r.Bytes;
                    Say(l.Title, r.Note ?? $"{Text.Size(r.Bytes)} freed." + (r.InUse > 0 ? $" {r.InUse:N0} files are in use and were left." : ""), r.Note is null ? "Good" : "Warn");
                }
                catch (IOException e) { Say(l.Title, e.Message, "Bad"); }
            }
            var downloads = chosen.Select(c => c.Source).OfType<CleanupFile>().ToList();
            if (downloads.Count > 0)
            {
                Stage = "Moving old downloads to the Recycle Bin";
                var r = await Task.Run(() => cleaner.Recycle(downloads), ct);
                Say("Old downloads", $"{r.Removed:N0} moved to the Recycle Bin. Empty it to free {Text.Size(r.Bytes)}." + (r.InUse > 0 ? $" {r.InUse:N0} could not be moved." : ""), r.InUse == 0 ? "Good" : "Warn");
            }
            foreach (var l in chosen.Where(c => c.Source is UnusedApp))
            {
                ct.ThrowIfCancellationRequested();
                Stage = "Uninstalling " + l.Title + ". Follow its uninstaller if it opens a window.";
                var app = ((UnusedApp)l.Source).App;
                var r = await Task.Run(() => remover.RemoveAsync(app, ct), ct);
                if (r.State is StepState.Done or StepState.AlreadyPresent) gone.Add(app.Id);
                if (r.State == StepState.Done) freed += l.Bytes;
                Say(l.Title, r.Message, r.State switch { StepState.Done or StepState.AlreadyPresent => "Good", StepState.Failed => "Bad", _ => "Warn" });
            }
        }
        finally { main.Services.Forget(gone); }
        await FindAsync(ct);
        Message = $"Finished. About {Text.Size(freed)} was freed.";
    }
}
