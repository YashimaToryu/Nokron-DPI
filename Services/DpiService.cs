using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Nokron.Services;

public enum DpiState { Stopped, Starting, Running, Error }

public enum GameFilterMode { Disabled = 0, TcpAndUdp = 1, Tcp = 2, Udp = 3 }

public class BuiltinStrategy
{
    public string Name { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
}

public class DpiService
{
    private Process? _proc;
    private bool _intentionalStop;
    public Action<string> Log { get; set; } = s => { };
    public DpiState State { get; private set; } = DpiState.Stopped;
    public event Action<DpiState>? StateChanged;
    public string SelectedStrategy { get; set; } = string.Empty;

    /// <summary>Причина последнего неудачного запуска (для журнала и подбора).</summary>
    public string LastError { get; private set; } = string.Empty;

    // ---- Режимы фильтрации (аналог пунктов меню интерфейса) ----
    public GameFilterMode GameFilterMode { get; set; } = GameFilterMode.Disabled;
    public bool GameFilterEnabled => GameFilterMode != GameFilterMode.Disabled;
    public string GameFilterTcpRange { get; set; } = "1024-65535";
    public string GameFilterUdpRange { get; set; } = "1024-65535";
    public bool IpsetFilter { get; set; } = true;

    /// <summary>Домен-донор для подмены SNI в фейковом TLS-пакете.</summary>
    public string FakeSniDonor { get; set; } = "www.google.com";

    public static string BaseDir => AppPaths.Root;   // папка с winws/стратегиями/списками
    public string StrategiesDir => Path.Combine(BaseDir, "strategies");
    public string ListsDir => Path.Combine(BaseDir, "lists");
    public string BinDir => Path.Combine(BaseDir, "fakes");

    public const string BuiltinListsStrategyName = "general (lists и ipset)";
    public const string BuiltinGameStrategyName = "ИГРЫ (Steam/DS3, без ipset)";
    public const string BuiltinDs3StrategyName = "DARK SOULS (порт 50050)";
    public const string BuiltinEosStrategyName = "EPIC / Space Marine 2 (EOS)";
    public const string BuiltinAllInOneStrategyName = "EPIC + YouTube + Discord";
    public const string BuiltinSniStrategyName = "МАСКИРОВКА SNI (донор)";
    public const string BuiltinSafeStrategyName = "БЕЗОПАСНЫЙ РЕЖИМ (античиты)";
    public const string BuiltinDynamicStrategyName = "ИГРА (динамические порты)";
    /// <summary>Служебный профиль только для подбора TTL: один fake на TLS.</summary>
    public const string BuiltinPlayStrategyName = "ПРОБА TTL";
    public const string BuiltinYouTubeStrategyName = "YOUTUBE / GOOGLE";
    public const string BuiltinDiscordStrategyName = "DISCORD (голос и сайт)";
    public const string BuiltinTwitchStrategyName = "TWITCH";
    public const string BuiltinNetflixStrategyName = "NETFLIX";
    public const string BuiltinCascadeStrategyName = "КАСКАД (YouTube + Discord + игры + сайты)";
    public const string BuiltinComboStrategyName = "КОМБО (игра + голос)";
    public const string BuiltinTikTokStrategyName = "TIKTOK (видео и стрим)";

    /// <summary>Подобранный TTL для фейковых пакетов (0 — не задавать).</summary>
    public int BestTtl { get; set; }

    /// <summary>MTU провайдера, используется для seqovl.</summary>
    public int MtuSize { get; set; } = 1500;

    /// <summary>Порты, захваченные у запущенной игры (заполняется перед стартом).</summary>
    public string DynamicUdpPorts { get; set; } = string.Empty;

    /// <summary>
    /// Автолист (приём из zapret2): домены, которые не открылись после нескольких повторов,
    /// сами попадают в список обхода. Нужен для сайтов, которых нет в готовых списках.
    /// </summary>
    public bool AutoHostlist { get; set; } = true;

    public IReadOnlyList<BuiltinStrategy> BuiltinStrategies => new List<BuiltinStrategy>
    {
        new BuiltinStrategy
        {
            Name = BuiltinPlayStrategyName,
            Description = "Служебный профиль для автоподбора TTL: одиночный fake на TLS без дробления."
        },
        new BuiltinStrategy
        {
            Name = BuiltinComboStrategyName,
            Description = "Собран из победителей по классам: игровой секции и голосовой секции. Ставится после подбора, когда лучшая для игры и лучшая для голоса стратегии — разные."
        },
        new BuiltinStrategy
        {
            Name = BuiltinCascadeStrategyName,
            Description = "Один профиль с разными правилами по типам трафика: Google/YouTube, голос Discord, игры, остальные сайты. Каждому классу — своя тактика."
        },
        new BuiltinStrategy
        {
            Name = BuiltinYouTubeStrategyName,
            Description = "YouTube и Google: дробление ClientHello с перекрытием, подходит против DPI, который рвёт рукопожатие."
        },
        new BuiltinStrategy
        {
            Name = BuiltinDiscordStrategyName,
            Description = "Discord: сайт и голос. Голосовые порты обрабатываются без агрессии, чтобы не заливать медиа фейками."
        },
        new BuiltinStrategy
        {
            Name = BuiltinTwitchStrategyName,
            Description = "Twitch: фейк TLS и дробление по TLS-рукопожатию, плюс QUIC."
        },
        new BuiltinStrategy
        {
            Name = BuiltinNetflixStrategyName,
            Description = "Netflix: агрессивнее обычного, помогает при проверке региона и блокировке по SNI."
        },
        new BuiltinStrategy
        {
            Name = BuiltinTikTokStrategyName,
            Description = "TikTok: лента, видео и прямые эфиры. Дробление TLS с перекрытием против блокировки по имени сайта плюс подмена QUIC-пакета, потому что видео идёт по UDP 443. Домены TikTok и их CDN обрабатываются отдельным списком."
        },
        new BuiltinStrategy
        {
            Name = BuiltinGameStrategyName,
            Description = "Игровой профиль без ipset: Steam и игровые серверы по портам, голос Discord не заливается фейками."
        },
        new BuiltinStrategy
        {
            Name = BuiltinEosStrategyName,
            Description = "Epic Online Services: логин, матчмейкинг и трафик Space Marine 2 по портам EOS, плюс сайты и Discord."
        },
        new BuiltinStrategy
        {
            Name = BuiltinAllInOneStrategyName,
            Description = "Epic Online Services (Space Marine 2) + Discord (голос и медиа) + YouTube/Google + Dark Souls в одном профиле. Порты не пересекаются, голос Discord не заливается фейками."
        },
        new BuiltinStrategy
        {
            Name = BuiltinDynamicStrategyName,
            Description = "Игра с эфемерными портами: Nokron сам снимает активные UDP-порты процесса и обрабатывает только их. После закрытия игры правило снимается."
        },
        new BuiltinStrategy
        {
            Name = BuiltinSafeStrategyName,
            Description = "Щадящий профиль для игр с агрессивными античитами: только TCP и лёгкий fake, без disorder, без сложного дробления и без изменения UDP-трафика. Минимальный риск для EAC/Vanguard/Ricochet."
        },
        new BuiltinStrategy
        {
            Name = BuiltinSniStrategyName,
            Description = "Подмена SNI в фейковом пакете: DPI видит обращение к разрешённому донору (Google, Яндекс, VK), а соединение идёт к нужному серверу. Донор подбирается автоматически."
        }
    };

    public bool IsBuiltin(string name) => BuiltinStrategies.Any(b => b.Name == name);
    /// <summary>
    /// Какие классы трафика профиль реально затрагивает. Нужно, чтобы не путать
    /// «движок запустился» с «трафик обработан»: запуск подтверждает только синтаксис.
    /// </summary>
    public string DescribeCoverage(string strategyName)
    {
        var parts = new List<string>();

        if (strategyName == BuiltinSniStrategyName)
        {
            parts.Add("TCP 443: сайты и YouTube (подмена SNI)");
            parts.Add("UDP 443: QUIC-фейк");
            parts.Add("игровой UDP: не обрабатывается");
        }
        else if (strategyName == BuiltinSafeStrategyName)
        {
            parts.Add("TCP 443 и 80: сайты, Discord, YouTube");
            parts.Add("UDP: не обрабатывается вообще (риск для античитов)");
        }
        else if (strategyName == BuiltinDynamicStrategyName)
        {
            parts.Add("UDP игры: " + (string.IsNullOrWhiteSpace(DynamicUdpPorts) ? "не захвачены" : DynamicUdpPorts));
            parts.Add("UDP 50000-50100: голос Discord");
            parts.Add("UDP 3478-3481: STUN/NAT");
            parts.Add("TCP 443: сайты, Discord, YouTube");
        }
        else if (strategyName == BuiltinEosStrategyName)
        {
            parts.Add("UDP: порты EOS (Space Marine 2 и др.)");
            parts.Add("TCP 443: сайты и Discord");
            parts.Add("голос Discord: по общему диапазону");
        }
        else if (strategyName == BuiltinAllInOneStrategyName)
        {
            parts.Add("UDP: EOS, Discord-голос, STUN, P2P");
            parts.Add("TCP 443: сайты, YouTube, Discord");
        }
        else if (strategyName == BuiltinTikTokStrategyName)
        {
            parts.Add("TCP 443: tiktok.com и CDN (дробление TLS)");
            parts.Add("UDP 443: видео и эфиры по QUIC");
            parts.Add("остальные сайты: не затрагиваются");
        }
        else
        {
            parts.Add("параметры заданы самим .bat-профилем");
        }

        return string.Join("; ", parts);
    }

    public IEnumerable<string> AllBuiltinNames() => BuiltinStrategies.Select(b => b.Name);

    /// <summary>Состояние может меняться из потока завершения процесса — уведомляем UI-поток.</summary>
    private void RaiseState(DpiState state)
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
        if (State == DpiState.Running || State == DpiState.Starting) return false;
        State = DpiState.Starting; RaiseState(State);
            _intentionalStop = false;
        Log($"[{DateTime.Now:HH:mm:ss}] Запуск стратегии: {strategyName}");
        try
        {
            ProcessStartInfo psi;
            if (IsBuiltin(strategyName))
            {
                var missing = MissingDependencies();
                if (missing.Count > 0)
                {
                    LastError = "нет файлов: " + string.Join(", ", missing);
                Log($"[ERR] Не хватает файлов для встроенной стратегии: {LastError}");
                    State = DpiState.Error; RaiseState(State);
                    return false;
                }
                psi = new ProcessStartInfo
                {
                    FileName = Path.Combine(BaseDir, "winws.exe"),
                    Arguments = strategyName == BuiltinGameStrategyName ? BuildGameStrategyArgs()
                              : strategyName == BuiltinDs3StrategyName ? BuildDs3StrategyArgs()
                              : strategyName == BuiltinEosStrategyName ? BuildEosStrategyArgs()
                              : strategyName == BuiltinAllInOneStrategyName ? BuildAllInOneStrategyArgs()
                              : strategyName == BuiltinSniStrategyName ? BuildSniStrategyArgs()
                              : strategyName == BuiltinSafeStrategyName ? BuildSafeStrategyArgs()
                              : strategyName == BuiltinDynamicStrategyName ? BuildDynamicGameArgs()
                              : strategyName == BuiltinPlayStrategyName ? BuildTtlProbeArgs()
                              : strategyName == BuiltinComboStrategyName ? BuildComboArgs()
                              : strategyName == BuiltinCascadeStrategyName ? BuildCascadeArgs()
                              : strategyName == BuiltinYouTubeStrategyName ? BuildYouTubeArgs()
                              : strategyName == BuiltinDiscordStrategyName ? BuildDiscordArgs()
                              : strategyName == BuiltinTwitchStrategyName ? BuildTwitchArgs()
                              : strategyName == BuiltinNetflixStrategyName ? BuildNetflixArgs()
                              : strategyName == BuiltinTikTokStrategyName ? BuildTikTokArgs()
                              : BuildListsStrategyArgs(),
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
                    LastError = "стратегия не найдена: " + Path.GetFileName(strategyPath);
                Log($"[ERR] {LastError}");
                    State = DpiState.Error; RaiseState(State);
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
            // winws при неверных аргументах печатает полную справку на сотни строк:
            // запоминаем только первые строки, остальное считаем.
            var errSamples = new List<string>();
            var errCount = 0;
            void Note(string? raw, bool fromError)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                var line = raw.Trim();
                if (fromError && (line.StartsWith("--") || line.StartsWith(";") || line.Contains("; apply dpi")))
                {
                    errCount++;
                    return;
                }
                if (errSamples.Count < 4) errSamples.Add(line);
                errCount++;
            }
            _proc.OutputDataReceived += (_, e) => Note(e.Data, false);
            _proc.ErrorDataReceived += (_, e) => Note(e.Data, true);
            _proc.Exited += (_, _) =>
            {
                if (State == DpiState.Running || State == DpiState.Starting)
                {
                    State = DpiState.Stopped; RaiseState(State);
                    if (_intentionalStop) Log($"[{DateTime.Now:HH:mm:ss}] Остановлено.");
                    else Log($"[{DateTime.Now:HH:mm:ss}] Движок завершился сам — переподключаюсь.");
                }
            };
            if (!_proc.Start()) throw new Exception("Не удалось запустить процесс");
            _proc.BeginOutputReadLine();
            _proc.BeginErrorReadLine();
            await Task.Delay(1800);
            if (_proc.HasExited)
            {
                State = DpiState.Error; RaiseState(State);
                return false;
            }
            State = DpiState.Running; RaiseState(State);
            SelectedStrategy = strategyName;
            Log($"[{DateTime.Now:HH:mm:ss}] Подключено: {strategyName}");
            return true;
        }
        catch (Exception ex)
        {
            LastError = "исключение: " + ex.Message;
            Log($"[ERR] StartAsync: {ex.Message}");
            State = DpiState.Error; RaiseState(State);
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

        sb.Append($"--wf-tcp=80,443,50050,27015-27050,{tcpGame} --wf-udp=443,50050,{udpGame} ");

        // веб — как обычно, по спискам
        sb.Append($"--filter-udp=443 {hostIn} --dpi-desync=fake --dpi-desync-repeats=6 " +
                  $"--dpi-desync-fake-quic=\"{bin}quic_initial_www_google_com.bin\" --new ");
        sb.Append($"--filter-tcp=80,443 {hostIn} --filter-l7=tls --dpi-desync-cutoff=d10 " +
                  "--dpi-desync=fake,multidisorder --dpi-desync-split-pos=1,midsld " +
                  "--dpi-desync-fooling=md5sig --dpi-desync-repeats=11 --new ");
        // сервер логина/матчмейкинга Bandai Namco (Dark Souls II/III) — TCP 50050
        sb.Append("--filter-tcp=50050 --dpi-desync=fake,split2 --dpi-desync-split-pos=1 " +
                  "--dpi-desync-fooling=badseq --dpi-desync-repeats=8 --new ");
        // Steam-сеть (TCP)
        sb.Append("--filter-tcp=27015-27050 --dpi-desync=split2 --dpi-desync-split-pos=1 " +
                  "--dpi-desync-any-protocol=1 --dpi-desync-cutoff=n4 --new ");
        // игры (UDP) — главный профиль для Dark Souls III / кооператива
        sb.Append($"--filter-udp={udpGame} --dpi-desync=fake --dpi-desync-repeats=10 --dpi-desync-any-protocol=1 " +
                  $"--dpi-desync-cutoff=n3 --dpi-desync-fake-unknown-udp=\"{bin}ACTIVE_GAME_UDP.bin\"");

        return sb.ToString();
    }

    /// <summary>
    /// Игровой профиль под захваченные порты: обрабатываем только реальные порты игры,
    /// остальной трафик не трогаем — меньше риска и меньше побочных эффектов.
    /// </summary>
    public string BuildDynamicGameArgs()
    {
        var bin = BinDir.TrimEnd('\\') + "\\";
        var lists = ListsDir.TrimEnd('\\') + "\\";
        var ports = string.IsNullOrWhiteSpace(DynamicUdpPorts) ? "1024-65535" : DynamicUdpPorts;
        var sb = new StringBuilder();

        string hostEx = $"--hostlist-exclude=\"{lists}list-exclude.txt\" --hostlist-exclude=\"{lists}list-exclude-user.txt\"";
        string hostIn = $"--hostlist=\"{lists}list-general.txt\" --hostlist=\"{lists}list-general-user.txt\" {hostEx}";

        if (string.IsNullOrWhiteSpace(ports))
            return string.Empty;   // портов нет: профиль не имеет смысла

        // голос Discord и STUN обрабатываем всегда, порты игры добавляем к ним
        var wf = ports;
        if (!wf.Contains("50000", StringComparison.Ordinal))
            wf += ",50000-50100,3478-3481";

        sb.Append($"--wf-udp={wf} --wf-tcp=80,443 ");

        // 1) голос Discord: узкий диапазон, только лёгкий fake, без агрессии
        sb.Append("--filter-udp=50000-50100 --filter-l7=discord,stun --dpi-desync=fake --dpi-desync-repeats=4 " +
                  $"--dpi-desync-fake-discord=\"{bin}ACTIVE_DISCORD_UDP.bin\" --new ");

        // 2) порты самой игры: обрабатываем их отдельно
        sb.Append($"--filter-udp={ports} --dpi-desync=fake --dpi-desync-repeats=5 " +
                  $"--dpi-desync-fake-unknown=\"{bin}ACTIVE_GAME_UDP.bin\" --new ");

        // 3) STUN (NAT, P2P)
        sb.Append("--filter-udp=3478-3481 --dpi-desync=fake --dpi-desync-repeats=3 " +
                  $"--dpi-desync-fake-unknown=\"{bin}stun.bin\" --new ");

        // 4) TCP: Discord, YouTube, сайты
        sb.Append($"--filter-tcp=443 {hostIn} --dpi-desync=fake,split2 --dpi-desync-split-pos=1 " +
                  "--dpi-desync-fake-tls-mod=rnd,sni=" + FakeSniDonor);

        return sb.ToString();
    }

    /// <summary>Какие тактики выбраны для классов трафика (заполняет подбор).</summary>
    public string ComboGameMode { get; set; } = "dynamic";   // dynamic | eos | allinone | cascade
    public string ComboVoiceMode { get; set; } = "narrow";   // narrow | wide | off

    /// <summary>
    /// Комбинированный профиль: собирается из тактики для игры и тактики для голоса.
    /// Это то, чего не может одна стратегия: у игры и голоса разные требования.
    /// </summary>
    public string BuildComboArgs()
    {
        var bin = BinDir.TrimEnd('\\') + "\\";
        var lists = ListsDir.TrimEnd('\\') + "\\";
        string hostIn = $"--hostlist=\"{lists}list-general.txt\" --hostlist=\"{lists}list-general-user.txt\"";
        var gamePorts = string.IsNullOrWhiteSpace(DynamicUdpPorts) ? "27015-27050,30000-30100" : DynamicUdpPorts;

        var wfUdp = "443,3478-3481";
        if (ComboVoiceMode == "narrow") wfUdp += ",50000-50100";
        else if (ComboVoiceMode == "wide") wfUdp += ",50000-50100,50101-50999";
        wfUdp += "," + gamePorts;

        var sb = new StringBuilder();
        sb.Append("--wf-tcp=80,443 --wf-udp=" + wfUdp + " ");

        // 1) голос
        if (ComboVoiceMode != "off")
        {
            var voicePorts = ComboVoiceMode == "wide" ? "50000-50999" : "50000-50100";
            sb.Append($"--filter-udp={voicePorts} --filter-l7=discord,stun --dpi-desync=fake --dpi-desync-repeats=4 " +
                      $"--dpi-desync-fake-discord=\"{bin}ACTIVE_DISCORD_UDP.bin\" --new ");
        }

        // 2) игра — секция зависит от победителя по классу «игра»
        switch (ComboGameMode)
        {
            case "eos":
                sb.Append($"--filter-udp={gamePorts} --dpi-desync=fake --dpi-desync-repeats=8 " +
                          $"--dpi-desync-fake-unknown=\"{bin}ACTIVE_GAME_UDP.bin\" --new ");
                break;
            case "allinone":
                sb.Append($"--filter-udp={gamePorts} --dpi-desync=fake --dpi-desync-repeats=6 " +
                          $"--dpi-desync-fake-unknown=\"{bin}ACTIVE_GAME_UDP.bin\" --new ");
                sb.Append("--filter-udp=3478-3481 --dpi-desync=fake --dpi-desync-repeats=3 " +
                          $"--dpi-desync-fake-unknown=\"{bin}stun.bin\" --new ");
                break;
            case "cascade":
                sb.Append($"--filter-udp={gamePorts} --dpi-desync=fake --dpi-desync-repeats=5 " +
                          $"--dpi-desync-fake-unknown=\"{bin}ACTIVE_GAME_UDP.bin\" --new ");
                sb.Append("--filter-udp=3478-3481 --dpi-desync=fake --dpi-desync-repeats=3 " +
                          $"--dpi-desync-fake-unknown=\"{bin}stun.bin\" --new ");
                break;
            default:
                sb.Append($"--filter-udp={gamePorts} --dpi-desync=fake --dpi-desync-repeats=5 " +
                          $"--dpi-desync-fake-unknown=\"{bin}ACTIVE_GAME_UDP.bin\" --new ");
                break;
        }

        // 3) остальной TLS
        sb.Append($"--filter-tcp=443 {hostIn} --dpi-desync=fake,split2 --dpi-desync-split-pos=1 " +
                  "--dpi-desync-repeats=6 --dpi-desync-fake-tls-mod=rnd,dupsid" + TtlArg());

        return sb.ToString();
    }

    /// <summary>
    /// Временный обход только для доменов Cloudflare WARP (регистрация и туннель).
    /// Нужен, когда API Cloudflare заблокирован: без него warp-cli не может
    /// зарегистрировать клиент. Обычный трафик не затрагивается.
    /// </summary>
    public async Task<bool> StartWarpBypassAsync()
    {
        try
        {
            var lists = ListsDir.TrimEnd('\\') + "\\";
            var warp = Path.Combine(ListsDir, "list-warp.txt");
            if (!File.Exists(warp)) return false;

            var args = "--wf-tcp=443 " +
                       $"--filter-tcp=443 --hostlist=\"{warp}\" " +
                       "--dpi-desync=fake,multisplit --dpi-desync-split-pos=1 " +
                       "--dpi-desync-split-seqovl=568 --dpi-desync-fooling=ts --dpi-desync-repeats=8";

            await StopAsync();
            State = DpiState.Starting; RaiseState(State);
            _intentionalStop = false;
            LastError = string.Empty;

            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(BaseDir, "winws.exe"),
                Arguments = args,
                WorkingDirectory = BaseDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };

            _proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            _proc.OutputDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data)) Log("[warp] " + e.Data.Trim());
            };
            _proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data)) Log("[warp] " + e.Data.Trim());
            };
            _proc.Exited += (_, _) =>
            {
                if (State == DpiState.Running || State == DpiState.Starting)
                {
                    State = DpiState.Stopped; RaiseState(State);
                    Log($"[{DateTime.Now:HH:mm:ss}] Процесс завершился.");
                }
            };

            if (!_proc.Start()) throw new Exception("не удалось запустить");
            _proc.BeginOutputReadLine();
            _proc.BeginErrorReadLine();
            await Task.Delay(1800);

            if (_proc.HasExited)
            {
                State = DpiState.Error; RaiseState(State);
                LastError = $"движок завершился сразу (код {_proc.ExitCode})";
                return false;
            }

            State = DpiState.Running; RaiseState(State);
            Log($"[{DateTime.Now:HH:mm:ss}] Обход для WARP запущен (только домены Cloudflare).");
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            State = DpiState.Error; RaiseState(State);
            return false;
        }
    }

    /// <summary>Только fake с выбранным TTL: используется при подборе TTL.</summary>
    public string BuildTtlProbeArgs()
    {
        var sb = new StringBuilder();
        sb.Append("--wf-tcp=443 ");
        sb.Append("--filter-tcp=443 --dpi-desync=fake --dpi-desync-repeats=4" + TtlArg() +
                  $" --dpi-desync-fake-tls-mod=rnd,sni={FakeSniDonor}");
        return sb.ToString();
    }

    private string TtlArg() => BestTtl > 0 ? $" --dpi-desync-ttl={BestTtl}" : string.Empty;

    /// <summary>
    /// Фильтр захвата WinDivert по содержимому пакета (приём из zapret2).
    /// Вместо коврового UDP-порта ловим только нужный тип трафика (QUIC Initial,
    /// STUN). Меньше пакетов идёт через драйвер — меньше нагрузка на процессор,
    /// и DPI-обход не цепляет посторонний UDP.
    /// </summary>
    private string WfRawPart(string fileName)
    {
        var path = Path.Combine(BaseDir, "windivert.filter", fileName);
        return File.Exists(path) ? $"--wf-raw-part=@\"{path.TrimEnd('\\')}\" " : string.Empty;
    }

    /// <summary>
    /// Автолист (приём из zapret2): домены, которые после нескольких повторов так и не
    /// открылись, сами попадают в список обхода. Спасает сайты, которых нет в готовых
    /// списках, не заставляя держать в захвате весь трафик.
    /// </summary>
    private string AutoHostlistArg()
    {
        if (!AutoHostlist) return string.Empty;
        try
        {
            Directory.CreateDirectory(AppPaths.UserData);
            var file = Path.Combine(AppPaths.UserData, "auto-hostlist.txt");
            if (!File.Exists(file)) File.WriteAllText(file, string.Empty);
            return $"--hostlist-auto=\"{file}\" --hostlist-auto-fail-threshold=3 " +
                   "--hostlist-auto-fail-time=60 --hostlist-auto-retrans-threshold=3 ";
        }
        catch { return string.Empty; }
    }

    private string SeqOvl() => Math.Clamp(MtuSize - 40 - 40, 200, 1400).ToString();

    /// <summary>YouTube/Google: перекрытие и дробление рукопожатия.</summary>
    public string BuildYouTubeArgs()
    {
        var lists = ListsDir.TrimEnd('\\') + "\\";
        var g = File.Exists(Path.Combine(ListsDir, "list-google.txt")) ? $"--hostlist=\"{lists}list-google.txt\" " : string.Empty;
        var sb = new StringBuilder();
        sb.Append("--wf-tcp=80,443 " + WfRawPart("windivert_part.quic_initial_ietf.txt") + AutoHostlistArg());
        // Приёмы из zapret2: режем по середине имени сайта и подделываем TCP-сумму,
        // плюс отсечение после 10 пакетов с данными — видео не грузит процессор.
        sb.Append($"--filter-tcp=443 {g}--filter-l7=tls --dpi-desync-cutoff=d10 " +
                  $"--dpi-desync=fake,multidisorder --dpi-desync-split-pos=1,midsld " +
                  $"--dpi-desync-fooling=md5sig --dpi-desync-repeats=11" + TtlArg() + " --new ");
        sb.Append($"--filter-udp=443 {g}--filter-l7=quic --dpi-desync=fake --dpi-desync-repeats=6 " +
                  $"--dpi-desync-fake-quic=\"{BinDir.TrimEnd('\\')}\\quic_initial_www_google_com.bin\"");
        return sb.ToString();
    }

    /// <summary>Discord: сайт через TLS, голос через узкий диапазон без агрессии.</summary>
    public string BuildDiscordArgs()
    {
        var bin = BinDir.TrimEnd('\\') + "\\";
        var lists = ListsDir.TrimEnd('\\') + "\\";
        string hostIn = $"--hostlist=\"{lists}list-general.txt\" --hostlist=\"{lists}list-general-user.txt\"";
        var sb = new StringBuilder();
        sb.Append("--wf-tcp=80,443 --wf-udp=443,50000-50100,3478-3481 ");
        sb.Append($"--filter-tcp=443 {hostIn} --filter-l7=tls --dpi-desync=fake,multisplit " +
                  "--dpi-desync-split-pos=1,midsld --dpi-desync-fooling=md5sig " +
                  "--dpi-desync-repeats=6 --dpi-desync-fake-tls-mod=rnd,dupsid --new ");
        sb.Append("--filter-udp=50000-50100 --filter-l7=discord,stun --dpi-desync=fake --dpi-desync-repeats=4 " +
                  $"--dpi-desync-fake-discord=\"{bin}ACTIVE_DISCORD_UDP.bin\" --new ");
        sb.Append("--filter-udp=3478-3481 --dpi-desync=fake --dpi-desync-repeats=3 " +
                  $"--dpi-desync-fake-unknown=\"{bin}stun.bin\"");
        return sb.ToString();
    }

    /// <summary>Twitch: TLS-фейк и дробление, плюс QUIC.</summary>
    public string BuildTwitchArgs()
    {
        var bin = BinDir.TrimEnd('\\') + "\\";
        var lists = ListsDir.TrimEnd('\\') + "\\";
        string hostIn = $"--hostlist=\"{lists}list-general.txt\" --hostlist=\"{lists}list-general-user.txt\"";
        var sb = new StringBuilder();
        sb.Append("--wf-tcp=80,443 " + WfRawPart("windivert_part.quic_initial_ietf.txt") + AutoHostlistArg());
        sb.Append($"--filter-tcp=443 {hostIn} --filter-l7=tls --dpi-desync-cutoff=d10 " +
                  "--dpi-desync=fake,multidisorder --dpi-desync-split-pos=1,midsld " +
                  "--dpi-desync-fooling=md5sig --dpi-desync-repeats=11" + TtlArg() +
                  $" --dpi-desync-fake-tls=\"{bin}tls_clienthello_steamstatic_com.bin\" --new ");
        sb.Append($"--filter-udp=443 --filter-l7=quic --dpi-desync=fake --dpi-desync-repeats=6 " +
                  $"--dpi-desync-fake-quic=\"{bin}quic_initial_steamstatic_com.bin\"");
        return sb.ToString();
    }

    /// <summary>Netflix: максимально агрессивно, потому что проверка региона жёсткая.</summary>
    public string BuildNetflixArgs()
    {
        var bin = BinDir.TrimEnd('\\') + "\\";
        var lists = ListsDir.TrimEnd('\\') + "\\";
        string hostIn = $"--hostlist=\"{lists}list-general.txt\" --hostlist=\"{lists}list-general-user.txt\"";
        var sb = new StringBuilder();
        sb.Append("--wf-tcp=80,443 " + WfRawPart("windivert_part.quic_initial_ietf.txt") + AutoHostlistArg());
        sb.Append($"--filter-tcp=443 {hostIn} --filter-l7=tls --dpi-desync-cutoff=d10 " +
                  $"--dpi-desync=fake,multidisorder --dpi-desync-split-pos=1,midsld " +
                  $"--dpi-desync-fooling=badseq,md5sig --dpi-desync-repeats=11" + TtlArg() +
                  $" --new ");
        sb.Append($"--filter-udp=443 --filter-l7=quic --dpi-desync=fake --dpi-desync-repeats=8 " +
                  $"--dpi-desync-fake-quic=\"{bin}quic_initial_rutube_ru.bin\"");
        return sb.ToString();
    }

    /// <summary>
    /// TikTok: жёсткая блокировка по имени сайта. Лента и профиль идут по TLS,
    /// видео и эфиры — по QUIC (UDP 443), поэтому нужны оба правила.
    /// Тактика взята из zapret2: режем ClientHello по середине имени сайта
    /// (midsld) и подделываем контрольную сумму TCP (md5sig) — DPI такой пакет
    /// принимает за свой и пропускает, а сервер собирает рукопожатие из частей.
    /// </summary>
    public string BuildTikTokArgs()
    {
        var bin = BinDir.TrimEnd('\\') + "\\";
        var lists = ListsDir.TrimEnd('\\') + "\\";
        // Свой список доменов TikTok; если его нет — общий, чтобы профиль не падал.
        var hostIn = File.Exists(Path.Combine(ListsDir, "list-tiktok.txt"))
            ? $"--hostlist=\"{lists}list-tiktok.txt\""
            : $"--hostlist=\"{lists}list-general.txt\" --hostlist=\"{lists}list-general-user.txt\"";

        var sb = new StringBuilder();
        sb.Append("--wf-tcp=80,443 " + WfRawPart("windivert_part.quic_initial_ietf.txt") + AutoHostlistArg());
        // 1) TLS: фейк + перестановка кусков ClientHello. Отсечение d10 (как --out-range=-d10
        //    в zapret2) — после десяти пакетов с данными движок больше не обрабатывает
        //    соединение, это заметно экономит процессор при просмотре видео.
        sb.Append($"--filter-tcp=443 {hostIn} --filter-l7=tls --dpi-desync-cutoff=d10 " +
                  $"--dpi-desync=fake,multidisorder --dpi-desync-split-pos=1,midsld " +
                  $"--dpi-desync-fooling=md5sig --dpi-desync-repeats=11" + TtlArg() + " --new ");
        // 2) HTTP на CDN: лёгкий фейк, чтобы не рвать загрузку служебных файлов.
        sb.Append($"--filter-tcp=80 {hostIn} --dpi-desync=fake,split2 --dpi-desync-split-pos=1 " +
                  "--dpi-desync-repeats=6 --new ");
        // 3) QUIC: видео и прямые эфиры. Фейковый QUIC-пакет помечает поток как разрешённый.
        sb.Append($"--filter-udp=443 {hostIn} --filter-l7=quic --dpi-desync=fake --dpi-desync-repeats=8 " +
                  $"--dpi-desync-fake-quic=\"{bin}quic_initial_www_google_com.bin\"");
        return sb.ToString();
    }

    /// <summary>
    /// Каскад: разные правила для разных классов трафика в одном запуске.
    /// Порядок важен — winws берёт первое подходящее правило.
    /// </summary>
    public string BuildCascadeArgs()
    {
        var bin = BinDir.TrimEnd('\\') + "\\";
        var lists = ListsDir.TrimEnd('\\') + "\\";
        var google = File.Exists(Path.Combine(ListsDir, "list-google.txt"))
            ? $"--hostlist=\"{lists}list-google.txt\" " : string.Empty;
        string hostIn = $"--hostlist=\"{lists}list-general.txt\" --hostlist=\"{lists}list-general-user.txt\"";

        var ports = string.IsNullOrWhiteSpace(DynamicUdpPorts) ? "27015-27050,30000-30100" : DynamicUdpPorts;

        var sb = new StringBuilder();
        sb.Append("--wf-tcp=80,443 --wf-udp=443,50000-50100,3478-3481," + ports + " ");

        // 1) Google / YouTube
        sb.Append($"--filter-tcp=443 {google}--filter-l7=tls --dpi-desync=fake,multisplit --dpi-desync-split-pos=1 " +
                  $"--dpi-desync-split-seqovl={SeqOvl()} --dpi-desync-repeats=8" + TtlArg() + " --new ");

        // 2) голос Discord и STUN
        sb.Append("--filter-udp=50000-50100 --filter-l7=discord,stun --dpi-desync=fake --dpi-desync-repeats=4 " +
                  $"--dpi-desync-fake-discord=\"{bin}ACTIVE_DISCORD_UDP.bin\" --new ");
        sb.Append("--filter-udp=3478-3481 --dpi-desync=fake --dpi-desync-repeats=3 " +
                  $"--dpi-desync-fake-unknown=\"{bin}stun.bin\" --new ");

        // 3) порты игры
        sb.Append($"--filter-udp={ports} --dpi-desync=fake --dpi-desync-repeats=5 " +
                  $"--dpi-desync-fake-unknown=\"{bin}ACTIVE_GAME_UDP.bin\" --new ");

        // 4) всё остальное по TLS
        sb.Append($"--filter-tcp=443 {hostIn} --dpi-desync=fake,split2 --dpi-desync-split-pos=1 " +
                  "--dpi-desync-repeats=6 --dpi-desync-fake-tls-mod=rnd,dupsid");

        return sb.ToString();
    }

    /// <summary>
    /// Безопасный профиль для античитов: не трогаем игровой UDP вообще, только TCP 443
    /// с минимальным вмешательством (fake + одиночный split). Никакого disorder и сложной
    /// фрагментации — античиты реагируют именно на них.
    /// </summary>
    public string BuildSafeStrategyArgs()
    {
        var bin = BinDir.TrimEnd('\\') + "\\";
        var lists = ListsDir.TrimEnd('\\') + "\\";
        var sb = new StringBuilder();

        string hostEx = $"--hostlist-exclude=\"{lists}list-exclude.txt\" --hostlist-exclude=\"{lists}list-exclude-user.txt\"";
        string hostIn = $"--hostlist=\"{lists}list-general.txt\" --hostlist=\"{lists}list-general-user.txt\" {hostEx}";

        sb.Append("--wf-tcp=80,443 ");
        sb.Append($"--filter-tcp=443 {hostIn} --dpi-desync=fake,split2 --dpi-desync-split-pos=1 " +
                  "--dpi-desync-repeats=4 " +
                  $"--dpi-desync-fake-tls-mod=rnd,sni={FakeSniDonor} --new ");
        sb.Append($"--filter-tcp=80 {hostIn} --dpi-desync=fake --dpi-desync-repeats=3 " +
                  $"--dpi-desync-fake-http=\"{bin}tls_clienthello_www_sferum_ru.bin\"");
        return sb.ToString();
    }

    /// <summary>
    /// Стратегия «Маскировка SNI»: фейковый TLS-пакет получает SNI разрешённого донора,
    /// настоящий ClientHello дробится, чтобы DPI не собрал его целиком.
    /// </summary>
    public string BuildSniStrategyArgs()
    {
        var bin = BinDir.TrimEnd('\\') + "\\";
        var lists = ListsDir.TrimEnd('\\') + "\\";
        var donor = string.IsNullOrWhiteSpace(FakeSniDonor) ? "www.google.com" : FakeSniDonor.Trim();
        var sb = new StringBuilder();

        string hostEx = $"--hostlist-exclude=\"{lists}list-exclude.txt\" --hostlist-exclude=\"{lists}list-exclude-user.txt\"";
        string hostIn = $"--hostlist=\"{lists}list-general.txt\" --hostlist=\"{lists}list-general-user.txt\" {hostEx}";
        var g = File.Exists(Path.Combine(ListsDir, "list-google.txt")) ? $"--hostlist=\"{lists}list-google.txt\" " : string.Empty;

        sb.Append("--wf-tcp=80,443 " + WfRawPart("windivert_part.quic_initial_ietf.txt") + AutoHostlistArg());

        // основной TLS: фейк с донором + дробление
        sb.Append($"--filter-tcp=443 {hostIn} {g}--dpi-desync=fake,multisplit --dpi-desync-split-pos=1 " +
                  "--dpi-desync-split-seqovl=568 --dpi-desync-fooling=ts --dpi-desync-repeats=8 " +
                  $"--dpi-desync-split-seqovl-pattern=\"{bin}tls_clienthello_4pda_to.bin\" " +
                  $"--dpi-desync-fake-tls-mod=rnd,dupsid,sni={donor} --new ");

        // обычный http
        sb.Append($"--filter-tcp=80 {hostIn} --dpi-desync=fake,split2 --dpi-desync-split-pos=1 " +
                  $"--dpi-desync-repeats=6 --dpi-desync-fake-http=\"{bin}tls_clienthello_www_sferum_ru.bin\" --new ");

        // QUIC
        sb.Append($"--filter-udp=443 {hostIn} --dpi-desync=fake --dpi-desync-repeats=8 " +
                  $"--dpi-desync-fake-quic=\"{bin}quic_initial_www_google_com.bin\"");

        return sb.ToString();
    }

    /// <summary>
    /// Всё в одном (щадящая версия): Epic Online Services (Space Marine 2) + Discord +
    /// YouTube/Google + Dark Souls. Отличие от первой версии: НЕТ захвата всего UDP
    /// 1024-65535 и НЕТ fake для голоса Discord — именно они рвали голос и YouTube.
    /// Диапазоны портов не пересекаются, каждый поток обрабатывается одним профилем.
    /// </summary>
    public string BuildAllInOneStrategyArgs()
    {
        var bin = BinDir.TrimEnd('\\') + "\\";
        var lists = ListsDir.TrimEnd('\\') + "\\";
        var sb = new StringBuilder();

        var eosList = Path.Combine(ListsDir, "list-epic.txt");
        var eosArg = File.Exists(eosList) ? $"--hostlist=\"{eosList}\" " : string.Empty;

        string hostEx = $"--hostlist-exclude=\"{lists}list-exclude.txt\" --hostlist-exclude=\"{lists}list-exclude-user.txt\"";
        string hostIn = $"--hostlist=\"{lists}list-general.txt\" --hostlist=\"{lists}list-general-user.txt\" {hostEx}";

        // только нужные порты: никакого catch-all по всему UDP
        sb.Append("--wf-tcp=80,443,2053,2083,2087,2096,8443,50050,27015-27050 " +
                  "--wf-udp=443,19294-19344,50000-50100,3478,4379,6250,12000-65000 ");

        // 1) Epic Online Services (Space Marine 2) — логин и матчмейкинг
        sb.Append($"--filter-tcp=443 {eosArg}--hostlist-exclude=\"{lists}list-exclude.txt\" " +
                  $"--hostlist-exclude=\"{lists}list-exclude-user.txt\" --dpi-desync=fake,multisplit " +
                  "--dpi-desync-split-seqovl=681 --dpi-desync-split-pos=1 --dpi-desync-fooling=ts " +
                  "--dpi-desync-repeats=8 " +
                  $"--dpi-desync-split-seqovl-pattern=\"{bin}tls_clienthello_www_google_com.bin\" " +
                  "--dpi-desync-fake-tls-mod=rnd,dupsid,sni=www.google.com --new ");

        // 2) YouTube / Google
        sb.Append($"--filter-tcp=443 --hostlist=\"{lists}list-google.txt\" --ip-id=zero --dpi-desync=fake,multisplit " +
                  "--dpi-desync-split-seqovl=681 --dpi-desync-split-pos=1 --dpi-desync-fooling=ts " +
                  "--dpi-desync-repeats=8 " +
                  $"--dpi-desync-split-seqovl-pattern=\"{bin}tls_clienthello_www_google_com.bin\" " +
                  "--dpi-desync-fake-tls-mod=rnd,dupsid,sni=www.google.com --new ");

        // 3) обычный веб по общим спискам
        sb.Append($"--filter-tcp=80,443 {hostIn} --dpi-desync=fake,multisplit --dpi-desync-split-seqovl=681 " +
                  "--dpi-desync-split-pos=1 --dpi-desync-fooling=ts --dpi-desync-repeats=8 " +
                  $"--dpi-desync-split-seqovl-pattern=\"{bin}tls_clienthello_4pda_to.bin\" " +
                  "--dpi-desync-fake-tls-mod=rnd,dupsid,sni=www.google.com " +
                  $"--dpi-desync-fake-http=\"{bin}tls_clienthello_www_sferum_ru.bin\" --new ");

        // 4) Discord — медиа по TLS
        sb.Append("--filter-tcp=2053,2083,2087,2096,8443 --hostlist-domains=discord.media --dpi-desync=fake,multisplit " +
                  "--dpi-desync-split-seqovl=681 --dpi-desync-split-pos=1 --dpi-desync-fooling=ts " +
                  "--dpi-desync-repeats=8 " +
                  $"--dpi-desync-split-seqovl-pattern=\"{bin}tls_clienthello_www_google_com.bin\" " +
                  "--dpi-desync-fake-tls-mod=rnd,dupsid,sni=www.google.com --new ");

        // 5) Dark Souls II/III — сервер логина
        sb.Append("--filter-tcp=50050 --dpi-desync=fake,split2 --dpi-desync-split-pos=1 " +
                  "--dpi-desync-fooling=badseq --dpi-desync-repeats=8 --new ");

        // 6) QUIC (YouTube/веб) — только по спискам
        sb.Append($"--filter-udp=443 --hostlist=\"{lists}list-google.txt\" --hostlist=\"{lists}list-general.txt\" " +
                  $"--hostlist=\"{lists}list-general-user.txt\" --hostlist-exclude=\"{lists}list-exclude.txt\" " +
                  $"--hostlist-exclude=\"{lists}list-exclude-user.txt\" --dpi-desync=fake --dpi-desync-repeats=11 " +
                  $"--dpi-desync-fake-quic=\"{bin}quic_initial_www_google_com.bin\" --new ");

        // 7) Discord голос/STUN — БЕЗ fake-флуда и без l7 (голос шифрован, l7 его не ловит)
        sb.Append("--filter-udp=19294-19344,50000-50100 --dpi-desync=fake --dpi-desync-repeats=6 --new ");

        // 8) EOS relay (STUN/TURN)
        sb.Append("--filter-udp=3478,4379,6250 --dpi-desync=fake --dpi-desync-repeats=6 --dpi-desync-any-protocol=1 " +
                  $"--dpi-desync-fake-unknown-udp=\"{bin}ACTIVE_GAME_UDP.bin\" --new ");

        // 9) P2P Space Marine 2 — диапазон разорван вокруг портов Discord, чтобы не пересекаться
        sb.Append("--filter-udp=12000-49999,50101-65000 --dpi-desync=fake --dpi-desync-repeats=6 " +
                  "--dpi-desync-any-protocol=1 --dpi-desync-cutoff=n3 " +
                  $"--dpi-desync-fake-unknown-udp=\"{bin}ACTIVE_GAME_UDP.bin\"");

        return sb.ToString();
    }

    /// <summary>
    /// Epic Online Services (Warhammer 40,000: Space Marine 2, Fortnite, Rocket League и др.).
    /// Логин и матчмейкинг — HTTPS 443 к доменам Epic, транспорт — UDP relay 3478/4379/6250
    /// и P2P 12000-65000. Без обхода игра «не подключает сеть».
    /// </summary>
    public string BuildEosStrategyArgs()
    {
        var bin = BinDir.TrimEnd('\\') + "\\";
        var lists = ListsDir.TrimEnd('\\') + "\\";
        var sb = new StringBuilder();

        // домены Epic/EOS — отдельным hostlist, чтобы обход срабатывал именно на них
        var eosList = Path.Combine(ListsDir, "list-epic.txt");
        var eosArg = File.Exists(eosList) ? $"--hostlist=\"{eosList}\" " : string.Empty;

        string hostEx = $"--hostlist-exclude=\"{lists}list-exclude.txt\" --hostlist-exclude=\"{lists}list-exclude-user.txt\"";
        string hostIn = $"--hostlist=\"{lists}list-general.txt\" --hostlist=\"{lists}list-general-user.txt\" {hostEx}";

        sb.Append("--wf-tcp=80,443,50050 --wf-udp=443,3478-3481,4379,6250,27015-27050,30000-30100,12000-65000 ");

        // HTTPS к Epic (логин, EOS SDK, матчмейкинг)
        sb.Append($"--filter-tcp=443 {eosArg}{hostEx} --dpi-desync=fake,split2 --dpi-desync-split-pos=1 " +
                  "--dpi-desync-fooling=badseq --dpi-desync-repeats=8 --new ");
        // обычный веб по спискам
        sb.Append($"--filter-tcp=80,443 {hostIn} --dpi-desync=fake,split2 --dpi-desync-split-pos=1 " +
                  "--dpi-desync-repeats=6 --new ");
        // QUIC
        sb.Append($"--filter-udp=443 {hostIn} --dpi-desync=fake --dpi-desync-repeats=6 " +
                  $"--dpi-desync-fake-quic=\"{bin}quic_initial_www_google_com.bin\" --new ");
        // EOS relay: STUN/TURN 3478, 4379, 6250
        sb.Append("--filter-udp=3478,4379,6250 --dpi-desync=fake --dpi-desync-repeats=10 " +
                  $"--dpi-desync-any-protocol=1 --dpi-desync-fake-unknown-udp=\"{bin}ACTIVE_GAME_UDP.bin\" --new ");
        // P2P/кооператив Space Marine 2
        sb.Append("--filter-udp=12000-65000 --dpi-desync=fake --dpi-desync-repeats=10 " +
                  $"--dpi-desync-any-protocol=1 --dpi-desync-cutoff=n3 " +
                  $"--dpi-desync-fake-unknown-udp=\"{bin}ACTIVE_GAME_UDP.bin\" --new ");
        // остальной игровой UDP на всякий случай
        sb.Append("--filter-udp=1024-65535 --dpi-desync=fake --dpi-desync-repeats=8 " +
                  $"--dpi-desync-any-protocol=1 --dpi-desync-cutoff=n3 " +
                  $"--dpi-desync-fake-unknown-udp=\"{bin}ACTIVE_GAME_UDP.bin\"");

        return sb.ToString();
    }

    /// <summary>
    /// Отдельный профиль только под сервер логина Dark Souls II/III (TCP 50050).
    /// Нужен, когда обход применяется точечно, не трогая остальной трафик.
    /// </summary>
    public string BuildDs3StrategyArgs()
    {
        var bin = BinDir.TrimEnd('\\') + "\\";
        var lists = ListsDir.TrimEnd('\\') + "\\";
        var sb = new StringBuilder();

        string hostIn = $"--hostlist=\"{lists}list-general.txt\" --hostlist=\"{lists}list-general-user.txt\" " +
                        $"--hostlist-exclude=\"{lists}list-exclude.txt\" --hostlist-exclude=\"{lists}list-exclude-user.txt\"";

        sb.Append("--wf-tcp=80,443,50050 --wf-udp=443,50050 ");
        sb.Append($"--filter-udp=443 {hostIn} --dpi-desync=fake --dpi-desync-repeats=6 " +
                  $"--dpi-desync-fake-quic=\"{bin}quic_initial_www_google_com.bin\" --new ");
        sb.Append($"--filter-tcp=80,443 {hostIn} --dpi-desync=fake,split2 --dpi-desync-split-pos=1 " +
                  "--dpi-desync-repeats=6 --new ");
        // логин Dark Souls II/III
        sb.Append("--filter-tcp=50050 --dpi-desync=fake,split2 --dpi-desync-split-pos=1 " +
                  "--dpi-desync-fooling=badseq --dpi-desync-repeats=8 --new ");
        sb.Append("--filter-udp=50050 --dpi-desync=fake --dpi-desync-repeats=8 " +
                  $"--dpi-desync-any-protocol=1 --dpi-desync-fake-unknown-udp=\"{bin}ACTIVE_GAME_UDP.bin\"");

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
        Check(Path.Combine(ListsDir, "list-epic.txt"), "lists\\list-epic.txt");
        if (IpsetFilter) Check(Path.Combine(ListsDir, "ipset-all.txt"), "lists\\ipset-all.txt");
        return need;
    }

    public Task StopAsync()
    {
        Log($"[{DateTime.Now:HH:mm:ss}] Остановка...");
            _intentionalStop = true;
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
            State = DpiState.Stopped; RaiseState(State);
            Log($"[{DateTime.Now:HH:mm:ss}] Остановлено.");
        }
        return Task.CompletedTask;
    }
}
