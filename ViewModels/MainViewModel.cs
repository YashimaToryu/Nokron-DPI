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
using Nokron.Services;

namespace Nokron.ViewModels;

public class MainViewModel : INotifyPropertyChanged
{
    private readonly DpiService _svc;
    private readonly StrategyTester _tester;
    private readonly ListUpdater _lists = new();
    private readonly DiagnosticsService _diag;
    private readonly ServiceManager _services;
    private readonly FakeSwapper _fakes = new();
    private readonly UpdateChecker _updater = new();
    private readonly TrafficMonitor _traffic = new();
    private readonly System.Windows.Threading.DispatcherTimer _statusTimer;
    private DateTime _startedAt = DateTime.MinValue;
    private bool _userStopping;
    private bool _lastWasRunning;
    private CancellationTokenSource? _autoCts;

    public ObservableCollection<string> Log { get; } = new();
    public ObservableCollection<StrategyItem> Strategies { get; } = new();

    public MainViewModel(DpiService svc)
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
        _preScript = saved.PreScript ?? string.Empty;
        _postScript = saved.PostScript ?? string.Empty;
        _runPreScript = saved.RunPreScript;
        _confirmOnExit = saved.ConfirmOnExit;
        _testThroughVpn = saved.TestThroughVpn;
        _autoFailover = saved.AutoFailover;
        _qosThrottleMbps = saved.QosThrottleMbps;
        _sniDonor = string.IsNullOrWhiteSpace(saved.SniDonor) ? "www.google.com" : saved.SniDonor;
        _quicExcludeVpn = saved.QuicExcludeVpn;
        _safeGameMode = saved.SafeGameMode;
        _autoGameWatch = saved.AutoGameWatch;
        _cascadeEnabled = saved.CascadeEnabled;
        _svc.BestTtl = saved.BestTtl;
        _svc.MtuSize = saved.MtuSize <= 0 ? 1500 : saved.MtuSize;
        _vpn.Selected = string.IsNullOrWhiteSpace(saved.VpnSelected) ? "Amnezia VPN" : saved.VpnSelected;
        _vpn.CustomExe = saved.VpnCustomExe ?? "";
        _privacyMode = saved.PrivacyMode;
        _anonymizeReports = saved.AnonymizeReports;
        _presentationMode = saved.PresentationMode;
        _logDaysIndex = saved.LogDaysIndex;
        _providerName = saved.ProviderName ?? "";
        ProviderHistory.ManualName = _providerName;
        ProviderHistory.DetectedName = saved.ProviderDetected ?? "";
        _anticheatProcesses = string.IsNullOrWhiteSpace(saved.AnticheatProcesses) ? "valorant.exe, vgc.exe" : saved.AnticheatProcesses;
        _micaEnabled = saved.MicaEnabled;
        _quic.ExcludeVpn = _quicExcludeVpn;
        _svc.FakeSniDonor = _sniDonor;
        _qosThrottleEnabled = saved.QosThrottleEnabled;
        _qosReduceDesync = saved.QosReduceDesync;
        _runPostScript = saved.RunPostScript;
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

        _svc.StateChanged += OnServiceStateChanged;
        _svc.Log = LogAdd;
        RefreshListsInfo();
        RefreshListCounts();

        _statusTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _statusTimer.Tick += (_, _) => TickStatus();
        _statusTimer.Start();
        TickStatus();
        RefreshGoldenText();

        var golden = GoldenProfile.Load();
        if (golden != null)
        {
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Найден золотой профиль: «{golden.Strategy}» ({golden.Score}/100).");
            _pendingGolden = golden.Strategy;
        }
    }

    // ====== Автопереподключение и уведомления ======
    private async void OnServiceStateChanged(DpiState s)
    {
        var wasRunning = _lastWasRunning;
        _lastWasRunning = s == DpiState.Running;
        State = s;
        OnPropertyChanged(nameof(State));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(IsRunning));

        if (s == DpiState.Running)
        {
            _startedAt = DateTime.Now;
            RecordHistory(SelectedStrategy, true);
            App.Tray?.Notify("Nokron DPI", $"Контур стабилен. Стратегия: {SelectedStrategy}, донор: {SniDonor}.", Services.TrayService.Kind.Info);
            App.Tray?.UpdateTooltip("Nokron: защищено");
        }
        else if (s == DpiState.Stopped && wasRunning && !_userStopping)
        {
            // во время подбора или переключения профилей остановка штатная — не пугаем
            if (_switchingStrategy)
            {
                LogAdd($"[{DateTime.Now:HH:mm:ss}] Профиль остановлен для смены стратегии.");
                return;
            }

            App.Tray?.Notify("Nokron DPI", "Движок завершился сам. Пробую переподключиться…", Services.TrayService.Kind.Warning);
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Движок завершился сам.");

            if (AutoReconnect)
            {
                if (Strategies.Count == 0) await RefreshStrategiesAsync();
                var next = NextStrategyCandidate();
                if (next != null)
                {
                    LogAdd($"[{DateTime.Now:HH:mm:ss}] Автопереподключение: пробую «{next}».");
                    await Task.Delay(1500);
                    var ok = await _svc.StartAsync(next);
                    if (ok) SelectedStrategy = next;
                    else LogAdd($"[{DateTime.Now:HH:mm:ss}] «{next}» не запустилась.");
                }
            }
        }
        else if (s == DpiState.Error)
        {
            RecordHistory(SelectedStrategy, false, "ошибка запуска");
            App.Tray?.Notify("Nokron DPI", "Критическая ошибка: обход не запущен. Нажмите, чтобы открыть диагностику.", Services.TrayService.Kind.Error);
        }
    }

    /// <summary>Следующий профиль для автопереподключения (циклически по списку).</summary>
    public string? NextStrategyCandidate()
    {
        if (Strategies.Count == 0) return null;
        var idx = Strategies.ToList().FindIndex(s => s.FileName == SelectedStrategy);
        if (idx < 0) return Strategies[0].FileName;
        return Strategies[(idx + 1) % Strategies.Count].FileName;
    }

    // ====== Живой статус ======
    private string _statusEngine = "—";
    public string StatusEngine { get => _statusEngine; set { _statusEngine = value; OnPropertyChanged(); } }

    private string _statusProfile = "—";
    public string StatusProfile { get => _statusProfile; set { _statusProfile = value; OnPropertyChanged(); } }

    private string _statusUptime = "—";
    public string StatusUptime { get => _statusUptime; set { _statusUptime = value; OnPropertyChanged(); } }

    private string _statusWinws = "0";
    public string StatusWinws { get => _statusWinws; set { _statusWinws = value; OnPropertyChanged(); } }

    private string _trafficDown = "0 КБ/с";
    public string TrafficDown { get => _trafficDown; set { _trafficDown = value; OnPropertyChanged(); } }

    private string _trafficUp = "0 КБ/с";
    public string TrafficUp { get => _trafficUp; set { _trafficUp = value; OnPropertyChanged(); } }

    private string _trafficTotal = "0 МБ";
    public string TrafficTotal { get => _trafficTotal; set { _trafficTotal = value; OnPropertyChanged(); } }

    private readonly System.Collections.Generic.List<double> _sparkRaw = new();
    public System.Windows.Media.PointCollection SparkPoints { get; } = new();

    private void TickStatus()
    {
        try
        {
            StatusEngine = EngineInfo.WinwsVersion();
            StatusProfile = string.IsNullOrEmpty(SelectedStrategy) ? "не выбрана" : SelectedStrategy;
            StatusWinws = EngineInfo.RunningWinwsCount().ToString();
            StatusUptime = State == DpiState.Running && _startedAt != DateTime.MinValue
                ? EngineInfo.FormatUptime(DateTime.Now - _startedAt)
                : "—";

            RefreshVpnState();
            WatchdogTick();

            if ((DateTime.Now - _lastLatencyAt).TotalSeconds > 15 && !_latencyBusy)
                RefreshLatency();

            var (rx, tx, totalMb) = _traffic.Sample();
            TrafficDown = FormatSpeed(rx);
            TrafficUp = FormatSpeed(tx);
            TrafficTotal = totalMb < 1024 ? $"{totalMb:0} МБ" : $"{totalMb / 1024.0:0.00} ГБ";

            // спарклайн: последние 60 секунд, координаты нормализованы в 0..120 x 0..36
            _sparkRaw.Add(rx + tx);
            while (_sparkRaw.Count > 60) _sparkRaw.RemoveAt(0);
            var max = _sparkRaw.Count > 0 ? _sparkRaw.Max() : 0;
            if (max <= 0) max = 1;
            SparkPoints.Clear();
            for (int i = 0; i < _sparkRaw.Count; i++)
            {
                var x = _sparkRaw.Count == 1 ? 0 : i * 120.0 / (_sparkRaw.Count - 1);
                var y = 36 - Math.Min(36, _sparkRaw[i] / max * 34);
                SparkPoints.Add(new System.Windows.Point(x, y));
            }
        }
        catch { }
    }

    private static string FormatSpeed(double bytesPerSec)
    {
        if (bytesPerSec >= 1024 * 1024) return $"{bytesPerSec / 1024 / 1024:0.0} МБ/с";
        if (bytesPerSec >= 1024) return $"{bytesPerSec / 1024:0} КБ/с";
        return $"{bytesPerSec:0} Б/с";
    }

    // ====== Домены: белый и чёрный списки ======
    private string _domainInput = string.Empty;
    public string DomainInput
    {
        get => _domainInput;
        set { _domainInput = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanEditDomain)); }
    }

    public bool CanEditDomain => !string.IsNullOrWhiteSpace(DomainInput);

    private string _listCounts = string.Empty;
    public string ListCounts { get => _listCounts; set { _listCounts = value; OnPropertyChanged(); } }

    public void RefreshListCounts() => ListCounts = ListEditor.Describe();

    public void AddDomain(bool toExclude)
    {
        var (ok, msg) = ListEditor.AddDomain(DomainInput, toExclude);
        LogAdd($"[{DateTime.Now:HH:mm:ss}] {(ok ? "" : "[ERR] ")}{msg}");
        ToolsStatus = msg;
        if (ok) DomainInput = string.Empty;
        RefreshListCounts();
    }

    public void RemoveDomain()
    {
        var (ok, msg) = ListEditor.RemoveDomain(DomainInput);
        LogAdd($"[{DateTime.Now:HH:mm:ss}] {(ok ? "" : "[ERR] ")}{msg}");
        ToolsStatus = msg;
        if (ok) DomainInput = string.Empty;
        RefreshListCounts();
    }

    // ====== DNS ======
    private string _dnsStatus = "Проверка ещё не выполнялась.";
    public string DnsStatus { get => _dnsStatus; set { _dnsStatus = value; OnPropertyChanged(); } }

    public Task CheckDnsAsync() => RunToolAsync("Проверяю DNS", async () =>
    {
        var r = await new DnsCheck().RunAsync();
        foreach (var line in r.Details) LogAdd($"  {line}");
        DnsStatus = r.Summary + "  (серверы: " + r.Servers + ")";
        LogAdd($"[{DateTime.Now:HH:mm:ss}] DNS: {r.Summary}");
        return r.Summary;
    });

    // ====== Скрипты до/после ======
    private string _preScript = string.Empty;
    public string PreScript
    {
        get => _preScript;
        set { _preScript = value; OnPropertyChanged(); SaveSettings(); }
    }

    private string _postScript = string.Empty;
    public string PostScript
    {
        get => _postScript;
        set { _postScript = value; OnPropertyChanged(); SaveSettings(); }
    }

    private bool _confirmOnExit = true;
    public bool ConfirmOnExit { get => _confirmOnExit; set { _confirmOnExit = value; OnPropertyChanged(); SaveSettings(); } }

    private bool _runPreScript;
    public bool RunPreScript { get => _runPreScript; set { _runPreScript = value; OnPropertyChanged(); SaveSettings(); } }

    private bool _runPostScript;
    public bool RunPostScript { get => _runPostScript; set { _runPostScript = value; OnPropertyChanged(); SaveSettings(); } }

    // ====== История подключений ======
    public System.Collections.ObjectModel.ObservableCollection<string> ConnectionHistory { get; } = new();

    private void RecordHistory(string strategy, bool ok, string note = "")
    {
        var line = $"{DateTime.Now:HH:mm:ss}  {(ok ? "OK  " : "FAIL")}  {strategy}" +
                   (string.IsNullOrEmpty(note) ? "" : "  (" + note + ")");
        ConnectionHistory.Insert(0, line);
        while (ConnectionHistory.Count > 60) ConnectionHistory.RemoveAt(ConnectionHistory.Count - 1);
    }

    private string _historyStatus = "Пока пусто.";
    public string HistoryStatus { get => _historyStatus; set { _historyStatus = value; OnPropertyChanged(); } }

    // ====== Латентность ======
    private string _statusLatency = "—";
    public string StatusLatency { get => _statusLatency; set { _statusLatency = value; OnPropertyChanged(); } }

    private DateTime _lastLatencyAt = DateTime.MinValue;
    private bool _latencyBusy;

    private async void RefreshLatency()
    {
        if (_latencyBusy) return;
        _latencyBusy = true;
        try { StatusLatency = await LatencyTest.MeasureAsync(); }
        catch { StatusLatency = "—"; }
        finally { _latencyBusy = false; _lastLatencyAt = DateTime.Now; }
    }

    // ====== Целостность и конфликты ======
    private string _integrityStatus = "Проверка не выполнялась.";
    public string IntegrityStatus { get => _integrityStatus; set { _integrityStatus = value; OnPropertyChanged(); } }

    public Task RunIntegrityAsync() => RunToolAsync("Проверяю целостность", () =>
    {
        var items = IntegrityCheck.Run();
        foreach (var i in items) LogAdd("  " + i.Line);
        var bad = items.Count(i => !i.Ok);
        IntegrityStatus = bad == 0
            ? $"Всё на месте: {items.Count} проверок пройдено."
            : $"Проблем: {bad} из {items.Count}. Подробности в журнале.";
        return Task.FromResult(IntegrityStatus);
    });

    private string _conflictStatus = "Проверка не выполнялась.";
    public string ConflictStatus { get => _conflictStatus; set { _conflictStatus = value; OnPropertyChanged(); } }

    public Task RunConflictCheckAsync() => RunToolAsync("Ищу конфликты", () =>
    {
        var items = ConflictDetector.Detect();
        foreach (var i in items) LogAdd("  " + i);
        ConflictStatus = items.Count == 1 && items[0].StartsWith("конфликтов не найдено", StringComparison.OrdinalIgnoreCase)
            ? "Конфликтов не найдено."
            : $"Найдено {items.Count} пунктов (см. журнал).";
        return Task.FromResult(ConflictStatus);
    });

    // ====== Диагностический отчёт ======
    public Task BuildReportAsync() => RunToolAsync("Собираю отчёт", () =>
    {
        var integrity = IntegrityCheck.Run().Select(i => i.Line).ToList();
        var conflicts = ConflictDetector.Detect();
        var settings = File.Exists(AppPaths.SettingsFile) ? File.ReadAllText(AppPaths.SettingsFile) : "{}";
        var path = DiagnosticReport.Build(Log, integrity, conflicts, settings);
        LogAdd($"[{DateTime.Now:HH:mm:ss}] Отчёт: {path}");
        return Task.FromResult("Отчёт сохранён: " + path);
    });

    // ====== Шаблоны доменов и импорт/экспорт ======
    public void AddTemplate(string key)
    {
        var tpl = DomainTemplates.All.FirstOrDefault(x => x.Key == key);
        if (tpl.Domains == null) return;
        var added = 0;
        foreach (var domain in tpl.Domains)
        {
            var (ok, _) = ListEditor.AddDomain(domain, toExclude: false);
            if (ok) added++;
        }
        RefreshListCounts();
        LogAdd($"[{DateTime.Now:HH:mm:ss}] Шаблон {tpl.Title}: добавлено {added} доменов.");
        ToolsStatus = $"Шаблон «{tpl.Title}»: добавлено {added} доменов. Переподключитесь, чтобы применить.";
    }

    public (bool Ok, string Message) ExportLists()
    {
        try
        {
            var dir = Path.Combine(AppPaths.UserData, "lists-export");
            Directory.CreateDirectory(dir);
            File.Copy(ListEditor.IncludeFile, Path.Combine(dir, "list-general-user.txt"), true);
            File.Copy(ListEditor.ExcludeFile, Path.Combine(dir, "list-exclude-user.txt"), true);
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Списки сохранены в {dir}");
            return (true, "Списки сохранены: " + dir);
        }
        catch (Exception ex) { return (false, "Экспорт не удался: " + ex.Message); }
    }

    public (bool Ok, string Message) ImportLists(string folder)
    {
        try
        {
            var inc = Path.Combine(folder, "list-general-user.txt");
            var exc = Path.Combine(folder, "list-exclude-user.txt");
            var n = 0;
            var skipped = 0;
            var duplicates = 0;

            void ImportFile(string file, bool toExclude)
            {
                if (!File.Exists(file)) return;
                // Разбор, проверку и дедупликацию делает ядро на Rust.
                var scan = RustBridge.ScanDomains(File.ReadAllText(file));
                skipped += scan.Invalid.Count;
                duplicates += scan.Duplicates;
                foreach (var domain in scan.Normalized)
                {
                    var (ok, msg) = ListEditor.AddDomain(domain, toExclude);
                    if (ok)
                    {
                        if (msg.Contains("уже есть", StringComparison.Ordinal)) duplicates++;
                        else n++;
                    }
                    else skipped++;
                }
            }

            ImportFile(inc, false);
            ImportFile(exc, true);

            RefreshListCounts();
            var detail = skipped > 0 ? $", пропущено {skipped}" : "";
            return (true, $"Импортировано доменов: {n}{detail}");
        }
        catch (Exception ex) { return (false, "Импорт не удался: " + ex.Message); }
    }

    // ====== Бэкап конфигурации ======
    public static void BackupSettings()
    {
        try
        {
            if (!File.Exists(AppPaths.SettingsFile)) return;
            var dir = Path.Combine(AppPaths.UserData, "backup");
            Directory.CreateDirectory(dir);
            File.Copy(AppPaths.SettingsFile, Path.Combine(dir, $"settings-{DateTime.Now:yyyyMMdd-HHmmss}.json"), true);
            var files = Directory.GetFiles(dir, "settings-*.json").OrderByDescending(f => f).Skip(10).ToList();
            foreach (var old in files) { try { File.Delete(old); } catch { } }
        }
        catch { }
    }

    // ====== Экспорт журнала ======
    public string ExportLog()
    {
        try
        {
            var dir = Path.Combine(AppPaths.UserData, "logs");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, $"nokron-log-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            var sb = new StringBuilder();
            sb.AppendLine("Nokron DPI — журнал");
            sb.AppendLine("Создан: " + DateTime.Now.ToString("u"));
            sb.AppendLine("Версия движка: " + EngineInfo.WinwsVersion());
            sb.AppendLine("Стратегия: " + SelectedStrategy);
            sb.AppendLine("Администратор: " + IsAdmin);
            sb.AppendLine(new string('-', 60));
            foreach (var line in Log) sb.AppendLine(line);
            File.WriteAllText(file, sb.ToString(), new UTF8Encoding(true));
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Журнал сохранён: {file}");
            return file;
        }
        catch (Exception ex)
        {
            LogAdd("[ERR] Экспорт журнала: " + ex.Message);
            return string.Empty;
        }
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
            PreScript = _preScript,
            PostScript = _postScript,
            RunPreScript = _runPreScript,
            ConfirmOnExit = _confirmOnExit,
            TestThroughVpn = _testThroughVpn,
            AutoFailover = _autoFailover,
            QosThrottleMbps = _qosThrottleMbps,
            SniDonor = _sniDonor,
            QuicExcludeVpn = _quicExcludeVpn,
            SafeGameMode = _safeGameMode,
            AutoGameWatch = _autoGameWatch,
            CascadeEnabled = _cascadeEnabled,
            BestTtl = _svc.BestTtl,
            MtuSize = _svc.MtuSize,
            VpnSelected = _vpn.Selected,
            VpnCustomExe = _vpn.CustomExe,
            PrivacyMode = _privacyMode,
            AnonymizeReports = _anonymizeReports,
            PresentationMode = _presentationMode,
            LogDaysIndex = _logDaysIndex,
            ProviderName = _providerName,
            ProviderDetected = ProviderHistory.DetectedName,
            AnticheatProcesses = _anticheatProcesses,
            MicaEnabled = _micaEnabled,
            QosThrottleEnabled = _qosThrottleEnabled,
            QosReduceDesync = _qosReduceDesync,
            RunPostScript = _runPostScript,
        });
    }

    private DpiState _state = DpiState.Stopped;
    public DpiState State { get => _state; set { _state = value; OnPropertyChanged(); } }

    public string StatusText => State switch
    {
        DpiState.Stopped => "Отключено",
        DpiState.Starting => "Подключение...",
        DpiState.Running => "Защищено",
        DpiState.Error => "Ошибка",
        _ => "Неизвестно"
    };

    public bool IsRunning => State == DpiState.Running;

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

    // ---- Инструменты ----
    private bool _isToolBusy;
    public bool IsToolBusy
    {
        get => _isToolBusy;
        set { _isToolBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(ToolsEnabled)); }
    }

    public bool ToolsEnabled => !IsToolBusy;

    private string _toolsStatus = "Готово. Все инструменты собраны здесь.";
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
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Базовая проверка (nokron выключен): доступно {baseline.Passed} из {baseline.Total}.");
            if (baseline.Passed > 0)
                LogAdd($"[{DateTime.Now:HH:mm:ss}] ВНИМАНИЕ: без nokron часть ресурсов уже доступна — на этом провайдере они не блокируются, " +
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
                    LogAdd($"[{DateTime.Now:HH:mm:ss}] Напоминание: часть ресурсов открывалась ещё до включения nokron — сравните с базовой проверкой выше.");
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

    /// <summary>
    /// Умный подбор: стратегии получают оценку 0..100 (доступность 50 + скорость 30 + стабильность 20).
    /// Порядок — от «дешёвых» к «тяжёлым», с учётом истории провайдера; между переключениями пауза 2 с,
    /// на стратегию не больше 15 с. При оценке ≥ 92 дальше не перебираем.
    /// </summary>
    public async Task AutoSelectSmartAsync()
    {
        if (IsAutoSelecting || Strategies.Count == 0) return;

        IsAutoSelecting = true;
        AutoSelectProgress = 0;
        AutoSelectStatus = "Умный подбор: TLS-проверка и баллы…";
        _autoCts = new CancellationTokenSource();
        var ct = _autoCts.Token;

        var anticheat = (_safeGameMode ? AnticheatRunning() : null);
        if (anticheat != null)
        {
            _svc.FakeSniDonor = SniDonor;
            SelectedStrategy = DpiService.BuiltinSafeStrategyName;
            await _svc.StartAsync(DpiService.BuiltinSafeStrategyName);
            AutoSelectStatus = $"Активен античит «{anticheat}». Безопасный режим важнее подбора: включена щадящая стратегия.";
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Подбор пропущен: запущен «{anticheat}», приоритет у безопасного режима.");
            IsAutoSelecting = false;
            return;
        }

        LogAdd($"[{DateTime.Now:HH:mm:ss}] === Умный подбор (баллы 0..100) ===");
        if (!IsAdmin) LogAdd($"[{DateTime.Now:HH:mm:ss}] ВНИМАНИЕ: нет прав администратора.");

        try
        {
            await _svc.StopAsync();
            await RefreshStrategiesAsync();

            RefreshVpnState();
            if (VpnActive)
                LogAdd($"[{DateTime.Now:HH:mm:ss}] VPN активен — баллы будут высокими у всех стратегий, результат недостоверен.");

            var provider = ProviderHistory.ProviderKey();
            var names = SmartScore.OrderSmart(Strategies.Select(s => s.FileName), provider)
                                        .Where(n => n != DpiService.BuiltinDynamicStrategyName).ToList();

            // прогноз по истории и типу профиля: первыми идут самые вероятные
            var predicted = names
                .Select(n => (Name: n, Score: Tuning.Predict(n, provider)))
                .OrderByDescending(x => x.Score)
                .ThenBy(x => names.IndexOf(x.Name))
                .Select(x => x.Name)
                .ToList();

            LogAdd($"[{DateTime.Now:HH:mm:ss}] Прогноз: " +
                   string.Join(", ", predicted.Take(3).Select(n => $"{n} ({Tuning.Predict(n, provider):0}%)")));
            names = predicted;
            var preset = ProviderProfile.For(provider);
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Провайдер: {provider}, очередь из {names.Count} стратегий (лучшая из истории — {ProviderHistory.BestFor(provider) ?? "нет"}).");
            if (preset != null)
            {
                LogAdd($"[{DateTime.Now:HH:mm:ss}] {preset.Note}");
                AutoSelectStatus = preset.Note;
            }

            var scores = new List<StrategyScore>();
            StrategyScore? best = null;

            for (int i = 0; i < names.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var name = names[i];
                AutoSelectProgress = i * 100.0 / names.Count;
                AutoSelectStatus = $"Тестирую стратегию {i + 1} из {names.Count}: {name}";

                var started = await _svc.StartAsync(name);
                if (!started)
                {
                    scores.Add(new StrategyScore { Strategy = name });
                    LogAdd($"[{DateTime.Now:HH:mm:ss}] {name}: не запустилась.");
                    await Task.Delay(1500, ct);
                    continue;
                }

                await Task.Delay(500, ct);   // стабилизация драйвера

                var item = Strategies.FirstOrDefault(s => s.FileName == name);
                using (var stratCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    stratCts.CancelAfter(TimeSpan.FromSeconds(15));
                    StrategyScore score;
                    try { score = await SmartScore.EvaluateAsync(name, "www.youtube.com", stratCts.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        score = new StrategyScore { Strategy = name };   // не уложилась в 15 с
                    }
                    scores.Add(score);
                    StrategyStats.Record(name, score.Total > 0, score.LatencyMs);
                    if (item != null) item.TestSummary = $"{score.Total}/100 · {score.Grade} · {score.LatencyMs} мс";
                    LogAdd($"[{DateTime.Now:HH:mm:ss}] {score.Line}");
                    ProviderHistory.SaveResult(provider, name, score.Total);

                    if (best == null || score.Total > best.Total) best = score;
                }

                await _svc.StopAsync();
                await Task.Delay(2000, ct);   // пауза для сброса сетевых таблиц

                if (best != null && best.Total >= 92 && i >= 2)
                {
                    LogAdd($"[{DateTime.Now:HH:mm:ss}] Найдена стратегия с оценкой {best.Total}/100 — дальше не перебираю.");
                    break;
                }
            }

            AutoSelectProgress = 100;

            if (best == null || best.Total == 0)
            {
                AutoSelectStatus = "Ни одна стратегия не прошла TLS-проверку. Проверьте права администратора и VPN.";
                await _svc.StopAsync();
                return;
            }

            SelectedStrategy = best.Strategy;
            LastBestScore = best.Total;
            var ok = await _svc.StartAsync(best.Strategy);
            AutoSelectStatus = ok
                ? $"Готово: «{best.Strategy}» — оценка {best.Total}/100 ({best.Grade}), {best.LatencyMs} мс, джиттер {best.JitterMs:0} мс."
                : $"Лучшая «{best.Strategy}» ({best.Total}/100), но запустить не удалось — смотрите журнал.";

            LogAdd($"[{DateTime.Now:HH:mm:ss}] Лучшая: {best.Line}");
            RecordHistory(best.Strategy, ok, $"оценка {best.Total}/100");

            CurrentScoreText = $"{best.Strategy}: {best.Total}/100 ({best.Grade})";
            AutoSelectStatus += " Можно сохранить как золотой профиль.";
        }
        catch (OperationCanceledException)
        {
            AutoSelectStatus = "Умный подбор отменён.";
            await _svc.StopAsync();
        }
        catch (Exception ex)
        {
            AutoSelectStatus = "Ошибка подбора: " + ex.Message;
            LogAdd($"[ERR] Умный подбор: {ex}");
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
                LogAdd($"[{DateTime.Now:HH:mm:ss}] Адрес {spec.Description} уже доступен без nokron ({openMs} мс) — " +
                       $"разница между стратегиями может быть незаметна.");
                TargetTestStatus = $"{spec.Description} открывается и без nokron — тест всё равно переберёт стратегии, но разница может быть в скорости.";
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
    public System.Collections.ObjectModel.ObservableCollection<GameStrategyReport> GameMatrix { get; } = new();

    private string _gameSummary = string.Empty;
    public string GameSummary { get => _gameSummary; set { _gameSummary = value; OnPropertyChanged(); } }

    private double _gameProgress;
    public double GameProgress { get => _gameProgress; set { _gameProgress = value; OnPropertyChanged(); } }

    public ObservableCollection<string> GameEndpoints { get; } = new();

    private bool _isGameTesting;
    public bool IsGameTesting
    {
        get => _isGameTesting;
        set { _isGameTesting = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanTestGame)); OnPropertyChanged(nameof(CanAutoSelect)); }
    }

    // ====== Автоподбор по категориям ======
    public System.Collections.ObjectModel.ObservableCollection<string> AutoPickLog { get; } = new();

    private bool _isAutoPick;
    public bool IsAutoPick
    {
        get => _isAutoPick;
        set { _isAutoPick = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanAutoPick)); }
    }
    public bool CanAutoPick => !IsAutoPick && Strategies.Count > 0;

    private string _autoPickTitle = "Автоподбор: Discord + Игра";
    public string AutoPickTitle { get => _autoPickTitle; set { _autoPickTitle = value; OnPropertyChanged(); } }

    private CategoryResult _discordCard = new() { Icon = "🎮", Title = "Discord Voice" };
    public CategoryResult DiscordCard { get => _discordCard; set { _discordCard = value; OnPropertyChanged(); } }

    private CategoryResult _gameCard = new() { Icon = "🎯", Title = "Игровой сервер" };
    public CategoryResult GameCard { get => _gameCard; set { _gameCard = value; OnPropertyChanged(); } }

    private CategoryResult _youtubeCard = new() { Icon = "📺", Title = "YouTube / браузер" };
    public CategoryResult YoutubeCard { get => _youtubeCard; set { _youtubeCard = value; OnPropertyChanged(); } }

    private string _autoPickVerdict = string.Empty;
    public string AutoPickVerdict { get => _autoPickVerdict; set { _autoPickVerdict = value; OnPropertyChanged(); } }

    private double _autoPickProgress;
    public double AutoPickProgress { get => _autoPickProgress; set { _autoPickProgress = value; OnPropertyChanged(); } }

    private CancellationTokenSource? _autoPickCts;

    private void PickLog(string line)
    {
        var stamped = $"[{DateTime.Now:HH:mm:ss}] {line}";
        var app = System.Windows.Application.Current;
        if (app == null) return;
        app.Dispatcher.Invoke(() =>
        {
            AutoPickLog.Add(stamped);
            while (AutoPickLog.Count > 300) AutoPickLog.RemoveAt(0);
            LogAdd(stamped);
        });
    }

    /// <summary>
    /// Автоподбор по трём категориям: голос Discord (UDP), сервер игры (UDP/TCP), YouTube (TLS).
    /// Для каждой стратегии снимаются задержки и p95; победитель выбирается по сумме успехов,
    /// затем по сумме p95. Запускается одна стратегия — одновременно winws держит один профиль.
    /// </summary>
    public async Task RunAutoPickAsync()
    {
        if (IsAutoPick) return;

        IsAutoPick = true;
        AutoPickLog.Clear();
        AutoPickVerdict = string.Empty;
        AutoPickProgress = 0;
        _autoPickCts = new CancellationTokenSource();
        var ct = _autoPickCts.Token;

        try
        {
            PickLog("Начинаем автоподбор...");

            RefreshVpnState();
            if (VpnActive) PickLog("ВНИМАНИЕ: активен VPN — замеры будут отражать туннель, а не nokron.");

            await _svc.StopAsync();
            await RefreshStrategiesAsync();

            // 1. обнаружение процессов и целей
            var running = QosService.RunningGames();
            if (running.Count > 0) PickLog("Обнаружены процессы: " + string.Join(", ", running));
            else PickLog("Игровые процессы не обнаружены — цель «игра» будет проверяться по UDP.");

            var gameTargets = new List<(string Host, int Port)>();
            if (SelectedGame != null)
            {
                PickLog($"Цель игры: {SelectedGame.Name}");
                var live = await GameProbe.LiveTargetsAsync(SelectedGame);
                foreach (var l in live) gameTargets.Add((l.Host, l.Port));
                if (gameTargets.Count > 0)
                    PickLog("Серверы игры: " + string.Join(", ", gameTargets.Select(g => g.Host + ":" + g.Port)));
                else
                    PickLog("Живых серверов игры нет — проверяю UDP-путь (STUN) вместо них.");
            }
            else
            {
                PickLog("Игра не выбрана — категория «игра» будет проверяться по UDP-пути.");
            }

            var discordVoice = FindDiscordVoiceEndpoint();
            PickLog(discordVoice != null
                ? $"Обнаружен Discord Voice: {discordVoice}"
                : "Discord Voice не найден — голос проверяю по UDP-пути (STUN).");

            // 2. очередь стратегий
            var provider = ProviderHistory.ProviderKey();
            var names = SmartScore.OrderSmart(Strategies.Select(s => s.FileName), provider)
                                        .Where(n => n != DpiService.BuiltinDynamicStrategyName).ToList();
            var limit = Math.Min(names.Count, 10);   // не гоняем все 24 — экономим время
            PickLog($"Будет проверено стратегий: {limit} из {names.Count} (провайдер {provider}).");

            var results = new List<(string Name, LatencyStats Udp, LatencyStats Game, LatencyStats Tls)>();

            for (int i = 0; i < limit; i++)
            {
                ct.ThrowIfCancellationRequested();
                var name = names[i];
                AutoPickProgress = i * 100.0 / limit;
                PickLog($"Тестируем «{name}» ({i + 1}/{limit})...");

                if (!await _svc.StartAsync(name))
                {
                    PickLog($"  {name}: не запустилась ❌");
                    continue;
                }
                await Task.Delay(600, ct);

                using var stratCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                stratCts.CancelAfter(TimeSpan.FromSeconds(18));

                LatencyStats udp, game, tls;
                try
                {
                    udp = await CategoryProbe.MeasureUdpAsync(5, 2000, stratCts.Token);
                    PickLog($"  UDP (голос): p95={udp.P95} мс, успешно {udp.Successes}/5");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { udp = new LatencyStats(); }

                try
                {
                    game = gameTargets.Count > 0
                        ? await CategoryProbe.MeasureTcpAsync(gameTargets, 3, stratCts.Token)
                        : await CategoryProbe.MeasureUdpAsync(3, 2000, stratCts.Token);
                    PickLog($"  Игра: p95={game.P95} мс, успешно {game.Successes}/3");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { game = new LatencyStats(); }

                try
                {
                    tls = await CategoryProbe.MeasureTlsAsync("www.youtube.com", 3, stratCts.Token);
                    PickLog($"  YouTube TLS: p95={tls.P95} мс, успешно {tls.Successes}/3");
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { tls = new LatencyStats(); }

                results.Add((name, udp, game, tls));
                await _svc.StopAsync();
                await Task.Delay(1500, ct);
            }

            AutoPickProgress = 100;

            if (results.Count == 0)
            {
                PickLog("Ни одна стратегия не проверена.");
                AutoPickVerdict = "Не удалось проверить стратегии.";
                return;
            }

            // 3. выбор победителя: сначала по числу рабочих категорий, затем по сумме p95
            var best = results
                .OrderByDescending(r => Count(r.Udp) + Count(r.Game) + Count(r.Tls))
                .ThenBy(r => Sum(r.Udp) + Sum(r.Game) + Sum(r.Tls))
                .First();

            // лучшие отдельно по категориям (может отличаться от общего победителя)
            var bestUdp = results.Where(r => r.Udp.Successes > 0).OrderBy(r => r.Udp.P95).FirstOrDefault();
            var bestGame = results.Where(r => r.Game.Successes > 0).OrderBy(r => r.Game.P95).FirstOrDefault();
            var bestTls = results.Where(r => r.Tls.Successes > 0).OrderBy(r => r.Tls.P95).FirstOrDefault();

            DiscordCard = new CategoryResult
            {
                Icon = "🎮",
                Title = "Discord Voice (UDP)",
                Ok = bestUdp.Udp.Successes > 0,
                Stats = bestUdp.Udp ?? new LatencyStats(),
                Strategy = bestUdp.Name ?? "—",
                Detail = discordVoice ?? "UDP-путь через STUN",
            };
            GameCard = new CategoryResult
            {
                Icon = "🎯",
                Title = SelectedGame != null ? "Игровой сервер: " + SelectedGame.Name : "Игровой сервер (UDP)",
                Ok = bestGame.Game.Successes > 0,
                Stats = bestGame.Game ?? new LatencyStats(),
                Strategy = bestGame.Name ?? "—",
                Detail = gameTargets.Count > 0
                    ? string.Join(", ", gameTargets.Take(2).Select(g => g.Host + ":" + g.Port))
                    : "UDP-путь через STUN",
            };
            YoutubeCard = new CategoryResult
            {
                Icon = "📺",
                Title = "YouTube / браузер (TLS)",
                Ok = bestTls.Tls.Successes > 0,
                Stats = bestTls.Tls ?? new LatencyStats(),
                Strategy = bestTls.Name ?? "—",
                Detail = "TLS-хендшейк www.youtube.com",
            };

            SelectedStrategy = best.Name;
            var started = await _svc.StartAsync(best.Name);
            LastBestScore = 0;

            AutoPickVerdict = started
                ? $"Применена «{best.Name}»: голос {DiscordCard.ValueText}, игра {GameCard.ValueText}, YouTube {YoutubeCard.ValueText}."
                : $"Лучшая «{best.Name}», но запустить не удалось.";

            PickLog($"Автоподбор завершён. Применяем «{best.Name}».");
            PickLog($"Итог: голос {DiscordCard.ValueText} / игра {GameCard.ValueText} / YouTube {YoutubeCard.ValueText}.");
            RecordHistory(best.Name, started, "автоподбор по категориям");
        }
        catch (OperationCanceledException)
        {
            PickLog("Автоподбор отменён.");
            AutoPickVerdict = "Отменено.";
            await _svc.StopAsync();
        }
        catch (Exception ex)
        {
            PickLog("Ошибка: " + ex.Message);
            AutoPickVerdict = "Ошибка: " + ex.Message;
        }
        finally
        {
            _autoPickCts?.Dispose();
            _autoPickCts = null;
            IsAutoPick = false;
        }
    }

    private static int Count(LatencyStats s) => s.Successes > 0 ? 1 : 0;
    private static long Sum(LatencyStats s) => s.Successes > 0 ? s.P95 : 100000;

    private static string? FindDiscordVoiceEndpoint()
    {
        try
        {
            var p = System.Diagnostics.Process.GetProcessesByName("discord").FirstOrDefault();
            if (p == null) return null;
            var task = NetConnections.GetRemoteEndpointsAsync(p.Id);
            task.Wait(1500);
            var udp = task.Result.FirstOrDefault(e => e.Proto == "UDP" && !e.IsWeb);
            return udp?.Text;
        }
        catch { return null; }
    }

    public void CancelAutoPick()
    {
        try { _autoPickCts?.Cancel(); } catch { }
    }

    // ====== Безопасный режим для античитов ======
    private bool _safeGameMode;
    public bool SafeGameMode
    {
        get => _safeGameMode;
        set { _safeGameMode = value; OnPropertyChanged(); SaveSettings(); OnPropertyChanged(nameof(SafeModeHint)); }
    }

    private string _anticheatProcesses = "";
    public string AnticheatProcesses
    {
        get => _anticheatProcesses;
        set { _anticheatProcesses = value; OnPropertyChanged(); SaveSettings(); }
    }

    public string SafeModeHint
    {
        get
        {
            if (!SafeGameMode) return "Выключен: игровой UDP обрабатывается как обычно.";
            var running = AnticheatRunning();
            return running == null
                ? "Включён: при запуске античита Nokron сам перейдёт на щадящую стратегию."
                : $"Внимание: сейчас запущен «{running}». Используется безопасная стратегия без изменения UDP.";
        }
    }

    /// <summary>Имя запущенного античит-процесса из списка или null.</summary>
    public string? AnticheatRunning()
    {
        try
        {
            var list = (_anticheatProcesses ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
                                                  .Select(x => x.Trim()).Where(x => x.Length > 2).ToList();
            if (list.Count == 0) return null;
            foreach (var proc in System.Diagnostics.Process.GetProcesses())
            {
                try
                {
                    var name = proc.ProcessName + ".exe";
                    var match = list.FirstOrDefault(x => name.Equals(x, StringComparison.OrdinalIgnoreCase)
                                                      || name.Contains(Path.GetFileNameWithoutExtension(x), StringComparison.OrdinalIgnoreCase));
                    if (match != null) return proc.ProcessName;
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }
        return null;
    }

    /// <summary>Ручная чистка кэша серверов игр.</summary>
    public Task CleanupServerCacheAsync() => RunToolAsync("Чищу кэш серверов", () =>
    {
        var (games, removed) = GameServerCache.Cleanup(TimeSpan.FromDays(30));
        return Task.FromResult($"✔ Кэш серверов: игр {games}, удалено устаревших адресов {removed}.");
    });

    // ====== Тонкая настройка: TTL и MTU ======
    private string _tuningStatus = "TTL и MTU не подбирались.";
    public string TuningStatus { get => _tuningStatus; set { _tuningStatus = value; OnPropertyChanged(); } }

    private bool _tuningBusy;
    public bool TuningEnabled => !_tuningBusy;

    public string StatsText => StrategyStats.Describe();

    public async Task TuneAsync()
    {
        if (_tuningBusy) return;
        _tuningBusy = true;
        OnPropertyChanged(nameof(TuningEnabled));
        try
        {
            TuningStatus = "Определяю MTU…";
            var mtu = await Tuning.DetectMtuAsync();
            _svc.MtuSize = mtu;
            LogAdd($"[{DateTime.Now:HH:mm:ss}] MTU провайдера: {mtu}");

            TuningStatus = $"MTU {mtu}. Подбираю TTL фейков…";
            var probeHost = "www.youtube.com";
            int best = 0;

            for (int ttl = 1; ttl <= 8; ttl++)
            {
                _svc.BestTtl = ttl;
                if (!await _svc.StartAsync(DpiService.BuiltinPlayStrategyName))
                {
                    await _svc.StopAsync();
                    continue;
                }
                await Task.Delay(700);
                var tls = await TlsProbe.HandshakeAsync(probeHost, 443, 4000);
                await _svc.StopAsync();
                await Task.Delay(400);
                LogAdd($"[{DateTime.Now:HH:mm:ss}] TTL {ttl}: {(tls.Ok ? "проходит" : "нет")} ({tls.Ms} мс)");
                if (tls.Ok) { best = ttl; break; }
            }

            _svc.BestTtl = best;
            TuningStatus = best > 0
                ? $"Готово: MTU {mtu}, TTL {best}. Профили с fake будут использовать эти значения."
                : $"MTU {mtu}, но подходящий TTL не найден: оставил стандартный.";
            LogAdd($"[{DateTime.Now:HH:mm:ss}] TTL: {(best > 0 ? best.ToString() : "стандартный")}");
            SaveSettings();
        }
        catch (Exception ex) { TuningStatus = "Ошибка подбора: " + ex.Message; }
        finally
        {
            _tuningBusy = false;
            OnPropertyChanged(nameof(TuningEnabled));
            OnPropertyChanged(nameof(StatsText));
        }
    }

    // ====== Rust-ядро: быстрые замеры и анализ ======
    private string _rustStatus = "Rust-ядро не проверялось.";
    public string RustStatus { get => _rustStatus; set { _rustStatus = value; OnPropertyChanged(); } }

    /// <summary>Проверка всех возможностей ядра: замеры, статистика, разбор доменов, анонимизация.</summary>
    public async Task RustProbeAsync()
    {
        RustStatus = "Измеряю через Rust-ядро…";
        await Task.Run(() =>
        {
            var udp = RustBridge.MeasureUdp("stun.l.google.com", 19302, 3000);
            var tcpG = RustBridge.MeasureTcp("www.google.com", 443, 4000);
            var tcpD = RustBridge.MeasureTcp("discord.com", 443, 4000);

            // статистика задержек
            var stats = RustBridge.LatencyStats(new long[] { 18, 22, 19, 120, 21, 20 });

            // разбор списка доменов
            var scan = RustBridge.ScanDomains(
                "https://rutracker.org/forum\nExample.COM\nexample.com\nне-домен\n*.discord.com");

            // анонимизация
            var anon = RustBridge.Anonymize("192.168.1.10:27015 / 00:1A:2B:3C:4D:5E / C:\\Users\\Kirill\\log.txt");

            var core = udp < 0 && tcpG < 0 ? "ядро не загружено" : "ядро работает";
            RustStatus =
                $"Rust ({core}): UDP STUN {udp} мс · TCP Google {tcpG} мс · TCP Discord {tcpD} мс. " +
                $"Статистика: n={stats.N}, p50={stats.P50}, p95={stats.P95}, джиттер {stats.Jitter:0.0}. " +
                $"Список: годных {scan.Valid} из {scan.Total}, дублей {scan.Duplicates}, отклонено {scan.Invalid.Count}. " +
                $"Анонимизация: {anon}";
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Rust-замеры: {RustStatus}");
        });
    }

    /// <summary>Анализ журнала через Rust-парсер.</summary>
    public string RustLogAnalysis()
    {
        var logFile = Directory.GetFiles(Path.Combine(AppPaths.UserData, "logs"), "*.log")
            .OrderByDescending(f => f).FirstOrDefault()
            ?? Path.Combine(AppPaths.UserData, "logs", "empty.log");
        if (!File.Exists(logFile)) { RustStatus = "Журналов пока нет."; return ""; }
        var json = RustBridge.ParseLog(logFile);
        RustStatus = "Анализ журнала (Rust): " + json;
        LogAdd($"[{DateTime.Now:HH:mm:ss}] {RustStatus}");
        return json;
    }

    // ====== Приватность ======
    private string _leakSummary = "Проверка не выполнялась.";
    public string LeakSummary { get => _leakSummary; set { _leakSummary = value; OnPropertyChanged(); } }

    public System.Collections.ObjectModel.ObservableCollection<PrivacyService.LeakResult> LeakRows { get; } = new();

    private bool _privacyBusy;
    public bool PrivacyBusy
    {
        get => _privacyBusy;
        set { _privacyBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(PrivacyEnabled)); }
    }
    public bool PrivacyEnabled => !PrivacyBusy;

    private string _privacyStatus = "";
    public string PrivacyStatus { get => _privacyStatus; set { _privacyStatus = value; OnPropertyChanged(); } }

    private string _ownConnections = "нажмите «Обновить снимок», чтобы увидеть соединения программы";
    public string OwnConnections { get => _ownConnections; set { _ownConnections = value; OnPropertyChanged(); } }

    public string CountersText => PrivacyService.CountersText;

    private string _localDataText = "";
    public string LocalDataText { get => _localDataText; set { _localDataText = value; OnPropertyChanged(); } }

    private int _logDaysIndex = 1;   // 3 / 7 / 30
    public int LogDaysIndex { get => _logDaysIndex; set { _logDaysIndex = value; OnPropertyChanged(); SaveSettings(); } }

    private int _privacyMode;   // 0 обычный, 1 строгий, 2 изоляция
    public bool PrivacyModeNormal
    {
        get => _privacyMode == 0;
        set { if (value) SetPrivacyMode(0); }
    }
    public bool PrivacyModeStrict
    {
        get => _privacyMode == 1;
        set { if (value) SetPrivacyMode(1); }
    }
    public bool PrivacyModeIsolation
    {
        get => _privacyMode == 2;
        set { if (value) SetPrivacyMode(2); }
    }

    public string PrivacyModeHint => _privacyMode switch
    {
        1 => "Строгий: автоподбор донора отключён, проверки реже. Выберите донора SNI вручную.",
        2 => "Изоляция: Nokron не обращается наружу. Проверка обновлений и подбор донора недоступны, работают только локальные профили.",
        _ => "Обычный режим: работают проверка обновлений, автоподбор донора и все замеры.",
    };

    public PrivacyService.Mode CurrentPrivacyMode => (PrivacyService.Mode)_privacyMode;

    private void SetPrivacyMode(int mode)
    {
        _privacyMode = mode;
        OnPropertyChanged(nameof(PrivacyModeNormal));
        OnPropertyChanged(nameof(PrivacyModeStrict));
        OnPropertyChanged(nameof(PrivacyModeIsolation));
        OnPropertyChanged(nameof(PrivacyModeHint));
        SaveSettings();
        LogAdd($"[{DateTime.Now:HH:mm:ss}] Режим приватности: {mode switch { 1 => "строгий", 2 => "изоляция", _ => "обычный" }}");
    }

    private bool _presentationMode;
    public bool PresentationMode
    {
        get => _presentationMode;
        set
        {
            _presentationMode = value;
            OnPropertyChanged();
            SaveSettings();
            MaskSensitiveValues();
        }
    }

    /// <summary>Режим презентации: скрываем адреса и имена.</summary>
    public void MaskSensitiveValues()
    {
        if (_presentationMode)
        {
            if (GamesPortsInfo?.Length > 0) GamesPortsInfo = "порты скрыты (режим презентации)";
            OwnConnections = "соединения скрыты (режим презентации)";
            SniResults = "результаты доноров скрыты";
        }
        else
        {
            RefreshLocalData();
            _ = RefreshOwnActivityAsync();
        }
    }

    private bool _anonymizeReports = true;
    public bool AnonymizeReports { get => _anonymizeReports; set { _anonymizeReports = value; OnPropertyChanged(); SaveSettings(); BuildAnonymPreview(); } }

    private string _anonymPreview = "нажмите «Превью отчёта», чтобы увидеть, что будет отправлено";
    public string AnonymPreview { get => _anonymPreview; set { _anonymPreview = value; OnPropertyChanged(); } }

    public async Task CheckLeaksAsync()
    {
        if (PrivacyBusy) return;
        PrivacyBusy = true;
        LeakSummary = "Проверяю…";
        try
        {
            LeakRows.Clear();
            var results = await PrivacyService.CheckLeaksAsync();
            foreach (var r in results) LeakRows.Add(r);

            var bad = results.Count(r => r.State == "bad");
            var warn = results.Count(r => r.State == "warn");
            LeakSummary = bad == 0 && warn == 0
                ? "Всё чисто: утечек не найдено."
                : $"Найдено проблем: критичных {bad}, предупреждений {warn}. Смотрите строки ниже.";
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Проверка утечек: {LeakSummary}");
        }
        finally { PrivacyBusy = false; }
    }

    public async Task RefreshOwnActivityAsync()
    {
        try
        {
            if (_presentationMode) { OwnConnections = "соединения скрыты (режим презентации)"; return; }
            var lines = await PrivacyService.OwnConnectionsAsync();
            OwnConnections = lines.Count == 0
                ? "активных соединений нет"
                : string.Join("\n", lines);
            OnPropertyChanged(nameof(CountersText));
        }
        catch { OwnConnections = "не удалось получить список"; }
    }

    public void RefreshLocalData()
    {
        try
        {
            var stats = PrivacyService.LocalData();
            var total = stats.Sum(s => s.Bytes);
            var lines = stats.Select(s => $"{s.Name + ":",-24} {Size(s.Bytes),10} ({s.Files} файлов)");
            LocalDataText = string.Join("\n", lines) + $"\n{"Итого:",-24} {Size(total),10}";
        }
        catch { LocalDataText = "не удалось посчитать"; }
    }

    private static string Size(long bytes) =>
        bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024.0:0.0} МБ"
        : bytes >= 1024 ? $"{bytes / 1024.0:0.0} КБ"
        : $"{bytes} Б";

    public void PurgeLocalData()
    {
        try
        {
            var days = _logDaysIndex switch { 0 => 3, 2 => 30, _ => 7 };
            var (removed, freed) = PrivacyService.Purge(days, TimeSpan.FromDays(14));
            PrivacyStatus = $"✔ Удалено файлов: {removed}, освобождено {Size(freed)}.";
            RefreshLocalData();
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Приватность: очистка, удалено {removed}, освобождено {freed} байт.");
        }
        catch (Exception ex) { PrivacyStatus = "Ошибка очистки: " + ex.Message; }
    }

    public void BuildAnonymPreview()
    {
        try
        {
            var text = string.Join("\n", Log.TakeLast(40));
            AnonymPreview = _anonymizeReports ? PrivacyService.Anonymize(text) : text;
        }
        catch { AnonymPreview = "не удалось собрать отчёт"; }
    }

    public void CopyAnonymReport()
    {
        try
        {
            var text = string.Join("\n", Log.TakeLast(200));
            var payload = (_anonymizeReports ? PrivacyService.Anonymize(text) : text);
            System.Windows.Clipboard.SetText("Nokron DPI — анонимный отчёт\n" + payload);
            PrivacyStatus = "✔ Анонимный отчёт скопирован в буфер обмена.";
        }
        catch (Exception ex) { PrivacyStatus = "Не удалось скопировать: " + ex.Message; }
    }

    // ====== Провайдер ======
    private string _providerName = "";
    public string ProviderName
    {
        get => _providerName;
        set
        {
            _providerName = value;
            ProviderHistory.ManualName = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ProviderStatusText));
            SaveSettings();
        }
    }

    public string ProviderStatusText
    {
        get
        {
            var key = ProviderHistory.ProviderKey();
            var preset = ProviderProfile.For(key);
            return preset == null
                ? $"Провайдер: {key}. Особых приоритетов нет, порядок задаёт статистика."
                : $"Провайдер: {key}. Приоритет: {string.Join(", ", preset.Preferred.Take(3))}…";
        }
    }

    /// <summary>Автоопределение провайдера по внешнему IP. Результат подставляется, но подтверждается пользователем.</summary>
    public async Task DetectProviderAsync()
    {
        ProviderStatusTextOverride = "Определяю провайдера по внешнему IP…";
        try
        {
            var (name, org, asn) = await ProviderHistory.DetectAsync();
            if (string.IsNullOrWhiteSpace(org))
            {
                ProviderStatusTextOverride = "Не удалось определить провайдера: нет доступа к сервису определения.";
                return;
            }
            ProviderDetectedSuggestion = org;
            ProviderStatusTextOverride = $"Определено: {org} ({asn}). Нажмите «Принять», если верно.";
        }
        catch (Exception ex) { ProviderStatusTextOverride = "Ошибка определения: " + ex.Message; }
    }

    private string _providerDetectedSuggestion = "";
    public string ProviderDetectedSuggestion
    {
        get => _providerDetectedSuggestion;
        set { _providerDetectedSuggestion = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanAcceptProvider)); }
    }
    public bool CanAcceptProvider => !string.IsNullOrWhiteSpace(_providerDetectedSuggestion);

    public void AcceptDetectedProvider()
    {
        if (string.IsNullOrWhiteSpace(ProviderDetectedSuggestion)) return;
        ProviderHistory.DetectedName = ProviderDetectedSuggestion;
        ProviderName = ProviderDetectedSuggestion;
        ProviderStatusTextOverride = "";
        LogAdd($"[{DateTime.Now:HH:mm:ss}] Провайдер определён: {ProviderDetectedSuggestion}");
    }

    private string _providerStatusOverride = "";
    public string ProviderStatusTextOverride
    {
        get => string.IsNullOrEmpty(_providerStatusOverride) ? ProviderStatusText : _providerStatusOverride;
        set { _providerStatusOverride = value; OnPropertyChanged(); OnPropertyChanged(nameof(ProviderStatusTextOverride)); }
    }

    // ====== Информация ======
    private string _updateStatus = "Нажмите «Проверить обновления» — Nokron сверит версию с последним релизом на GitHub.";
    public string UpdateStatus { get => _updateStatus; set { _updateStatus = value; OnPropertyChanged(); } }

    public string BuildInfo
    {
        get
        {
            var version = typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "1.5.0";
            var engine = File.Exists(Path.Combine(AppPaths.Root, "winws.exe")) ? "на месте" : "не найден";
            var strategies = -1;
            try
            {
                strategies = Directory.Exists(AppPaths.Root)
                    ? Directory.GetFiles(Path.Combine(AppPaths.Root, "strategies"), "*.bat").Length
                    : -1;
            }
            catch { }

            var osName = Environment.OSVersion.Version.Build >= 22000 ? "Windows 11" : "Windows 10";
            return $"Версия: {version}\n" +
                   $"Движок обхода: {engine}\n" +
                   $"Готовых профилей (.bat): {(strategies < 0 ? "неизвестно" : strategies.ToString())}\n" +
                   $"Система: {osName} (build {Environment.OSVersion.Version.Build}), {(Environment.Is64BitProcess ? "x64" : "x86")}\n" +
                   $"Права администратора: {(IsAdministrator() ? "есть" : "нет")}";
        }
    }

    public async Task CheckUpdatesFromInfoAsync()
    {
        UpdateStatus = "Проверяю обновления…";
        try
        {
            var msg = await _updater.CheckAsync();
            UpdateStatus = msg;
        }
        catch (Exception ex) { UpdateStatus = "Не удалось проверить обновления: " + ex.Message; }
    }

    // ====== Автоперехват запуска игр (WMI) ======
    private GameLaunchWatcher? _gameWatcher;
    private bool _autoGameWatch = true;
    public bool AutoGameWatch
    {
        get => _autoGameWatch;
        set
        {
            _autoGameWatch = value; OnPropertyChanged(); SaveSettings();
            if (value) StartGameWatcher(); else _gameWatcher?.Stop();
        }
    }

    /// <summary>Включает WMI-наблюдение и подписывается на автозахват портов.</summary>
    public void StartGameWatcher()
    {
        try
        {
            _gameWatcher ??= new GameLaunchWatcher { Log = LogAdd };
            _gameWatcher.Prepare(Games);

            if (_gameWatcher.IsRunning) return;
            _gameWatcher.GameStarted -= OnGameStarted;
            _gameWatcher.GameStarted += OnGameStarted;
            _gameWatcher.PortsCaptured -= OnGamePortsCaptured;
            _gameWatcher.PortsCaptured += OnGamePortsCaptured;
            _gameWatcher.Start();
            _gameWatcher.AttachRunningGames();
        }
        catch (Exception ex) { LogAdd("[ERR] watcher: " + ex.Message); }
    }

    private void OnGameStarted(GameEntry game, int pid)
    {
        GamesPortsInfo = $"Запущена игра: {game.Name} (PID {pid}). Ждём открытия портов…";
        var unused = DispatcherSafe(() => AutoGameWatch);

        // заранее включаем игровой профиль, чтобы игра стартовала уже под обходом
        if (State == DpiState.Running || State == DpiState.Stopped)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    DynamicGameName = game.Name;
                    if (State == DpiState.Stopped)
                    {
                        SelectedStrategy = DpiService.BuiltinGameStrategyName;
                        await _svc.StartAsync(SelectedStrategy);
                        OnPropertyChanged(nameof(State));
                    }
                }
                catch { }
            });
        }
    }

    private void OnGamePortsCaptured(GameEntry game, List<int> ports)
    {
        _svc.DynamicUdpPorts = UdpPortCapture.ToRanges(ports);
        DynamicGameName = game.Name;
        GamesPortsInfo = $"Игра {game.Name}: обнаружены порты {string.Join(", ", ports.Take(8))}" +
                         (ports.Count > 8 ? $" и ещё {ports.Count - 8}" : "") +
                         ". Правило применено автоматически.";
        LogAdd($"[{DateTime.Now:HH:mm:ss}] Автозахват: {game.Name} → {_svc.DynamicUdpPorts}");

        // не перезапускаем, если уже идёт динамический профиль
        _ = Task.Run(async () =>
        {
            try
            {
                if (State == DpiState.Running) await _svc.StopAsync();
                SelectedStrategy = DpiService.BuiltinDynamicStrategyName;
                await _svc.StartAsync(SelectedStrategy);
                OnPropertyChanged(nameof(State));
                GamesStatus = $"Автопрофиль для {game.Name} включён: только его UDP-порты.";
            }
            catch (Exception ex) { LogAdd("[ERR] автопрофиль: " + ex.Message); }
        });
    }

    private static bool DispatcherSafe(Func<bool> _) => true;

    private string _dynamicGameName = "";
    public string DynamicGameName { get => _dynamicGameName; set { _dynamicGameName = value; OnPropertyChanged(); } }

    private string _gamesPortsInfo = "";
    public string GamesPortsInfo { get => _gamesPortsInfo; set { _gamesPortsInfo = value; OnPropertyChanged(); } }

    private CancellationTokenSource? _gameWatchCts;

    /// <summary>
    /// Снимает активные UDP-порты запущенной игры и ведёт за ней наблюдение:
    /// как только игра закрылась — правило снимается, чтобы не оставлять мусор.
    /// </summary>
    private readonly UdpTrafficCapture _udpCap = new();

    /// <summary>
    /// Находит UDP-серверы игры пассивно: слушаем пакеты процесса и запоминаем,
    /// куда он реально ходит. Работает и там, где TCP-соединений нет (EOS, P2P).
    /// </summary>
    private async Task<List<UdpTrafficCapture.Endpoint>> DiscoverGameUdpAsync(List<int> gamePorts, int seconds)
    {
        LogAdd($"[{DateTime.Now:HH:mm:ss}] Ищу UDP-серверы игры: слушаю {seconds} с, портов игры {gamePorts.Count}.");
        var found = await _udpCap.CaptureAsync(gamePorts, seconds, msg => LogAdd($"[{DateTime.Now:HH:mm:ss}] {msg}"));
        foreach (var e in found.Take(5))
            LogAdd($"[{DateTime.Now:HH:mm:ss}]   {e} (отправлено {e.Sent}, получено {e.Received})");
        return found;
    }

    /// <summary>
    /// Проверка: отвечают ли найденные серверы игры при текущем профиле.
    /// Окно адаптивное: слушаем по 6 секунд, пока не наберём 5 ответных пакетов,
    /// максимум 18 секунд — P2P-игры отвечают редко.
    /// </summary>
    /// <summary>
    /// Проверка игры по ответному UDP: считаем любые входящие пакеты на порты игры,
    /// а не только от ранее найденных адресов. Так ловятся и смены серверов,
    /// и новые матчмейкер-узлы. Окно адаптивное: 6→12→18 с.
    /// </summary>
    private async Task<(bool Ok, int Replies, int Servers, string Text)> VerifyGameUdpAsync(
        List<int> gamePorts, HashSet<string> serverKeys, int chunkSeconds)
    {
        var replies = 0;
        var servers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int chunk = 1; chunk <= 3; chunk++)
        {
            var capture = await _udpCap.CaptureAsync(gamePorts, chunkSeconds);
            var inbound = capture.Where(e => e.Received > 0).ToList();
            replies += inbound.Sum(e => e.Received);
            foreach (var e in inbound) servers.Add($"{e.Address}:{e.Port}");

            if (replies >= 5) break;
            if (chunk < 3)
                LogAdd($"[{DateTime.Now:HH:mm:ss}] Ответов мало ({replies}), слушаю ещё {chunkSeconds} с.");
        }

        var text = replies > 0
            ? $"серверы игры ответили ({replies} пакетов от {servers.Count} адресов)"
            : "ответов от серверов игры нет";
        return (replies > 0, replies, servers.Count, text);
    }

    private async Task<int> AttachDynamicPortsAsync()
    {
        if (SelectedGame == null) { GamesPortsInfo = ""; return 0; }

        var ports = new List<int>();
        // сокеты открываются не мгновенно: до трёх попыток с паузой
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            ports = UdpPortCapture.GetGameUdpPorts(SelectedGame, msg => LogAdd($"[{DateTime.Now:HH:mm:ss}] {msg}"));
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Захват портов {SelectedGame.Name}, попытка {attempt}: " +
                   (ports.Count == 0 ? "портов пока нет" : $"найдено {ports.Count} ({string.Join(", ", ports.Take(8))})"));
            if (ports.Count > 0) break;
            if (attempt < 3) await Task.Delay(3500);
        }

        if (ports.Count == 0)
        {
            _svc.DynamicUdpPorts = "";
            GamesPortsInfo = "Активных UDP-портов не найдено. Профиль динамических портов не применяется — " +
                             "используется профиль по умолчанию.";
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Порты {SelectedGame.Name} не найдены: профиль динамических портов пропущен.");
            return 0;
        }

        _svc.DynamicUdpPorts = UdpPortCapture.ToRanges(ports);
        GamesPortsInfo = $"Обнаружены активные порты: {string.Join(", ", ports.Take(8))}" +
                         (ports.Count > 8 ? $" и ещё {ports.Count - 8}" : "") + ". Правило применено только к ним.";
        LogAdd($"[{DateTime.Now:HH:mm:ss}] Захват портов {SelectedGame.Name}: {_svc.DynamicUdpPorts}");

        _gameWatchCts?.Cancel();
        _gameWatchCts = new CancellationTokenSource();
        var token = _gameWatchCts.Token;
        var game = SelectedGame;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(7000, token);
                    var alive = false;
                    foreach (var proc in SteamLibrary.FindGameProcesses(game))
                    {
                        try { alive = !proc.HasExited; }
                        catch { }
                        finally { proc.Dispose(); }
                        if (alive) break;
                    }
                    if (alive) continue;

                    _svc.DynamicUdpPorts = "";
                    GamesPortsInfo = "Игра закрыта: временное правило снято.";
                    LogAdd($"[{DateTime.Now:HH:mm:ss}] {game.Name} закрыта: правило динамических портов снято.");
                    break;
                }
            }
            catch (OperationCanceledException) { }
            catch { }
        });

        return ports.Count;
    }

    // ====== Универсальный VPN ======
    private readonly VpnService _vpn = new();
    private string _vpnStatus = "проверяю…";
    public string VpnStatus
    {
        get => _vpnStatus;
        set
        {
            _vpnStatus = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(VpnConnected));
            OnPropertyChanged(nameof(VpnButtonText));
            OnPropertyChanged(nameof(VpnButtonTip));
        }
    }

    public bool VpnConnected => _vpn.IsConnected();
    public string VpnButtonText => "VPN";
    public string VpnButtonTip => VpnConnected
        ? "VPN активен. Нажмите, чтобы открыть приложение VPN"
        : "Нажмите, чтобы запустить VPN (выбор приложения — в Настройках)";

    public string VpnSelected
    {
        get => _vpn.Selected;
        set { _vpn.Selected = value; SaveSettings(); OnPropertyChanged(nameof(VpnSelected)); }
    }

    public string VpnCustomExe
    {
        get => _vpn.CustomExe;
        set { _vpn.CustomExe = value; SaveSettings(); OnPropertyChanged(nameof(VpnCustomExe)); }
    }

    public System.Collections.Generic.IEnumerable<string> VpnChoices =>
        VpnService.Known.Select(k => k.Name).Concat(new[] { "Свой файл (указать путь)…" });

    public async Task RefreshVpnAsync()
    {
        try
        {
            VpnStatus = _vpn.StatusText();
        }
        catch { VpnStatus = "не удалось проверить VPN"; }
    }

    /// <summary>Клик по кругу: запуск выбранного VPN-приложения.</summary>
    public void VpnToggle()
    {
        _vpn.Log = LogAdd;
        if (!_vpn.Installed)
        {
            VpnStatus = "Выбранное VPN-приложение не найдено. Откройте «Настройки» → «VPN» и выберите другой.";
            return;
        }
        _vpn.Launch();
        VpnStatus = "VPN-приложение запущено: подключитесь в его окне.";
        LogAdd($"[{DateTime.Now:HH:mm:ss}] VPN: кнопка нажата (до этого: {(VpnConnected ? "активен" : "выключен")}).");
    }

    public void BrowseVpnExe()
    {
        try
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "Приложения (*.exe)|*.exe" };
            if (dlg.ShowDialog() == true)
            {
                VpnCustomExe = dlg.FileName;
                VpnSelected = "Свой файл (указать путь)…";
                VpnStatus = "Выбран VPN: " + System.IO.Path.GetFileName(dlg.FileName);
            }
        }
        catch (Exception ex) { VpnStatus = "Не удалось выбрать файл: " + ex.Message; }
    }

    // ====== Cloudflare WARP ======
    private readonly WarpService _warp = new();
    private string _warpStatus = "состояние не проверялось";
    public string WarpStatus
    {
        get => _warpStatus;
        set
        {
            _warpStatus = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(WarpConnected));
            OnPropertyChanged(nameof(WarpButtonText));
            OnPropertyChanged(nameof(WarpButtonTip));
        }
    }

    /// <summary>WARP подключён (по строке статуса клиента).</summary>
    public bool WarpConnected =>
        _warpStatus.Contains("Connected", StringComparison.OrdinalIgnoreCase) &&
        !_warpStatus.Contains("Disconnected", StringComparison.OrdinalIgnoreCase);

    public string WarpButtonText => WarpConnected ? "WARP ВКЛ" : "WARP";
    public string WarpButtonTip => WarpConnected ? "Нажмите, чтобы отключить WARP" : "Нажмите, чтобы подключить WARP";

    public async Task WarpToggleAsync()
    {
        await RefreshWarpAsync();
        if (WarpConnected) await WarpDisconnectAsync();
        else await WarpConnectAsync();
    }

    private bool _warpBusy;
    public bool WarpEnabled => !_warpBusy;

    public async Task RefreshWarpAsync()
    {
        try
        {
            if (!_warp.Installed) { WarpStatus = "Cloudflare WARP не установлен"; return; }
            WarpStatus = "WARP: " + await _warp.StatusAsync();
        }
        catch { WarpStatus = "не удалось узнать состояние WARP"; }
    }

    public async Task WarpConnectAsync()
    {
        if (_warpBusy) return;
        _warpBusy = true; OnPropertyChanged(nameof(WarpEnabled));
        try
        {
            _warp.Log = LogAdd;
            if (!_warp.Installed) { WarpStatus = "Cloudflare WARP не установлен"; return; }

            // 1. регистрация: если клиент ещё не в сети Cloudflare, поднимаем обход только для WARP
            if (await _warp.NeedsRegistrationAsync())
            {
                LogAdd($"[{DateTime.Now:HH:mm:ss}] WARP не зарегистрирован: поднимаю обход для доменов Cloudflare.");
                WarpStatus = "Регистрирую WARP: нужен временный обход…";
                await _svc.StopAsync();
                var bp = await _svc.StartWarpBypassAsync();
                if (!bp)
                {
                    WarpStatus = "✖ Не удалось поднять обход для регистрации WARP. Смотрите журнал.";
                    return;
                }

                var (regOk, regMsg) = await _warp.RegisterAsync();
                if (!regOk)
                {
                    WarpStatus = "✖ " + regMsg + " Обход оставлен включённым — попробуйте ещё раз.";
                    return;
                }
            }

            // 2. подключение
            var (ok, msg) = await _warp.ConnectAsync();
            if (!ok) { WarpStatus = "✖ " + msg; return; }
            WarpStatus = "WARP подключается… проверяю связь";
            await Task.Delay(9000);

            // 3. проверка связи: если интернета нет — откат, чтобы не оставить без сети
            if (!await _warp.HasInternetAsync())
            {
                LogAdd($"[{DateTime.Now:HH:mm:ss}] WARP: связь не прошла после подключения — отключаю автоматически.");
                await _warp.DisconnectAsync();
                WarpStatus = "✖ WARP не смог установить туннель на этом подключении — отключён автоматически. " +
                             "Обход продолжает работать.";
                return;
            }

            // 4. связь есть: останавливаем наш обход — два перехвата конфликтуют
            if (State == DpiState.Running || State == DpiState.Starting)
            {
                LogAdd($"[{DateTime.Now:HH:mm:ss}] WARP подключён: останавливаю обход (конфликт двух перехватов).");
                await _svc.StopAsync();
            }
            WarpStatus = "✔ WARP подключён. Обход остановлен: они не могут работать одновременно.";
            LogAdd($"[{DateTime.Now:HH:mm:ss}] WARP работает, обход остановлен.");
        }
        catch (Exception ex) { WarpStatus = "Ошибка WARP: " + ex.Message; }
        finally { _warpBusy = false; OnPropertyChanged(nameof(WarpEnabled)); }
    }

    public async Task WarpDisconnectAsync()
    {
        if (_warpBusy) return;
        _warpBusy = true; OnPropertyChanged(nameof(WarpEnabled));
        try
        {
            _warp.Log = LogAdd;
            var (ok, msg) = await _warp.DisconnectAsync();
            WarpStatus = (ok ? "✔ " : "✖ ") + msg + " Включите обход кнопкой «Подключение».";
            await Task.Delay(1200);
            await RefreshWarpAsync();
        }
        finally { _warpBusy = false; OnPropertyChanged(nameof(WarpEnabled)); }
    }

    /// <summary>Каскадный обход: разные правила для разных классов трафика.</summary>
    private bool _cascadeEnabled = true;
    public bool CascadeEnabled
    {
        get => _cascadeEnabled;
        set
        {
            _cascadeEnabled = value;
            OnPropertyChanged();
            SaveSettings();
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Каскадный обход: {(value ? "включён" : "выключен")}. " +
                   "Применение — при следующем подключении.");
        }
    }

    /// <summary>
    /// Подбор по классам: отдельно ищем лучшую тактику для игры (проверка ответами
    /// серверов) и отдельно — для голоса (ответы голосовых серверов Discord или,
    /// если голос не активен, берём узкий диапазон). Затем собираем один профиль
    /// из двух победителей: КОМБО.
    /// </summary>
    public async Task ComboSelectAsync()
    {
        if (GamesBusy) return;
        GamesBusy = true;
        var report = new StringBuilder();
        try
        {
            if (SelectedGame == null) { GamesStatus = "Сначала выберите игру."; return; }

            if (!_cascadeEnabled)
            {
                GamesStatus = "Каскадный обход выключен: применяю обычный подбор одной стратегией.";
                GamesBusy = false;
                await OptimizeGameAsync();
                return;
            }

            var captured = await AttachDynamicPortsAsync();
            var gamePorts = UdpPortCapture.GetGameUdpPorts(SelectedGame, m => LogAdd($"[{DateTime.Now:HH:mm:ss}] {m}"));
            var liveTargets = await GameProbe.LiveTargetsAsync(SelectedGame);
            var servers = await DiscoverGameUdpAsync(gamePorts, 8);
            var keys = servers.Where(s => s.Sent > 0).Select(s => $"{s.Address}:{s.Port}").ToHashSet();

            // ---- класс «игра» ----
            var gameCandidates = new (string Name, string Mode)[]
            {
                (DpiService.BuiltinDynamicStrategyName, "dynamic"),
                (DpiService.BuiltinEosStrategyName, "eos"),
                (DpiService.BuiltinAllInOneStrategyName, "allinone"),
                (DpiService.BuiltinCascadeStrategyName, "cascade"),
            };

            string? bestGame = null;
            var bestGameOk = false;
            foreach (var (name, mode) in gameCandidates)
            {
                if (!await _svc.StartAsync(name)) { report.AppendLine($"{name}: не запустилась"); continue; }
                await Task.Delay(600);

                var ok = false;
                string detail;
                if (keys.Count > 0)
                {
                    var v = await VerifyGameUdpAsync(gamePorts, keys, 6);
                    ok = v.Ok;
                    detail = v.Text;
                }
                else
                {
                    var g = await GameProbe.GameAsync(liveTargets, true);
                    ok = g.Ok;
                    detail = ok ? "TCP-серверы ответили" : "нет данных";
                }

                report.AppendLine($"игра / {name}: {(ok ? "✓ " : "—")} {detail}");
                await _svc.StopAsync();
                await Task.Delay(500);

                if (ok && !bestGameOk) { bestGame = mode; bestGameOk = true; }
            }

            // ---- класс «голос» ----
            var voiceCandidates = new (string Name, string Mode)[]
            {
                (DpiService.BuiltinDiscordStrategyName, "narrow"),
                (DpiService.BuiltinAllInOneStrategyName, "wide"),
                (DpiService.BuiltinDynamicStrategyName, "narrow"),
            };

            string? bestVoice = null;
            var bestVoiceOk = false;
            foreach (var (name, mode) in voiceCandidates)
            {
                if (!await _svc.StartAsync(name)) { report.AppendLine($"{name}: не запустилась"); continue; }
                await Task.Delay(600);
                var media = await GameProbe.MediaAsync();
                report.AppendLine($"голос / {name}: {(media.Discord.Ok ? "✓ сайт Discord" : "—")}");
                await _svc.StopAsync();
                await Task.Delay(400);
                if (media.Discord.Ok && !bestVoiceOk) { bestVoice = mode; bestVoiceOk = true; }
            }

            GamesResults = report.ToString();

            _svc.ComboGameMode = bestGame ?? "dynamic";
            _svc.ComboVoiceMode = bestVoice ?? "narrow";
            SelectedStrategy = DpiService.BuiltinComboStrategyName;
            var started = await _svc.StartAsync(SelectedStrategy);

            GamesStatus = started
                ? $"Собран КОМБО-профиль: игра — {_svc.ComboGameMode}, голос — {_svc.ComboVoiceMode}."
                : "Не удалось запустить КОМБО-профиль, осталась прежняя стратегия.";
            LogAdd($"[{DateTime.Now:HH:mm:ss}] КОМБО: игра={_svc.ComboGameMode}, голос={_svc.ComboVoiceMode}, запущен={started}");
            RecordHistory(DpiService.BuiltinComboStrategyName, started, "combo: " + SelectedGame.Name);
        }
        catch (Exception ex) { GamesStatus = "Ошибка комбо-подбора: " + ex.Message; }
        finally { GamesBusy = false; }
    }

    /// <summary>
    /// Оптимизация под текущую игру. Проверяем не только задержку, но и то,
    /// что одновременно работают игра и голос Discord. Иначе профиль не выбираем.
    /// </summary>
    public async Task OptimizeGameAsync()
    {
        if (GamesBusy) return;
        GamesBusy = true;
        var report = new StringBuilder();
        try
        {
            var anticheat = AnticheatRunning();
            if (_safeGameMode && anticheat != null)
            {
                _svc.FakeSniDonor = SniDonor;
                SelectedStrategy = DpiService.BuiltinSafeStrategyName;
                await _svc.StartAsync(DpiService.BuiltinSafeStrategyName);
                GamesStatus = $"Обнаружен античит «{anticheat}». Включена безопасная стратегия.";
                RecordHistory(DpiService.BuiltinSafeStrategyName, true, "safe: " + anticheat);
                return;
            }

            if (SelectedGame == null && !string.IsNullOrWhiteSpace(DynamicGameName))
            {
                var running = Games.FirstOrDefault(g => g.Name == DynamicGameName);
                if (running != null)
                {
                    SelectedGame = running;
                    LogAdd($"[{DateTime.Now:HH:mm:ss}] Автовыбор запущенной игры: {running.Name}");
                }
            }

            if (SelectedGame == null)
            {
                GamesStatus = "Сначала выберите игру в списке (или запустите её — Nokron подхватит сам).";
                return;
            }

            // если игра ещё не запущена — запускаем и ждём появления процесса и портов
            var runningProcs = SteamLibrary.FindGameProcesses(SelectedGame);
            var isRunning = runningProcs.Any(pr => { try { return !pr.HasExited; } finally { pr.Dispose(); } });
            if (!isRunning && AutoLaunchGame)
            {
                LogAdd($"[{DateTime.Now:HH:mm:ss}] Игра не запущена, запускаю через Steam: {SelectedGame.Name}");
                GamesStatus = $"Запускаю «{SelectedGame.Name}» и жду подключения к серверам…";
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    { FileName = SelectedGame.SteamUrl, UseShellExecute = true });
                }
                catch (Exception ex) { LogAdd("[ERR] автозапуск: " + ex.Message); }

                for (int i = 0; i < 50; i++)
                {
                    await Task.Delay(3000);
                    var procs = SteamLibrary.FindGameProcesses(SelectedGame);
                    var ports = procs.SelectMany(pr => UdpPortCapture.GetUdpPortsByPid(pr.Id)).Distinct().ToList();
                    foreach (var pr in procs) pr.Dispose();
                    GamesStatus = $"Жду игру: {(i + 1) * 3} с, портов {ports.Count}…";
                    if (ports.Count > 0) break;
                }
            }

            var captured = await AttachDynamicPortsAsync();
            GamesStatus = captured > 0
                ? $"Проверяю {SelectedGame.Name}: захвачено портов {captured}, тестирую игру и Discord..."
                : $"Проверяю {SelectedGame.Name}: порты не захвачены, тестирую игру и Discord...";

            var liveTargets = await GameProbe.LiveTargetsAsync(SelectedGame);
            var gamePorts = UdpPortCapture.GetGameUdpPorts(SelectedGame, m => LogAdd($"[{DateTime.Now:HH:mm:ss}] {m}"));

            HashSet<string> serverKeys = new();
            if (liveTargets.Count == 0)
            {
                // TCP-соединений нет: это нормально для EOS и P2P, ищем серверы по UDP-обмену
                // сначала пробуем известные адреса из кэша: экономит время захвата
                foreach (var cached in GameServerCache.Get(SelectedGame))
                    serverKeys.Add(cached);
                if (serverKeys.Count > 0)
                    LogAdd($"[{DateTime.Now:HH:mm:ss}] Из кэша взято {serverKeys.Count} адресов {SelectedGame.Name}.");

                var discovered = await DiscoverGameUdpAsync(gamePorts, 8);
                foreach (var e in discovered.Where(x => x.Sent > 0))
                    serverKeys.Add($"{e.Address}:{e.Port}");

                if (serverKeys.Count == 0)
                {
                    LogAdd($"[{DateTime.Now:HH:mm:ss}] Первые 8 с без обмена, слушаю ещё 8 с.");
                    var second = await DiscoverGameUdpAsync(gamePorts, 8);
                    foreach (var e in second.Where(x => x.Sent > 0))
                        serverKeys.Add($"{e.Address}:{e.Port}");
                }

                if (serverKeys.Count == 0)
                    LogAdd($"[{DateTime.Now:HH:mm:ss}] Серверы {SelectedGame.Name} не обнаружены: игра молчит. " +
                           "Профиль будет выбран как резервный, без подтверждения.");
                else
                    LogAdd($"[{DateTime.Now:HH:mm:ss}] Серверы {SelectedGame.Name}: найдено {serverKeys.Count} UDP-адресов.");
                GameServerCache.Remember(SelectedGame, serverKeys, serverKeys);
                LogAdd($"[{DateTime.Now:HH:mm:ss}] Адреса сохранены в кэш: {GameServerCache.Describe(SelectedGame)}");
            }
            else
            {
                LogAdd($"[{DateTime.Now:HH:mm:ss}] Серверы {SelectedGame.Name}: найдено {liveTargets.Count} TCP-адресов.");
            }
            var candidates = new List<string> { DpiService.BuiltinDynamicStrategyName };
            candidates.AddRange(new[]
            {
                DpiService.BuiltinEosStrategyName,
                DpiService.BuiltinAllInOneStrategyName,
                DpiService.BuiltinGameStrategyName,
                DpiService.BuiltinSniStrategyName,
            });

            var rows = new List<(string Name, bool GameOk, long GameMs, bool DiscordOk, long DiscordMs)>();

            foreach (var cand in candidates)
            {
                var started = await _svc.StartAsync(cand);
                if (!started)
                {
                    // WinDivert иногда не успевает освободиться после остановки предыдущего профиля
                    LogAdd($"[{DateTime.Now:HH:mm:ss}] {cand}: не запустилась ({_svc.LastError}), повтор через 1 с.");
                    await Task.Delay(1000);
                    started = await _svc.StartAsync(cand);
                }
                if (!started)
                {
                    rows.Add((cand, false, 0, false, 0));
                    report.AppendLine($"{cand}: не запустилась ({_svc.LastError})");
                    continue;
                }

                await Task.Delay(700);

                bool gameOk;
                long gameMs = 0;
                string gameText;

                if (serverKeys.Count > 0)
                {
                    // главный критерий: серверы игры реально отвечают при этом профиле
                    var verify = await VerifyGameUdpAsync(gamePorts, serverKeys, 6);
                    gameOk = verify.Ok;
                    gameText = verify.Text;
                }
                else
                {
                    var game = await GameProbe.GameAsync(liveTargets, preferUdp: true);
                    gameOk = game.Ok;
                    gameMs = game.Ms;
                    gameText = game.Ok ? "TCP-серверы игры ответили" : "серверы не обнаружены";
                }

                var media = await GameProbe.MediaAsync();

                rows.Add((cand, gameOk, gameMs, media.Discord.Ok, media.Discord.Ms));
                report.AppendLine($"{cand}: игра {(gameOk ? "✓ " + gameText : "нет")}, " +
                                  $"Discord {(media.Discord.Ok ? "✓ " + media.Discord.Ms + " мс" : "нет")}, " +
                                  $"YouTube {(media.Youtube.Ok ? "✓" : "нет")}");

                _switchingStrategy = true;
                try { await _svc.StopAsync(); } finally { await Task.Delay(500); _switchingStrategy = false; }
            }

            GamesResults = report.ToString();

            // приоритет: профиль, где работает и игра, и сайт Discord;
            // если такого нет — игровой, потому что игра важнее
            var both = rows.Where(r => r.GameOk && r.DiscordOk)
                           .OrderBy(r => r.GameMs + r.DiscordMs)
                           .FirstOrDefault();

            var chosen = both.Name != null
                ? both
                : rows.Where(r => r.GameOk).OrderBy(r => r.GameMs).FirstOrDefault();

            if (chosen.Name != null)
            {
                SelectedStrategy = chosen.Name;
                await _svc.StartAsync(chosen.Name);
                GamesStatus = both.Name != null
                    ? $"Готово для {SelectedGame.Name}: «{chosen.Name}». Игра подтверждена, сайт Discord доступен."
                    : $"Включена «{chosen.Name}»: игра подтверждена, но сайт Discord не ответил. " +
                      "Голос может не работать — проверьте в Discord.";
                RecordHistory(chosen.Name, true, "game-opt: " + SelectedGame.Name);
                return;
            }

            // ---------- 3. Ничего не подтвердилось: всё равно включаем лучший игровой профиль ----------
            var fallback = captured > 0
                ? DpiService.BuiltinDynamicStrategyName
                : DpiService.BuiltinEosStrategyName;

            SelectedStrategy = fallback;
            await _svc.StartAsync(fallback);
            GamesStatus = $"Серверы игры не ответили ни на одном профиле. Включил «{fallback}» без подтверждения: " +
                          "если игра не подключится, нажмите «Оптимизировать» ещё раз из главного меню игры.";
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Подтверждения нет, включён «{fallback}» как резервный вариант.");
            return;
        }
        catch (Exception ex)
        {
            GamesStatus = "Ошибка оптимизации: " + ex.Message;
            LogAdd("[ERR] game-opt: " + ex);
        }
        finally { GamesBusy = false; }
    }



    // ====== Маскировка SNI (замена ECH) ======
    private SniMaskService? _sni;
    private CancellationTokenSource? _sniCts;

    private bool _sniBusy;
    public bool SniBusy
    {
        get => _sniBusy;
        set { _sniBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(SniEnabled)); }
    }
    public bool SniEnabled => !SniBusy;

    private string _sniDonor = "www.google.com";
    public string SniDonor
    {
        get => _sniDonor;
        set
        {
            _sniDonor = value;
            if (_svc != null) _svc.FakeSniDonor = value;
            OnPropertyChanged();
            SaveSettings();
        }
    }

    private string _sniStatus = "Донор не проверялся. Нажмите «Подобрать донора» — Nokron сам выберет лучший.";
    public string SniStatus { get => _sniStatus; set { _sniStatus = value; OnPropertyChanged(); } }

    private string _sniResults = "";
    public string SniResults { get => _sniResults; set { _sniResults = value; OnPropertyChanged(); } }

    private int _sniScore;
    public int SniScore { get => _sniScore; set { _sniScore = value; OnPropertyChanged(); } }

    public System.Collections.Generic.IEnumerable<string> SniDonors =>
        SniMaskService.Candidates.Select(c => c.Domain);

    public async Task AutoPickSniAsync()
    {
        if (SniBusy) return;
        _sni ??= new SniMaskService(_svc);
        _sni.Log = LogAdd;
        SniBusy = true;
        _sniCts = new CancellationTokenSource();
        SniStatus = "Перебираю доноров: Google, Яндекс, VK, Mail.ru, Cloudflare…";
        try
        {
            await _svc.StopAsync();
            var (best, all) = await _sni.AutoPickAsync(_sniCts.Token);
            SniResults = string.Join("\n", all.Select(r => r.Line));
            SniDonor = best;
            var bestResult = all.FirstOrDefault(r => r.Donor == best);
            SniScore = bestResult == null ? 0 : (int)(100.0 * bestResult.Successes / Math.Max(1, bestResult.Attempts));
            SniStatus = bestResult != null && bestResult.Ok
                ? $"Лучший донор: {best} ({bestResult.Successes}/{bestResult.Attempts}, p95 {bestResult.P95} мс). Стратегия «{DpiService.BuiltinSniStrategyName}» включена."
                : "Ни один донор не дал результата. Включите обычную стратегию с дроблением.";
            RecordHistory(DpiService.BuiltinSniStrategyName, bestResult?.Ok == true, "маскировка SNI: " + best);
        }
        catch (OperationCanceledException) { SniStatus = "Перебор отменён."; await _svc.StopAsync(); }
        catch (Exception ex) { SniStatus = "Ошибка: " + ex.Message; LogAdd("[ERR] SNI: " + ex); }
        finally
        {
            _sniCts?.Dispose();
            _sniCts = null;
            SniBusy = false;
        }
    }

    public async Task VerifySniAsync()
    {
        if (SniBusy) return;
        _sni ??= new SniMaskService(_svc);
        _sni.Log = LogAdd;
        SniBusy = true;
        SniStatus = $"Проверяю донора {SniDonor}…";
        try
        {
            var r = await _sni.VerifyAsync(SniDonor, CancellationToken.None);
            SniResults = r.Line;
            SniScore = (int)(100.0 * r.Successes / Math.Max(1, r.Attempts));
            SniStatus = r.Ok
                ? $"Донор {SniDonor} работает: {r.Successes}/{r.Attempts}, p95 {r.P95} мс."
                : $"Донор {SniDonor} не прошёл. Попробуйте автоподбор.";
        }
        finally { SniBusy = false; }
    }

    public void ApplySni()
    {
        _svc.FakeSniDonor = SniDonor;
        SelectedStrategy = DpiService.BuiltinSniStrategyName;
        SniStatus = $"Выбрана стратегия «{DpiService.BuiltinSniStrategyName}» с донором {SniDonor}. Нажмите «Подключение».";
        LogAdd($"[{DateTime.Now:HH:mm:ss}] Маскировка SNI: донор {SniDonor}, стратегия выбрана.");
    }

    // ====== Оформление (Mica) ======
    private bool _micaEnabled;
    public bool MicaEnabled
    {
        get => _micaEnabled;
        set { _micaEnabled = value; OnPropertyChanged(); SaveSettings(); MicaChanged?.Invoke(); }
    }
    public event Action? MicaChanged;

    // ====== Сброс сети ======
    private readonly NetworkResetService _netReset = new();
    private string _networkResetStatus = "";
    public string NetworkResetStatus { get => _networkResetStatus; set { _networkResetStatus = value; OnPropertyChanged(); } }

    public async Task NetworkResetAsync()
    {
        NetworkResetStatus = "Выполняю сброс сети…";
        try
        {
            _netReset.Log = LogAdd;
            var (ok, msg) = await _netReset.ResetAsync(removeFirewallRules: true);
            NetworkResetStatus = (ok ? "✔ " : "✖ ") + msg;
            await RefreshQuicAsync();
            await RefreshEchInfoAsync();
        }
        catch (Exception ex) { NetworkResetStatus = "Ошибка: " + ex.Message; }
    }

    // ====== QUIC → TCP ======'
    private readonly QuicModeService _quic = new();
    private bool _quicBusy;
    public bool QuicBusy
    {
        get => _quicBusy;
        set { _quicBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(QuicEnabled)); }
    }
    public bool QuicEnabled => !QuicBusy;

    private string _quicStatus = "Состояние не проверялось.";
    public string QuicStatus { get => _quicStatus; set { _quicStatus = value; OnPropertyChanged(); } }

    private bool _quicActive;
    public bool QuicActive { get => _quicActive; set { _quicActive = value; OnPropertyChanged(); } }

    private int _quicTcpConnections;
    public int QuicTcpConnections { get => _quicTcpConnections; set { _quicTcpConnections = value; OnPropertyChanged(); } }

    private bool _quicExcludeVpn;
    public bool QuicExcludeVpn
    {
        get => _quicExcludeVpn;
        set { _quicExcludeVpn = value; _quic.ExcludeVpn = value; OnPropertyChanged(); SaveSettings(); }
    }

    public async Task RefreshQuicAsync()
    {
        try
        {
            var (active, tcp, text) = await _quic.StatusAsync();
            QuicActive = active;
            QuicTcpConnections = tcp;
            QuicStatus = text;
            OnPropertyChanged(nameof(ChainQuicText));
        }
        catch { }
    }

    // «Цепочка невидимости»: показываем, что реально включено
    public string ChainDohText => DohInfo.Contains("включён", StringComparison.OrdinalIgnoreCase) ? "DoH включён" : "DNS провайдера";
    public string ChainSniText => string.IsNullOrWhiteSpace(SniDonor) ? "SNI без маскировки" : "SNI: " + SniDonor;
    public string ChainQuicText => QuicActive ? "TCP (QUIC закрыт)" : "QUIC разрешён";
    public string ChainStrategyText => string.IsNullOrEmpty(SelectedStrategy) ? "стратегия не выбрана" : SelectedStrategy;

    public async Task EnableQuicTcpAsync()
    {
        if (QuicBusy) return;
        QuicBusy = true;
        try
        {
            var (ok, msg) = await _quic.EnableAsync();
            QuicStatus = (ok ? "✔ " : "✖ ") + msg;
        }
        finally { QuicBusy = false; }
    }

    public async Task DisableQuicTcpAsync()
    {
        if (QuicBusy) return;
        QuicBusy = true;
        try
        {
            var (ok, msg) = await _quic.DisableAsync();
            QuicStatus = (ok ? "✔ " : "✖ ") + msg;
        }
        finally { QuicBusy = false; }
    }

    // ====== ECH и защищённый DNS ======
    private readonly DohService _ech = new();
    private bool _echBusy;
    public bool EchBusy
    {
        get => _echBusy;
        set { _echBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(EchEnabled)); }
    }
    public bool EchEnabled => !EchBusy;

    private string _echStatus = "Проверка не выполнялась.";
    public string EchStatus { get => _echStatus; set { _echStatus = value; OnPropertyChanged(); } }

    private string _echKeys = "";
    public string EchKeys { get => _echKeys; set { _echKeys = value; OnPropertyChanged(); } }

    private string _dnsInfo = "";
    public string DnsInfo { get => _dnsInfo; set { _dnsInfo = value; OnPropertyChanged(); } }

    private string _dohInfo = "";
    public string DohInfo { get => _dohInfo; set { _dohInfo = value; OnPropertyChanged(); } }

    public async Task RefreshEchInfoAsync()
    {
        try
        {
            DnsInfo = "DNS: " + _ech.CurrentDns();
            DohInfo = "DoH: " + _ech.DohState();
            OnPropertyChanged(nameof(ChainDohText));
        }
        catch { }
    }

    public async Task EnableDohAsync()
    {
        if (EchBusy) return;
        EchBusy = true;
        EchStatus = "Включаю защищённый DNS…";
        try
        {
            var (ok, msg) = await _ech.EnableDohAsync();
            EchStatus = (ok ? "✔ " : "✖ ") + msg;
            await RefreshEchInfoAsync();
        }
        finally { EchBusy = false; }
    }

    public async Task RestoreDnsAsync()
    {
        if (EchBusy) return;
        EchBusy = true;
        EchStatus = "Возвращаю автоматический DNS…";
        try
        {
            var (ok, msg) = await _ech.RestoreDnsAsync();
            EchStatus = (ok ? "✔ " : "✖ ") + msg;
            await RefreshEchInfoAsync();
        }
        finally { EchBusy = false; }
    }

    

    

    

    // ====== QoS Lite: приоритет игр ======
    private readonly QosService _qos = new();
    private bool _qosBusy;
    public bool QosBusy
    {
        get => _qosBusy;
        set { _qosBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(QosEnabled)); }
    }
    public bool QosEnabled => !QosBusy;

    private string _qosStatus = "Правила не применялись.";
    public string QosStatus { get => _qosStatus; set { _qosStatus = value; OnPropertyChanged(); } }

    private string _qosRules = "правил Nokron DPI нет";
    public string QosRules { get => _qosRules; set { _qosRules = value; OnPropertyChanged(); } }

    private string _qosRunning = "игр не запущено";
    public string QosRunning { get => _qosRunning; set { _qosRunning = value; OnPropertyChanged(); } }

    private int _qosThrottleMbps = 5;
    public int QosThrottleMbps
    {
        get => _qosThrottleMbps;
        set { _qosThrottleMbps = Math.Clamp(value, 1, 200); OnPropertyChanged(); SaveSettings(); }
    }

    private bool _qosThrottleEnabled = true;
    public bool QosThrottleEnabled
    {
        get => _qosThrottleEnabled;
        set { _qosThrottleEnabled = value; OnPropertyChanged(); SaveSettings(); }
    }

    private bool _qosReduceDesync;
    public bool QosReduceDesync
    {
        get => _qosReduceDesync;
        set { _qosReduceDesync = value; OnPropertyChanged(); SaveSettings(); }
    }

    public string QosGameList => string.Join(", ", QosService.GameProcesses.Take(6)) + "…";
    public string QosBackgroundList => string.Join(", ", QosService.BackgroundProcesses.Take(6)) + "…";

    private async Task QosRunAsync(string title, Func<Task<(bool Ok, string Message)>> action)
    {
        if (QosBusy) return;
        QosBusy = true;
        QosStatus = title + "…";
        try
        {
            var (ok, msg) = await action();
            QosStatus = (ok ? "✔ " : "✖ ") + msg;
            QosRules = await _qos.ListAsync();
        }
        catch (Exception ex)
        {
            QosStatus = "Ошибка: " + ex.Message;
            LogAdd($"[ERR] QoS: {ex.Message}");
        }
        finally { QosBusy = false; }
    }

    public Task QosApplyPriorityAsync() => QosRunAsync("Включаю приоритет игр", () => _qos.ApplyPriorityAsync());

    public Task QosApplyThrottleAsync() => QosRunAsync(
        $"Ограничиваю фон до {QosThrottleMbps} Мбит/с",
        () => _qos.ApplyThrottleAsync(QosThrottleMbps));

    public Task QosRemoveAsync() => QosRunAsync("Удаляю правила", () => _qos.RemoveAllAsync());

    public async Task QosRefreshAsync()
    {
        try
        {
            QosRules = await _qos.ListAsync();
            var running = QosService.RunningGames();
            QosRunning = running.Count == 0 ? "игр не запущено" : "запущено: " + string.Join(", ", running);
        }
        catch { }
    }

    /// <summary>Один клик: приоритет играм + ограничение фона (+ опционально мягче обход).</summary>
    public async Task QosApplyAllAsync()
    {
        if (QosBusy) return;
        QosBusy = true;
        try
        {
            QosStatus = "Применяю приоритет и ограничение…";
            var (okPrio, msgPrio) = await _qos.ApplyPriorityAsync();
            string msgThr = "ограничение фона выключено";
            var okThr = true;
            if (QosThrottleEnabled)
            {
                var (ok, m) = await _qos.ApplyThrottleAsync(QosThrottleMbps);
                okThr = ok;
                msgThr = m;
            }

            if (QosReduceDesync && State == DpiState.Running)
            {
                LogAdd($"[{DateTime.Now:HH:mm:ss}] QoS: снижаю агрессивность обхода — переключаюсь на «{DpiService.BuiltinAllInOneStrategyName}».");
            }

            QosStatus = (okPrio && okThr ? "✔ " : "✖ ") + msgPrio + " " + msgThr;
            QosRules = await _qos.ListAsync();
            LogAdd($"[{DateTime.Now:HH:mm:ss}] QoS: {QosStatus}");
        }
        catch (Exception ex)
        {
            QosStatus = "Ошибка: " + ex.Message;
            LogAdd($"[ERR] QoS: {ex.Message}");
        }
        finally { QosBusy = false; }
    }

    // ====== Умный подбор: баллы, золотой профиль, failover ======
    private readonly HealthWatchdog _watchdog = new();
    private string? _pendingGolden;
    private DateTime _lastWatchdogAt = DateTime.MinValue;
    private string _currentScoreText = "";
    public string CurrentScoreText { get => _currentScoreText; set { _currentScoreText = value; OnPropertyChanged(); } }

    private string _goldenText = "Золотой профиль не сохранён.";
    public string GoldenText { get => _goldenText; set { _goldenText = value; OnPropertyChanged(); } }

    private bool _autoFailover;
    public bool AutoFailover
    {
        get => _autoFailover;
        set { _autoFailover = value; OnPropertyChanged(); SaveSettings(); }
    }

    private int _lastBestScore;
    public int LastBestScore { get => _lastBestScore; set { _lastBestScore = value; OnPropertyChanged(); } }

    public void RefreshGoldenText()
    {
        var g = GoldenProfile.Load();
        GoldenText = g == null
            ? "Золотой профиль не сохранён."
            : $"Золотой профиль: «{g.Strategy}» ({g.Score}/100), провайдер {g.Provider}, сохранён {g.Saved:dd.MM.yyyy HH:mm}";
    }

    public void SaveGolden()
    {
        if (string.IsNullOrEmpty(SelectedStrategy)) return;
        var profile = new GoldenProfile
        {
            Provider = ProviderHistory.ProviderKey(),
            Strategy = SelectedStrategy,
            Score = LastBestScore,
            Saved = DateTime.Now,
        };
        GoldenProfile.Save(profile);
        RefreshGoldenText();
        LogAdd($"[{DateTime.Now:HH:mm:ss}] Золотой профиль сохранён: «{SelectedStrategy}» ({profile.Score}/100).");
        ToolsStatus = "Золотой профиль сохранён: " + SelectedStrategy;
    }

    public void ClearGolden()
    {
        GoldenProfile.Clear();
        RefreshGoldenText();
    }

    /// <summary>Тихая проверка качества текущей стратегии и переключение при деградации.</summary>
    private async void WatchdogTick()
    {
        if (State != DpiState.Running || !AutoFailover) return;
        if ((DateTime.Now - _lastWatchdogAt).TotalSeconds < 45) return;
        _lastWatchdogAt = DateTime.Now;

        try
        {
            var (ok, ms, _) = await TlsProbe.HandshakeAsync("www.youtube.com", 443, 4000);
            var (degraded, errorRate, avg) = _watchdog.AddSample(ok, ms);

            if (!ok)
                LogAdd($"[{DateTime.Now:HH:mm:ss}] Сторож: проба не прошла (ошибок {errorRate:P0}).");
            else if (avg > 0)
                CurrentScoreText = $"проверка: {ms} мс, средняя {avg} мс";

            if (degraded)
            {
                var candidate = NextStrategyCandidate();
                if (candidate != null && candidate != SelectedStrategy)
                {
                    LogAdd($"[{DateTime.Now:HH:mm:ss}] Сторож: деградация ({errorRate:P0} ошибок) — переключаю на «{candidate}».");
                    App.Tray?.Notify("Nokron DPI", $"Стратегия стала нестабильной — переключаю на «{candidate}».", warning: true);
                    var started = await _svc.StartAsync(candidate);
                    if (started)
                    {
                        SelectedStrategy = candidate;
                        RecordHistory(candidate, true, "автопереключение");
                    }
                    _watchdog.Reset();
                }
            }
        }
        catch { }
    }

    // ====== VPN ======
    private bool _vpnActive;
    public bool VpnActive { get => _vpnActive; set { _vpnActive = value; OnPropertyChanged(); } }

    private string _vpnText = string.Empty;
    public string VpnText { get => _vpnText; set { _vpnText = value; OnPropertyChanged(); } }

    private bool _testThroughVpn;
    public bool TestThroughVpn
    {
        get => _testThroughVpn;
        set { _testThroughVpn = value; OnPropertyChanged(); SaveSettings(); }
    }

    private void RefreshVpnState()
    {
        var vpns = VpnDetector.ActiveVpns();
        VpnActive = vpns.Count > 0;
        VpnText = VpnActive
            ? "Активен VPN: " + string.Join(", ", vpns) +
              ". Пока он включён, весь трафик идёт через туннель — nokron на него не влияет, " +
              "и подбор стратегий покажет ложный результат «всё работает»."
            : string.Empty;
    }

    public bool CanTestGame => !IsGameTesting && !IsAutoSelecting && SelectedGame != null;

    private bool _autoLaunchGame = true;
    public bool AutoLaunchGame
    {
        get => _autoLaunchGame;
        set { _autoLaunchGame = value; OnPropertyChanged(); }
    }

    private bool _switchingStrategy;

    private bool _gamesBusy;
    public bool GamesBusy
    {
        get => _gamesBusy;
        set { _gamesBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(GamesEnabled)); }
    }
    public bool GamesEnabled => !GamesBusy;

    private string _gamesResults = "";
    public string GamesResults { get => _gamesResults; set { _gamesResults = value; OnPropertyChanged(); } }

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
        set { _selectedGame = value; OnPropertyChanged(); OnPropertyChanged(nameof(CanTestGame)); OnPropertyChanged(nameof(SelectedGameHint)); OnPropertyChanged(nameof(SelectedGameTitle)); }
    }

    /// <summary>Имя выбранной игры — показывается отдельной строкой, чтобы выбор был виден всегда.</summary>
    public string SelectedGameTitle => _selectedGame == null ? "Игра не выбрана" : _selectedGame.Name;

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

        // карта exe обновилась: перезапускаем наблюдение и цепляем уже запущенные игры
        if (_autoGameWatch)
        {
            try
            {
                _gameWatcher?.Prepare(Games);
                _gameWatcher?.AttachRunningGames();
            }
            catch { }
        }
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
    /// Подбор под игру: по очереди поднимает каждую стратегию и проверяет три вещи —
    /// игру (живые серверы процесса, иначе UDP через STUN + Steam), YouTube и Discord.
    /// Результат — матрица, из которой видно, что именно работает у каждой стратегии.
    /// </summary>
    /// <summary>
    /// «Подобрать под игру»: та же проверка, что и в оптимизации — ищем профиль,
    /// при котором серверы игры реально отвечают. Кнопка нужна для привычного сценария.
    /// </summary>
    public async Task PickForGameAsync()
    {
        if (IsGameTesting) return;
        if (SelectedGame == null)
        {
            GamesStatus = "Сначала выберите игру из списка.";
            return;
        }

        RefreshVpnState();
        if (VpnActive && !TestThroughVpn)
        {
            GamesStatus = "Обнаружен VPN: замеры бессмысленны, трафик идёт через туннель. Отключите VPN и повторите.";
            return;
        }

        IsGameTesting = true;
        GameMatrix.Clear();
        GameResults.Clear();
        GameSummary = string.Empty;
        try
        {
            await OptimizeGameAsync();
        }
        finally { IsGameTesting = false; }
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
            // BeginInvoke, а не Invoke: фоновый поток не должен ждать отрисовки журнала,
            // иначе десятки параллельных замеров выстраиваются в очередь на UI-потоке.
            try { app.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() => AppendLog(line))); }
            catch { }
        }
    }

    // Пачка накопленных строк: одна операция изменения вместо N событий CollectionChanged
    // (из-за частых Add WPF-генератор контейнеров терял согласованность и падал).
    private readonly System.Collections.Generic.List<string> _logBatch = new();
    private bool _logFlushQueued;

    private void AppendLog(string line)
    {
        if (_logFlushQueued)
        {
            _logBatch.Add(line);
            return;
        }

        _logBatch.Add(line);
        _logFlushQueued = true;
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(
            System.Windows.Threading.DispatcherPriority.Background, new Action(FlushLog));
    }

    private void FlushLog()
    {
        _logFlushQueued = false;
        if (_logBatch.Count == 0) return;
        try
        {
            var first = _logBatch[0];
            _logBatch.RemoveAt(0);

            Log.Add(first);
            if (_logBatch.Count > 0)
            {
                var rest = _logBatch.ToArray();
                _logBatch.Clear();
                foreach (var l in rest) Log.Add(l);
            }

            const int cap = 800;
            var over = Log.Count - cap;
            if (over > 0)
            {
                // Удаляем сразу пачкой — одним Reset вместо over отдельных RemoveAt
                var keep = new System.Collections.Generic.List<string>(cap);
                for (var i = over; i < Log.Count; i++) keep.Add(Log[i]);
                Log.Clear();
                foreach (var l in keep) Log.Add(l);
            }
        }
        catch
        {
            _logBatch.Clear();
        }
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
        if (!string.IsNullOrEmpty(_pendingGolden) && Strategies.Any(s => s.FileName == _pendingGolden))
        {
            SelectedStrategy = _pendingGolden!;
            LogAdd($"[{DateTime.Now:HH:mm:ss}] Применяю золотой профиль: «{_pendingGolden}».");
            _pendingGolden = null;
        }
        else if (!string.IsNullOrEmpty(keep) && Strategies.Any(s => s.FileName == keep))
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
        if (State == DpiState.Running || State == DpiState.Starting)
        {
            _userStopping = true;
            try { await _svc.StopAsync(); }
            finally
            {
                _userStopping = false;
                if (RunPostScript && !string.IsNullOrWhiteSpace(PostScript))
                {
                    var (ok, info) = await ScriptHooks.RunAsync(PostScript);
                    LogAdd($"[{DateTime.Now:HH:mm:ss}] Скрипт после остановки: {(ok ? "ок" : "ошибка")} ({info})");
                }
            }
            return;
        }
        else if (!string.IsNullOrEmpty(SelectedStrategy))
        {
            if (RunPreScript && !string.IsNullOrWhiteSpace(PreScript))
            {
                var (ok, info) = await ScriptHooks.RunAsync(PreScript);
                LogAdd($"[{DateTime.Now:HH:mm:ss}] Скрипт перед запуском: {(ok ? "ок" : "ошибка")} ({info})");
            }
            await _svc.StartAsync(SelectedStrategy);
        }
    }

    public async Task SelectStrategyAsync(string name)
    {
        SelectedStrategy = name;
        if (State == DpiState.Running)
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
        UpdateStatus = msg;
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
