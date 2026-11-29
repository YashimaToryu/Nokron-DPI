using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using ZapretGUI.Services;
using ZapretGUI.ViewModels;

namespace ZapretGUI;

public partial class MainWindow : Window
{
    private TrayService? _tray;

    public void MinimizeToTrayTest()
    {
        App.MainWindowTrayCreated = _tray != null;
    }

    public MainWindow()
    {
        InitializeComponent();
        DataContext = App.ViewModel;
        SourceInitialized += (_, _) => ApplyDarkTitleBar();
        ApplyWindowBackground();

        if (App.ViewModel != null)
        {
            AdminStatus.Text = App.ViewModel.IsAdmin ? "Администратор: да" : "Администратор: нет";
            AdminBanner.Visibility = App.ViewModel.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
        }

        _tray = new TrayService(
            () => { Show(); WindowState = WindowState.Normal; Activate(); },
            () => { if (App.ViewModel != null) _ = App.ViewModel.ToggleAsync(); },
            () => { System.Windows.Application.Current.Shutdown(); });

        if (App.ViewModel != null && App.ViewModel.MinimizeToTray)
            StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) Hide(); };

        Closing += (_, e) =>
        {
            if (App.ViewModel?.MinimizeToTray == true)
            {
                e.Cancel = true;
                Hide();
            }
        };

        Activated += (_, _) => UpdateSidebar();
        UpdateSidebar();
    }

    private void ApplyWindowBackground()
    {
        try
        {
            Background = (System.Windows.Media.Brush)FindResource("BgBrush");
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush");
        }
        catch { }
    }

    // ---- тёмная шапка окна (иначе Windows рисует белую полосу заголовка) ----
    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private void ApplyDarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int)); // DWMWA_USE_IMMERSIVE_DARK_MODE
            int caption = 0x00121519;                               // COLORREF для #191512
            DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int)); // DWMWA_CAPTION_COLOR
            int text = 0x00DFEAF3;                                  // COLORREF для #F3EADF
            DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));    // DWMWA_TEXT_COLOR
            int border = 0x00231C17;                                // COLORREF для #231C17
            DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));  // DWMWA_BORDER_COLOR
        }
        catch { }
    }

    public void Navigate(int index)
    {
        _currentIndex = index;
        ViewConnect.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        ViewStrat.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        ViewGames.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        ViewTools.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        ViewSettings.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;
        ViewLog.Visibility = index == 5 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSidebar();
    }

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && int.TryParse(b.Tag?.ToString(), out var idx))
            Navigate(idx);
    }

    private void UpdateSidebar()
    {
        var items = new[] { BtnConnect, BtnStrat, BtnGames, BtnTools, BtnSettings, BtnLog };
        for (int i = 0; i < items.Length; i++)
            items[i].Style = (Style)FindResource(i == _currentIndex ? "SidebarItemActive" : "SidebarItem");
    }

    private int _currentIndex;

    private void RestartAdmin_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule!.FileName,
                Verb = "runas",
                UseShellExecute = true,
            };
            Process.Start(psi);
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show("Не удалось перезапустить: " + ex.Message);
        }
    }
}
