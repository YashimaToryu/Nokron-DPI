using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretGUI.Services;

public class DiagItem
{
    public string Label { get; init; } = string.Empty;
    public bool Ok { get; init; }
    public bool Warning { get; init; }
    public string Detail { get; init; } = string.Empty;

    public string Mark => Warning ? "!" : Ok ? "V" : "X";
    public string Line => $"[{Mark}] {Label}" + (string.IsNullOrEmpty(Detail) ? "" : ": " + Detail);
}

public class DiagnosticsReport
{
    public List<DiagItem> Items { get; } = new();
    public int Passed => Items.Count(i => i.Ok && !i.Warning);
    public int Warnings => Items.Count(i => i.Warning);
    public int Failed => Items.Count(i => !i.Ok && !i.Warning);
    public string Summary => $"Проверок: {Items.Count}, успешно: {Passed}, предупреждений: {Warnings}, проблем: {Failed}";
}

/// <summary>
/// Диагностика (аналог «Run Diagnostics» / test zapret.ps1 в оригинальном GUI).
/// </summary>
public class DiagnosticsService
{
    public Action<string> Log { get; set; } = _ => { };

    private static readonly (string Name, string Url)[] Targets =
    {
        ("Discord", "https://discord.com"),
        ("Discord Gateway", "https://gateway.discord.gg"),
        ("Discord CDN", "https://cdn.discordapp.com"),
        ("YouTube", "https://www.youtube.com"),
        ("YouTube Short", "https://youtu.be"),
        ("YouTube Image", "https://i.ytimg.com"),
        ("Google Video", "https://redirector.googlevideo.com"),
        ("Google", "https://www.google.com"),
        ("gstatic", "https://www.gstatic.com"),
        ("Cloudflare", "https://www.cloudflare.com"),
        ("Cloudflare CDN", "https://cdnjs.cloudflare.com"),
    };

    private static readonly string[] DnsNames = { "youtube.com", "discord.com", "www.google.com" };
    private static readonly string[] PingHosts = { "1.1.1.1", "8.8.8.8" };

    private static readonly string[] Conflicting =
    {
        "openvpn", "wireguard", "wireguard-go", "amneziawg", "outline", "proxifier", "goodbyedpi",
        "tunsafe", "protonvpn", "windscribe", "nekoray", "v2ray", "xray", "sing-box", "clash", "tgwsproxy"
    };

    private readonly ZapretService _svc;
    public DiagnosticsService(ZapretService svc) { _svc = svc; }

    public async Task<DiagnosticsReport> RunAsync(CancellationToken ct = default)
    {
        var r = new DiagnosticsReport();
        var baseDir = AppPaths.Root;
        Log($"[{DateTime.Now:HH:mm:ss}] ===== Диагностика =====");

        // 1. Права администратора
        bool admin;
        using (var id = System.Security.Principal.WindowsIdentity.GetCurrent())
            admin = new System.Security.Principal.WindowsPrincipal(id)
                .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        r.Items.Add(new DiagItem
        {
            Label = "Права администратора",
            Ok = admin,
            Detail = admin ? "есть" : "нет — winws/WinDivert не смогут перехватывать трафик"
        });

        // 2. Система
        r.Items.Add(new DiagItem
        {
            Label = "Система",
            Ok = true,
            Detail = $"{Environment.OSVersion.VersionString}, .NET {Environment.Version}, x64={Environment.Is64BitOperatingSystem}"
        });

        // 3. Файлы
        var files = new (string Path, string Label)[]
        {
            (Path.Combine(baseDir, "winws.exe"), "winws.exe"),
            (Path.Combine(baseDir, "cygwin1.dll"), "cygwin1.dll"),
            (Path.Combine(baseDir, "WinDivert.dll"), "WinDivert.dll"),
            (Path.Combine(baseDir, "WinDivert64.sys"), "WinDivert64.sys"),
            (Path.Combine(_svc.BinDir, "ACTIVE_DISCORD_UDP.bin"), "bin\\ACTIVE_DISCORD_UDP.bin"),
            (Path.Combine(_svc.BinDir, "ACTIVE_GAME_UDP.bin"), "bin\\ACTIVE_GAME_UDP.bin"),
            (Path.Combine(_svc.BinDir, "quic_initial_www_google_com.bin"), "bin\\quic_initial_www_google_com.bin"),
            (Path.Combine(_svc.BinDir, "tls_clienthello_4pda_to.bin"), "bin\\tls_clienthello_4pda_to.bin"),
            (Path.Combine(_svc.ListsDir, "list-general.txt"), "lists\\list-general.txt"),
            (Path.Combine(_svc.ListsDir, "ipset-all.txt"), "lists\\ipset-all.txt"),
        };
        var missing = files.Where(f => !File.Exists(f.Path)).Select(f => f.Label).ToList();
        r.Items.Add(new DiagItem
        {
            Label = "Файлы приложения",
            Ok = missing.Count == 0,
            Detail = missing.Count == 0 ? $"все {files.Length} файлов на месте" : "отсутствуют: " + string.Join(", ", missing)
        });

        // 4. Служба WinDivert
        try
        {
            var sc = await RunProcessAsync("sc.exe", "query windivert");
            var installed = sc.Ok && sc.Output.Contains("windivert", StringComparison.OrdinalIgnoreCase);
            var running = sc.Output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase) ||
                          sc.Output.Contains("РАБОТАЕТ", StringComparison.OrdinalIgnoreCase);
            r.Items.Add(new DiagItem
            {
                Label = "Служба WinDivert",
                Ok = true,
                Warning = !running,
                Detail = !installed
                    ? "драйвер ещё не установлен — поставится автоматически при первом запуске winws"
                    : (running ? "установлена и запущена" : "установлена, но не запущена (запустится вместе с winws)")
            });
        }
        catch (Exception ex)
        {
            r.Items.Add(new DiagItem { Label = "Служба WinDivert", Ok = false, Detail = ex.Message });
        }

        // 5. Процессы
        var winwsProcs = Process.GetProcessesByName("winws");
        var foreign = new List<string>();
        foreach (var p in winwsProcs)
        {
            try
            {
                var path = p.MainModule?.FileName ?? "";
                if (!string.IsNullOrEmpty(path) &&
                    !path.StartsWith(baseDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    foreign.Add(path);
            }
            catch { }
        }
        r.Items.Add(new DiagItem
        {
            Label = "Процесс winws",
            Ok = true,
            Warning = winwsProcs.Length == 0 || foreign.Count > 0,
            Detail = winwsProcs.Length == 0
                ? "не запущен (обход DPI выключен)"
                : $"запущено {winwsProcs.Length} шт., состояние оболочки: {_svc.State}" +
                  (foreign.Count > 0 ? "; ЧУЖИЕ экземпляры: " + string.Join(", ", foreign.Distinct()) : "")
        });

        // 5b. Служба zapret (может быть от другой установки)
        try
        {
            var qc = await RunProcessAsync("sc.exe", "qc zapret");
            var pathLine = qc.Output.Split('\n')
                .FirstOrDefault(l => l.TrimStart().StartsWith("BINARY_PATH_NAME", StringComparison.OrdinalIgnoreCase)
                                  || l.TrimStart().StartsWith("ПУТЬ_К_ДВОИЧНОМУ_ФАЙЛУ", StringComparison.OrdinalIgnoreCase));
            if (!qc.Ok || pathLine == null)
            {
                r.Items.Add(new DiagItem { Label = "Служба zapret", Ok = true, Detail = "не установлена (обход запускается только из этого приложения)" });
            }
            else
            {
                var path = pathLine.Substring(pathLine.IndexOf(':') + 1).Trim();
                var ours = path.Contains(baseDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
                r.Items.Add(new DiagItem
                {
                    Label = "Служба zapret",
                    Ok = ours,
                    Warning = !ours,
                    Detail = ours ? "установлена этим приложением: " + path
                                  : "найдена служба от ДРУГОЙ установки: " + path + " — она может перехватывать трафик параллельно"
                });
            }
        }
        catch (Exception ex)
        {
            r.Items.Add(new DiagItem { Label = "Служба zapret", Ok = false, Detail = ex.Message });
        }

        var conflicts = Conflicting
            .SelectMany(name => Process.GetProcessesByName(name).Select(p => p.ProcessName))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        r.Items.Add(new DiagItem
        {
            Label = "Конфликтующие VPN/прокси",
            Ok = conflicts.Count == 0,
            Warning = conflicts.Count > 0,
            Detail = conflicts.Count == 0 ? "не найдены" : "найдены: " + string.Join(", ", conflicts) + " — могут мешать перехвату"
        });

        // 6. DNS
        var dnsProblems = new List<string>();
        var dnsOk = new List<string>();
        foreach (var name in DnsNames)
        {
            try
            {
                var addrs = await Dns.GetHostAddressesAsync(name);
                if (addrs.Length == 0) dnsProblems.Add(name); else dnsOk.Add($"{name}->{addrs[0]}");
            }
            catch { dnsProblems.Add(name); }
        }
        r.Items.Add(new DiagItem
        {
            Label = "DNS-разрешение",
            Ok = dnsProblems.Count == 0,
            Warning = dnsProblems.Count > 0,
            Detail = dnsProblems.Count == 0 ? string.Join(", ", dnsOk) : "не разрешаются: " + string.Join(", ", dnsProblems)
        });

        // 7. Ping
        foreach (var host in PingHosts)
        {
            long ms = -1; bool ok = false;
            try
            {
                using var ping = new Ping();
                var reply = await ping.SendPingAsync(host, 3000);
                ok = reply.Status == IPStatus.Success;
                ms = reply.RoundtripTime;
            }
            catch { }
            r.Items.Add(new DiagItem
            {
                Label = "Ping " + host,
                Ok = ok,
                Detail = ok ? ms + " мс" : "нет ответа (ICMP может быть заблокирован провайдером)"
            });
        }

        // 8. HTTP/TLS-проверки целевых ресурсов
        var probeTasks = Targets.Select(t => ProbeAsync(t.Name, t.Url, ct)).ToArray();
        var probes = await Task.WhenAll(probeTasks);
        for (int i = 0; i < probes.Length; i++)
        {
            var p = probes[i];
            r.Items.Add(new DiagItem
            {
                Label = "Доступ: " + Targets[i].Name,
                Ok = p.Ok,
                Detail = p.Ok ? $"{p.Status}, {p.Ms} мс" : p.Error
            });
        }
        // 9. hosts
        try
        {
            var hostsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32", "drivers", "etc", "hosts");
            if (File.Exists(hostsPath))
            {
                var text = File.ReadAllText(hostsPath);
                var hasYt = text.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) ||
                            text.Contains("youtu.be", StringComparison.OrdinalIgnoreCase);
                var lines = text.Split('\n').Length;
                r.Items.Add(new DiagItem
                {
                    Label = "Файл hosts",
                    Ok = true,
                    Warning = hasYt,
                    Detail = hasYt
                        ? $"содержит записи youtube ({lines} строк) — при проблемах с YouTube очистите эти строки"
                        : $"записей youtube нет ({lines} строк)"
                });
            }
            else
            {
                r.Items.Add(new DiagItem { Label = "Файл hosts", Ok = false, Detail = "файл не найден: " + hostsPath });
            }
        }
        catch (Exception ex)
        {
            r.Items.Add(new DiagItem { Label = "Файл hosts", Ok = false, Detail = ex.Message });
        }

        // 10. Итог
        foreach (var item in r.Items) Log("  " + item.Line);
        Log($"[{DateTime.Now:HH:mm:ss}] ===== Диагностика завершена: {r.Summary} =====");
        return r;
    }

    /// <summary>«Run Tests»: быстрый прогон по целевым ресурсам без диагностики системы.</summary>
    public async Task<string> RunTestsAsync(CancellationToken ct = default)
    {
        Log($"[{DateTime.Now:HH:mm:ss}] ===== Тесты доступности ({Targets.Length} ресурсов) =====");
        var probes = await Task.WhenAll(Targets.Select(t => ProbeAsync(t.Name, t.Url, ct)));
        int ok = 0;
        for (int i = 0; i < probes.Length; i++)
        {
            if (probes[i].Ok) ok++;
            Log($"  [{(probes[i].Ok ? "V" : "X")}] {Targets[i].Name}: " +
                (probes[i].Ok ? $"{probes[i].Status}, {probes[i].Ms} мс" : probes[i].Error));
        }
        var summary = $"Доступно {ok} из {Targets.Length} ресурсов";        Log($"[{DateTime.Now:HH:mm:ss}] ===== Тесты завершены: {summary} =====");
        return summary;
    }

    private static async Task<(bool Ok, string Status, long Ms, string Error)> ProbeAsync(string name, string url, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var handler = new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(6) };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(9));
            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            sw.Stop();
            var ok = (int)resp.StatusCode < 500;
            return (ok, ((int)resp.StatusCode).ToString(), sw.ElapsedMilliseconds, ok ? "" : "HTTP " + (int)resp.StatusCode);
        }
        catch (Exception ex)
        {
            sw.Stop();
            var msg = ex is TaskCanceledException ? "таймаут" : ex.Message;
            return (false, "-", sw.ElapsedMilliseconds, msg);
        }
    }

    private static async Task<(bool Ok, string Output)> RunProcessAsync(string file, string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = file,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            var outText = await p.StandardOutput.ReadToEndAsync();
            outText += await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            return (p.ExitCode == 0, outText);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
}
