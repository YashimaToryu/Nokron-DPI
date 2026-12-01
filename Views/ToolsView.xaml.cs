using System.Windows;
using Nokron.Services;
using Nokron.ViewModels;

namespace Nokron.Views;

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




    private async void NetworkReset_Click(object sender, RoutedEventArgs e)
    {
        var answer = System.Windows.MessageBox.Show(
            "Полный сброс сети:\n\n• очистка DNS-кэша\n• сброс сокетов (winsock)\n• сброс стека TCP/IP\n" +
            "• снятие правил Nokron из брандмауэра\n• перезапуск сетевого адаптера\n\n" +
            "Интернет может пропасть на 10–30 секунд, а Windows может потребовать перезагрузку. Продолжить?",
            "Nokron DPI — сброс сети", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;
        if (VM != null) await VM.NetworkResetAsync();
    }

    private async void CleanupServers_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.CleanupServerCacheAsync(); }

    private void AddInclude_Click(object sender, RoutedEventArgs e) { VM?.AddDomain(toExclude: false); }
    private void AddExclude_Click(object sender, RoutedEventArgs e) { VM?.AddDomain(toExclude: true); }
    private void RemoveDomain_Click(object sender, RoutedEventArgs e) { VM?.RemoveDomain(); }
    private async void CheckDns_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.CheckDnsAsync(); }

    private void TplYouTube_Click(object sender, RoutedEventArgs e) { VM?.AddTemplate("youtube"); }
    private void TplDiscord_Click(object sender, RoutedEventArgs e) { VM?.AddTemplate("discord"); }
    private void TplTwitch_Click(object sender, RoutedEventArgs e) { VM?.AddTemplate("twitch"); }
    private void TplTelegram_Click(object sender, RoutedEventArgs e) { VM?.AddTemplate("telegram"); }
    private void TplInstagram_Click(object sender, RoutedEventArgs e) { VM?.AddTemplate("instagram"); }
    private void TplSteam_Click(object sender, RoutedEventArgs e) { VM?.AddTemplate("steam"); }

    private void ExportLists_Click(object sender, RoutedEventArgs e)
    {
        if (VM == null) return;
        var (ok, msg) = VM.ExportLists();
        VM.ToolsStatus = msg;
        VM.LogAdd($"[{DateTime.Now:HH:mm:ss}] {(ok ? "" : "[ERR] ")}{msg}");
    }

    private void ImportLists_Click(object sender, RoutedEventArgs e)
    {
        if (VM == null) return;
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Папка с list-general-user.txt и list-exclude-user.txt",
            UseDescriptionForTitle = true,
        };
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        var (ok, msg) = VM.ImportLists(dlg.SelectedPath);
        VM.ToolsStatus = msg;
        VM.LogAdd($"[{DateTime.Now:HH:mm:ss}] {(ok ? "" : "[ERR] ")}{msg}");
    }

    private async void Integrity_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.RunIntegrityAsync(); }
    private async void Conflicts_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.RunConflictCheckAsync(); }

    private async void Report_Click(object sender, RoutedEventArgs e)
    {
        if (VM == null) return;
        await VM.BuildReportAsync();
        try
        {
            var dir = System.IO.Path.Combine(AppPaths.UserData, "reports");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = dir, UseShellExecute = true });
        }
        catch { }
    }
}
