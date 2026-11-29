using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using Point = System.Windows.Point;

namespace ZapretGUI.Views;

/// <summary>
/// Маскот: глаз, целиком собранный из символов кода. Никаких заливок и контуров —
/// форму задаёт обрезка по геометрии. Движется только «фон»: символы кода плывут
/// и по ним бегут градиентные полосы. Глаз не моргает, зрачок не двигается.
/// </summary>
public partial class MascotView : System.Windows.Controls.UserControl
{
    private const int Fps = 30;
    private static readonly Random Rnd = new();

    private readonly List<GradientStop> _shimmerStops = new();
    private readonly List<TranslateTransform> _drifts = new();

    private static readonly Color Dim = Color.FromRgb(0x7A, 0x49, 0x1A);
    private static readonly Color Mid = Color.FromRgb(0xD9, 0x83, 0x24);
    private static readonly Color Bright = Color.FromRgb(0xF2, 0xC0, 0x78);
    private static readonly Color Hot = Color.FromRgb(0xFF, 0xF0, 0xD8);

    public MascotView()
    {
        InitializeComponent();
        Loaded += (_, _) => Build();
        Unloaded += (_, _) => StopAnimations();
    }

    private void Build()
    {
        EyeLayer.Children.Clear();
        IrisLayer.Children.Clear();
        PupilLayer.Children.Clear();
        _shimmerStops.Clear();
        _drifts.Clear();

        FillWithCode(EyeLayer, 104, 58, rows: 7, charsPerRow: 25, fontSize: 7.2, lineHeight: 8.4,
            phase: 0.0, baseColor: Dim, accentColor: Mid);

        FillWithCode(IrisLayer, 36, 36, rows: 4, charsPerRow: 9, fontSize: 7.2, lineHeight: 9,
            phase: 0.35, baseColor: Mid, accentColor: Bright);

        FillWithCode(PupilLayer, 14, 14, rows: 2, charsPerRow: 4, fontSize: 7.2, lineHeight: 8,
            phase: 0.7, baseColor: Bright, accentColor: Hot);

        StartBackgroundAnimation();
    }

    private void FillWithCode(Grid host, double width, double height, int rows, int charsPerRow,
                              double fontSize, double lineHeight, double phase, Color baseColor, Color accentColor)
    {
        var brush = MakeShimmer(baseColor, accentColor, phase);

        var panel = new StackPanel
        {
            Width = width,
            CacheMode = new BitmapCache(),
            RenderTransform = new TranslateTransform(),
        };
        _drifts.Add((TranslateTransform)panel.RenderTransform);

        for (int r = 0; r < rows; r++)
        {
            panel.Children.Add(new TextBlock
            {
                Text = RandomCode(charsPerRow),
                FontFamily = new FontFamily("Consolas"),
                FontSize = fontSize,
                LineHeight = lineHeight,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                Foreground = brush,
                CacheMode = new BitmapCache(),
            });
        }

        host.Children.Add(panel);
    }

    private static string RandomCode(int length)
    {
        const string alphabet = "0101011010ABCDEF";
        var chars = new char[length];
        for (int i = 0; i < length; i++)
            chars[i] = alphabet[Rnd.Next(alphabet.Length)];
        return new string(chars);
    }

    private LinearGradientBrush MakeShimmer(Color baseColor, Color accentColor, double phase)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
        };

        brush.GradientStops.Add(new GradientStop(baseColor, 0.0));
        brush.GradientStops.Add(new GradientStop(accentColor, 0.25 + phase % 0.5));
        brush.GradientStops.Add(new GradientStop(baseColor, 0.5 + phase % 0.4));
        brush.GradientStops.Add(new GradientStop(accentColor, 0.75 + phase % 0.25));

        for (int i = 1; i <= 3; i++) _shimmerStops.Add(brush.GradientStops[i]);
        return brush;
    }

    /// <summary>Двигается только фон: переливание по символам и вертикальное «течение» кода.</summary>
    private void StartBackgroundAnimation()
    {
        for (int i = 0; i < _shimmerStops.Count; i++)
        {
            var stop = _shimmerStops[i];
            var from = 0.05 + i * 0.25;
            var anim = new DoubleAnimation(from, from + 0.55, TimeSpan.FromSeconds(2.2 + i * 0.45))
            {
                RepeatBehavior = RepeatBehavior.Forever,
                AutoReverse = true,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            };
            Timeline.SetDesiredFrameRate(anim, Fps);
            stop.BeginAnimation(GradientStop.OffsetProperty, anim);
        }

        if (_drifts.Count > 0)
            _drifts[0].BeginAnimation(TranslateTransform.YProperty, MakeDrift(-6, 2, 7.5), HandoffBehavior.SnapshotAndReplace);
        if (_drifts.Count > 1)
            _drifts[1].BeginAnimation(TranslateTransform.YProperty, MakeDrift(-2, 2, 4.5), HandoffBehavior.SnapshotAndReplace);
        if (_drifts.Count > 2)
            _drifts[2].BeginAnimation(TranslateTransform.YProperty, MakeDrift(-1, 1, 3.2), HandoffBehavior.SnapshotAndReplace);
    }

    private static DoubleAnimation MakeDrift(double from, double to, double seconds)
    {
        var a = new DoubleAnimation(from, to, TimeSpan.FromSeconds(seconds))
        {
            RepeatBehavior = RepeatBehavior.Forever,
            AutoReverse = true,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Timeline.SetDesiredFrameRate(a, Fps);
        return a;
    }

    private void StopAnimations()
    {
        try
        {
            foreach (var s in _shimmerStops) s.BeginAnimation(GradientStop.OffsetProperty, null);
            foreach (var d in _drifts) d.BeginAnimation(TranslateTransform.YProperty, null);
        }
        catch { }
    }
}