using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Nokron.ViewModels;

namespace Nokron.Views;

public partial class LogView : System.Windows.Controls.UserControl
{
    // Прокрутка вниз откладывается: раньше ScrollIntoView вызывался прямо внутри
    // CollectionChanged и синхронно запускал UpdateLayout, из-за чего генератор
    // контейнеров WPF падал с «ItemsControl is inconsistent». Плюс флаг _pending
    // склеивает пачку добавлений в одно обновление раскладки.
    private bool _pending;
    private bool _hooked;
    private ScrollViewer? _scroll;

    public LogView()
    {
        InitializeComponent();
        DataContext = App.ViewModel;
        Hook();
        Loaded += (_, _) => Hook();
        Unloaded += (_, _) => Unhook();
    }

    private void Hook()
    {
        if (_hooked || App.ViewModel == null) return;
        App.ViewModel.Log.CollectionChanged += OnLogChanged;
        _hooked = true;
    }

    private void Unhook()
    {
        if (!_hooked || App.ViewModel == null) return;
        App.ViewModel.Log.CollectionChanged -= OnLogChanged;
        _hooked = false;
    }

    private void OnLogChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_pending) return;
        _pending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _pending = false;
            try
            {
                if (!IsLoaded) return;
                _scroll ??= FindScrollViewer(LogBox);
                if (_scroll != null) _scroll.ScrollToEnd();
            }
            catch { }
        }));
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv) return sv;
            var nested = FindScrollViewer(child);
            if (nested != null) return nested;
        }
        return null;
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
