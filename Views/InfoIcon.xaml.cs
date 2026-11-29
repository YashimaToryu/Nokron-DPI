using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace ZapretGUI.Views;

public partial class InfoIcon : System.Windows.Controls.UserControl
{
    public static readonly DependencyProperty InfoTextProperty = DependencyProperty.Register(
        nameof(InfoText), typeof(string), typeof(InfoIcon),
        new PropertyMetadata(string.Empty, OnInfoTextChanged));

    public string InfoText
    {
        get => (string)GetValue(InfoTextProperty);
        set => SetValue(InfoTextProperty, value);
    }

    public InfoIcon()
    {
        InitializeComponent();
        ToolTipService.SetShowDuration(this, 60000);
        ToolTipService.SetInitialShowDelay(this, 150);
        ToolTipService.SetBetweenShowDelay(this, 0);
    }

    private static void OnInfoTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not InfoIcon icon) return;
        var text = e.NewValue as string ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text)) { icon.ToolTip = null; return; }

        icon.ToolTip = new System.Windows.Controls.ToolTip
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2F, 0x33, 0x39)),
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE6, 0xE8, 0xEA)),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3D, 0xDC, 0x97)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Content = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 360,
                FontSize = 12,
                LineHeight = 17,
            }
        };
    }
}
