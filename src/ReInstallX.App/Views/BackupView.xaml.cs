using ReInstallX.App.ViewModels;

namespace ReInstallX.App.Views;

public partial class BackupView
{
    public BackupView()
    {
        InitializeComponent();
        Pw.PasswordChanged += (_, _) => { if (DataContext is BackupVm vm) vm.Password = Pw.Password; };
        Pw2.PasswordChanged += (_, _) => { if (DataContext is BackupVm vm) vm.Repeat = Pw2.Password; };
        // The view is created anew on every visit, so the fields start empty and must match the model.
        DataContextChanged += (_, _) => { if (DataContext is BackupVm vm) { Pw.Password = vm.Password; Pw2.Password = vm.Repeat; } };
    }
}
