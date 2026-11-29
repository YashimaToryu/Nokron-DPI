using System;
using System.Diagnostics;
using System.Windows;
using ZapretGUI.ViewModels;

namespace ZapretGUI.Views;

public partial class GamesView : System.Windows.Controls.UserControl
{
    public GamesView()
    {
        InitializeComponent();
        DataContext = App.ViewModel;
        Loaded += async (_, _) =>
        {
            if (App.ViewModel != null && App.ViewModel.Games.Count == 0)
                await App.ViewModel.ScanGamesAsync();
        };
    }

    private async void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (App.ViewModel != null) await App.ViewModel.ScanGamesAsync();
    }

    private void OpenSteam_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = "steam://open/games", UseShellExecute = true });
        }
        catch (Exception ex)
        {
            App.ViewModel?.LogAdd("[ERR] Не удалось открыть Steam: " + ex.Message);
        }
    }

    private void Launch_Click(object sender, RoutedEventArgs e)
    {
        App.ViewModel?.LaunchGame();
    }

    private async void Pick_Click(object sender, RoutedEventArgs e)
    {
        if (App.ViewModel != null) await App.ViewModel.PickForGameAsync();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        App.ViewModel?.CancelGameTest();
    }
}