using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using ZapretGUI.Services;

namespace ZapretGUI.ViewModels;

public class MainViewModel : INotifyPropertyChanged
{
    private readonly ZapretService _svc;
    private readonly StrategyTester _tester;
    private readonly ListUpdater _lists = new();
    private readonly DiagnosticsService _diag;
    private readonly ServiceManager _services;
    private readonly FakeSwapper _fakes = new();
    private readonly UpdateChecker _updater = new();
    private CancellationTokenSource? _autoCts;

    public ObservableCollection<string> Log { get; } = new();
    public ObservableCollection<StrategyItem> Strategies { get; } = new();

    public MainViewModel(ZapretService svc)
    {
        _svc = svc;
        _tester = new StrategyTester(svc);
        _diag = new DiagnosticsService(svc);
        _services = new ServiceManager(svc);

        var saved = SettingsStore.Load();
        _svc.GameFilterMode = (GameFilterMode)Math.Clamp(saved.GameFilterMode, 0, 3);
        _svc.IpsetFilter = saved.IpsetFilter;
        _minimizeToTray = saved.MinimizeToTray;
        _autoCheckUpdates = saved.AutoCheckUpdates;
        _customTarget = saved.CustomTarget ?? string.Empty;
        _startWithWindows = StartupService.IsEnabled();
        SaveSettings();

        _tester.Log = LogAdd;
        _tester.Progress = (done, total, text) =>
        {
            AutoSelectStatus = text;
            AutoSelectProgress = total == 0 ? 0 : done * 100.0 / total;
            if (_isTargetTesting) TargetTestStatus = text;
        };
        _lists.Log = LogAdd;
        _diag.Log = LogAdd;
        _services.Log = LogAdd;
        _fakes.Log = LogAdd;
        _updater.Log = LogAdd;

        _svc.StateChanged += s =>
        {
            State = s;
            OnPropertyChanged(nameof(State));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(IsRunning));
        };
        _svc.Log = LogAdd;
        RefreshListsInfo();
    }

    private void SaveSettings()
    {
        SettingsStore.Save(new AppSettings
        {
            GameFilterMode = (int)_svc.GameFilterMode,
            IpsetFilter = _svc.IpsetFilter,
            MinimizeToTray = _minimizeToTray,
            AutoCheckUpdates = _autoCheckUpdates,
            StartWithWindows = _startWithWindows,
            CustomTarget = _customTarget,
        });
    }

    private ZapretState _state = ZapretState.Stopped;
    public ZapretState State { get => _state; set { _state = value; OnPropertyChanged(); } }

    public string StatusText => State switch
    {
        ZapretState.Stopped => "Отключено",
        ZapretState.Starting => "Подключение...",
        ZapretState.Running => "Защищено",
        ZapretState.Error => "Ошибка",
        _ => "Неизвестно"
    };

    public bool IsRunning => State == ZapretState.Running;

    private string _selectedStrategy = string.Empty;
    public string SelectedStrategy
    {
        get => _selectedStrategy;
        set
        {
            _selectedStrategy = value;
            foreach (var s in Strategies) s.IsSelected = s.FileName == value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(SelectedStrategyCard));
        }
    }

    public StrategyItem? SelectedStrategyCard => Strategies.FirstOrDefault(s => s.FileName == SelectedStrategy);

    private bool _startWithWindows;
    public bool StartWithWindows { get => _startWithWindows; set { _startWithWindows = value; StartupService.SetEnabled(value); OnPropertyChanged(); } }

    private bool _minimizeToTray = true;
    public bool MinimizeToTray { get => _minimizeToTray; set { _minimizeToTray = value; OnPropertyChanged(); SaveSettings(); } }

    private bool _autoReconnect;
    public bool AutoReconnect { get => _autoReconnect; set { _autoReconnect = value; OnPropertyChanged(); } }

    private bool _autoCheckUpdates = true;
    public bool AutoCheckUpdates { get => _autoCheckUpdates; set { _autoCheckUpdates = value; OnPropertyChanged(); SaveSettings(); } }

    /// <summary>Аналог Auto-Update Check: проверяет, не устарел ли ipset-лист, и напоминает в журнале.</summary>
    public Task CheckListsFreshnessAsync()
    {
        try
        {
            var ipset = Path.Combine(_svc.ListsDir, "ipset-all.txt");
            if (!File.Exists(ipset))
            {
                LogAdd($"[{DateTime.Now:HH:mm:ss}] ipset-лист не найден — нажмите «Обновить IPSet-лист» на экране «Инструменты».");
                ToolsStatus = "ipset-лист не найден. Обновите его на экране «Инструменты».";
                return Task.CompletedTask;
            }
            var age = DateTime.Now - File.GetLastWriteTime(ipset);
            if (age.TotalDays > 14)
            {
                LogAdd($"[{DateTime.Now:HH:mm:ss}] ipset-лист устарел ({(int)age.TotalDays} дн. назад) — рекомендуется «Обновить IPSet-лист».");
                ToolsStatus = $"ipset-лист устарел ({(int)age.TotalDays} дн.). Рекомендуется обновление.";
            }
            else
            {
                LogAdd($"[{DateTime.Now:HH:mm:ss}] ipset-лист актуален (обновлён {(int)age.TotalDays} дн. назад).");
            }
        }
        catch (Exception ex) { LogAdd($"[ERR] Проверка свежести списков: {ex.Message}"); }
        return Task.CompletedTask;
    }

    private string _strategiesFolder = string.Empty;
    public string StrategiesFolder { get => _strategiesFolder; set { _strategiesFolder = value; OnPropertyChanged(); } }

    public bool IsAdmin { get; } = IsAdministrator();

    // ---- Автоподбор стратегий ----
    private bool _isAutoSelecting;
    public bool IsAutoSelecting
    {
        get => _isAutoSelecting;
        set { _isAutoSelecting = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanAutoSelect)); }
    }

    public bool CanAutoSelect => !IsAutoSelecting && !IsTargetTesting && Strategies.Count > 0;

    private string _autoSelectStatus = "Автоподбор переберёт все стратегии и выберет самую быструю рабочую.";
    public string AutoSelectStatus { get => _autoSelectStatus; set { _autoSelectStatus = value; OnPropertyChanged(); } }

    private double _autoSelectProgress;
    public double AutoSelectProgress { get => _autoSelectProgress; set { _autoSelectProgress = value; OnPropertyChanged(); } }

    // ---- Инструменты (аналог меню оригинального Zapret GUI) ----
    private bool _isToolBusy;
    public bool IsToolBusy
    {
        get => _isToolBusy;
        set { _isToolBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(ToolsEnabled)); }
    }

    public bool ToolsEnabled => !IsToolBusy;

    private string _toolsStatus = "Готово. Все инструменты оригинального Zapret GUI собраны здесь.";
    public string ToolsStatus { get => _toolsStatus; set { _toolsStatus = value; OnPropertyChanged(); } }

    private string _listsSummary = string.Empty;
    public string ListsSummary { get => _listsSummary; set { _listsSummary = value; OnPropertyChanged(); } }

    private string _serviceStatusText = "Статус службы не проверялся.";
    public string ServiceStatusText { get => _serviceStatusText; set { _serviceStatusText = value; OnPropertyChanged(); } }

    /// <summary>0 = выключен, 1 = TCP+UDP, 2 = только TCP, 3 = только UDP.</summary>
    public int GameFilterModeIndex
    {
        get => (int)_svc.GameFilterMode;
        set
        {
            var mode = (GameFilterMode)Math.Clamp(value, 0, 3);
            if (_svc.GameFilterMode == mode) return;
            _svc.GameFilterMode = mode;
            OnPropertyChanged();
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Game Filter: {GameFilterModeText}. Применится при следующем подключении.");
            ToolsStatus = $"Game Filter: {GameFilterModeText}. Нажмите «Подключиться» заново, чтобы применить.";
        }
    }

    public string GameFilterModeText => _svc.GameFilterMode switch
    {
        GameFilterMode.TcpAndUdp => "TCP и UDP",
        GameFilterMode.Tcp => "только TCP",
        GameFilterMode.Udp => "только UDP",
        _ => "выключен"
    };

    public string GameFilterTcpRange
    {
        get => _svc.GameFilterTcpRange;
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            _svc.GameFilterTcpRange = value.Trim();
            OnPropertyChanged();
        }
    }

    public string GameFilterUdpRange
    {
        get => _svc.GameFilterUdpRange;
        set
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            _svc.GameFilterUdpRange = value.Trim();
            OnPropertyChanged();
        }
    }

    public bool IpsetFilter
    {
        get => _svc.IpsetFilter;
        set
        {
            if (_svc.IpsetFilter == value) return;
            _svc.IpsetFilter = value;
            OnPropertyChanged();
            LogAdd($"[{DateTime.Now:HH:mm:ss}] IPSet Filter: {(value ? "включён" : "выключен")}. Применится при следующем подключении.");
            ToolsStatus = $"IPSet Filter {(value ? "включён" : "выключен")}. Нажмите «Подключиться» заново, чтобы применить.";
        }
    }

    public async Task AutoSelectAsync()
    {
        if (IsAutoSelecting || Strategies.Count == 0) return;

        IsAutoSelecting = true;
        AutoSelectProgress = 0;
        AutoSelectStatus = "Начинаю автоподбор…";
        _autoCts = new CancellationTokenSource();
        var ct = _autoCts.Token;
        bool baselineWasClean = false;

        LogAdd($"[{DateTime.Now:HH:mm:ss}] === Автоподбор стратегий: {Strategies.Count} шт. ===");
        if (!IsAdmin) LogAdd($"[{DateTime.Now:HH:mm:ss}] ВНИМАНИЕ: нет прав администратора — winws не сможет перехватывать трафик.");

        try
        {
            await _svc.StopAsync();


            // 2. Базовая проверка без наших стратегий и без чужого zapret
            var baseline = await _tester.BaselineAsync(ct);
            baselineWasClean = baseline.Passed == 0;
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Базовая проверка (zapret выключен): доступно {baseline.Passed} из {baseline.Total}.");
            if (baseline.Passed > 0)
                LogAdd($"[{DateTime.Now:HH:mm:ss}] ВНИМАНИЕ: без zapret часть ресурсов уже доступна — на этом провайдере они не блокируются, " +
                       $"поэтому автоподбор не сможет отличить стратегии по доступу (выберет по скорости).");

            await RefreshStrategiesAsync();
            var names = Strategies.Select(s => s.FileName).ToList();
            foreach (var s in Strategies) s.TestSummary = string.Empty;

            var results = await _tester.RunAllAsync(names, ct);
            foreach (var r in results)
            {
                var item = Strategies.FirstOrDefault(s => s.FileName == r.FileName);
                if (item != null) item.TestSummary = r.Summary;
            }

            var best = StrategyTester.PickBest(results);
            if (best == null)
            {
                AutoSelectStatus = "Рабочих стратегий не найдено. Проверьте права администратора и доступность интернета.";
                LogAdd($"[{DateTime.Now:HH:mm:ss}] Автоподбор: ни одна стратегия не дала доступа.");
                await _svc.StopAsync();
            }
            else
            {
                SelectedStrategy = best.FileName;
                AutoSelectStatus = $"Лучшая стратегия: {best.FileName} — {best.Summary}. Включаю…";
                LogAdd($"[{DateTime.Now:HH:mm:ss}] Автоподбор: выбрана «{best.FileName}» ({best.Summary})");
                if (baseline.Passed > 0)
                    LogAdd($"[{DateTime.Now:HH:mm:ss}] Напоминание: часть ресурсов открывалась ещё до включения zapret — сравните с базовой проверкой выше.");
                await _svc.StartAsync(best.FileName);
                AutoSelectStatus = $"Готово. Лучшая стратегия: {best.FileName} ({best.Passed}/{best.Total}, {best.AvgMs} мс).";
            }
            AutoSelectProgress = 100;
        }
        catch (OperationCanceledException)
        {
            AutoSelectStatus = "Автоподбор отменён.";
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Автоподбор отменён пользователем.");
            await _svc.StopAsync();
        }
        catch (Exception ex)
        {
            AutoSelectStatus = "Ошибка автоподбора: " + ex.Message;
            LogAdd($"[ERR] Автоподбор: {ex}");
        }
        finally
        {
            _autoCts?.Dispose();
            _autoCts = null;
            IsAutoSelecting = false;
        }
    }

    public void CancelAutoSelect()
    {
        try { _autoCts?.Cancel(); } catch { }
    }

    // ================= Проверка своего адреса =================
    private string _customTarget = string.Empty;
    public string CustomTarget
    {
        get => _customTarget;
        set
        {
            _customTarget = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanTestTarget));
            SaveSettings();
        }
    }

    private bool _isTargetTesting;
    public bool IsTargetTesting
    {
        get => _isTargetTesting;
        set
        {
            _isTargetTesting = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(CanTestTarget));
            OnPropertyChanged(nameof(CanAutoSelect));
        }
    }

    public bool CanTestTarget =>
        !IsTargetTesting && !IsAutoSelecting && Strategies.Count > 0 && !string.IsNullOrWhiteSpace(CustomTarget);

    private string _targetTestStatus =
        "Вставьте ссылку на нерабочий сайт (https://…) или адрес игрового сервера (host:port) — приложение переберёт все стратегии и найдёт рабочую.";
    public string TargetTestStatus
    {
        get => _targetTestStatus;
        set { _targetTestStatus = value; OnPropertyChanged(); }
    }

    public ObservableCollection<CustomTargetResult> TargetResults { get; } = new();

    private CancellationTokenSource? _targetCts;

    public async Task TestCustomTargetAsync()
    {
        if (IsTargetTesting) return;

        TargetSpec spec;
        try { spec = TargetSpec.Parse(CustomTarget); }
        catch (Exception ex)
        {
            TargetTestStatus = "Не понял адрес: " + ex.Message + ". Примеры: https://rutracker.org, 1.2.3.4:27015, site.com:443";
            return;
        }

        IsTargetTesting = true;
        TargetResults.Clear();
        TargetTestStatus = $"Проверяю {spec.Description} на всех стратегиях…";
        _targetCts = new CancellationTokenSource();
        var ct = _targetCts.Token;

        LogAdd($"[{DateTime.Now:HH:mm:ss}] === Подбор стратегии под {spec.Description} ({spec.Raw}) ===");

        try
        {
            await _svc.StopAsync();
            await RefreshStrategiesAsync();

            // если адрес и так открыт — предупредим: сравнивать нечего
            var (openOk, openMs, _) = await TargetProbe.CheckAsync(spec, ct);
            if (openOk)
            {
                LogAdd($"[{DateTime.Now:HH:mm:ss}] Адрес {spec.Description} уже доступен без zapret ({openMs} мс) — " +
                       $"разница между стратегиями может быть незаметна.");
                TargetTestStatus = $"{spec.Description} открывается и без zapret — тест всё равно переберёт стратегии, но разница может быть в скорости.";
            }

            var names = Strategies.Select(s => s.FileName).ToList();
            var results = await _tester.RunForTargetAsync(names, spec, ct);
            foreach (var r in results) TargetResults.Add(r);

            var working = results.Where(r => r.Ok).ToList();
            if (working.Count == 0)
            {
                TargetTestStatus = $"{spec.Description}: ни одна из {results.Count} стратегий не дала доступа. " +
                                   "Проверьте, что адрес верный и запущено от администратора.";
                LogAdd($"[{DateTime.Now:HH:mm:ss}] Подбор: рабочих стратегий для {spec.Description} не найдено.");
                await _svc.StopAsync();
            }
            else
            {
                var best = StrategyTester.PickBestTarget(results)!;
                SelectedStrategy = best.FileName;
                TargetTestStatus = $"{spec.Description}: работают {working.Count} из {results.Count}. Лучшая — {best.FileName} ({best.Ms} мс). Включаю…";
                LogAdd($"[{DateTime.Now:HH:mm:ss}] Подбор: работают {working.Count}: " +
                       string.Join(", ", working.OrderBy(w => w.Ms).Select(w => $"{w.FileName} ({w.Ms} мс)")));
                var ok = await _svc.StartAsync(best.FileName);
                TargetTestStatus = ok
                    ? $"{spec.Description}: подключено через «{best.FileName}» ({best.Ms} мс)."
                    : $"{spec.Description}: лучшая стратегия «{best.FileName}», но запустить её не удалось — смотрите журнал.";
            }
        }
        catch (OperationCanceledException)
        {
            TargetTestStatus = "Проверка отменена.";
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Подбор под адрес отменён.");
            await _svc.StopAsync();
        }
        catch (Exception ex)
        {
            TargetTestStatus = "Ошибка проверки: " + ex.Message;
            LogAdd($"[ERR] Подбор под адрес: {ex}");
        }
        finally
        {
            _targetCts?.Dispose();
            _targetCts = null;
            IsTargetTesting = false;
        }
    }

    public void CancelTargetTest()
    {
        try { _targetCts?.Cancel(); } catch { }
    }

    // ================= Игры Steam =================
    public ObservableCollection<GameEntry> Games { get; } = new();
    public ObservableCollection<CustomTargetResult> GameResults { get; } = new();
    public ObservableCollection<string> GameEndpoints { get; } = new();

    private bool _isGameTesting;
    public bool IsGameTesting
    {
        get => _isGameTesting;
        set { _isGameTesting = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanTestGame)); OnPropertyChanged(nameof(CanAutoSelect)); }
    }

    public bool CanTestGame => !IsGameTesting && !IsAutoSelecting && SelectedGame != null;

    private bool _autoLaunchGame = true;
    public bool AutoLaunchGame
    {
        get => _autoLaunchGame;
        set { _autoLaunchGame = value; OnPropertyChanged(); }
    }

    private string _gamesStatus = "Нажмите «Найти игры Steam» — приложение покажет установленные игры.";
    public string GamesStatus
    {
        get => _gamesStatus;
        set { _gamesStatus = value; OnPropertyChanged(); }
    }

    private GameEntry? _selectedGame;
    public GameEntry? SelectedGame
    {
        get => _selectedGame;
        set { _selectedGame = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanTestGame)); OnPropertyChanged(nameof(SelectedGameHint)); }
    }

    public string SelectedGameHint => _selectedGame == null
        ? "Игра не выбрана"
        : _selectedGame.InstallDir;

    public Task ScanGamesAsync()
    {
        Games.Clear();
        var list = SteamLibrary.GetInstalledGames();
        foreach (var g in list) Games.Add(g);
        GamesStatus = list.Count == 0
            ? "Игры Steam не найдены. Убедитесь, что Steam установлен и игры загружены."
            : $"Найдено игр: {list.Count}. Выберите игру и нажмите «Подобрать под игру».";
        if (list.Count > 0 && SelectedGame == null) SelectedGame = Games[0];
        LogAdd($"[{DateTime.Now:HH:mm:ss}] Найдено игр Steam: {list.Count} (библиотек: {SteamLibrary.GetLibraries().Count}).");
        return Task.CompletedTask;
    }

    public void LaunchGame()
    {
        if (SelectedGame == null) return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = SelectedGame.SteamUrl, UseShellExecute = true });
            GamesStatus = $"Запускаю «{SelectedGame.Name}» через Steam…";
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Запуск игры: {SelectedGame.Name} ({SelectedGame.SteamUrl})");
        }
        catch (Exception ex)
        {
            GamesStatus = "Не удалось запустить игру: " + ex.Message;
        }
    }

    private CancellationTokenSource? _gameCts;

    /// <summary>
    /// Подбор под игру. Включает Game Filter, ищет живые подключения процесса игры.
    /// Важно: проверка возможна только по TCP-адресам серверов; игровой трафик почти всегда UDP,
    /// поэтому если серверы игры видны только по UDP — честно включаем игровой профиль
    /// и просим проверить в самой игре, а не показываем «все стратегии подходят».
    /// </summary>
    public async Task PickForGameAsync()
    {
        if (IsGameTesting) return;
        if (SelectedGame == null) { GamesStatus = "Сначала выберите игру из списка."; return; }

        var game = SelectedGame;
        IsGameTesting = true;
        GameResults.Clear();
        GameEndpoints.Clear();
        _gameCts = new CancellationTokenSource();
        var ct = _gameCts.Token;

        try
        {
            // 1. «добавляем что нужно»: игровой фильтр портов
            if (GameFilterModeIndex != 1)
            {
                GameFilterModeIndex = 1;
                LogAdd($"[{DateTime.Now:HH:mm:ss}] Для игры включён Game Filter (TCP и UDP 1024-65535).");
            }

            GamesStatus = $"Ищу серверы игры «{game.Name}»…";
            await _svc.StopAsync();

            // 2. ждём запуск игры и её подключения
            var tcpSpecs = new List<TargetSpec>();
            var udpCount = 0;
            var deadline = DateTime.Now.AddSeconds(150);
            bool launched = false;

            while (DateTime.Now < deadline)
            {
                ct.ThrowIfCancellationRequested();
                var procs = SteamLibrary.FindGameProcesses(game);
                if (procs.Count == 0)
                {
                    if (!launched)
                    {
                        if (!AutoLaunchGame)
                        {
                            GamesStatus = $"«{game.Name}» не запущена. Запустите игру и нажмите «Подобрать под игру» ещё раз — " +
                                          "серверы ищутся по живым подключениям игры.";
                            return;
                        }
                        GamesStatus = $"«{game.Name}» не запущена — запускаю через Steam и жду подключения к серверам…";
                        LaunchGame();
                        launched = true;
                    }
                    await Task.Delay(4000, ct);
                    continue;
                }

                foreach (var p in procs)
                {
                    var endpoints = await NetConnections.GetRemoteEndpointsAsync(p.Id);
                    foreach (var e in endpoints)
                    {
                        var isWeb = e.IsWeb;
                        var proto = e.Proto;

                        if (proto == "UDP")
                        {
                            udpCount++;
                            if (GameEndpoints.Count < 12) GameEndpoints.Add($"UDP {e.Text}  (игровой трафик)");
                            continue;
                        }
                        if (isWeb) continue;                       // 443/80 — это Steam CDN, не серверы игры

                        if (tcpSpecs.Count >= 4) continue;
                        try
                        {
                            var spec = TargetSpec.Parse(e.Text);
                            if (tcpSpecs.All(s => s.Host != spec.Host || s.Port != spec.Port))
                            {
                                tcpSpecs.Add(spec);
                                if (GameEndpoints.Count < 12) GameEndpoints.Add($"TCP {e.Text}");
                            }
                        }
                        catch { }
                    }
                }

                if (tcpSpecs.Count > 0 || udpCount > 0) break;
                GamesStatus = $"Игра «{game.Name}» запущена, жду подключения к серверам… ({GameEndpoints.Count} адресов)";
                await Task.Delay(4000, ct);
            }

            LogAdd($"[{DateTime.Now:HH:mm:ss}] «{game.Name}»: TCP-серверов для проверки {tcpSpecs.Count}, UDP-подключений {udpCount}.");

            // 3. UDP-трафик проверить нельзя: включаем игровой профиль и говорим правду
            if (tcpSpecs.Count == 0)
            {
                var reason = udpCount > 0
                    ? $"Серверы «{game.Name}» общаются по UDP ({udpCount} подключений) — проверить их доступность автоматически нельзя."
                    : $"У «{game.Name}» не найдено активных подключений к серверам (игра не в сети или ещё грузится).";

                GamesStatus = reason + " Включаю игровой профиль (все порты 1024-65535, без ipset) — запустите/перезапустите игру и проверьте вход в онлайн.";
                LogAdd($"[{DateTime.Now:HH:mm:ss}] {reason} Включаю «{ZapretService.BuiltinGameStrategyName}».");

                await RefreshStrategiesAsync();
                var gameStrategy = Strategies.FirstOrDefault(s => s.FileName == ZapretService.BuiltinGameStrategyName);
                if (gameStrategy != null)
                {
                    SelectedStrategy = gameStrategy.FileName;
                    var started = await _svc.StartAsync(gameStrategy.FileName);
                    GamesStatus += started
                        ? " Профиль включён."
                        : " Не удалось запустить профиль — смотрите журнал.";
                }
                else
                {
                    GamesStatus = "Игровой профиль не найден в сборке — обновите приложение.";
                }
                return;
            }

            // 4. есть TCP-адреса (не 443) — по ним и проверяем
            GamesStatus = $"Найдено TCP-адресов серверов: {tcpSpecs.Count}" +
                          (udpCount > 0 ? $" (+{udpCount} UDP, их проверить нельзя)" : "") +
                          ". Перебираю стратегии…";

            await RefreshStrategiesAsync();
            var names = Strategies.Select(s => s.FileName).ToList();
            var results = await _tester.RunForTargetsAsync(names, tcpSpecs, ct);
            foreach (var r in results) GameResults.Add(r);

            var working = results.Where(r => r.Ok).ToList();
            if (working.Count == 0)
            {
                GamesStatus = $"Для «{game.Name}» ни одна из {results.Count} стратегий не подошла по TCP-адресам. " +
                              $"Включаю игровой профиль на всякий случай — проверьте вход в игру.";
                await _svc.StartAsync(ZapretService.BuiltinGameStrategyName);
            }
            else
            {
                var best = working.OrderBy(w => w.Ms).First();
                SelectedStrategy = best.FileName;
                await _svc.StartAsync(best.FileName);
                GamesStatus = $"«{game.Name}»: TCP-адреса открылись через {working.Count} из {results.Count} стратегий. " +
                              $"Включена «{best.FileName}» ({best.Ms} мс)." +
                              (udpCount > 0 ? " UDP-трафик игры так не проверить — вход в онлайн проверьте в игре." : "");
                LogAdd($"[{DateTime.Now:HH:mm:ss}] Игра «{game.Name}»: выбрана «{best.FileName}» ({best.Ms} мс).");
            }
        }
        catch (OperationCanceledException)
        {
            GamesStatus = "Подбор под игру отменён.";
            await _svc.StopAsync();
        }
        catch (Exception ex)
        {
            GamesStatus = "Ошибка подбора под игру: " + ex.Message;
            LogAdd($"[ERR] Игра: {ex}");
        }
        finally
        {
            _gameCts?.Dispose();
            _gameCts = null;
            IsGameTesting = false;
        }
    }

    public void CancelGameTest()
    {
        try { _gameCts?.Cancel(); } catch { }
    }

    public void LogAdd(string line)
    {
        var app = System.Windows.Application.Current;
        if (app == null) return;
        if (app.Dispatcher.CheckAccess())
        {
            AppendLog(line);
        }
        else
        {
            app.Dispatcher.Invoke(() => AppendLog(line));
        }
    }

    private void AppendLog(string line)
    {
        Log.Add(line);
        if (Log.Count > 800) Log.RemoveAt(0);
    }

    public Task RefreshStrategiesAsync()
    {
        var keep = SelectedStrategy;
        Strategies.Clear();
        foreach (var name in _svc.ScanStrategies())
        {
            if (_svc.IsBuiltin(name))
            {
                Strategies.Add(new StrategyItem
                {
                    FileName = name,
                    IsBuiltin = true,
                    Description = _svc.BuiltinStrategies.First(b => b.Name == name).Description,
                    Date = DateTime.Now,
                    Size = 0
                });
            }
            else
            {
                var path = Path.Combine(_svc.StrategiesDir, name);
                var fi = new FileInfo(path);
                Strategies.Add(new StrategyItem { FileName = name, Size = fi.Length, Date = fi.LastWriteTime });
            }
        }
        if (!string.IsNullOrEmpty(keep) && Strategies.Any(s => s.FileName == keep))
            SelectedStrategy = keep;
        else if (Strategies.Count > 0)
        {
            // приоритет: моя рабочая стратегия (перенесённая), затем general.bat, затем первая
            var preferred =
                Strategies.FirstOrDefault(s => s.FileName.Contains("МОЯ РАБОЧАЯ", StringComparison.OrdinalIgnoreCase))
                ?? Strategies.FirstOrDefault(s => s.FileName.Equals("general.bat", StringComparison.OrdinalIgnoreCase))
                ?? Strategies[0];
            SelectedStrategy = preferred.FileName;
        }

        OnPropertyChanged(nameof(CanAutoSelect));
        return Task.CompletedTask;
    }

    public async Task ToggleAsync()
    {
        if (State == ZapretState.Running || State == ZapretState.Starting)
            await _svc.StopAsync();
        else if (!string.IsNullOrEmpty(SelectedStrategy))
            await _svc.StartAsync(SelectedStrategy);
    }

    public async Task SelectStrategyAsync(string name)
    {
        SelectedStrategy = name;
        if (State == ZapretState.Running)
        {
            await _svc.StopAsync();
            await _svc.StartAsync(name);
        }
    }

    // ================= Инструменты =================

    public void RefreshListsInfo()
    {
        var lines = _lists.DescribeLists();
        var sb = new StringBuilder();
        sb.AppendLine(_svc.ListsDir);
        foreach (var l in lines) sb.AppendLine("  " + l);
        ListsSummary = sb.ToString().TrimEnd();
    }

    private async Task RunToolAsync(string title, Func<Task<string>> action)
    {
        if (IsToolBusy) return;
        IsToolBusy = true;
        ToolsStatus = title + "…";
        try
        {
            ToolsStatus = await action();
        }
        catch (Exception ex)
        {
            ToolsStatus = "Ошибка: " + ex.Message;
            LogAdd($"[ERR] {title}: {ex}");
        }
        finally
        {
            IsToolBusy = false;
            RefreshListsInfo();
        }
    }

    public Task UpdateIpsetListAsync() => RunToolAsync("Обновляю ipset-лист", async () =>
    {
        var (ok, msg) = await _lists.UpdateIpsetAsync();
        return (ok ? "✔ " : "✖ ") + msg;
    });

    public Task UpdateHostsAsync() => RunToolAsync("Обновляю hosts", async () =>
    {
        var (ok, msg) = await _lists.UpdateHostsAsync();
        return (ok ? "✔ " : "✖ ") + msg;
    });

    public Task ShowListsAsync() => RunToolAsync("Читаю папку lists", () =>
    {
        LogAdd($"[{DateTime.Now:HH:mm:ss}] --- Папка lists: {_svc.ListsDir} ---");
        foreach (var l in _lists.DescribeLists()) LogAdd("  " + l);
        return Task.FromResult("Содержимое папки lists выведено в журнал");
    });

    public Task OpenFolderAsync(string which) => RunToolAsync("Открываю папку", () =>
    {
        var path = which == "lists" ? _svc.ListsDir : _svc.StrategiesDir;
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        return Task.FromResult("Открыта папка: " + path);
    });

    public Task InstallServiceAsync() => RunToolAsync("Устанавливаю службу Windows", async () =>
    {
        var (ok, msg) = await _services.InstallAsync();
        ServiceStatusText = msg;
        return (ok ? "✔ " : "✖ ") + msg;
    });

    public Task RemoveServiceAsync() => RunToolAsync("Удаляю службу Windows", async () =>
    {
        var (ok, msg) = await _services.RemoveAsync();
        ServiceStatusText = msg;
        return (ok ? "✔ " : "✖ ") + msg;
    });

    public Task CheckServiceStatusAsync() => RunToolAsync("Проверяю статус службы", async () =>
    {
        var text = await _services.DescribeStatusAsync();
        ServiceStatusText = text;
        return text;
    });

    public Task RunDiagnosticsAsync() => RunToolAsync("Выполняю диагностику", async () =>
    {
        var report = await _diag.RunAsync();
        return report.Summary;
    });

    public Task RunTestsAsync() => RunToolAsync("Выполняю тесты доступности", async () =>
    {
        var summary = await _diag.RunTestsAsync();
        return summary;
    });

    public Task CheckUpdatesAsync() => RunToolAsync("Проверяю обновления", async () =>
    {
        var msg = await _updater.CheckAsync();
        return msg;
    });

    public Task SwapFakeAsync() => RunToolAsync("Меняю активный фейк", () =>
    {
        var (ok, msg) = _fakes.ReplaceWithNext();
        return Task.FromResult((ok ? "✔ " : "✖ ") + msg);
    });

    public string CurrentFakeText => _fakes.CurrentFake() ?? "по умолчанию (из комплекта)";

    private static bool IsAdministrator()
    {
        using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
        var p = new System.Security.Principal.WindowsPrincipal(id);
        return p.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

public class StrategyItem : INotifyPropertyChanged
{
    public string FileName { get; set; } = string.Empty;
    public long Size { get; set; }
    public DateTime Date { get; set; }
    public bool IsBuiltin { get; set; }
    public string Description { get; set; } = string.Empty;

    public string KindText => IsBuiltin ? "встроенная" : "файл .bat";
    public string SizeText => IsBuiltin ? "—" : (Size < 1024 ? $"{Size} B" : $"{Size / 1024.0:0.0} KB");
    public string DateText => IsBuiltin ? "сборка приложения" : Date.ToString("dd.MM.yyyy HH:mm");
    public string BuiltinBadge => IsBuiltin ? "★" : string.Empty;
    public string DescriptionText => string.IsNullOrEmpty(Description) ? "Пользовательская .bat-стратегия из папки strategies." : Description;

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set { _isSelected = value; OnPropertyChanged(); }
    }

    private string _testSummary = string.Empty;
    public string TestSummary
    {
        get => _testSummary;
        set { _testSummary = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasTestResult)); }
    }

    public bool HasTestResult => !string.IsNullOrEmpty(_testSummary);

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}
