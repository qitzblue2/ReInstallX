using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ReInstallX.App.Services;
using ReInstallX.App.ViewModels;

namespace ReInstallX.App;

public partial class MainWindow : Window
{
    private const int DeviceChange = 0x0219, DeviceArrival = 0x8000, DeviceRemoved = 0x8004;
    private readonly DispatcherTimer _driveTimer;
    public MainVm Vm { get; }

    public MainWindow(AppServices services)
    {
        InitializeComponent();
        DataContext = Vm = new MainVm(services);
        // A new drive needs a moment before its files are readable; several messages arrive per device.
        _driveTimer = new(TimeSpan.FromMilliseconds(1200), DispatcherPriority.Background, async (_, _) => { _driveTimer!.Stop(); await Vm.DrivesChangedAsync(); }, Dispatcher) { IsEnabled = false };
        Vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(MainVm.Page) || !SystemParameters.ClientAreaAnimation) return;
            var time = new Duration(TimeSpan.FromMilliseconds(180));
            Host.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, time));
            Slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(10, 0, time) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
        };
        SourceInitialized += (_, _) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(OnMessage);
    }

    private nint OnMessage(nint hwnd, int msg, nint w, nint l, ref bool handled)
    {
        if (msg == DeviceChange && (int)w is DeviceArrival or DeviceRemoved) { _driveTimer.Stop(); _driveTimer.Start(); }
        return 0;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        var busy = Vm.RestorePage.Working || Vm.Nav.Any(n => n.Page is BackupVm { Running: true });
        if (busy && !Dialogs.Ask("Work is still in progress", "If you close ReInstallX now, it stops after the current step. Finished parts are kept and it continues next time.", "Close anyway", "Keep working")) e.Cancel = true;
        else Vm.Selection.Save();
        base.OnClosing(e);
    }
}
