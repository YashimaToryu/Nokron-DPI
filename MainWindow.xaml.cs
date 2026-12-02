using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Nokron.Services;
using Nokron.ViewModels;

namespace Nokron;

public partial class MainWindow : Window
{
    private TrayService? _tray;
    private bool _forceClose;
    private HwndSource? _hwndSource;
    private const int HotkeyId = 0x5A01;
    private const int HotkeyIdPresentation = 0x5A02;
    private const int WmHotkey = 0x0312;

    public void MinimizeToTrayTest()
    {
        App.MainWindowTrayCreated = _tray != null;
    }

    public MainWindow()
    {
        InitializeComponent();
        DataContext = App.ViewModel;
        SourceInitialized += (_, _) =>
        {
            ApplyDarkTitleBar();
            ApplyMicaState();
            RegisterHotkey();
        };

        if (App.ViewModel != null)
            App.ViewModel.MicaChanged += () => Dispatcher.BeginInvoke(new Action(ApplyMicaState));
        ApplyWindowBackground();

        if (App.ViewModel != null)
        {
            AdminStatus.Text = App.ViewModel.IsAdmin ? "Администратор: да" : "Администратор: нет";
            AdminBanner.Visibility = App.ViewModel.IsAdmin ? Visibility.Collapsed : Visibility.Visible;
        }

        _tray = new TrayService(
            () => { Show(); WindowState = WindowState.Normal; Activate(); },
            () => { if (App.ViewModel != null) _ = App.ViewModel.ToggleAsync(); },
            () => ExitApplication());

        // Клик по иконке в панели задач должен разворачивать окно, а не сворачивать.
        // Прячем в трей только при сворачивании, и всегда восстанавливаем состояние при активации.
        Activated += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }
            if (!IsVisible) Show();
            UpdateSidebar();

        // Сначала список игр (карта exe), потом наблюдение: иначе карта пуста
        // чистка устаревших адресов серверов игр
        try
        {
            var (games, removed) = GameServerCache.Cleanup();
            App.ViewModel?.LogAdd($"[{DateTime.Now:HH:mm:ss}] Кэш серверов игр: записей {games}, убрано устаревших {removed}.");
        }
        catch { }

        _ = App.ViewModel?.ScanGamesAsync();
        if (App.ViewModel?.AutoGameWatch == true)
            App.ViewModel.StartGameWatcher();
        };

        if (_tray != null)
            _tray.NotifyClicked += kind =>
            {
                Show(); WindowState = WindowState.Normal; Activate();
                Navigate(5);   // Инструменты = диагностика
                if (kind == TrayService.Kind.Error && App.ViewModel != null)
                    _ = App.ViewModel.RunDiagnosticsAsync();
            };

        // Клик по кнопке в панели задач должен работать нативно (свернуть/развернуть),
        // а не прятать окно в трей. Скрытие в трей остаётся только при закрытии окна крестиком.


        Closing += (_, e) =>
        {
            if (_forceClose) return;

            // настоящий выход: спрашиваем, если обход включён
            if (App.ViewModel?.ConfirmOnExit == true && App.ViewModel.State == DpiState.Running)
            {
                var answer = System.Windows.MessageBox.Show(
                    "Обход DPI сейчас включён. Выйти и остановить его?",
                    "Nokron DPI", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
                ExitApplication();
                e.Cancel = true;
                return;
            }

            if (App.ViewModel?.MinimizeToTray == true)
            {
                e.Cancel = true;
                Hide();
            }
        };
    }

    /// <summary>Выход из приложения: останавливает winws и закрывает окно без переспроса.</summary>
    public void ExitApplication()
    {
        if (_forceClose) return;
        _forceClose = true;
        try
        {
            App.ViewModel?.CancelAutoSelect();
            App.ViewModel?.CancelTargetTest();
            App.ViewModel?.CancelGameTest();
        }
        catch { }
        UnregisterHotkey();
        try { _tray?.Dispose(); } catch { }
        System.Windows.Application.Current.Shutdown();
    }

    // ---- глобальная горячая клавиша Ctrl+Alt+Z: вкл/выкл ----
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private void TogglePresentation()
    {
        if (App.ViewModel == null) return;
        App.ViewModel.PresentationMode = !App.ViewModel.PresentationMode;
        App.Tray?.Notify("Nokron DPI", App.ViewModel.PresentationMode
            ? "Режим презентации включён: адреса и имена скрыты."
            : "Режим презентации выключен.");
    }

    private void RegisterHotkey()
    {
        try
        {
            var helper = new WindowInteropHelper(this);
            _hwndSource = HwndSource.FromHwnd(helper.Handle);
            _hwndSource?.AddHook(HotkeyHook);
            const uint MOD_ALT = 0x0001, MOD_CONTROL = 0x0002, MOD_NOREPEAT = 0x4000;
            RegisterHotKey(helper.Handle, HotkeyId, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, 0x5A);       // Ctrl+Alt+Z
            RegisterHotKey(helper.Handle, HotkeyIdPresentation, MOD_CONTROL | 0x0004 | MOD_NOREPEAT, 0x50); // Ctrl+Shift+P
        }
        catch { }
    }

    private void UnregisterHotkey()
    {
        try
        {
            var helper = new WindowInteropHelper(this);
            UnregisterHotKey(helper.Handle, HotkeyId);
            UnregisterHotKey(helper.Handle, HotkeyIdPresentation);
        }
        catch { }
        try { _hwndSource?.RemoveHook(HotkeyHook); } catch { }
    }

    private IntPtr HotkeyHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyIdPresentation)
        {
            handled = true;
            TogglePresentation();
            return IntPtr.Zero;
        }

        if (msg == WmHotkey && wParam.ToInt32() == HotkeyId)
        {
            handled = true;
            if (App.ViewModel != null)
            {
                _ = App.ViewModel.ToggleAsync();
                App.Tray?.Notify("Nokron DPI", App.ViewModel.State == DpiState.Running
                    ? "Обход включён (Ctrl+Alt+Z)"
                    : "Обход выключен (Ctrl+Alt+Z)");
            }
        }
        return IntPtr.Zero;
    }

    /// <summary>Mica: полупрозрачный фон окна (Windows 11). На старой Windows просто игнорируется.</summary>
    public void ApplyMicaState()
    {
        try
        {
            var enabled = App.ViewModel?.MicaEnabled == true && MicaSupport.IsSupported;
            var hwnd = new WindowInteropHelper(this).Handle;
            var applied = MicaSupport.Apply(hwnd, enabled);

            if (applied && enabled)
            {
                Background = System.Windows.Media.Brushes.Transparent;
                ContentRoot.Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromArgb(0xE0, 0x0D, 0x0F, 0x17));
            }
            else
            {
                Background = (System.Windows.Media.Brush)FindResource("BgBrush");
                ContentRoot.Background = (System.Windows.Media.Brush)FindResource("BgBrush");
            }
        }
        catch { }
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

    // ---- тёмная шапка окна ----
    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private void ApplyDarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            int caption = 0x00170F0D;
            DwmSetWindowAttribute(hwnd, 35, ref caption, sizeof(int));
            int text = 0x00F8ECE9;
            DwmSetWindowAttribute(hwnd, 36, ref text, sizeof(int));
            int border = 0x00272427;
            DwmSetWindowAttribute(hwnd, 34, ref border, sizeof(int));
        }
        catch { }
    }

    public void Navigate(int index)
    {
        _currentIndex = index;
        ViewConnect.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        ViewStrat.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        ViewGames.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        ViewStealth.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        ViewPrivacy.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;
        ViewQos.Visibility = index == 5 ? Visibility.Visible : Visibility.Collapsed;
        ViewTools.Visibility = index == 6 ? Visibility.Visible : Visibility.Collapsed;
        ViewSettings.Visibility = index == 7 ? Visibility.Visible : Visibility.Collapsed;
        ViewLog.Visibility = index == 8 ? Visibility.Visible : Visibility.Collapsed;
        ViewInfo.Visibility = index == 9 ? Visibility.Visible : Visibility.Collapsed;
        UpdateSidebar();
    }

    private void Nav_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && int.TryParse(b.Tag?.ToString(), out var idx))
            Navigate(idx);
    }

    private void UpdateSidebar()
    {
        var items = new[] { BtnConnect, BtnStrat, BtnGames, BtnStealth, BtnPrivacy, BtnQos, BtnTools, BtnSettings, BtnLog, BtnInfo };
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
            ExitApplication();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show("Не удалось перезапустить: " + ex.Message);
        }
    }
}