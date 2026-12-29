using System.Windows;

namespace ReInstallX.App.Views;

public partial class PasswordWindow
{
    private PasswordWindow()
    {
        InitializeComponent();
        Owner = Application.Current.MainWindow;
        Ok.Click += (_, _) => DialogResult = true;
        Loaded += (_, _) => Pw.Focus();
    }

    /// <summary>Null when cancelled.</summary>
    public static string? Ask() { var w = new PasswordWindow(); return w.ShowDialog() == true ? w.Pw.Password : null; }
}
