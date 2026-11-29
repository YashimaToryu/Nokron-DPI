using System.Windows;
using ZapretGUI.ViewModels;

namespace ZapretGUI.Views;

public partial class ToolsView : System.Windows.Controls.UserControl
{
    public ToolsView()
    {
        InitializeComponent();
        DataContext = App.ViewModel;
        Loaded += (_, _) => App.ViewModel?.RefreshListsInfo();
    }

    private MainViewModel? VM => App.ViewModel;

    private async void UpdateIpset_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.UpdateIpsetListAsync(); }
    private async void UpdateHosts_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.UpdateHostsAsync(); }
    private async void ShowLists_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.ShowListsAsync(); }
    private async void OpenLists_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.OpenFolderAsync("lists"); }
    private async void OpenStrategies_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.OpenFolderAsync("strategies"); }
    private async void InstallService_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.InstallServiceAsync(); }
    private async void RemoveService_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.RemoveServiceAsync(); }
    private async void ServiceStatus_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.CheckServiceStatusAsync(); }
    private async void Diagnostics_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.RunDiagnosticsAsync(); }
    private async void Tests_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.RunTestsAsync(); }
    private async void CheckUpdates_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.CheckUpdatesAsync(); }
    private async void SwapFake_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.SwapFakeAsync(); }
}
