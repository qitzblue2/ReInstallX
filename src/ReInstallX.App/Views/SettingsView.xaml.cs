using ReInstallX.App.ViewModels;

namespace ReInstallX.App.Views;

public partial class SettingsView
{
    public SettingsView()
    {
        InitializeComponent();
        Pw.PasswordChanged += (_, _) => { if (DataContext is SettingsVm vm) vm.SchedulePassword = Pw.Password; };
    }
}
