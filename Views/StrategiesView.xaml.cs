using System.Windows;
using ZapretGUI.ViewModels;

namespace ZapretGUI.Views;

public partial class StrategiesView : System.Windows.Controls.UserControl
{
    public StrategiesView()
    {
        InitializeComponent();
        DataContext = App.ViewModel;
        Loaded += async (_, _) => { if (App.ViewModel != null) await App.ViewModel.RefreshStrategiesAsync(); };
    }

    private void Select_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Tag is string name && App.ViewModel != null)
            _ = App.ViewModel.SelectStrategyAsync(name);
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (App.ViewModel != null) await App.ViewModel.RefreshStrategiesAsync();
    }

    private async void AutoSelect_Click(object sender, RoutedEventArgs e)
    {
        if (App.ViewModel != null) await App.ViewModel.AutoSelectAsync();
    }

    private void CancelAuto_Click(object sender, RoutedEventArgs e)
    {
        App.ViewModel?.CancelAutoSelect();
    }

    private async void TestTarget_Click(object sender, RoutedEventArgs e)
    {
        if (App.ViewModel != null) await App.ViewModel.TestCustomTargetAsync();
    }

    private void CancelTarget_Click(object sender, RoutedEventArgs e)
    {
        App.ViewModel?.CancelTargetTest();
    }
}