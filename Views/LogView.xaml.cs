using System.Windows;
using System.Windows.Controls;
using System.Collections.Specialized;
using ZapretGUI.ViewModels;

namespace ZapretGUI.Views;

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
}
