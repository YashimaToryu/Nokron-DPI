using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Nokron.Services;
using Nokron.ViewModels;

namespace Nokron.Views;

public partial class ConnectView : System.Windows.Controls.UserControl
{
    private string _pulseKey = string.Empty;

    public ConnectView()
    {
        InitializeComponent();
        DataContext = App.ViewModel;
        if (App.ViewModel != null)
            App.ViewModel.PropertyChanged += (_, e) => { if (e.PropertyName == "State") ApplyState(); };
        Loaded += (_, _) => { ApplyState(); AnimateNebula(); };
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
        if (App.ViewModel != null) await App.ViewModel.AutoSelectSmartAsync();
    }

    private void AnimateNebula()
    {
        try
        {
            // медленное вращение облака
            var spin = new System.Windows.Media.Animation.DoubleAnimation(0, 360, TimeSpan.FromSeconds(90))
            {
                RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
            };
            System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(spin, 30);
            NebulaSpin.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, spin);

            // мерцание слоёв с разными фазами
            AnimateLayer(NebulaLayer1, 1.0, 0.45, 2.3);
            AnimateLayer(NebulaLayer2, 0.9, 0.35, 3.1);
            AnimateLayer(NebulaLayer3, 0.8, 0.55, 4.2);

            // «дыхание» ядра
            var pulse = new System.Windows.Media.Animation.DoubleAnimation(18, 22, TimeSpan.FromSeconds(2.6))
            {
                AutoReverse = true,
                RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
                EasingFunction = new System.Windows.Media.Animation.SineEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut },
            };
            NebulaCore.BeginAnimation(System.Windows.FrameworkElement.WidthProperty, pulse);
            NebulaCore.BeginAnimation(System.Windows.FrameworkElement.HeightProperty, pulse);
        }
        catch { }
    }

    private static void AnimateLayer(System.Windows.FrameworkElement layer, double from, double to, double seconds)
    {
        var a = new System.Windows.Media.Animation.DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds))
        {
            AutoReverse = true,
            RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
            EasingFunction = new System.Windows.Media.Animation.SineEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseInOut },
        };
        System.Windows.Media.Animation.Timeline.SetDesiredFrameRate(a, 30);
        layer.BeginAnimation(System.Windows.FrameworkElement.OpacityProperty, a);
    }

    private void SetNebula(System.Windows.Media.Brush brush)
    {
        try
        {
            NebulaCore.Fill = brush;
            
        }
        catch { }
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
            case DpiState.Starting:
                SetNebula((System.Windows.Media.Brush)FindResource("AccentBrush"));
                StatusHint.Text = "Устанавливаю соединение…";
                var da = new DoubleAnimation(0, 0.9, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
                PulseRing.BeginAnimation(OpacityProperty, da);
                var sa = new DoubleAnimation(1, 1.12, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
                st?.BeginAnimation(ScaleTransform.ScaleXProperty, sa);
                st?.BeginAnimation(ScaleTransform.ScaleYProperty, sa);
                break;
            case DpiState.Running:
                SetNebula(new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x0D, 0x0F, 0x17)));
                StatusHint.Text = "Трафик защищён, DPI обходится";
                break;
            case DpiState.Error:
                SetNebula((System.Windows.Media.Brush)FindResource("DangerBrush"));
                StatusHint.Text = "Не удалось запустить стратегию — смотрите журнал";
                break;
            default:
                SetNebula((System.Windows.Media.Brush)FindResource("TextSecondaryBrush"));
                StatusHint.Text = "Нажмите, чтобы включить обход DPI";
                break;
        }
    }
}
