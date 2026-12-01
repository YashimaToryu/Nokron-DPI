using System.Collections.Specialized;
using System.Windows;
using Nokron.ViewModels;

namespace Nokron.Views;

public partial class AutoPickView : System.Windows.Controls.UserControl
{
    public AutoPickView()
    {
        InitializeComponent();
        DataContext = App.ViewModel;
        if (App.ViewModel != null)
        {
            App.ViewModel.AutoPickLog.CollectionChanged += OnLogChanged;
        }
    }

    private void OnLogChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (AutoLogBox.Items.Count > 0)
            AutoLogBox.ScrollIntoView(AutoLogBox.Items[AutoLogBox.Items.Count - 1]);
    }

    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (App.ViewModel != null) await App.ViewModel.RunAutoPickAsync();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        App.ViewModel?.CancelAutoPick();
    }
}