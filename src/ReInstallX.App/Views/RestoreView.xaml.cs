using System.Windows.Input;
using ReInstallX.App.ViewModels;

namespace ReInstallX.App.Views;

public partial class RestoreView
{
    public RestoreView()
    {
        InitializeComponent();
        Pw.PasswordChanged += (_, _) => { if (DataContext is RestoreVm vm) vm.Password = Pw.Password; };
        Pw.KeyDown += (_, e) => { if (e.Key == Key.Enter && DataContext is RestoreVm vm) vm.UnlockCommand.Execute(null); };
    }
}
