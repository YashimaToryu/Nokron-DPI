using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using ZapretGUI.Services;
using ZapretGUI.ViewModels;

namespace ZapretGUI;

public partial class App : System.Windows.Application
{
    public static MainViewModel? ViewModel { get; private set; }
    public static ZapretService? Zapret { get; private set; }
    public static TrayService? Tray { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, args) =>
        {
            WriteCrash("DispatcherUnhandledException", args.Exception);
            try
            {
                System.Windows.MessageBox.Show(
                    "Произошла ошибка, приложение продолжит работу.\n\n" + args.Exception.Message +
                    "\n\nПодробности в crash.log рядом с ZapretGUI.exe.",
                    "Zapret GUI", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            catch { }
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            WriteCrash("AppDomain.UnhandledException", args.ExceptionObject as Exception);
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            WriteCrash("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };

        var selfTest = e.Args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase));
        var uiTest = e.Args.Any(a => a.Equals("--uitest", StringComparison.OrdinalIgnoreCase));
        var autoTest = e.Args.Any(a => a.Equals("--autotest", StringComparison.OrdinalIgnoreCase));
        var toolsTest = e.Args.Any(a => a.Equals("--toolstest", StringComparison.OrdinalIgnoreCase));
        var strategyTest = e.Args.Any(a => a.Equals("--strategytest", StringComparison.OrdinalIgnoreCase));
        var baseTest = e.Args.Any(a => a.Equals("--baselinetest", StringComparison.OrdinalIgnoreCase));
        var targetIdx = Array.FindIndex(e.Args, a => a.Equals("--targettest", StringComparison.OrdinalIgnoreCase));
        var targetTestUrl = targetIdx >= 0 && targetIdx + 1 < e.Args.Length ? e.Args[targetIdx + 1] : null;
        var guiAutoTest = e.Args.Any(a => a.Equals("--guiauto", StringComparison.OrdinalIgnoreCase));
        var gameTest = e.Args.Any(a => a.Equals("--gametest", StringComparison.OrdinalIgnoreCase));
        base.OnStartup(e);

        // «всё в одном exe»: распаковываем встроенный payload в %LOCALAPPDATA%\ZapretGUI
        try
        {
            if (PayloadExtractor.HasEmbeddedPayload())
            {
                var dir = PayloadExtractor.EnsureExtracted(s => WriteDiag("payload: " + s));
                AppPaths.Root = dir;
            }
        }
        catch (Exception ex)
        {
            WriteCrash("payload-extract", ex);
        }

        Zapret = new ZapretService();
        ViewModel = new MainViewModel(Zapret);

        if (selfTest)
        {
            _ = RunSelfTestAsync();
        }
        else if (autoTest)
        {
            _ = RunAutoTestAsync();
        }
        else if (toolsTest)
        {
            _ = RunToolsTestAsync();
        }
        else if (strategyTest)
        {
            _ = RunStrategyTestAsync();
        }
        else if (baseTest)
        {
            _ = RunBaselineTestAsync();
        }
        else if (targetTestUrl != null)
        {
            _ = RunTargetTestAsync(targetTestUrl);
        }
        else if (gameTest)
        {
            _ = RunGameTestAsync();
        }
        else
        {
            var wnd = new MainWindow();
            MainWindow = wnd;
            wnd.Show();
            if (ViewModel!.AutoCheckUpdates) _ = ViewModel!.CheckListsFreshnessAsync();
            if (uiTest) ScheduleUiTest(wnd);
            if (guiAutoTest) ScheduleGuiAuto(wnd);
        }
    }

    private async System.Threading.Tasks.Task RunBaselineTestAsync()
    {
        var sb = new StringBuilder();
        void W(string s) => sb.AppendLine(s);
        var svcMgr = new ServiceManager(Zapret!);
        var tester = new StrategyTester(Zapret!);
        bool serviceWasRunning = false;
        try
        {
            W("BASELINETEST " + DateTime.Now.ToString("u"));
            W("Наш zapret state до теста: " + Zapret!.State);
            await Zapret!.StopAsync();

            var foreignService = await svcMgr.ExistsAsync();
            var path = foreignService ? await svcMgr.GetBinaryPathAsync() : "(нет)";
            serviceWasRunning = foreignService && await svcMgr.IsRunningAsync();
            W("Чужая служба zapret: installed=" + foreignService + ", running=" + serviceWasRunning + ", path=" + path);

            if (serviceWasRunning)
            {
                var (okStop, _) = await svcMgr.StopServiceAsync();
                W("sc stop zapret -> " + okStop);
                await Task.Delay(1500);
            }
            var foreign = System.Diagnostics.Process.GetProcessesByName("winws")
                .Select(p => { try { return p.MainModule?.FileName ?? ""; } catch { return ""; } })
                .Where(s => !string.IsNullOrEmpty(s)).ToList();
            W("winws процессов: " + foreign.Count + (foreign.Count > 0 ? " (" + string.Join("; ", foreign) + ")" : ""));

            W("winws процессов сейчас: " + System.Diagnostics.Process.GetProcessesByName("winws").Length);
            var baseline = await tester.BaselineAsync(default);
            W($"БАЗОВАЯ ПРОВЕРКА БЕЗ ZAPRET: доступно {baseline.Passed} из {baseline.Total}");
        }
        catch (Exception ex) { W("EXCEPTION: " + ex); }
        finally
        {
            try
            {
                if (serviceWasRunning)
                {
                    var (ok, _) = await svcMgr.StartServiceAsync();
                    W("sc start zapret -> " + ok);
                }
            }
            catch { }
            try { File.WriteAllText(Path.Combine(AppPaths.Root, "baselinetest.log"), sb.ToString()); } catch { }
            Shutdown();
        }
    }

    private async System.Threading.Tasks.Task RunGameTestAsync()
    {
        var sb = new StringBuilder();
        void W(string s) => sb.AppendLine(s);
        try
        {
            W("GAMETEST " + DateTime.Now.ToString("u"));
            W("Steam path: " + (SteamLibrary.FindSteamPath() ?? "не найден"));
            var libs = SteamLibrary.GetLibraries();
            W("Библиотек: " + libs.Count + " -> " + string.Join("; ", libs));

            await ViewModel!.ScanGamesAsync();
            W("Игр найдено: " + ViewModel!.Games.Count);
            foreach (var g in ViewModel!.Games.Take(20))
                W($"  {g.Name} | appid={g.AppId} | dir={g.InstallDir}");

            if (ViewModel!.Games.Count > 0)
            {
                var game = ViewModel!.Games.First();
                var procs = SteamLibrary.FindGameProcesses(game);
                W("Процессов игры «" + game.Name + "»: " + procs.Count);

                // проверяем парсер сетевых подключений на процессах, которые точно есть
                var selfPid = System.Diagnostics.Process.GetCurrentProcess().Id;
                var selfEndpoints = await NetConnections.GetRemoteEndpointsAsync(selfPid);
                W("Свои сетевые подключения (проверка netstat-парсера): " + selfEndpoints.Count);

                var candidates = System.Diagnostics.Process.GetProcesses()
                    .Where(p => { try { return p.MainWindowHandle != IntPtr.Zero || p.ProcessName is "chrome" or "steam" or "Discord" or "svchost"; } catch { return false; } })
                    .Take(40).ToList();
                int withConn = 0;
                foreach (var p in candidates)
                {
                    var eps = await NetConnections.GetRemoteEndpointsAsync(p.Id);
                    if (eps.Count == 0) continue;
                    withConn++;
                    if (withConn <= 5)
                        W($"  {p.ProcessName} ({p.Id}): {eps.Count} -> " + string.Join(", ", eps.Take(3)));
                }
                W("Процессов с найденными подключениями: " + withConn + " из " + candidates.Count);

                ViewModel!.AutoLaunchGame = false;
                ViewModel!.SelectedGame = game;
                var t = DateTime.Now;
                await ViewModel!.PickForGameAsync();
                W("PickForGameAsync (без автозапуска игры) за " + (DateTime.Now - t).TotalSeconds.ToString("0.0") + " с");
                W("GamesStatus=" + ViewModel!.GamesStatus);
                W("GameFilterMode=" + ViewModel!.GameFilterModeIndex);
            }
        }
        catch (Exception ex) { W("EXCEPTION: " + ex); }
        try { File.WriteAllText(Path.Combine(AppPaths.Root, "gametest.log"), sb.ToString()); } catch { }
        Shutdown();
    }

    private async System.Threading.Tasks.Task RunTargetTestAsync(string url)
    {
        var sb = new StringBuilder();
        void W(string s) => sb.AppendLine(s);
        try
        {
            W("TARGETTEST " + DateTime.Now.ToString("u") + " url=" + url);
            ViewModel!.CustomTarget = url;
            await ViewModel!.RefreshStrategiesAsync();
            W("Стратегий: " + ViewModel!.Strategies.Count);
            var started = DateTime.Now;
            await ViewModel!.TestCustomTargetAsync();
            W("Elapsed=" + (DateTime.Now - started).TotalSeconds.ToString("0.0") + " s");
            W("Status=" + ViewModel!.TargetTestStatus);
            W("Selected=" + ViewModel!.SelectedStrategy + ", state=" + ViewModel!.State);
            foreach (var r in ViewModel!.TargetResults) W("  " + r.Line);
            await Zapret!.StopAsync();
        }
        catch (Exception ex) { W("EXCEPTION: " + ex); }
        try { File.WriteAllText(Path.Combine(AppPaths.Root, "targettest.log"), sb.ToString()); } catch { }
        Shutdown();
    }

    private async System.Threading.Tasks.Task RunStrategyTestAsync()
    {
        var sb = new StringBuilder();
        void W(string s) => sb.AppendLine(s);
        try
        {
            W("STRATEGYTEST " + DateTime.Now.ToString("u"));
            await ViewModel!.RefreshStrategiesAsync();
            var names = ViewModel!.Strategies.Select(s => s.FileName).ToList();
            W("Всего стратегий: " + names.Count);
            int ok = 0, fail = 0;
            foreach (var name in names)
            {
                await Zapret!.StopAsync();
                var started = await Zapret!.StartAsync(name);
                await Task.Delay(700);
                var alive = Zapret!.StartAsync != null && Zapret!.State == Services.ZapretState.Running;
                W($"  [{(started && alive ? "V" : "X")}] {name} — started={started}, state={Zapret!.State}");
                if (started && alive) ok++; else fail++;
                await Zapret!.StopAsync();
            }
            W($"ИТОГО: работает {ok}, не запустилось {fail}");
        }
        catch (Exception ex) { W("EXCEPTION: " + ex); }
        try { File.WriteAllText(Path.Combine(AppPaths.Root, "strategytest.log"), sb.ToString()); } catch { }
        Shutdown();
    }

    private async System.Threading.Tasks.Task RunToolsTestAsync()
    {
        var sb = new StringBuilder();
        void W(string s) => sb.AppendLine(s);
        try
        {
            W("TOOLSTEST " + DateTime.Now.ToString("u"));
            var vm = ViewModel!;
            await vm.RefreshStrategiesAsync();
            W("Strategies=" + vm.Strategies.Count);
            foreach (var s in vm.Strategies) W("  " + s.FileName + " | builtin=" + s.IsBuiltin + " | " + s.KindText);

            W("--- lists info ---");
            vm.RefreshListsInfo();
            W(vm.ListsSummary);

            W("--- update ipset ---");
            await vm.UpdateIpsetListAsync();
            W("ToolsStatus=" + vm.ToolsStatus);
            await Task.Delay(5000);
            W("ToolsStatus(after delay)=" + vm.ToolsStatus);

            W("--- service status ---");
            await vm.CheckServiceStatusAsync();
            W("ServiceStatusText=" + vm.ServiceStatusText);

            W("--- check updates ---");
            await vm.CheckUpdatesAsync();
            W("ToolsStatus=" + vm.ToolsStatus);
            await Task.Delay(4000);
            W("ToolsStatus(after delay)=" + vm.ToolsStatus);

            W("--- swap fake ---");
            await vm.SwapFakeAsync();
            W("ToolsStatus=" + vm.ToolsStatus);
            W("CurrentFake=" + vm.CurrentFakeText);

            W("--- run tests (targets) ---");
            await vm.RunTestsAsync();
            W("ToolsStatus=" + vm.ToolsStatus);

            W("--- diagnostics ---");
            await vm.RunDiagnosticsAsync();
            W("ToolsStatus=" + vm.ToolsStatus);

            W("--- builtin strategy start (lists + ipset) ---");
            var builtinName = ZapretGUI.Services.ZapretService.BuiltinListsStrategyName;
            var started = await Zapret!.StartAsync(builtinName);
            W("StartAsync(" + builtinName + ")=" + started + " state=" + Zapret!.State);
            if (started)
            {
                await Task.Delay(4000);
                W("state after 4s=" + Zapret!.State + " winws processes=" + System.Diagnostics.Process.GetProcessesByName("winws").Length);
            }
            await Zapret!.StopAsync();
            await Task.Delay(1000);
            W("after stop state=" + Zapret!.State + " winws left=" + System.Diagnostics.Process.GetProcessesByName("winws").Length);

            W("--- game/ipset filter args ---");
            Zapret!.GameFilterMode = GameFilterMode.Disabled;
            Zapret!.IpsetFilter = true;
            W("ARGS(disabled/ipset): " + Zapret!.BuildListsStrategyArgs().Length + " chars");
            W("has --ipset=" + Zapret!.BuildListsStrategyArgs().Contains("--ipset="));
            Zapret!.GameFilterMode = GameFilterMode.TcpAndUdp;
            Zapret!.IpsetFilter = false;
            var args = Zapret!.BuildListsStrategyArgs();
            W("ARGS(game tcp+udp/no ipset): has --filter-tcp=1024-65535 -> " + args.Contains("--filter-tcp=1024-65535"));
            W("has --filter-udp=1024-65535 -> " + args.Contains("--filter-udp=1024-65535"));
            W("has --ipset= -> " + args.Contains("--ipset="));
            W("wf-tcp contains game range -> " + args.Contains("--wf-tcp=80,443,2053,2083,2087,2096,8443,1024-65535"));
            Zapret!.GameFilterMode = GameFilterMode.Tcp;
            var argsTcp = Zapret!.BuildListsStrategyArgs();
            W("TCP-only: has --filter-tcp=1024-65535 -> " + argsTcp.Contains("--filter-tcp=1024-65535") + ", udp game -> " + argsTcp.Contains("--filter-udp=1024-65535"));
            Zapret!.GameFilterMode = GameFilterMode.Disabled;

            W("--- журнал (last 40 lines) ---");
            foreach (var line in vm.Log.Reverse().Take(40).Reverse()) W("  " + line);
        }
        catch (Exception ex) { W("EXCEPTION: " + ex); }
        try { File.WriteAllText(Path.Combine(AppPaths.Root, "toolstest.log"), sb.ToString()); } catch { }
        Shutdown();
    }

    private async System.Threading.Tasks.Task RunAutoTestAsync()
    {
        var sb = new StringBuilder();
        void W(string s) => sb.AppendLine(s);
        try
        {
            W("AUTOTEST " + DateTime.Now.ToString("u"));
            W("IsAdmin=" + ViewModel!.IsAdmin);
            await ViewModel!.RefreshStrategiesAsync();
            W("Strategies=" + ViewModel!.Strategies.Count);
            var started = DateTime.Now;
            await ViewModel!.AutoSelectAsync();
            W("Elapsed=" + (DateTime.Now - started).TotalSeconds.ToString("0.0") + " s");
            W("AutoSelectStatus=" + ViewModel!.AutoSelectStatus);
            W("SelectedStrategy=" + ViewModel!.SelectedStrategy);
            W("State=" + ViewModel!.State);
            foreach (var s in ViewModel!.Strategies)
                W("  " + s.FileName + " -> " + (string.IsNullOrEmpty(s.TestSummary) ? "(нет результата)" : s.TestSummary));
            W("Progress=" + ViewModel!.AutoSelectProgress);
            W("IsAutoSelecting=" + ViewModel!.IsAutoSelecting);
            await Zapret!.StopAsync();
        }
        catch (Exception ex) { W("EXCEPTION: " + ex); }
        try { File.WriteAllText(Path.Combine(AppPaths.Root, "autotest.log"), sb.ToString()); } catch { }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { Zapret?.StopAsync().GetAwaiter().GetResult(); } catch { }
        try { Tray?.Dispose(); } catch { }
        base.OnExit(e);
    }

    private void ScheduleGuiAuto(MainWindow wnd)
    {
        // имитация нажатия «Автоподбор» в реальном окне — чтобы ловить падения UI-потока
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            WriteDiag("guiauto: старт автоподбора из UI");
            try
            {
                wnd.Navigate(1);
                await ViewModel!.AutoSelectAsync();
                WriteDiag("guiauto: автоподбор завершён, status=" + ViewModel!.AutoSelectStatus);
            }
            catch (Exception ex)
            {
                WriteCrash("guiauto", ex);
            }
            await System.Threading.Tasks.Task.Delay(1500);
            WriteDiag("guiauto: выход");
            Shutdown();
        };
        timer.Start();
    }

    internal static void WriteCrash(string source, Exception? ex)
    {
        try
        {
            var path = Path.Combine(AppPaths.Root, "crash.log");
            var text = "=== " + DateTime.Now.ToString("u") + " [" + source + "] ===\r\n" + (ex?.ToString() ?? "(null)") + "\r\n\r\n";
            File.AppendAllText(path, text);
        }
        catch { }
    }

    internal static void WriteDiag(string line)
    {
        try
        {
            var path = Path.Combine(AppPaths.Root, "crash.log");
            File.AppendAllText(path, "DIAG " + DateTime.Now.ToString("HH:mm:ss") + " " + line + "\r\n");
        }
        catch { }
    }

    private void ScheduleUiTest(MainWindow wnd)
    {
        var sb = new StringBuilder();
        void W(string s) => sb.AppendLine(s);
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            try
            {
                W("UITEST " + DateTime.Now.ToString("u"));
                W("WindowLoaded=" + wnd.IsLoaded);
                W("WindowTitle=" + wnd.Title);
                W("IsAdmin=" + ViewModel!.IsAdmin);
                W("AdminBanner=" + wnd.AdminBanner.Visibility);
                W("Views: connect=" + (wnd.ViewConnect != null) + " strategies=" + (wnd.ViewStrat != null) +
                  " games=" + (wnd.ViewGames != null) + " tools=" + (wnd.ViewTools != null) +
                  " settings=" + (wnd.ViewSettings != null) + " log=" + (wnd.ViewLog != null));
                W("Connect visible=" + wnd.ViewConnect.Visibility);
                W("Strategies count in VM=" + ViewModel!.Strategies.Count);
                W("SelectedStrategy=" + ViewModel!.SelectedStrategy);
                W("StatusText=" + ViewModel!.StatusText);
                W("GamesCount=" + ViewModel!.Games.Count + " selectedGame=" + (ViewModel!.SelectedGame?.Name ?? "нет"));
                wnd.Navigate(1);
                W("After Navigate(1): strat=" + wnd.ViewStrat.Visibility + " connect=" + wnd.ViewConnect.Visibility);
                wnd.Navigate(2);
                W("After Navigate(2): games=" + wnd.ViewGames.Visibility + " tools=" + wnd.ViewTools.Visibility);
                wnd.Navigate(3);
                W("After Navigate(3): tools=" + wnd.ViewTools.Visibility);
                W("InfoIconsInTools=" + CountInfoIcons(wnd.ViewTools));
                W("InfoIconsInGames=" + CountInfoIcons(wnd.ViewGames));
                wnd.Navigate(4);
                W("After Navigate(4): settings=" + wnd.ViewSettings.Visibility);
                wnd.Navigate(5);
                W("After Navigate(5): log=" + wnd.ViewLog.Visibility);
                wnd.Navigate(0);
                W("After Navigate(0): connect=" + wnd.ViewConnect.Visibility);
                W("SidebarItemActive applied=" + ReferenceEquals(wnd.BtnConnect.Style, wnd.FindResource("SidebarItemActive")));
                W("SidebarItem inactive on others=" + ReferenceEquals(wnd.BtnStrat.Style, wnd.FindResource("SidebarItem")));
                W("Sidebar texts=[" + wnd.BtnConnect.Content + "|" + wnd.BtnStrat.Content + "|" + wnd.BtnGames.Content + "|" +
                  wnd.BtnTools.Content + "|" + wnd.BtnSettings.Content + "|" + wnd.BtnLog.Content + "]");
                W("AdminStatusText=" + wnd.AdminStatus.Text);
                W("AutoSelectButtonPresent=" + (wnd.ViewStrat != null));
                W("CanAutoSelect=" + ViewModel!.CanAutoSelect);
                W("BuiltinStrategyPresent=" + ViewModel!.Strategies.Any(s => s.IsBuiltin));
                ViewModel!.GameFilterModeIndex = 1;
                W("GameFilterModeIndex set 1 -> " + ViewModel!.GameFilterModeIndex + " (" + ViewModel!.GameFilterModeText + ")");
                ViewModel!.IpsetFilter = false;
                W("IpsetFilter set false -> " + ViewModel!.IpsetFilter);
                ViewModel!.GameFilterModeIndex = 0;
                ViewModel!.IpsetFilter = true;
                W("ToolsStatus=" + ViewModel!.ToolsStatus);
                W("ListsSummaryHasIpse tLine=" + ViewModel!.ListsSummary.Contains("ipset-all.txt"));
                W("ThemeBg=" + ((System.Windows.Media.SolidColorBrush)wnd.FindResource("BgBrush")).Color);
                W("ThemeAccent=" + ((System.Windows.Media.SolidColorBrush)wnd.FindResource("AccentBrush")).Color);
                W("ThemeText=" + ((System.Windows.Media.SolidColorBrush)wnd.FindResource("TextPrimaryBrush")).Color);
                W("ComboForeground=" + ((System.Windows.Media.SolidColorBrush)wnd.ViewTools.GameModeBox.Foreground).Color);
                W("ComboItems=" + wnd.ViewTools.GameModeBox.Items.Count);
                W("MascotMode=анимированный глаз (вектор)");
                W("WindowBg=" + (wnd.Background is System.Windows.Media.SolidColorBrush wb ? wb.Color.ToString() : "null"));
                var logBox = wnd.ViewLog.LogBox;
                W("LogListBg=" + (logBox.Background is System.Windows.Media.SolidColorBrush lb ? lb.Color.ToString() : logBox.Background?.ToString() ?? "null"));
                W("SettingsFileExists=" + System.IO.File.Exists(System.IO.Path.Combine(AppPaths.Root, "settings.json")));
                ViewModel!.CustomTarget = "https://example.com";
                W("CanTestTarget=" + ViewModel!.CanTestTarget);
                var input = wnd.ViewStrat.TargetInput;
                var go = wnd.ViewStrat.TargetGo;
                wnd.Navigate(1);
                wnd.UpdateLayout();
                var iy = input.TranslatePoint(new System.Windows.Point(0, 0), wnd.ViewStrat).Y;
                var gy = go.TranslatePoint(new System.Windows.Point(0, 0), wnd.ViewStrat).Y;
                W($"TargetRow: input h={input.ActualHeight:0.#} y={iy:0.#}, button h={go.ActualHeight:0.#} y={gy:0.#}, " +
                  $"sameLevel={Math.Abs(iy - gy) < 1.5}, inputWidth={input.ActualWidth:0.#}");
                wnd.Navigate(0);
                W("Mascot animations live: iris=" + wnd.Mascot.IrisShift.HasAnimatedProperties +
                  " blink=" + wnd.Mascot.Blink.HasAnimatedProperties +
                  " pupil=" + wnd.Mascot.PupilShift.HasAnimatedProperties);
                W("TargetParseUrls=" + string.Join(" | ",
                    new[] { "https://rutracker.org", "1.2.3.4:27015", "discord.com:443", "site.com" }
                        .Select(s => { try { var t = ZapretGUI.Services.TargetSpec.Parse(s); return t.Description; } catch (Exception ex) { return "ERR:" + ex.Message; } })));
                wnd.MinimizeToTrayTest();
                W("TrayCreated=" + MainWindowTrayCreated);
            }
            catch (Exception ex) { W("EXCEPTION: " + ex); }
            try { File.WriteAllText(Path.Combine(AppPaths.Root, "uitest.log"), sb.ToString()); } catch { }
            System.Windows.Application.Current.Shutdown();
        };
        timer.Start();
    }

    public static bool MainWindowTrayCreated { get; set; }

    private static int CountInfoIcons(System.Windows.DependencyObject root)
    {
        int count = 0;
        foreach (var child in System.Windows.LogicalTreeHelper.GetChildren(root))
        {
            if (child is ZapretGUI.Views.InfoIcon) count++;
            if (child is System.Windows.DependencyObject dep) count += CountInfoIcons(dep);
        }
        return count;
    }

    private async System.Threading.Tasks.Task RunSelfTestAsync()
    {
        var sb = new StringBuilder();
        void W(string s) { sb.AppendLine(s); }
        try
        {
            W("SELFTEST " + DateTime.Now.ToString("u"));
            W("IsAdmin=" + ViewModel!.IsAdmin);
            W("BaseDir=" + AppPaths.Root);
            W("StrategiesDir=" + Zapret!.StrategiesDir);
            var list = Zapret.ScanStrategies();
            W("Strategies found=" + list.Count + " [" + string.Join(", ", list) + "]");
            W("Winws present=" + File.Exists(Path.Combine(AppPaths.Root, "winws.exe")));
            W("WinDivert dll present=" + File.Exists(Path.Combine(AppPaths.Root, "WinDivert.dll")));
            W("WinDivert sys present=" + File.Exists(Path.Combine(AppPaths.Root, "WinDivert64.sys")));
            StartupService.SetEnabled(true);
            var regOn = StartupService.IsEnabled();
            StartupService.SetEnabled(false);
            var regOff = StartupService.IsEnabled();
            W("Startup registry round-trip: set true -> " + regOn + ", set false -> " + regOff);

            if (list.Count > 0)
            {
                var ok = await Zapret.StartAsync(list[0]);
                W("StartAsync returned=" + ok + " state=" + Zapret.State);
                await System.Threading.Tasks.Task.Delay(1500);
                W("State after 1.5s=" + Zapret.State);
                await Zapret.StopAsync();
                W("State after stop=" + Zapret.State);
                await System.Threading.Tasks.Task.Delay(800);
                var leftover = System.Diagnostics.Process.GetProcessesByName("winws").Length;
                W("winws processes left after stop=" + leftover);
                W("cmd processes left after stop=" + System.Diagnostics.Process.GetProcessesByName("cmd").Length);
            }
        }
        catch (Exception ex)
        {
            W("EXCEPTION: " + ex);
        }
        try { File.WriteAllText(Path.Combine(AppPaths.Root, "selftest.log"), sb.ToString()); } catch { }
        Shutdown();
    }
}

