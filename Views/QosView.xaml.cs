using System.Windows;
using Nokron.ViewModels;

namespace Nokron.Views;

public partial class QosView : System.Windows.Controls.UserControl
{
    public QosView()
    {
        InitializeComponent();
        DataContext = App.ViewModel;
        Loaded += async (_, _) => { if (App.ViewModel != null) await App.ViewModel.QosRefreshAsync(); };
    }

    private MainViewModel? VM => App.ViewModel;

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (VM != null) await VM.QosRefreshAsync();
    }

    private async void Priority_Click(object sender, RoutedEventArgs e)
    {
        if (VM != null) await VM.QosApplyPriorityAsync();
    }

    private async void Throttle_Click(object sender, RoutedEventArgs e)
    {
        if (VM != null) await VM.QosApplyThrottleAsync();
    }

    private async void ApplyAll_Click(object sender, RoutedEventArgs e)
    {
        if (VM != null) await VM.QosApplyAllAsync();
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (VM != null) await VM.QosRemoveAsync();
    }
}