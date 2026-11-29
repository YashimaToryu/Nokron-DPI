using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ZapretGUI.Services;

public enum ZapretState { Stopped, Starting, Running, Error }

public enum GameFilterMode { Disabled = 0, TcpAndUdp = 1, Tcp = 2, Udp = 3 }

public class BuiltinStrategy
{
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
}

public class ZapretService
{
    private Process? _proc;
    public Action<string> Log { get; set; } = s => { };
    public ZapretState State { get; private set; } = ZapretState.Stopped;
    public event Action<ZapretState>? StateChanged;
    public string SelectedStrategy { get; set; } = string.Empty;

    // ---- Режимы фильтрации (аналог пунктов меню оригинального GUI) ----
    public GameFilterMode GameFilterMode { get; set; } = GameFilterMode.Disabled;
    public bool GameFilterEnabled => GameFilterMode != GameFilterMode.Disabled;
    public string GameFilterTcpRange { get; set; } = "1024-65535";
    public string GameFilterUdpRange { get; set; } = "1024-65535";
    public bool IpsetFilter { get; set; } = true;

    public static string BaseDir => AppPaths.Root;   // папка с winws/стратегиями/списками
    public string StrategiesDir => Path.Combine(BaseDir, "strategies");
    public string ListsDir => Path.Combine(BaseDir, "lists");
    public string BinDir => Path.Combine(BaseDir, "fakes");

    public const string BuiltinListsStrategyName = "general (lists и ipset)";
    public const string BuiltinGameStrategyName = "ИГРЫ (Steam/DS3, без ipset)";

    public IReadOnlyList<BuiltinStrategy> BuiltinStrategies => new List<BuiltinStrategy>
    {
        new BuiltinStrategy
        {
            Name = BuiltinListsStrategyName,
            Description = "Полная стратегия с hostlist/ipset из папки lists и поддержкой Game Filter — как general.bat в оригинальном Zapret GUI."
        },
        new BuiltinStrategy
        {
            Name = BuiltinGameStrategyName,
            Description = "Игровой профиль: все порты 1024-65535 (UDP fake, TCP split) БЕЗ ipset — для игр, чьи серверы не в списках (Steam, Dark Souls III, кооператив)."
        }
    };

    public bool IsBuiltin(string name) => BuiltinStrategies.Any(b => b.Name == name);

    /// <summary>Состояние может меняться из потока завершения процесса — уведомляем UI-поток.</summary>
    private void RaiseState(ZapretState state)
    {
        var handler = StateChanged;
        if (handler == null) return;
        var app = System.Windows.Application.Current;
        if (app != null && !app.Dispatcher.CheckAccess())
        {
            app.Dispatcher.BeginInvoke(new Action(() => handler(state)));
        }
        else
        {
            handler(state);
        }
    }

    /// <summary>Список стратегий: встроенные + пользовательские .bat.</summary>
    public List<string> ScanStrategies()
    {
        try
        {
            var list = BuiltinStrategies.Select(b => b.Name).ToList();
            if (Directory.Exists(StrategiesDir))
                list.AddRange(Directory.GetFiles(StrategiesDir, "*.bat")
                    .Select(Path.GetFileName).Where(f => f != null).Cast<string>()
                    .Where(f => !f.StartsWith("_", StringComparison.Ordinal)).OrderBy(f => f));
            return list;
        }
        catch (Exception ex) { Log($"[ERR] ScanStrategies: {ex.Message}"); return new List<string>(); }
    }

    public async Task<bool> StartAsync(string strategyName)
    {
        if (State == ZapretState.Running || State == ZapretState.Starting) return false;
        State = ZapretState.Starting; RaiseState(State);
        Log($"[{DateTime.Now:HH:mm:ss}] Запуск стратегии: {strategyName}");
        try
        {
            ProcessStartInfo psi;
            if (IsBuiltin(strategyName))
            {
                var missing = MissingDependencies();
                if (missing.Count > 0)
                {
                    Log($"[ERR] Не хватает файлов для встроенной стратегии: {string.Join(", ", missing)}");
                    State = ZapretState.Error; RaiseState(State);
                    return false;
                }
                psi = new ProcessStartInfo
                {
                    FileName = Path.Combine(BaseDir, "winws.exe"),
                    Arguments = strategyName == BuiltinGameStrategyName ? BuildGameStrategyArgs() : BuildListsStrategyArgs(),
                    WorkingDirectory = BaseDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
            }
            else
            {
                var strategyPath = Path.Combine(StrategiesDir, strategyName);
                if (!File.Exists(strategyPath))
                {
                    Log($"[ERR] Стратегия не найдена: {strategyPath}");
                    State = ZapretState.Error; RaiseState(State);
                    return false;
                }
                psi = new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c \"\"{strategyPath}\"\"",
                    WorkingDirectory = Path.GetDirectoryName(strategyPath) ?? StrategiesDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                // .bat-стратегии (в т.ч. из пака Flowseal) берут диапазоны Game Filter из переменных окружения,
                // "12" — служебный порт-заглушка, когда фильтр выключен.
                psi.Environment["GameFilterTCP"] =
                    GameFilterMode is GameFilterMode.TcpAndUdp or GameFilterMode.Tcp ? GameFilterTcpRange : "12";
                psi.Environment["GameFilterUDP"] =
                    GameFilterMode is GameFilterMode.TcpAndUdp or GameFilterMode.Udp ? GameFilterUdpRange : "12";
            }

            _proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log(e.Data!); };
            _proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log("[winws] " + e.Data); };
            _proc.Exited += (_, _) =>
            {
                if (State == ZapretState.Running || State == ZapretState.Starting)
                {
                    State = ZapretState.Stopped; RaiseState(State);
                    Log($"[{DateTime.Now:HH:mm:ss}] Процесс завершился.");
                }
            };
            if (!_proc.Start()) throw new Exception("Не удалось запустить процесс");
            _proc.BeginOutputReadLine();
            _proc.BeginErrorReadLine();
            await Task.Delay(1800);
            if (_proc.HasExited)
            {
                State = ZapretState.Error; RaiseState(State);
                Log($"[ERR] Процесс завершился сразу (код {_proc.ExitCode}). Частая причина — нет прав администратора.");
                return false;
            }
            State = ZapretState.Running; RaiseState(State);
            SelectedStrategy = strategyName;
            Log($"[{DateTime.Now:HH:mm:ss}] Подключено: {strategyName}");
            return true;
        }
        catch (Exception ex)
        {
            Log($"[ERR] StartAsync: {ex.Message}");
            State = ZapretState.Error; RaiseState(State);
            return false;
        }
    }

    /// <summary>
    /// Игровой профиль: обход для портов игры без привязки к ipset/hostlist.
    /// Нужен, когда серверы игры (Steam, Dark Souls III, кооператив) не входят в списки,
    /// и обычные профили их просто не трогают.
    /// </summary>
    public string BuildGameStrategyArgs()
    {
        var bin = BinDir.TrimEnd('\\') + "\\";
        var lists = ListsDir.TrimEnd('\\') + "\\";
        var sb = new StringBuilder();

        string hostEx = $"--hostlist-exclude=\"{lists}list-exclude.txt\" --hostlist-exclude=\"{lists}list-exclude-user.txt\"";
        string hostIn = $"--hostlist=\"{lists}list-general.txt\" --hostlist=\"{lists}list-general-user.txt\" {hostEx}";

        var tcpGame = string.IsNullOrWhiteSpace(GameFilterTcpRange) ? "1024-65535" : GameFilterTcpRange;
        var udpGame = string.IsNullOrWhiteSpace(GameFilterUdpRange) ? "1024-65535" : GameFilterUdpRange;

        sb.Append($"--wf-tcp=80,443,27015-27050,{tcpGame} --wf-udp=443,{udpGame} ");

        // веб — как обычно, по спискам
        sb.Append($"--filter-udp=443 {hostIn} --dpi-desync=fake --dpi-desync-repeats=6 " +
                  $"--dpi-desync-fake-quic=\"{bin}quic_initial_www_google_com.bin\" --new ");
        sb.Append($"--filter-tcp=80,443 {hostIn} --dpi-desync=fake,split2 --dpi-desync-split-pos=1 " +
                  "--dpi-desync-repeats=6 --new ");
        // Steam-сеть (TCP)
        sb.Append("--filter-tcp=27015-27050 --dpi-desync=split2 --dpi-desync-split-pos=1 " +
                  "--dpi-desync-any-protocol=1 --dpi-desync-cutoff=n4 --new ");
        // игры (UDP) — главный профиль для Dark Souls III / кооператива
        sb.Append($"--filter-udp={udpGame} --dpi-desync=fake --dpi-desync-repeats=10 --dpi-desync-any-protocol=1 " +
                  $"--dpi-desync-cutoff=n3 --dpi-desync-fake-unknown-udp=\"{bin}ACTIVE_GAME_UDP.bin\"");

        return sb.ToString();
    }

    /// <summary>Собирает аргументы winws для встроенной стратегии с учётом Game Filter и IPSet Filter.</summary>
    public string BuildListsStrategyArgs()
    {
        var bin = BinDir.TrimEnd('\\') + "\\";
        var lists = ListsDir.TrimEnd('\\') + "\\";
        var sb = new StringBuilder();

        string hostEx = $"--hostlist-exclude=\"{lists}list-exclude.txt\" --hostlist-exclude=\"{lists}list-exclude-user.txt\" " +
                        $"--ipset-exclude=\"{lists}ipset-exclude.txt\" --ipset-exclude=\"{lists}ipset-exclude-user.txt\"";
        string hostIn = $"--hostlist=\"{lists}list-general.txt\" --hostlist=\"{lists}list-general-user.txt\" {hostEx}";

        // wf-порты: базовые + диапазоны Game Filter
        var tcpWf = "80,443,2053,2083,2087,2096,8443";
        var udpWf = "443,19294-19344,50000-50100";
        if (GameFilterMode is GameFilterMode.TcpAndUdp or GameFilterMode.Tcp)
            tcpWf += "," + GameFilterTcpRange;
        if (GameFilterMode is GameFilterMode.TcpAndUdp or GameFilterMode.Udp)
            udpWf += "," + GameFilterUdpRange;
        sb.Append($"--wf-tcp={tcpWf} --wf-udp={udpWf} ");

        // UDP 443 по hostlist
        sb.Append($"--filter-udp=443 {hostIn} --dpi-desync=fake --dpi-desync-repeats=6 " +
                  $"--dpi-desync-fake-quic=\"{bin}quic_initial_www_google_com.bin\" --new ");
        // Discord/STUN UDP
        sb.Append("--filter-udp=19294-19344,50000-50100 --filter-l7=discord,stun --dpi-desync=fake " +
                  $"--dpi-desync-fake-discord=\"{bin}ACTIVE_DISCORD_UDP.bin\" --dpi-desync-fake-stun=\"{bin}ACTIVE_DISCORD_UDP.bin\" " +
                  "--dpi-desync-repeats=6 --new ");
        // Discord media
        sb.Append("--filter-tcp=2053,2083,2087,2096,8443 --hostlist-domains=discord.media --dpi-desync=multisplit " +
                  $"--dpi-desync-split-seqovl=681 --dpi-desync-split-pos=1 --dpi-desync-split-seqovl-pattern=\"{bin}tls_clienthello_www_google_com.bin\" --new ");
        // Google по list-google
        sb.Append($"--filter-tcp=443 --hostlist=\"{lists}list-google.txt\" --ip-id=zero --dpi-desync=multisplit " +
                  $"--dpi-desync-split-seqovl=681 --dpi-desync-split-pos=1 --dpi-desync-split-seqovl-pattern=\"{bin}tls_clienthello_www_google_com.bin\" --new ");
        // TCP 80/443 общий список
        sb.Append($"--filter-tcp=80,443 {hostIn} --dpi-desync=multisplit " +
                  $"--dpi-desync-split-seqovl=568 --dpi-desync-split-pos=1 --dpi-desync-split-seqovl-pattern=\"{bin}tls_clienthello_4pda_to.bin\" --new ");

        // Профили по ipset (IPSet Filter)
        if (IpsetFilter)
        {
            string ipsetIn = $"--ipset=\"{lists}ipset-all.txt\" {hostEx}";
            sb.Append($"--filter-udp=443 {ipsetIn} --dpi-desync=fake --dpi-desync-repeats=6 " +
                      $"--dpi-desync-fake-quic=\"{bin}quic_initial_www_google_com.bin\" --new ");
            sb.Append($"--filter-tcp=80,443,8443 {ipsetIn} --dpi-desync=multisplit " +
                      $"--dpi-desync-split-seqovl=568 --dpi-desync-split-pos=1 --dpi-desync-split-seqovl-pattern=\"{bin}tls_clienthello_4pda_to.bin\" --new ");
        }

        // Профили Game Filter
        if (GameFilterEnabled)
        {
            string ipsetIn = IpsetFilter
                ? $"--ipset=\"{lists}ipset-all.txt\" --ipset-exclude=\"{lists}ipset-exclude.txt\" --ipset-exclude=\"{lists}ipset-exclude-user.txt\" "
                : string.Empty;
            if (GameFilterMode is GameFilterMode.TcpAndUdp or GameFilterMode.Tcp)
            {
                sb.Append($"--filter-tcp={GameFilterTcpRange} {ipsetIn}--dpi-desync=multisplit --dpi-desync-any-protocol=1 " +
                          $"--dpi-desync-cutoff=n3 --dpi-desync-split-seqovl=568 --dpi-desync-split-pos=1 " +
                          $"--dpi-desync-split-seqovl-pattern=\"{bin}tls_clienthello_4pda_to.bin\" --new ");
            }
            if (GameFilterMode is GameFilterMode.TcpAndUdp or GameFilterMode.Udp)
            {
                sb.Append($"--filter-udp={GameFilterUdpRange} {ipsetIn}--dpi-desync=fake --dpi-desync-repeats=12 " +
                          $"--dpi-desync-any-protocol=1 --dpi-desync-fake-unknown-udp=\"{bin}ACTIVE_GAME_UDP.bin\" --dpi-desync-cutoff=n2 --new ");
            }
        }

        var args = sb.ToString().TrimEnd();
        if (args.EndsWith("--new", StringComparison.Ordinal))
            args = args.Substring(0, args.Length - 5).TrimEnd();
        return args;
    }

    public List<string> MissingDependencies()
    {
        var need = new List<string>();
        void Check(string path, string label) { if (!File.Exists(path)) need.Add(label); }
        Check(Path.Combine(BaseDir, "winws.exe"), "winws.exe");
        Check(Path.Combine(BaseDir, "cygwin1.dll"), "cygwin1.dll");
        Check(Path.Combine(BinDir, "quic_initial_www_google_com.bin"), "fakes\\quic_initial_www_google_com.bin");
        Check(Path.Combine(BinDir, "ACTIVE_DISCORD_UDP.bin"), "fakes\\ACTIVE_DISCORD_UDP.bin");
        Check(Path.Combine(BinDir, "ACTIVE_GAME_UDP.bin"), "fakes\\ACTIVE_GAME_UDP.bin");
        Check(Path.Combine(BinDir, "tls_clienthello_4pda_to.bin"), "fakes\\tls_clienthello_4pda_to.bin");
        Check(Path.Combine(BinDir, "tls_clienthello_www_google_com.bin"), "fakes\\tls_clienthello_www_google_com.bin");
        Check(Path.Combine(ListsDir, "list-general.txt"), "lists\\list-general.txt");
        Check(Path.Combine(ListsDir, "list-exclude.txt"), "lists\\list-exclude.txt");
        Check(Path.Combine(ListsDir, "list-google.txt"), "lists\\list-google.txt");
        if (IpsetFilter) Check(Path.Combine(ListsDir, "ipset-all.txt"), "lists\\ipset-all.txt");
        return need;
    }

    public Task StopAsync()
    {
        Log($"[{DateTime.Now:HH:mm:ss}] Остановка...");
        try
        {
            if (_proc != null && !_proc.HasExited)
            {
                try { _proc.Kill(entireProcessTree: true); } catch { }
            }
            foreach (var name in new[] { "winws", "WinDivert" })
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try
                    {
                        // гасим только СВОИ процессы: winws/WinDivert из папки этого приложения.
                        // Чужие сборки zapret (например C:\zapret) не трогаем.
                        var path = p.MainModule?.FileName ?? string.Empty;
                        if (string.IsNullOrEmpty(path) ||
                            !path.StartsWith(BaseDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                            continue;
                        p.Kill();
                        p.WaitForExit(2000);
                    }
                    catch { }
                }
            }
        }
        catch (Exception ex) { Log($"[ERR] StopAsync: {ex.Message}"); }
        finally
        {
            _proc = null;
            State = ZapretState.Stopped; RaiseState(State);
            Log($"[{DateTime.Now:HH:mm:ss}] Остановлено.");
        }
        return Task.CompletedTask;
    }
}
