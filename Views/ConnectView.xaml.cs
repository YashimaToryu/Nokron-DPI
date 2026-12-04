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
        Loaded += async (_, _) => { ApplyState(); if (App.ViewModel != null) { await App.ViewModel.RefreshVpnAsync(); await App.ViewModel.RefreshWarpAsync(); } };
    }

    private void Vpn_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        App.ViewModel?.VpnToggle();
    }

    private async void Warp_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (App.ViewModel != null) await App.ViewModel.WarpToggleAsync();
    }

    private async void WarpOn_Click(object sender, System.Windows.RoutedEventArgs e) { if (App.ViewModel != null) await App.ViewModel.WarpConnectAsync(); }
    private async void WarpOff_Click(object sender, System.Windows.RoutedEventArgs e) { if (App.ViewModel != null) await App.ViewModel.WarpDisconnectAsync(); }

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

    private void SetLabel(System.Windows.Media.Brush brush)
    {
        try
        {
            PowerLabel.Foreground = brush;
            UpdateLabelText();
        }
        catch { }
    }

    /// <summary>Текст на кнопке зависит от состояния: Подключение / Подключение… / Подключено.</summary>
    private void UpdateLabelText()
    {
        var state = App.ViewModel?.State ?? Nokron.Services.DpiState.Stopped;
        switch (state)
        {
            case Nokron.Services.DpiState.Starting:
                PowerLabel.Text = "Подключение";
                PowerSub.Text = "обход трафика…";
                PowerSub.Opacity = 0.85;
                break;
            case Nokron.Services.DpiState.Running:
                PowerLabel.Text = "Подключено";
                PowerSub.Text = "трафик обходится";
                PowerSub.Opacity = 0.9;
                PowerSub.Foreground = (System.Windows.Media.Brush)FindResource("AccentSoftBrush");
                break;
            case Nokron.Services.DpiState.Error:
                PowerLabel.Text = "Повторить";
                PowerSub.Text = "обход не запустился";
                PowerSub.Opacity = 0.9;
                break;
            default:
                PowerLabel.Text = "Подключение";
                PowerSub.Text = "обход трафика";
                PowerSub.Opacity = 0.85;
                PowerSub.Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
                break;
        }
    }

    private void Power_Enter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var vm = App.ViewModel;
        if (vm == null || vm.State != Nokron.Services.DpiState.Stopped) return;
        PowerBg.Stroke = (System.Windows.Media.Brush)FindResource("AccentBrush");
        PowerRim.Stroke = (System.Windows.Media.Brush)FindResource("AccentSoftBrush");
    }

    private void Power_Leave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        ApplyFrame();
    }

    /// <summary>Цвет обода под текущее состояние.</summary>
    private void ApplyFrame()
    {
        var state = App.ViewModel?.State ?? Nokron.Services.DpiState.Stopped;
        var stroke = state switch
        {
            Nokron.Services.DpiState.Running => (System.Windows.Media.Brush)FindResource("AccentSoftBrush"),
            Nokron.Services.DpiState.Starting => (System.Windows.Media.Brush)FindResource("AccentBrush"),
            Nokron.Services.DpiState.Error => (System.Windows.Media.Brush)FindResource("DangerBrush"),
            _ => new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2C, 0x36, 0x56)),
        };
        PowerBg.Stroke = stroke;
        PowerRim.Stroke = state == Nokron.Services.DpiState.Stopped
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x45, 0x70))
            : stroke;

        if (state == Nokron.Services.DpiState.Running)
        {
            PowerBg.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = System.Windows.Media.Color.FromRgb(0x9B, 0xB0, 0xFF),
                BlurRadius = 42, ShadowDepth = 0, Opacity = 0.6,
            };
        }
        else PowerBg.Effect = null;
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
        ApplyWarpFrame();
        ApplyVpnFrame();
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

        ApplyFrame();

        switch (state)
        {
            case DpiState.Starting:
                SetLabel((System.Windows.Media.Brush)FindResource("AccentBrush"));
                StatusHint.Text = "Устанавливаю соединение…";
                var da = new DoubleAnimation(0, 0.9, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
                PulseRing.BeginAnimation(OpacityProperty, da);
                var sa = new DoubleAnimation(1, 1.12, TimeSpan.FromMilliseconds(700)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
                st?.BeginAnimation(ScaleTransform.ScaleXProperty, sa);
                st?.BeginAnimation(ScaleTransform.ScaleYProperty, sa);
                break;
            case DpiState.Running:
                SetLabel((System.Windows.Media.Brush)FindResource("AccentSoftBrush"));
                StatusHint.Text = "Трафик защищён, DPI обходится";
                break;
            case DpiState.Error:
                SetLabel((System.Windows.Media.Brush)FindResource("DangerBrush"));
                StatusHint.Text = "Не удалось запустить стратегию — смотрите журнал";
                break;
            default:
                SetLabel((System.Windows.Media.Brush)FindResource("TextSecondaryBrush"));
                StatusHint.Text = "Нажмите, чтобы включить обход DPI";
                break;
        }
    }

    // ---------- WARP: наведение и активное состояние ----------
    private void Warp_Enter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (App.ViewModel == null || App.ViewModel.WarpConnected) return;
        WarpBg.Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF6, 0x82, 0x1F));
        WarpRim.Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xB0, 0x67));
    }

    private void Warp_Leave(object sender, System.Windows.Input.MouseEventArgs e) => ApplyWarpFrame();

    private void ApplyWarpFrame()
    {
        if (App.ViewModel == null) return;
        var connected = App.ViewModel.WarpConnected;
        WarpBg.Stroke = connected
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xB0, 0x67))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x7A, 0x4A, 0x1C));
        WarpRim.Stroke = connected
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xB0, 0x67))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8A, 0x5A, 0x20));

        if (connected)
        {
            WarpBg.Fill = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF6, 0x82, 0x1F));
            WarpBg.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = System.Windows.Media.Color.FromRgb(0xF6, 0x82, 0x1F),
                BlurRadius = 40, ShadowDepth = 0, Opacity = 0.65,
            };
        }
        else
        {
            WarpBg.Fill = new System.Windows.Media.RadialGradientBrush
            {
                GradientStops =
                {
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x3A, 0x25, 0x13), 0),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x1A, 0x12, 0x08), 1),
                }
            };
            WarpBg.Effect = null;
        }
    }

    // ---------- VPN: наведение и активное состояние ----------
    private void Vpn_Enter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (App.ViewModel == null) return;
        if (App.ViewModel.VpnConnected)
        {
            // активный VPN: наведение усиливает свечение и обод
            VpnBg.Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8F, 0xE8, 0xD0));
            VpnRim.Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8F, 0xE8, 0xD0));
            VpnBg.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = System.Windows.Media.Color.FromRgb(0x1E, 0x7A, 0x63),
                BlurRadius = 50, ShadowDepth = 0, Opacity = 0.9,
            };
        }
        else
        {
            // выключенный VPN: светлый обод, как у остальных кнопок
            VpnBg.Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x6F, 0xD4, 0xB8));
            VpnRim.Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x8F, 0xE8, 0xD0));
        }
    }

    private void Vpn_Leave(object sender, System.Windows.Input.MouseEventArgs e) => ApplyVpnFrame();

    private void ApplyVpnFrame()
    {
        if (App.ViewModel == null) return;
        var connected = App.ViewModel.VpnConnected;
        VpnBg.Stroke = connected
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x6F, 0xD4, 0xB8))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x7A, 0x63));
        VpnRim.Stroke = connected
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x6F, 0xD4, 0xB8))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x8F, 0x7A));

        if (connected)
        {
            VpnBg.Fill = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1E, 0x7A, 0x63));
            VpnBg.Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = System.Windows.Media.Color.FromRgb(0x1E, 0x7A, 0x63),
                BlurRadius = 40, ShadowDepth = 0, Opacity = 0.7,
            };
        }
        else
        {
            VpnBg.Fill = new System.Windows.Media.RadialGradientBrush
            {
                GradientStops =
                {
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x10, 0x2A, 0x24), 0),
                    new System.Windows.Media.GradientStop(System.Windows.Media.Color.FromRgb(0x08, 0x18, 0x15), 1),
                }
            };
            VpnBg.Effect = null;
        }
    }

}
