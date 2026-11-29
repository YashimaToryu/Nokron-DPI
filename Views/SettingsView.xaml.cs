using System;
using System.Windows;
using System.Windows.Controls;
using ZapretGUI.Services;

namespace ZapretGUI.Views;

public partial class SettingsView : System.Windows.Controls.UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        DataContext = App.ViewModel;
        if (App.ViewModel != null && string.IsNullOrWhiteSpace(App.ViewModel.StrategiesFolder))
            App.ViewModel.StrategiesFolder = App.Zapret?.StrategiesDir ?? string.Empty;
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
            App.Zapret?.Log($"[{System.DateTime.Now:HH:mm:ss}] Папка стратегий: {dlg.SelectedPath}");
            _ = App.ViewModel.RefreshStrategiesAsync();
        }
    }
}
