using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using ReInstallX.Core.Backup;
using ReInstallX.Core.Util;

namespace ReInstallX.App.Views;

public sealed partial class FileRow(BackedUpFile f, bool selected) : ObservableObject
{
    public string Path { get; } = f.Path;
    public string Info { get; } = $"{Text.Size(f.Size)}, {f.Modified.ToLocalTime():g}";
    [ObservableProperty] public partial bool Selected { get; set; } = selected;
}

public partial class FilesWindow
{
    private FilesWindow(ManifestItem item, HashSet<string>? chosen)
    {
        InitializeComponent();
        Owner = Application.Current.MainWindow;
        Heading.Text = $"{item.App.Name}: files in the backup";
        Rows = item.Files.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).Select(f => new FileRow(f, chosen?.Contains(f.Path) ?? true)).ToList();
        var view = new ListCollectionView(Rows) { Filter = o => Search.Text.Length == 0 || ((FileRow)o).Path.Contains(Search.Text, StringComparison.CurrentCultureIgnoreCase) };
        List.ItemsSource = view;
        Search.TextChanged += (_, _) => view.Refresh();
        All.Click += (_, _) => { foreach (FileRow r in view) r.Selected = true; };
        None.Click += (_, _) => { foreach (FileRow r in view) r.Selected = false; };
        Ok.Click += (_, _) => DialogResult = true;
    }

    private List<FileRow> Rows { get; }

    /// <summary>Null when cancelled.</summary>
    public static HashSet<string>? Choose(ManifestItem item, HashSet<string>? chosen)
    {
        var w = new FilesWindow(item, chosen);
        return w.ShowDialog() == true ? w.Rows.Where(r => r.Selected).Select(r => r.Path).ToHashSet() : null;
    }
}
