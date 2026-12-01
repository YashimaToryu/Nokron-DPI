using System.Windows;
using System.Windows.Controls;
using System.Collections.Specialized;
using Nokron.ViewModels;

namespace Nokron.Views;

public partial class LogView : System.Windows.Controls.UserControl
{
    public LogView()
    {
        InitializeComponent();
        DataContext = App.ViewModel;
        if (App.ViewModel != null)
        {
            App.ViewModel.Log.CollectionChanged += (_, _) =>
            {
                if (LogBox.Items.Count > 0)
                    LogBox.ScrollIntoView(LogBox.Items[LogBox.Items.Count - 1]);
            };
        }
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        App.ViewModel?.Log.Clear();
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        var file = App.ViewModel?.ExportLog();
        if (string.IsNullOrEmpty(file)) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = "/select,\"" + file + "\"",
                UseShellExecute = true,
            });
        }
        catch { }
    }
}
