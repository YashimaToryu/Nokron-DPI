using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ZapretGUI.Services;
using ZapretGUI.ViewModels;

namespace ZapretGUI.Views;

public partial class ConnectView : System.Windows.Controls.UserControl
{
    private string _pulseKey = string.Empty;

    public ConnectView()
    {
        InitializeComponent();
        DataContext = App.ViewModel;
        if (App.ViewModel != null)
            App.ViewModel.PropertyChanged += (_, e) => { if (e.PropertyName == "State") ApplyState(); };
        Loaded += (_, _) => ApplyState();
    }

    private void Power_Click(object sender, RoutedEventArgs e)
    {
        if (App.ViewModel != null) _ = App.ViewModel.ToggleAsync();
    }

    private void Change_Click(object sender, RoutedEventArgs e)
    {
        (Window.GetWindow(this) as MainWindow)?.Navigate(1);
    }

    private async void AutoSelect_Click(object sender, RoutedEventArgs e)
    {
        if (App.ViewModel != null) await App.ViewModel.AutoSelectAsync();
    }

    private void ApplyState()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(ApplyState));
            return;
        }
        var vm = App.ViewModel;
        if (vm == null) return;
        var state = vm.State;
        var key = state.ToString();
        if (key == _pulseKey) return;
        _pulseKey = key;

        PulseRing.BeginAnimation(OpacityProperty, null);
        var st = PulseRing.RenderTransform as ScaleTransform;
        if (st != null)
        {
            st.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            st.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            st.ScaleX = st.ScaleY = 1;
        }

        switch (state)
        {
            case ZapretState.Starting:
                PowerIcon.Foreground = (System.Windows.Media.Brush)FindResource("AccentBrush");
                StatusHint.Text = "Устанавливаю соединение…";
                var da = new DoubleAnimation(0, 0.9, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
                PulseRing.BeginAnimation(OpacityProperty, da);
                var sa = new DoubleAnimation(1, 1.12, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
                st?.BeginAnimation(ScaleTransform.ScaleXProperty, sa);
                st?.BeginAnimation(ScaleTransform.ScaleYProperty, sa);
                break;
            case ZapretState.Running:
                PowerIcon.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1C, 0x1E, 0x22));
                StatusHint.Text = "Трафик защищён, DPI обходится";
                break;
            case ZapretState.Error:
                PowerIcon.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
                StatusHint.Text = "Не удалось запустить стратегию — смотрите журнал";
                break;
            default:
                PowerIcon.Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
                StatusHint.Text = "Нажмите, чтобы включить обход DPI";
                break;
        }
    }
}
