using System.Windows;
using System.Diagnostics;
using Nokron.ViewModels;

namespace Nokron.Views;

public partial class PrivacyView : System.Windows.Controls.UserControl
{
    public PrivacyView()
    {
        InitializeComponent();
        DataContext = App.ViewModel;
        Loaded += async (_, _) =>
        {
            if (App.ViewModel != null)
            {
                App.ViewModel.RefreshLocalData();
                await App.ViewModel.RefreshOwnActivityAsync();
            }
        };
    }

    private MainViewModel? VM => App.ViewModel;

    private async void CheckLeaks_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.CheckLeaksAsync(); }

    private void OpenWebRtc_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "https://browserleaks.com/webrtc", UseShellExecute = true });
        }
        catch { }
    }

    private async void RefreshActivity_Click(object sender, RoutedEventArgs e) { if (VM != null) await VM.RefreshOwnActivityAsync(); }

    private void Purge_Click(object sender, RoutedEventArgs e)
    {
        if (VM == null) return;
        var answer = System.Windows.MessageBox.Show("Удалить старые логи, устаревшие адреса серверов и отчёты? Настройки останутся.",
            "Nokron DPI", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Yes) VM.PurgeLocalData();
    }

    private void Preview_Click(object sender, RoutedEventArgs e) => VM?.BuildAnonymPreview();

    private void CopyReport_Click(object sender, RoutedEventArgs e) => VM?.CopyAnonymReport();
}