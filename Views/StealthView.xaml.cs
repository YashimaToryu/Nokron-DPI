using System.Windows;
using Nokron.ViewModels;

namespace Nokron.Views;

public partial class StealthView : System.Windows.Controls.UserControl
{
    public StealthView()
    {
        InitializeComponent();
        DataContext = App.ViewModel;
        Loaded += async (_, _) =>
        {
            if (App.ViewModel == null) return;
            await App.ViewModel.RefreshEchInfoAsync();
            await App.ViewModel.RefreshQuicAsync();
            await App.ViewModel.RefreshWarpAsync();
        };
    }

    private MainViewModel? VM => App.ViewModel;

    private async void AutoSni_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.AutoPickSniAsync(); }
    private async void VerifySni_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.VerifySniAsync(); }
    private void ApplySni_Click(object sender, RoutedEventArgs e) { VM?.ApplySni(); }

    private async void QuicOn_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.EnableQuicTcpAsync(); }
    private async void QuicOff_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.DisableQuicTcpAsync(); }

    private async void RustProbe_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.RustProbeAsync(); }
    private void RustLog_Click(object sender, RoutedEventArgs e) { VM?.RustLogAnalysis(); }

    private async void WarpOn_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.WarpConnectAsync(); }
    private async void WarpOff_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.WarpDisconnectAsync(); }
    private async void WarpRefresh_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.RefreshWarpAsync(); }

    private async void Tune_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.TuneAsync(); }

    private async void EnableDoh_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.EnableDohAsync(); }
    private async void RestoreDns_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.RestoreDnsAsync(); }
}