using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ReInstallX.App.Services;
using ReInstallX.Core.Backup;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.App.ViewModels;

public static class Display
{
    public static string Category(ItemCategory c) => c switch
    {
        ItemCategory.DevelopmentTools => "Development Tools", ItemCategory.ProgrammingLanguages => "Programming Languages", ItemCategory.DriversAndHardware => "Drivers and Hardware Software",
        ItemCategory.WindowsComponents => "Windows Components", ItemCategory.UserData => "User Data", ItemCategory.EnvironmentVariables => "Environment Variables", ItemCategory.SystemConfigurations => "System Configurations", _ => c.ToString()
    };

    public static string CategoryIcon(ItemCategory c) => c switch
    {
        ItemCategory.DevelopmentTools => "\uEC7A", ItemCategory.ProgrammingLanguages => "\uE943", ItemCategory.Games => "\uE7FC", ItemCategory.Utilities => "\uE90F", ItemCategory.DriversAndHardware => "\uE950",
        ItemCategory.WindowsComponents => "\uE782", ItemCategory.UserData => "\uE8B7", ItemCategory.EnvironmentVariables => "\uE8FD", ItemCategory.SystemConfigurations => "\uE713", _ => "\uE71D"
    };

    public static string Compatibility(Compatibility c) => c switch
    {
        Core.Model.Compatibility.FullyPortable => "Fully portable backup", Core.Model.Compatibility.InstallerReinstall => "Reinstallable through an installer", Core.Model.Compatibility.PackageManagerReinstall => "Package-manager reinstall",
        Core.Model.Compatibility.DataOnly => "Data and settings backup only", Core.Model.Compatibility.ManualRestore => "Manual restoration required", _ => "Unsupported"
    };

    public static Brush CompatibilityBrush(Compatibility c) => Brush(c switch
    {
        Core.Model.Compatibility.FullyPortable or Core.Model.Compatibility.InstallerReinstall or Core.Model.Compatibility.PackageManagerReinstall => "Good",
        Core.Model.Compatibility.DataOnly => "AccentHover", Core.Model.Compatibility.ManualRestore => "Warn", _ => "TextDim"
    });

    public static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);
    public static string When(DateTime utc) => utc.ToLocalTime().ToString("f");
}

public sealed partial class DataSetVm(DataSet set) : ObservableObject
{
    public DataSet Set { get; } = set;
    [ObservableProperty] public partial bool Selected { get; set; } = set.SelectedByDefault;
    public string Label => Set.Label;
    public string Info => $"{Set.FileCount:N0} files, {Text.Size(Set.SizeBytes)}";
    public string? Note => Set.Note;
    public string Paths => string.Join("\n", Set.Roots.Take(8).Select(r => r.Path)) + (Set.Roots.Count > 8 ? $"\nand {Set.Roots.Count - 8} more" : "");
    public bool IsCredential => Set.Kind == DataKind.Credentials;
}

public sealed partial class ItemVm : ObservableObject
{
    public AppItem App { get; }
    public List<DataSetVm> Data { get; }
    public bool IsVariable => App.Category == ItemCategory.EnvironmentVariables;
    [ObservableProperty] public partial bool Selected { get; set; }
    [ObservableProperty] public partial bool IncludeProgram { get; set; } = true;
    [ObservableProperty] public partial bool SaveInstaller { get; set; }
    [ObservableProperty] public partial string? VariableNote { get; set; }

    public ItemVm(AppItem app)
    {
        App = app;
        Data = app.Data.Select(d => new DataSetVm(d)).ToList();
        IncludeProgram = CanReinstall;
        foreach (var d in Data) d.PropertyChanged += (_, _) => { if (d.Selected) Selected = true; OnPropertyChanged(nameof(SizeText)); };
    }

    public bool CanReinstall => !IsVariable && App.Compatibility is Compatibility.FullyPortable or Compatibility.InstallerReinstall or Compatibility.PackageManagerReinstall or Compatibility.ManualRestore && App.Id != "windows-preferences";
    public bool CanSaveInstaller => App.InstallerPath is not null || App.Package("winget") is not null && App.Method is not (InstallMethod.Portable or InstallMethod.Archive or InstallMethod.Msix) && App.PackageLists.All(l => l.Kind != "vs-components");
    public string ProgramLabel => App.Compatibility == Compatibility.ManualRestore ? "Remember this program in the backup (you reinstall it yourself)" : "Reinstall the program";
    public string Name => App.Name;
    public string Subtitle => string.Join("  ·  ", new[] { App.Publisher, App.Version }.Where(s => !string.IsNullOrEmpty(s)));
    public string Icon => Display.CategoryIcon(App.Category);
    public string CompatibilityText => IsVariable ? "Restored with adjusted paths" : Display.Compatibility(App.Compatibility);
    public Brush CompatibilityBrush => IsVariable ? Display.Brush("Good") : Display.CompatibilityBrush(App.Compatibility);
    public long BackupBytes => Data.Where(d => d.Selected).Sum(d => d.Set.SizeBytes);
    public string SizeText => IsVariable ? "" : BackupBytes > 0 ? Text.Size(BackupBytes) : "-";
    public string InstalledSize => App.SizeBytes > 0 ? Text.Size(App.SizeBytes) : "Unknown";
    public bool HasData => Data.Count > 0;
    public bool HasNotes => App.Notes.Count > 0;
    public string Notes => string.Join("\n\n", App.Notes);
    public string Lists => string.Join("\n", App.PackageLists.Select(l => $"{l.Label}: {string.Join(", ", l.Items.Take(12).Select(i => i.Version is null ? i.Name : $"{i.Name} {i.Version}"))}{(l.Items.Count > 12 ? $" and {l.Items.Count - 12} more" : "")}"));
    public bool HasLists => App.PackageLists.Count > 0;

    public IEnumerable<KeyValuePair<string, string>> Facts
    {
        get
        {
            KeyValuePair<string, string> P(string k, string v) => new(k, v);
            if (IsVariable) { yield return P("Value", App.Details.GetValueOrDefault("Value", "")); yield break; }
            yield return P("Version", App.Version ?? "Unknown");
            yield return P("Found through", string.Join(", ", App.Sources));
            if (App.InstallLocation is { } l) yield return P("Installed in", l);
            if (App.ExecutablePath is { } e) yield return P("Program file", e);
            if (App.InstallDate is { } d) yield return P("Installed on", d.ToString("D"));
            yield return P("Installed size", InstalledSize);
            if (App.Packages.Count > 0) yield return P("Packages", string.Join(", ", App.Packages.Select(p => $"{p.Id} ({p.Manager})")));
            yield return P("Installer available", App.InstallerPath ?? (CanSaveInstaller ? "Can be downloaded from the publisher through winget" : "No"));
            if (App.RequiresSpecialHandling) yield return P("Special handling", "Yes");
            foreach (var (k, v) in App.Details.Where(x => x.Value.Length > 0 && x.Key is not ("PackageFolder" or "PackageName" or "HardwareIds" or "Value")).Take(6)) yield return P(k, v.Length > 200 ? v[..200] + "…" : v);
        }
    }

    [RelayCommand] private void Complete() { IncludeProgram = CanReinstall; foreach (var d in Data) d.Selected = d.Set.Confident && !d.IsCredential && d.Set.Kind != DataKind.Cache; Selected = true; }
    [RelayCommand] private void SettingsOnly() => Only(DataKind.Settings, DataKind.Extensions);
    [RelayCommand] private void DataOnly() => Only(DataKind.UserData, DataKind.Settings, DataKind.Extensions);
    private void Only(params DataKind[] kinds) { IncludeProgram = false; SaveInstaller = false; foreach (var d in Data) d.Selected = kinds.Contains(d.Set.Kind) && d.Set.Confident; Selected = Data.Any(d => d.Selected); }

    public ItemSelection ToSelection() => new() { ItemId = App.Id, Reinstall = IncludeProgram, SaveInstaller = SaveInstaller && CanSaveInstaller, DataSets = Data.Where(d => d.Selected).Select(d => d.Set.Id).ToList() };
}

/// <summary>Everything found by the scan together with what the user ticked. Shared by the pages.</summary>
public sealed partial class SelectionModel : ObservableObject
{
    private readonly AppServices _s;
    public List<ItemVm> Items { get; private set; } = [];
    public event Action? Rebuilt;
    public event Action? Changed;
    private bool _busy;

    public SelectionModel(AppServices s) { _s = s; s.ScanChanged += Build; Build(); }

    private void Build()
    {
        var saved = _s.Selection;
        var known = saved.Known.ToHashSet();
        var chosen = saved.Items.ToDictionary(i => i.ItemId);
        var items = new List<ItemVm>();
        foreach (var a in _s.Scan?.Items ?? [])
        {
            var vm = new ItemVm(a);
            if (chosen.TryGetValue(a.Id, out var c))
            {
                foreach (var d in vm.Data) d.Selected = c.DataSets.Contains(d.Set.Id);
                vm.IncludeProgram = c.Reinstall && vm.CanReinstall; vm.SaveInstaller = c.SaveInstaller; vm.Selected = true;
            }
            else vm.Selected = !known.Contains(a.Id) && Recommended(a);
            items.Add(vm);
        }
        foreach (var v in (_s.Scan?.Environment ?? []).Where(v => !v.WindowsDefault)) items.Add(Variable($"{v.Scope}:{v.Name}", v.Name, v.Scope, v.Sensitive ? "Hidden, because it looks like a password or key. It is only saved when credentials are enabled." : v.Value));
        foreach (var g in (_s.Scan?.PathEntries ?? []).Where(p => !p.WindowsDefault).GroupBy(p => p.Scope)) items.Add(Variable($"{g.Key}:Path", "PATH", g.Key, string.Join("\n", g.Select(p => p.Value + (p.Exists ? "" : "   (folder is missing)")))));
        foreach (var i in items) i.PropertyChanged += (_, e) => { if (!_busy && e.PropertyName is nameof(ItemVm.Selected) or nameof(ItemVm.SizeText) or nameof(ItemVm.IncludeProgram)) Changed?.Invoke(); };
        Items = items;
        Rebuilt?.Invoke();
        Changed?.Invoke();

        ItemVm Variable(string id, string name, EnvScope scope, string value) => new(new() { Id = "env:" + id, Name = name, Publisher = scope == EnvScope.User ? "Only for you" : "For all users of this PC", Category = ItemCategory.EnvironmentVariables, CompatibilityReason = "Folders in the value are adjusted to the new PC. Entries that point to missing programs are left out and reported.", Details = { ["Value"] = value } }) { Selected = !saved.ExcludedVariables.Contains(id) };
    }

    /// <summary>What a person usually wants back. Drivers, components and whole Linux systems are left for them to add.</summary>
    private static bool Recommended(AppItem a) => a.Compatibility != Compatibility.Unsupported && a.Category != ItemCategory.DriversAndHardware && !a.Details.ContainsKey("Included in SDK") && a.HandlerId != "wsl" && a.Id is not ("folder-downloads" or "folder-videos") && !(a.Compatibility == Compatibility.ManualRestore && a.Method == InstallMethod.Portable);

    public void SetAll(IEnumerable<ItemVm> items, bool on) { _busy = true; foreach (var i in items) i.Selected = on; _busy = false; Changed?.Invoke(); }

    public IEnumerable<ItemVm> Chosen => Items.Where(i => i.Selected && !i.IsVariable);
    public long BackupBytes => Chosen.Sum(i => i.BackupBytes);

    public List<ItemSelection> Save()
    {
        var sel = Chosen.Select(i => i.ToSelection()).ToList();
        if (_s.Scan is not null) _s.SaveSelection(new() { Items = sel, Known = Items.Where(i => !i.IsVariable).Select(i => i.App.Id).ToList(), ExcludedVariables = Items.Where(i => i.IsVariable && !i.Selected).Select(i => i.App.Id[4..]).ToList() });
        return sel;
    }
}
