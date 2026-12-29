using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ReInstallX.App.Services;

public static class Dialogs
{
    /// <summary>Set in screenshot mode, where nobody can answer.</summary>
    public static bool Silent { get; set; }

    public static bool Ask(string title, string text, string yes, string? no = "Cancel")
    {
        if (Silent) return false;
        var ok = false;
        var owner = Application.Current.MainWindow;
        var w = new Window { Title = "ReInstallX", Owner = owner, WindowStartupLocation = WindowStartupLocation.CenterOwner, SizeToContent = SizeToContent.Height, Width = 520, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, Background = (Brush)Application.Current.FindResource("CardBg"), FontFamily = owner?.FontFamily };
        var p = new StackPanel { Margin = new Thickness(26) };
        p.Children.Add(new TextBlock { Text = title, Style = (Style)Application.Current.FindResource("H2"), Margin = new Thickness(0, 0, 0, 10) });
        p.Children.Add(new ScrollViewer { MaxHeight = 380, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = new TextBlock { Text = text, Style = (Style)Application.Current.FindResource("Body") } });
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 22, 0, 0) };
        if (no is not null) row.Children.Add(new Button { Content = no, IsCancel = true, Margin = new Thickness(0, 0, 10, 0) });
        var b = new Button { Content = yes, IsDefault = true, IsCancel = no is null, Style = (Style)Application.Current.FindResource("Primary") };
        b.Click += (_, _) => { ok = true; w.Close(); };
        row.Children.Add(b);
        p.Children.Add(row);
        w.Content = p;
        w.ShowDialog();
        return ok;
    }

    public static void Tell(string title, string text) => Ask(title, text, "OK", null);

    public static string? PickFolder(string title)
    {
        var d = new Microsoft.Win32.OpenFolderDialog { Title = title };
        return d.ShowDialog(Application.Current.MainWindow) == true ? d.FolderName : null;
    }

    public static void Open(string target)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true })?.Dispose(); }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or System.IO.FileNotFoundException) { Tell("Could not open", $"{target}\n\n{e.Message}"); }
    }
}
