using System;
using System.Windows;
using System.Windows.Controls;
using Nokron.Services;

namespace Nokron.Views;

public partial class SettingsView : System.Windows.Controls.UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        DataContext = App.ViewModel;
        if (App.ViewModel != null && string.IsNullOrWhiteSpace(App.ViewModel.StrategiesFolder))
            App.ViewModel.StrategiesFolder = App.Dpi?.StrategiesDir ?? string.Empty;
    }

    private void SaveGolden_Click(object sender, RoutedEventArgs e) => App.ViewModel?.SaveGolden();
    private void ClearGolden_Click(object sender, RoutedEventArgs e) => App.ViewModel?.ClearGolden();

    private void BrowsePre_Click(object sender, RoutedEventArgs e) => PickScript(true);
    private void BrowsePost_Click(object sender, RoutedEventArgs e) => PickScript(false);

    private void PickScript(bool pre)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = pre ? "Скрипт перед запуском" : "Скрипт после остановки",
            Filter = "Скрипты (*.bat;*.cmd;*.ps1)|*.bat;*.cmd;*.ps1|Все файлы (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog() != true || App.ViewModel == null) return;
        if (pre) App.ViewModel.PreScript = dlg.FileName;
        else App.ViewModel.PostScript = dlg.FileName;
    }

    private void OpenAppFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = AppPaths.Root,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "Выберите папку со стратегиями (.bat)",
            UseDescriptionForTitle = true,
            SelectedPath = App.ViewModel?.StrategiesFolder ?? string.Empty,
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK && App.ViewModel != null)
        {
            App.ViewModel.StrategiesFolder = dlg.SelectedPath;
            App.Dpi?.Log($"[{System.DateTime.Now:HH:mm:ss}] Папка стратегий: {dlg.SelectedPath}");
            _ = App.ViewModel.RefreshStrategiesAsync();
        }
    }

    private void BrowseVpn_Click(object sender, RoutedEventArgs e) => App.ViewModel?.BrowseVpnExe();

    private async void DetectProvider_Click(object sender, RoutedEventArgs e)
    {
        if (App.ViewModel != null) await App.ViewModel.DetectProviderAsync();
    }

    private void AcceptProvider_Click(object sender, RoutedEventArgs e) => App.ViewModel?.AcceptDetectedProvider();
}
