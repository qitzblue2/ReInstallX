using System.Windows;
using System.Windows.Controls;

namespace ReInstallX.App;

public partial class MainWindow : Window
{
    private static readonly (string Name, string Icon, string Pending)[] Pages =
    [
        ("Dashboard", "\uE80F", "2"), ("Scan PC", "\uE721", "2"), ("Applications", "\uE71D", "5"),
        ("Development Environments", "\uE943", "3"), ("Backup", "\uE74E", "6"), ("Restore", "\uE777", "8"),
        ("Backup History", "\uE81C", "6"), ("Settings", "\uE713", "5")
    ];

    public MainWindow()
    {
        InitializeComponent();
        foreach (var p in Pages)
        {
            var b = new RadioButton { Content = p.Name, Tag = p.Icon, GroupName = "nav", Style = (Style)FindResource("NavItem") };
            b.Checked += (_, _) => Show(p.Name, p.Pending);
            Nav.Children.Add(b);
        }
        Navigate("Dashboard");
    }

    public IEnumerable<string> PageNames => Pages.Select(p => p.Name);

    public void Navigate(string name) =>
        Nav.Children.OfType<RadioButton>().First(b => (string)b.Content == name).IsChecked = true;

    private void Show(string name, string stage)
    {
        var panel = new StackPanel { Margin = new Thickness(36, 30, 36, 30) };
        panel.Children.Add(new TextBlock { Text = name, Style = (Style)FindResource("H1"), Margin = new Thickness(0, 0, 0, 16) });
        panel.Children.Add(new Border
        {
            Style = (Style)FindResource("Card"),
            Child = new TextBlock { Text = $"Not implemented yet (development stage {stage}).", Style = (Style)FindResource("Body") }
        });
        Host.Content = panel;
    }
}
