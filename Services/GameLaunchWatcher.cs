using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Management;
using System.Threading;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>
/// Следит за запуском игр через WMI (Win32_ProcessStartTrace). Когда стартует
/// процесс из установленных игр, ловим его PID и снимаем UDP-порты — но не сразу,
/// а с повторами: сокеты открываются через несколько секунд после старта.
/// </summary>
public class GameLaunchWatcher : IDisposable
{
    private ManagementEventWatcher? _watcher;
    private readonly Dictionary<string, GameEntry> _exeMap = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Уже обработанные сессии: (PID, время старта) — защита от повторных срабатываний.</summary>
    private readonly HashSet<(int Pid, DateTime Start)> _handled = new();

    public Action<string> Log { get; set; } = _ => { };

    /// <summary>Событие: игра запустилась (имя игры, PID).</summary>
    public event Action<GameEntry, int>? GameStarted;

    /// <summary>Событие: у игры появились UDP-порты.</summary>
    public event Action<GameEntry, List<int>>? PortsCaptured;

    public bool IsRunning => _watcher != null;

    /// <summary>Кэширует exe-имена установленных игр, чтобы узнавать их в потоке стартов процессов.</summary>
    public void Prepare(IEnumerable<GameEntry> games)
    {
        _exeMap.Clear();
        foreach (var game in games)
        {
            foreach (var exe in FindExeNames(game))
            {
                if (!_exeMap.ContainsKey(exe)) _exeMap[exe] = game;
            }
        }
        Log($"[{DateTime.Now:HH:mm:ss}] Наблюдение за играми: известно {_exeMap.Count} исполняемых файлов.");
    }

    private static IEnumerable<string> FindExeNames(GameEntry game)
    {
        var names = new List<string>();
        if (string.IsNullOrWhiteSpace(game.InstallDir) || !System.IO.Directory.Exists(game.InstallDir))
            return names;
        try
        {
            // корень и типичные подпапки с бинарником игры
            var dirs = new List<string> { game.InstallDir };
            foreach (var sub in new[] { "bin", "Bin", "binaries", "Binaries", "x64", "game", "Game", "Game/Binaries/Win64" })
            {
                var d = System.IO.Path.Combine(game.InstallDir, sub.Replace('/', System.IO.Path.DirectorySeparatorChar));
                if (System.IO.Directory.Exists(d)) dirs.Add(d);
            }

            foreach (var dir in dirs)
            {
                foreach (var exe in System.IO.Directory.EnumerateFiles(dir, "*.exe", System.IO.SearchOption.TopDirectoryOnly))
                {
                    var n = System.IO.Path.GetFileNameWithoutExtension(exe);
                    if (n.Contains("unins", StringComparison.OrdinalIgnoreCase)) continue;
                    if (n.Contains("crash", StringComparison.OrdinalIgnoreCase)) continue;
                    names.Add(n);
                }
            }
        }
        catch { }
        return names.Distinct(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Если игра УЖЕ запущена до открытия Nokron, WMI-события не будет.
    /// Проходим по запущенным процессам и сразу снимаем порты.
    /// </summary>
    public void AttachRunningGames()
    {
        try
        {
            var all = Process.GetProcesses();
            foreach (var proc in all)
            {
                try
                {
                    var exe = proc.ProcessName;
                    if (!_exeMap.TryGetValue(exe, out var game)) continue;

                    var ports = UdpPortCapture.GetUdpPortsByPid(proc.Id);
                    Log($"[{DateTime.Now:HH:mm:ss}] Игра уже запущена: {game.Name} (PID {proc.Id}), портов {ports.Count}.");
                    GameStarted?.Invoke(game, proc.Id);
                    if (ports.Count > 0) PortsCaptured?.Invoke(game, ports);
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch (Exception ex) { Log($"[ERR] AttachRunningGames: {ex.Message}"); }
    }

    public void Start()
    {
        if (_watcher != null) return;
        try
        {
            var query = new WqlEventQuery("SELECT * FROM Win32_ProcessStartTrace");
            _watcher = new ManagementEventWatcher(query);
            _watcher.EventArrived += OnProcessStarted;
            _watcher.Start();
            Log($"[{DateTime.Now:HH:mm:ss}] WMI-наблюдение за запуском игр включено.");
            Task.Run(AttachRunningGames);
        }
        catch (Exception ex)
        {
            _watcher = null;
            Log($"[ERR] WMI-наблюдение недоступно: {ex.Message}");
        }
    }

    private void OnProcessStarted(object sender, EventArrivedEventArgs e)
    {
        try
        {
            var name = e.NewEvent.Properties["ProcessName"]?.Value as string;
            var pidRaw = e.NewEvent.Properties["ProcessID"]?.Value;
            if (string.IsNullOrWhiteSpace(name) || pidRaw == null) return;

            var pid = Convert.ToInt32(pidRaw);
            var exe = System.IO.Path.GetFileNameWithoutExtension(name);

            // steam.exe и его помощники — лаунчеры, а не игры
            if (exe.Equals("steam", StringComparison.OrdinalIgnoreCase) ||
                exe.StartsWith("steamwebhelper", StringComparison.OrdinalIgnoreCase) ||
                exe.StartsWith("steamerrorreporter", StringComparison.OrdinalIgnoreCase))
                return;

            if (!_exeMap.TryGetValue(exe, out var game)) return;

            // один и тот же процесс не обрабатываем повторно
            var key = (pid, ProcessStartTime(pid));
            if (!_handled.Add(key))
            {
                Log($"[{DateTime.Now:HH:mm:ss}] {game.Name} (PID {pid}) уже обработан, пропускаю.");
                return;
            }

            Log($"[{DateTime.Now:HH:mm:ss}] Запуск игры: {game.Name} (PID {pid}).");
            GameStarted?.Invoke(game, pid);

            // порты открываются не сразу: несколько попыток с паузой
            _ = Task.Run(async () =>
            {
                for (int attempt = 0; attempt < 12; attempt++)
                {
                    await Task.Delay(1500);
                    try
                    {
                        using var proc = Process.GetProcessById(pid);
                        if (proc.HasExited) return;
                    }
                    catch { return; }

                    var ports = UdpPortCapture.GetUdpPortsByPid(pid);
                    if (ports.Count > 0)
                    {
                        Log($"[{DateTime.Now:HH:mm:ss}] {game.Name}: захвачено портов {ports.Count} ({string.Join(",", ports.Take(6))}).");
                        PortsCaptured?.Invoke(game, ports);
                        return;
                    }
                }
                Log($"[{DateTime.Now:HH:mm:ss}] {game.Name}: UDP-портов не появилось за 18 секунд.");
            });
        }
        catch (Exception ex) { Log($"[ERR] WMI-событие: {ex.Message}"); }
    }

    private static DateTime ProcessStartTime(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.StartTime; }
        catch { return DateTime.MinValue; }
    }

    public void Stop()
    {
        try
        {
            if (_watcher != null)
            {
                _watcher.EventArrived -= OnProcessStarted;
                _watcher.Stop();
                _watcher.Dispose();
            }
        }
        catch { }
        finally { _watcher = null; }
    }

    public void Dispose() => Stop();
}
