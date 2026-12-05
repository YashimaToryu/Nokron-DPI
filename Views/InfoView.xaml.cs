using System.Diagnostics;
using System.Windows;
using Nokron.ViewModels;

namespace Nokron.Views;

public partial class InfoView : System.Windows.Controls.UserControl
{
    public InfoView()
    {
        InitializeComponent();
        DataContext = App.ViewModel;
    }

    private async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (App.ViewModel != null) await App.ViewModel.CheckUpdatesFromInfoAsync();
    }

    private void OpenReleases_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "https://github.com/YashimaToryu/Nokron-DPI/releases",
                UseShellExecute = true,
            });
        }
        catch { }
    }

    private void OpenRepo_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "https://github.com/YashimaToryu/Nokron-DPI",
                UseShellExecute = true,
            });
        }
        catch { }
    }
}