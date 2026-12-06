using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using Nokron.Services;
using Nokron.ViewModels;

namespace Nokron;

public partial class App : System.Windows.Application
{
    public static MainViewModel? ViewModel { get; private set; }
    public static DpiService? Dpi { get; private set; }
    public static TrayService? Tray { get; private set; }

    // Защита от лавины повторяющихся исключений: один обработчик, одно сообщение,
    // без рекурсии в журнал.
    private static int _handlerBusy;
    private static int _crashCount;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            // Раньше здесь на каждый сбой открывался MessageBox и снова писалось в журнал.
            // Если сбой повторялся на каждой отрисовке, обработчик вызывал сам себя
            // и приложение умирало с переполнением стека (0xc00000fd в dwrite.dll).
            if (Interlocked.Exchange(ref _handlerBusy, 1) == 1) return;
            try
            {
                WriteCrash("DispatcherUnhandledException", args.Exception);
                if (Interlocked.Increment(ref _crashCount) <= 1)
                {
                    System.Windows.MessageBox.Show(
                        "Произошла ошибка, приложение продолжит работу.\n\n" + args.Exception.Message +
                        "\n\nПодробности в crash.log рядом с Nokron.exe.",
                        "Nokron DPI", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch { }
            finally { Interlocked.Exchange(ref _handlerBusy, 0); }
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

        base.OnStartup(e);

        // «всё в одном exe»: распаковываем встроенный payload в %LOCALAPPDATA%\Nokron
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

        Dpi = new DpiService();
        ViewModel = new MainViewModel(Dpi);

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

        else if (e.Args.Any(a => a.Equals("--extra", StringComparison.OrdinalIgnoreCase)))
        {
            _ = RunExtrasTestAsync();
        }
        else if (e.Args.Any(a => a.Equals("--render", StringComparison.OrdinalIgnoreCase)))
        {
            _ = RunRenderTestAsync();
        }
        else if (e.Args.Any(a => a.Equals("--autopick", StringComparison.OrdinalIgnoreCase)))
        {
            _ = RunAutoPickTestAsync();
        }
        else if (e.Args.Any(a => a.Equals("--matrix", StringComparison.OrdinalIgnoreCase)))
        {
            _ = RunMatrixTestAsync();
        }
        else
        {
            var wnd = new MainWindow();
            MainWindow = wnd;
            wnd.Show();
            if (ViewModel!.AutoCheckUpdates) _ = ViewModel!.CheckListsFreshnessAsync();
            if (uiTest) ScheduleUiTest(wnd);
            if (guiAutoTest) ScheduleGuiAuto(wnd);
            if (e.Args.Any(a => a.Equals("--logstress", StringComparison.OrdinalIgnoreCase))) ScheduleLogStress(wnd);
            if (e.Args.Any(a => a.Equals("--rusttest", StringComparison.OrdinalIgnoreCase))) ScheduleRustTest();
        }
    }

    /// <summary>
    /// Проверка ядра на Rust из самого приложения: замеры, статистика задержек,
    /// разбор списка доменов и анонимизация. Результат пишется в rusttest.log.
    /// </summary>
    private void ScheduleRustTest()
    {
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            var sb = new StringBuilder();
            void W(string s) { sb.AppendLine(s); }
            try
            {
                W("RUSTTEST " + DateTime.Now.ToString("u"));
                W("dll рядом: " + File.Exists(Path.Combine(AppContext.BaseDirectory, "nokron_core.dll")));

                var tcp = RustBridge.MeasureTcp("discord.com", 443, 4000);
                W("tcp discord: " + tcp + " мс");
                var udp = RustBridge.MeasureUdp("stun.l.google.com", 19302, 3000);
                W("udp stun: " + udp + " мс");

                var st = RustBridge.LatencyStats(new long[] { 18, 22, 19, 120, 21, 20 });
                W($"stats: n={st.N} min={st.Min} max={st.Max} mean={st.Mean:0.0} p50={st.P50} p95={st.P95} jitter={st.Jitter:0.0}");

                var stEmpty = RustBridge.LatencyStats(Array.Empty<long>());
                W("stats пустой: n=" + stEmpty.N);

                var scan = RustBridge.ScanDomains("https://rutracker.org/forum\nExample.COM\nexample.com\nне-домен\n*.discord.com");
                W($"scan: total={scan.Total} valid={scan.Valid} dup={scan.Duplicates} invalid={scan.Invalid.Count} " +
                  "normalized=" + string.Join(",", scan.Normalized));

                var anon = RustBridge.Anonymize("192.168.1.10:27015 mac 00:1A:2B:3C:4D:5E путь C:\\Users\\Kirill\\a.txt v 1.5.1");
                W("anon: " + anon);

                // проверки-утверждения
                W("CHECK ip скрыт: " + (!anon.Contains("192.168.1.10")));
                W("CHECK mac скрыт: " + (!anon.Contains("00:1A:2B:3C:4D:5E")));
                W("CHECK имя пользователя скрыто: " + (!anon.Contains("Kirill")));
                W("CHECK версия сохранена: " + anon.Contains("1.5.1"));
                W("CHECK p95=120: " + (st.P95 == 120));
                W("CHECK дубль найден: " + (scan.Duplicates == 1));
                W("CHECK домены очищены: " + string.Join(",", scan.Normalized).Equals("rutracker.org,example.com,discord.com"));

                // LatencyStats из замеров (тот класс, которым пользуется подбор)
                var ls = new Services.LatencyStats();
                foreach (var sample in new long[] { 30, 40, 50, 900 }) ls.Samples.Add(sample);
                W($"LatencyStats: avg={ls.Avg} p95={ls.P95} jitter={ls.Jitter:0.0} text={ls.Text}");
                W("CHECK LatencyStats.p95=900: " + (ls.P95 == 900));

                // --- новые модули на Rust ---
                var t1 = Services.TargetSpec.Parse("https://rutracker.org/forum/index.php");
                W($"target http: kind={t1.Kind} host={t1.Host} port={t1.Port}");
                var t2 = Services.TargetSpec.Parse("1.2.3.4:27015");
                W($"target tcp: kind={t2.Kind} host={t2.Host} port={t2.Port}");
                W("CHECK target http: " + (t1.Kind == Services.TargetKind.Http && t1.Host == "rutracker.org" && t1.Port == 443));
                W("CHECK target tcp: " + (t2.Kind == Services.TargetKind.Tcp && t2.Host == "1.2.3.4" && t2.Port == 27015));
                var badTarget = false;
                try { Services.TargetSpec.Parse("это не адрес"); } catch (ArgumentException) { badTarget = true; }
                W("CHECK target мусор отклонён: " + badTarget);

                var ss = new Services.StrategyScore
                {
                    Availability = 50,
                    LatencyMs = (long)new long[] { 120, 130, 125, 140, 135 }.Average(),
                };
                var fastScore = RustBridge.ScoreStrategy(new long[] { 120, 130, 125, 140, 135 }, 5, 5);
                W("score_strategy raw: " + RustBridge.LastError);
                W($"score_strategy: total={fastScore?.Total} speed={fastScore?.Speed} stability={fastScore?.Stability} latency={fastScore?.Latency}");
                W("CHECK score_strategy total>=90: " + (fastScore != null && fastScore.Total >= 90));
                W("CHECK score_strategy пусто: " + (RustBridge.ScoreStrategy(Array.Empty<long>(), 5, 0)?.Total == 0));

                var gs = RustBridge.ScoreGame(new long[] { 40, 42, 45, 48, 50 }, 0);
                W($"score_game: total={gs?.Total} p50={gs?.P50} p95={gs?.P95} jitter={gs?.Jitter:0.0} dq={gs?.Disqualified}");
                W("CHECK score_game ok: " + (gs != null && !gs.Disqualified && gs.Total > 50));
                var gsLoss = RustBridge.ScoreGame(Array.Empty<long>(), 10);
                W("CHECK score_game нет ответов -> дисквал: " + (gsLoss != null && gsLoss.Disqualified));

                var items = new[] { "general (ALT).bat", "general (EXP).bat", "general (SIMPLE FAKE).bat", "general (FAKE TLS AUTO).bat", "general.bat" };
                var ordered = RustBridge.OrderSmart(items, null, null, new[] { "general (ALT).bat", "general (SIMPLE FAKE).bat" });
                W("order_smart: " + string.Join(" | ", ordered ?? new List<string>()));
                W("CHECK order_smart сохранил все: " + (ordered != null && ordered.Count == items.Length));
                W("CHECK order_smart пресет первым: " + (ordered != null && ordered.Count > 0 && ordered[0] == "general (ALT).bat"));

                // --- новые модули: прогноз, SNI, чистка кэша, нормализация домена ---
                var pred = RustBridge.Predict("general (FAKE TLS AUTO).bat", "general (FAKE TLS AUTO).bat",
                    new[] { "general (FAKE TLS AUTO).bat", "general (ALT).bat" }, 10, 9, 20);
                W("predict: " + pred);
                W("CHECK predict >50: " + (pred != null && pred.Value > 50));
                W("CHECK predict в диапазоне: " + (pred != null && pred.Value >= 0 && pred.Value <= 100));

                var dom = RustBridge.NormalizeDomain("  \"HTTPS://Example.COM:8443/path?x=1\"  ");
                W("normalize_domain: " + dom);
                W("CHECK normalize_domain: " + (dom == "example.com"));

                var tmpSrc = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sni-src.bin");
                var tmpDst = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sni-dst.bin");
                var donor = "ya.ru";
                var fakeSni = new byte[64];
                // вручную собираем расширение server_name: 00 00 <len16> 00 <namelen16> <name>
                var nameBytes = System.Text.Encoding.ASCII.GetBytes("www.example.com");
                fakeSni[0] = 0; fakeSni[1] = 0;
                fakeSni[2] = 0; fakeSni[3] = (byte)(3 + nameBytes.Length);
                fakeSni[4] = 0;
                fakeSni[5] = 0; fakeSni[6] = (byte)nameBytes.Length;
                Array.Copy(nameBytes, 0, fakeSni, 7, nameBytes.Length);
                System.IO.File.WriteAllBytes(tmpSrc, fakeSni);
                var sni = RustBridge.RewriteSni(tmpSrc, donor, tmpDst);
                var sniOut = System.IO.File.Exists(tmpDst) ? System.Text.Encoding.ASCII.GetString(System.IO.File.ReadAllBytes(tmpDst), 7, nameBytes.Length) : "";
                W($"rewrite_sni: ok={sni?.Ok} msg={sni?.Message} first={sniOut}");
                W("CHECK rewrite_sni: " + (sni != null && sni.Ok && sniOut.StartsWith(donor)));
                try { System.IO.File.Delete(tmpSrc); System.IO.File.Delete(tmpDst); } catch { }

                var now = DateTime.Now;
                var seen = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase)
                {
                    ["1.2.3.4:27015"] = now,
                    ["5.6.7.8:27015"] = now.AddDays(-30),
                };
                var pruned = RustBridge.PruneEndpoints(
                    new[] { "1.2.3.4:27015", "5.6.7.8:27015", "9.9.9.9:27015" },
                    seen, now.AddDays(-1), now, TimeSpan.FromDays(14), TimeSpan.FromHours(6), 8);
                W("prune: " + string.Join(",", pruned ?? new List<string>()));
                W("CHECK prune оставил живой: " + (pruned != null && pruned.Contains("1.2.3.4:27015")));
                W("CHECK prune убрал старый: " + (pruned != null && !pruned.Contains("5.6.7.8:27015")));
                W("CHECK prune убрал неотвечавший: " + (pruned != null && !pruned.Contains("9.9.9.9:27015")));

                var httpProbe = RustBridge.HttpProbe("www.google.com", 443, 8000);
                W("http_probe: " + (httpProbe == null ? "null" : $"ok={httpProbe.Ok} ms={httpProbe.Ms} err={httpProbe.Error}"));
                W("CHECK http_probe ок: " + (httpProbe != null && httpProbe.Ok));

                var tcpProbe = RustBridge.TcpProbe("discord.com", 443, 5000);
                W("tcp_probe: " + (tcpProbe == null ? "null" : $"ok={tcpProbe.Ok} ms={tcpProbe.Ms} err={tcpProbe.Error}"));
                W("CHECK tcp_probe ок: " + (tcpProbe != null && tcpProbe.Ms > 0));

                var hdr = RustBridge.ParseHttpHeaders("HTTP/1.1 301 Moved\r\nServer: nginx\r\nContent-Type: text/html\r\nLocation: https://x.y/\r\n\r\n");
                W("headers: " + (hdr == null ? "null" : $"status={hdr.Status} server={hdr.Server} ct={hdr.ContentType} loc={hdr.Location}"));
                W("CHECK headers: " + (hdr != null && hdr.Status == 301 && hdr.Server == "nginx" && hdr.Location == "https://x.y/"));

                W("ГОТОВО");
            }
            catch (Exception ex) { W("ОШИБКА: " + ex); }
            try { File.WriteAllText(Path.Combine(AppPaths.Root, "rusttest.log"), sb.ToString(), new UTF8Encoding(false)); } catch { }
            Shutdown();
        };
        timer.Start();
    }

    /// <summary>
    /// Проверка устойчивости журнала: пишет тысячи строк из многих потоков,
    /// попутно заставляя окно перерисовываться. Именно на этом сценарии
    /// приложение раньше падало с «ItemsControl is inconsistent».
    /// </summary>
    private void ScheduleLogStress(MainWindow wnd)
    {
        var sb = new StringBuilder();
        void W(string s) { sb.AppendLine(s); lock (sb) { } }
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += async (_, _) =>
        {
            timer.Stop();
            var started = DateTime.Now;
            try
            {
                W("LOGSTRESS " + DateTime.Now.ToString("u"));
                wnd.Navigate(7);   // открываем сам журнал

                const int producers = 8, perProducer = 400;
                var tasks = new System.Threading.Tasks.Task[producers];
                for (var p = 0; p < producers; p++)
                {
                    var id = p;
                    tasks[p] = System.Threading.Tasks.Task.Run(() =>
                    {
                        for (var i = 0; i < perProducer; i++)
                            ViewModel!.LogAdd($"[{DateTime.Now:HH:mm:ss.fff}] поток {id} строка {i} — проверка устойчивости журнала");
                    });
                }
                await System.Threading.Tasks.Task.WhenAll(tasks);
                W("все потоки отработали за " + (DateTime.Now - started).TotalMilliseconds.ToString("0") + " мс");

                // выдаём очередь диспетчера и принудительно раскладываем окно
                for (var i = 0; i < 40; i++)
                {
                    await System.Threading.Tasks.Task.Delay(25);
                    wnd.UpdateLayout();
                }

                W("строк в журнале после обрезки: " + ViewModel!.Log.Count);
                W("вертикальная прокрутка видна: " + (wnd.ViewLog.Visibility.ToString()));
                W("ошибок не зафиксировано");
            }
            catch (Exception ex)
            {
                W("EXCEPTION: " + ex);
            }
            try { File.WriteAllText(Path.Combine(AppPaths.Root, "logstress.log"), sb.ToString()); } catch { }
            Shutdown();
        };
        timer.Start();
    }

    private async System.Threading.Tasks.Task RunBaselineTestAsync()
    {
        var sb = new StringBuilder();
        void W(string s) => sb.AppendLine(s);
        var svcMgr = new ServiceManager(Dpi!);
        var tester = new StrategyTester(Dpi!);
        bool serviceWasRunning = false;
        try
        {
            W("BASELINETEST " + DateTime.Now.ToString("u"));
            W("Наш nokron state до теста: " + Dpi!.State);
            await Dpi!.StopAsync();

            var foreignService = await svcMgr.ExistsAsync();
            var path = foreignService ? await svcMgr.GetBinaryPathAsync() : "(нет)";
            serviceWasRunning = foreignService && await svcMgr.IsRunningAsync();
            W("Чужая служба nokron: installed=" + foreignService + ", running=" + serviceWasRunning + ", path=" + path);

            if (serviceWasRunning)
            {
                var (okStop, _) = await svcMgr.StopServiceAsync();
                W("sc stop nokron -> " + okStop);
                await Task.Delay(1500);
            }
            var foreign = System.Diagnostics.Process.GetProcessesByName("winws")
                .Select(p => { try { return p.MainModule?.FileName ?? ""; } catch { return ""; } })
                .Where(s => !string.IsNullOrEmpty(s)).ToList();
            W("winws процессов: " + foreign.Count + (foreign.Count > 0 ? " (" + string.Join("; ", foreign) + ")" : ""));

            W("winws процессов сейчас: " + System.Diagnostics.Process.GetProcessesByName("winws").Length);
            var baseline = await tester.BaselineAsync(default);
            W($"БАЗОВАЯ ПРОВЕРКА БЕЗ ОБХОДА: доступно {baseline.Passed} из {baseline.Total}");
        }
        catch (Exception ex) { W("EXCEPTION: " + ex); }
        finally
        {
            try
            {
                if (serviceWasRunning)
                {
                    var (ok, _) = await svcMgr.StartServiceAsync();
                    W("sc start nokron -> " + ok);
                }
            }
            catch { }
            try { File.WriteAllText(Path.Combine(AppPaths.Root, "baselinetest.log"), sb.ToString()); } catch { }
            Shutdown();
        }
    }

    private System.Threading.Tasks.Task RunRenderTestAsync()
    {
        var sb = new StringBuilder();
        void W(string s) => sb.AppendLine(s);
        try
        {
            W("RENDER " + DateTime.Now.ToString("u"));
            var view = new Nokron.Views.ConnectView { Width = 420, Height = 640 };
            view.Measure(new System.Windows.Size(420, 640));
            view.Arrange(new System.Windows.Rect(0, 0, 420, 640));
            view.UpdateLayout();

            var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap(420, 640, 96, 96,
                System.Windows.Media.PixelFormats.Pbgra32);
            bmp.Render(view);
            var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
            enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
            var path = Path.Combine(AppPaths.UserData, "ouroboros.png");
            using (var fs = File.Create(path)) enc.Save(fs);
            W("png=" + path + " bytes=" + new FileInfo(path).Length);

            var label = view.GetType().GetField("PowerLabel",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)
                ?.GetValue(view) as System.Windows.Controls.TextBlock;
            var sub = view.GetType().GetField("PowerSub",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)
                ?.GetValue(view) as System.Windows.Controls.TextBlock;
            if (label != null && ViewModel != null)
            {
                foreach (var st in new[] { Nokron.Services.DpiState.Stopped, Nokron.Services.DpiState.Starting,
                                           Nokron.Services.DpiState.Running, Nokron.Services.DpiState.Error })
                {
                    ViewModel.State = st;
                    view.UpdateLayout();
                    W($"state={st}: label='{label.Text}' subOpacity={(sub?.Opacity ?? -1):0.0#}");
                }
                ViewModel.State = Nokron.Services.DpiState.Stopped;
            }

            foreach (var name in new[] { "PowerBtn", "PowerLabel" })
            {
                var field = view.GetType().GetField(name,
                    System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
                var el = field?.GetValue(view) as System.Windows.FrameworkElement;
                if (el == null) { W(name + ": не найден"); continue; }
                var b = el.TransformToAncestor(view).TransformBounds(new System.Windows.Rect(0,0,el.ActualWidth,el.ActualHeight));
                W($"{name}: bounds {b.X:0.#},{b.Y:0.#} {b.Width:0.#}x{b.Height:0.#}");
            }
        }
        catch (Exception ex) { W("EXCEPTION: " + ex); }
        try { File.WriteAllText(Path.Combine(AppPaths.UserData, "render.log"), sb.ToString()); } catch { }
        Shutdown();
        return Task.CompletedTask;
    }

    private async System.Threading.Tasks.Task RunAutoPickTestAsync()
    {
        var sb = new StringBuilder();
        void W(string s) => sb.AppendLine(s);
        try
        {
            W("AUTOPICK " + DateTime.Now.ToString("u"));
            var vm = ViewModel!;
            await vm.RefreshStrategiesAsync();
            if (vm.Games.Count == 0) await vm.ScanGamesAsync();
            var g = vm.Games.FirstOrDefault(x => x.Name.Contains("DARK SOULS", StringComparison.OrdinalIgnoreCase)) ?? vm.Games.FirstOrDefault();
            vm.SelectedGame = g;
            W("game=" + (g?.Name ?? "нет"));
            var sw = DateTime.Now;
            await vm.RunAutoPickAsync();
            W("elapsed=" + (DateTime.Now - sw).TotalSeconds.ToString("0") + "s");
            W("verdict=" + vm.AutoPickVerdict);
            W($"discord={vm.DiscordCard.ValueText} ok={vm.DiscordCard.Ok} strategy={vm.DiscordCard.Strategy}");
            W($"game={vm.GameCard.ValueText} ok={vm.GameCard.Ok} strategy={vm.GameCard.Strategy}");
            W($"youtube={vm.YoutubeCard.ValueText} ok={vm.YoutubeCard.Ok} strategy={vm.YoutubeCard.Strategy}");
            W("selected=" + vm.SelectedStrategy);
            W("--- log ---");
            foreach (var l in vm.AutoPickLog) W("  " + l);
            await Dpi!.StopAsync();
        }
        catch (Exception ex) { W("EXCEPTION: " + ex); }
        try { File.WriteAllText(Path.Combine(AppPaths.UserData, "autopick.log"), sb.ToString()); } catch { }
        Shutdown();
    }

    private async System.Threading.Tasks.Task RunMatrixTestAsync()
    {
        var sb = new StringBuilder();
        void W(string s) => sb.AppendLine(s);
        try
        {
            W("MATRIX " + DateTime.Now.ToString("u"));
            var vm = ViewModel!;
            if (vm.Games.Count == 0) await vm.ScanGamesAsync();
            var g = vm.Games.FirstOrDefault(x => x.Name.Contains("DARK SOULS", StringComparison.OrdinalIgnoreCase)) ?? vm.Games.FirstOrDefault();
            if (g == null) { W("игр не найдено"); return; }
            vm.SelectedGame = g;
            vm.AutoLaunchGame = true;
            W("game=" + g.Name);
            var sw = DateTime.Now;
            await vm.PickForGameAsync();
            W("elapsed=" + (DateTime.Now - sw).TotalSeconds.ToString("0") + "s");
            W("status=" + vm.GamesStatus);
            W("summary=" + vm.GameSummary);
            W("selected=" + vm.SelectedStrategy);
            foreach (var r in vm.GameMatrix)
                W($"  {r.FileName,-40} game={r.GameText,-12} yt={r.YoutubeText,-10} dc={r.DiscordText,-10} | {r.Verdict}");
            await Dpi!.StopAsync();
        }
        catch (Exception ex) { W("EXCEPTION: " + ex); }
        try { File.WriteAllText(Path.Combine(AppPaths.UserData, "matrix.log"), sb.ToString()); } catch { }
        Shutdown();
    }

    private async System.Threading.Tasks.Task RunExtrasTestAsync()
    {
        var sb = new StringBuilder();
        void W(string s) => sb.AppendLine(s);
        try
        {
            W("EXTRAS " + DateTime.Now.ToString("u"));
            var vm = ViewModel!;
            W("Engine=" + EngineInfo.WinwsVersion());
            W("WinwsCount=" + EngineInfo.RunningWinwsCount());
            W("SettingsFile=" + AppPaths.SettingsFile + " exists=" + File.Exists(AppPaths.SettingsFile));
            W("Lists=" + ListEditor.Describe());

            vm.DomainInput = "https://test-domain.example/path?x=1";
            W("Normalize=" + ListEditor.Normalize(vm.DomainInput));
            vm.AddDomain(toExclude: false);
            W("msg1=" + vm.ToolsStatus);
            W("after add include: " + ListEditor.Describe());
            vm.AddDomain(toExclude: true);
            W("msg2=" + vm.ToolsStatus);
            W("after add exclude: " + ListEditor.Describe());
            vm.DomainInput = "test-domain.example";
            vm.RemoveDomain();
            W("after remove: " + ListEditor.Describe());

            var dns = await new DnsCheck().RunAsync();
            W("DNS servers=" + dns.Servers);
            foreach (var d in dns.Details) W("  " + d);
            W("DNS summary=" + dns.Summary);

            await Task.Delay(2200);
            W($"Traffic down={vm.TrafficDown} up={vm.TrafficUp} total={vm.TrafficTotal} spark={vm.SparkPoints.Count}");

            var logFile = vm.ExportLog();
            W("LogExport=" + logFile + " exists=" + File.Exists(logFile));

            W("NextCandidate=" + vm.NextStrategyCandidate());
            W("Vpn=" + string.Join(",", VpnDetector.ActiveVpns()));

            var integ = IntegrityCheck.Run();
            foreach (var i in integ) W("INT " + i.Line);
            foreach (var c in ConflictDetector.Detect()) W("CONFLICT " + c);
            W("Latency=" + await LatencyTest.MeasureAsync());
            vm.AddTemplate("youtube");
            W("AfterTemplate=" + ListEditor.Describe());
            var (eok, emsg) = vm.ExportLists();
            W("ExportLists=" + eok + " " + emsg);
            await vm.BuildReportAsync();
            W("ReportStatus=" + vm.ToolsStatus);
            W("History=" + vm.ConnectionHistory.Count + " items");

            W("Provider=" + ProviderHistory.ProviderKey());
            var order = SmartScore.OrderSmart(vm.Strategies.Select(s => s.FileName), ProviderHistory.ProviderKey());
            W("Order=" + string.Join(" | ", order.Take(6)));
            foreach (var host in new[] { "www.youtube.com", "discord.com" })
            {
                var tls = await TlsProbe.HandshakeAsync(host);
                W($"Tls {host}: ok={tls.Ok} {tls.Ms}ms {tls.Error}");
            }
            var sc = await SmartScore.EvaluateAsync("test", "www.youtube.com", System.Threading.CancellationToken.None);
            W("ScoreSample=" + sc.Line);
            vm.RefreshGoldenText();
            W("Golden=" + vm.GoldenText);

            var ech = new DohService { Log = s => W("ECHLOG " + s) };
            W("DNS=" + ech.CurrentDns());









            Dpi!.FakeSniDonor = "ya.ru";
            W("SNI args: " + Dpi!.BuildSniStrategyArgs().Substring(0, Math.Min(300, Dpi!.BuildSniStrategyArgs().Length)));
            var sniStarted = await Dpi!.StartAsync(Nokron.Services.DpiService.BuiltinSniStrategyName);
            W("SNI strategy started=" + sniStarted + " state=" + Dpi!.State);
            if (sniStarted)
            {
                await Task.Delay(1500);
                var tls = await Nokron.Services.TlsProbe.HandshakeAsync("discord.com", 443, 6000);
                W($"SNI+tls discord.com ok={tls.Ok} {tls.Ms}ms");
            }
            await Dpi!.StopAsync();
            W("DoH=" + ech.DohState());
            var chk = await ech.CheckEchAsync();
            W("ECH ok=" + chk.Ok + " :: " + chk.Message);

            var qos = new QosService { Log = s => W("QOSLOG " + s) };
            var prio = await qos.ApplyPriorityAsync();
            W($"QosPriority ok={prio.Ok} msg={prio.Message}");
            W("QosRules=" + await qos.ListAsync());
            var thr = await qos.ApplyThrottleAsync(5);
            W($"QosThrottle ok={thr.Ok} msg={thr.Message}");
            W("QosRules2=" + await qos.ListAsync());
            var rem = await qos.RemoveAllAsync();
            W($"QosRemove ok={rem.Ok} msg={rem.Message}");
            W("QosRulesAfter=" + await qos.ListAsync());
            W("RunningGames=" + string.Join(",", QosService.RunningGames()));

            W("Stun=" + (await GameProbe.StunAsync()).Note + " ok=" + (await GameProbe.StunAsync()).Ok);
            var media = await GameProbe.MediaAsync();
            W($"Media youtube={media.Youtube.Ok}({media.Youtube.Ms}ms) discord={media.Discord.Ok}({media.Discord.Ms}ms)");
            var tcp = await GameProbe.TcpAsync("steamcommunity.com", 443);
            W($"TcpSteam ok={tcp.Ok} {tcp.Ms}ms");

            if (vm.Games.Count == 0) await vm.ScanGamesAsync();
            var g = vm.Games.FirstOrDefault(x => x.Name.Contains("DARK SOULS", StringComparison.OrdinalIgnoreCase)) ?? vm.Games.FirstOrDefault();
            if (g != null)
            {
                W("Game=" + g.Name);
                var live = await GameProbe.LiveTargetsAsync(g);
                W("LiveTargets=" + live.Count + " " + string.Join(", ", live.Select(s => s.Host + ":" + s.Port)));
                var cres = await GameProbe.GameAsync(live, preferUdp: live.Count == 0);
                W($"GameProbe ok={cres.Ok} {cres.Ms}ms note={cres.Note}");
            }
        }
        catch (Exception ex) { W("EXCEPTION: " + ex); }
        try { File.WriteAllText(Path.Combine(AppPaths.UserData, "extras.log"), sb.ToString()); } catch { }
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
            await ViewModel!.RefreshStrategiesAsync();
            W("Стратегий после: " + ViewModel!.Strategies.Count);
            foreach (var r in ViewModel!.TargetResults) W("  " + r.Line);
            await Dpi!.StopAsync();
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
                await Dpi!.StopAsync();
                var started = await Dpi!.StartAsync(name);
                await Task.Delay(700);
                var alive = Dpi!.StartAsync != null && Dpi!.State == Services.DpiState.Running;
                W($"  [{(started && alive ? "V" : "X")}] {name} — started={started}, state={Dpi!.State}");
                if (started && alive) ok++; else fail++;
                await Dpi!.StopAsync();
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
            var builtinName = Nokron.Services.DpiService.BuiltinListsStrategyName;
            var started = await Dpi!.StartAsync(builtinName);
            W("StartAsync(" + builtinName + ")=" + started + " state=" + Dpi!.State);
            if (started)
            {
                await Task.Delay(4000);
                W("state after 4s=" + Dpi!.State + " winws processes=" + System.Diagnostics.Process.GetProcessesByName("winws").Length);
            }
            await Dpi!.StopAsync();
            await Task.Delay(1000);
            W("after stop state=" + Dpi!.State + " winws left=" + System.Diagnostics.Process.GetProcessesByName("winws").Length);

            W("--- game/ipset filter args ---");
            Dpi!.GameFilterMode = GameFilterMode.Disabled;
            Dpi!.IpsetFilter = true;
            W("ARGS(disabled/ipset): " + Dpi!.BuildListsStrategyArgs().Length + " chars");
            W("has --ipset=" + Dpi!.BuildListsStrategyArgs().Contains("--ipset="));
            Dpi!.GameFilterMode = GameFilterMode.TcpAndUdp;
            Dpi!.IpsetFilter = false;
            var args = Dpi!.BuildListsStrategyArgs();
            W("ARGS(game tcp+udp/no ipset): has --filter-tcp=1024-65535 -> " + args.Contains("--filter-tcp=1024-65535"));
            W("has --filter-udp=1024-65535 -> " + args.Contains("--filter-udp=1024-65535"));
            W("has --ipset= -> " + args.Contains("--ipset="));
            W("wf-tcp contains game range -> " + args.Contains("--wf-tcp=80,443,2053,2083,2087,2096,8443,1024-65535"));
            Dpi!.GameFilterMode = GameFilterMode.Tcp;
            var argsTcp = Dpi!.BuildListsStrategyArgs();
            W("TCP-only: has --filter-tcp=1024-65535 -> " + argsTcp.Contains("--filter-tcp=1024-65535") + ", udp game -> " + argsTcp.Contains("--filter-udp=1024-65535"));
            Dpi!.GameFilterMode = GameFilterMode.Disabled;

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
            await Dpi!.StopAsync();
        }
        catch (Exception ex) { W("EXCEPTION: " + ex); }
        try { File.WriteAllText(Path.Combine(AppPaths.Root, "autotest.log"), sb.ToString()); } catch { }
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { Dpi?.StopAsync().GetAwaiter().GetResult(); } catch { }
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
                W("Views: connect=" + (wnd.ViewConnect != null) + " strategies=" + (wnd.ViewStrat != null) + " games=" + (wnd.ViewGames != null) + " stealth=" + (wnd.ViewStealth != null) + " privacyTab=" + (wnd.ViewStealth != null) + " qos=" + (wnd.ViewQos != null) + " tools=" + (wnd.ViewTools != null) + " settings=" + (wnd.ViewSettings != null) + " log=" + (wnd.ViewLog != null));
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
                W("Sidebar texts=[" + wnd.BtnConnect.Content + "|" + wnd.BtnStrat.Content + "|" + wnd.BtnGames.Content + "|" + wnd.BtnQos.Content + "|" + wnd.BtnTools.Content + "|" + wnd.BtnSettings.Content + "|" + wnd.BtnLog.Content + "]");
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
                W("TargetParseUrls=" + string.Join(" | ",
                    new[] { "https://rutracker.org", "1.2.3.4:27015", "discord.com:443", "site.com" }
                        .Select(s => { try { var t = Nokron.Services.TargetSpec.Parse(s); return t.Description; } catch (Exception ex) { return "ERR:" + ex.Message; } })));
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
            if (child is Nokron.Views.InfoIcon) count++;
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
            W("StrategiesDir=" + Dpi!.StrategiesDir);
            var list = Dpi.ScanStrategies();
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
                var ok = await Dpi.StartAsync(list[0]);
                W("StartAsync returned=" + ok + " state=" + Dpi.State);
                await System.Threading.Tasks.Task.Delay(1500);
                W("State after 1.5s=" + Dpi.State);
                await Dpi.StopAsync();
                W("State after stop=" + Dpi.State);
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

