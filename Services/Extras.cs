using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>Добавление/удаление доменов в белый (обход) и чёрный (исключение) списки.</summary>
public class ListEditor
{
    private static string Lists => Path.Combine(AppPaths.Root, "lists");

    public static string IncludeFile => Path.Combine(Lists, "list-general-user.txt");
    public static string ExcludeFile => Path.Combine(Lists, "list-exclude-user.txt");

    public static int CountLines(string file)
    {
        try
        {
            if (!File.Exists(file)) return 0;
            return File.ReadAllLines(file)
                .Count(l => !string.IsNullOrWhiteSpace(l) && !l.TrimStart().StartsWith("#"));
        }
        catch { return 0; }
    }

    /// <summary>Нормализует ввод: убирает схему, путь, порт, звёздочку.</summary>
    public static string Normalize(string input)
    {
        // Быстрое ядро на Rust; при его отсутствии — прежняя C#-логика.
        var fast = RustBridge.NormalizeDomain(input ?? string.Empty);
        if (fast != null) return fast;

        var s = (input ?? string.Empty).Trim().Trim('"', '\'', ',', ';');
        if (s.Length == 0) return string.Empty;
        if (s.Contains("://")) s = s[(s.IndexOf("://", StringComparison.Ordinal) + 3)..];
        var slash = s.IndexOf('/');
        if (slash >= 0) s = s[..slash];
        var colon = s.IndexOf(':');
        if (colon > 0) s = s[..colon];
        s = s.TrimStart('*', '.').TrimEnd('.').ToLowerInvariant();
        return s;
    }

    public static (bool Ok, string Message) AddDomain(string input, bool toExclude)
    {
        var domain = Normalize(input);
        if (domain.Length == 0) return (false, "Пустой домен");
        if (!domain.Contains('.') && domain != "localhost")
            return (false, "Не похоже на домен: " + domain);

        var file = toExclude ? ExcludeFile : IncludeFile;
        try
        {
            Directory.CreateDirectory(Lists);
            var lines = File.Exists(file)
                ? new List<string>(File.ReadAllLines(file))
                : new List<string> { "# Персональные списки Nokron DPI" };

            if (lines.Any(l => string.Equals(l.Trim(), domain, StringComparison.OrdinalIgnoreCase)))
                return (true, $"«{domain}» уже есть в {(toExclude ? "исключениях" : "списке обхода")}");

            lines.Add(domain);
            File.WriteAllLines(file, lines, new UTF8Encoding(false));

            var other = toExclude ? IncludeFile : ExcludeFile;
            if (File.Exists(other))
            {
                var ol = File.ReadAllLines(other);
                if (ol.Any(l => string.Equals(l.Trim(), domain, StringComparison.OrdinalIgnoreCase)))
                {
                    var cleaned = ol.Where(l => !string.Equals(l.Trim(), domain, StringComparison.OrdinalIgnoreCase)).ToArray();
                    File.WriteAllLines(other, cleaned, new UTF8Encoding(false));
                    return (true, $"«{domain}» перенесён в {(toExclude ? "исключения" : "список обхода")}");
                }
            }

            return (true, $"«{domain}» добавлен в {(toExclude ? "исключения" : "список обхода")}. Переподключитесь, чтобы применить.");
        }
        catch (Exception ex) { return (false, "Ошибка записи: " + ex.Message); }
    }

    public static (bool Ok, string Message) RemoveDomain(string input)
    {
        var domain = Normalize(input);
        if (domain.Length == 0) return (false, "Пустой домен");
        var removed = 0;
        foreach (var file in new[] { IncludeFile, ExcludeFile })
        {
            try
            {
                if (!File.Exists(file)) continue;
                var lines = File.ReadAllLines(file);
                var kept = lines.Where(l => !string.Equals(l.Trim(), domain, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (kept.Length != lines.Length)
                {
                    File.WriteAllLines(file, kept, new UTF8Encoding(false));
                    removed++;
                }
            }
            catch { }
        }
        return removed > 0
            ? (true, $"«{domain}» удалён из списков")
            : (false, $"«{domain}» не найден в списках");
    }

    public static string Describe()
    {
        var inc = CountLines(IncludeFile);
        var exc = CountLines(ExcludeFile);
        return $"Обход (list-general-user.txt): {inc} доменов · Исключения (list-exclude-user.txt): {exc} доменов";
    }
}

/// <summary>Проверка системного DNS: какие серверы заданы, отвечают ли, не подменяются ли ответы.</summary>
public class DnsCheck
{
    public class Result
    {
        public string Servers { get; set; } = "(не определены)";
        public bool SystemOk { get; set; }
        public bool PublicOk { get; set; }
        public bool Suspect { get; set; }
        public string Summary { get; set; } = string.Empty;
        public List<string> Details { get; } = new();
    }

    private static readonly string[] Probes = { "www.google.com", "youtube.com", "discord.com" };

    public async Task<Result> RunAsync()
    {
        var r = new Result();

        r.Servers = ReadDnsServers();
        r.Details.Add("DNS-серверы: " + r.Servers);

        foreach (var host in Probes)
        {
            try
            {
                var ips = await Dns.GetHostAddressesAsync(host);
                var text = ips.Length > 0 ? string.Join(", ", ips.Take(3).Select(i => i.ToString())) : "пусто";
                r.Details.Add($"системный DNS: {host} -> {text}");
                if (ips.Length > 0) r.SystemOk = true;
            }
            catch (Exception ex)
            {
                r.Details.Add($"системный DNS: {host} -> ОШИБКА ({ex.Message})");
            }
        }

        // сравнение с публичным DNS через DoH (Cloudflare) — без смены системных настроек
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("accept", "application/dns-json");
            var dohEndpoints = new[]
            {
                "https://cloudflare-dns.com/dns-query?name={0}&type=A",
                "https://dns.google/resolve?name={0}&type=A",
                "https://1.1.1.1/dns-query?name={0}&type=A",
            };
            foreach (var host in Probes.Take(2))
            {
                foreach (var template in dohEndpoints)
                {
                    try
                    {
                        var json = await http.GetStringAsync(string.Format(template, host));
                        var hasAnswer = json.Contains("\"Answer\"", StringComparison.OrdinalIgnoreCase);
                        r.Details.Add($"публичный DoH ({new Uri(string.Format(template, host)).Host}): {host} -> {(hasAnswer ? "есть ответ" : "нет ответа")}");
                        if (hasAnswer) { r.PublicOk = true; break; }
                    }
                    catch { }
                }
            }
        }
        catch (Exception ex)
        {
            r.Details.Add("публичный DoH недоступен: " + ex.Message);
        }

        r.Suspect = r.PublicOk && !r.SystemOk;
        r.Summary = r.Suspect
            ? "Системный DNS не отвечает на часть доменов, а публичный (1.1.1.1) отвечает — похоже на подмену/блокировку DNS. Стоит сменить DNS на 1.1.1.1 или 8.8.8.8."
            : r.SystemOk
                ? "Системный DNS отвечает. Если сайты всё равно не открываются — проблема в DPI на уровне TLS, а не в DNS."
                : "DNS не отвечает ни локально, ни через публичный сервер. Проверьте подключение к сети.";

        return r;
    }

    public static string ReadDnsServers()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "netsh.exe",
                Arguments = "interface ipv4 show dnsservers",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Nokron.Services.Enc.Oem,
                StandardErrorEncoding = Nokron.Services.Enc.Oem,
            };
            using var p = Process.Start(psi)!;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(4000);

            var servers = new List<string>();
            foreach (var line in text.Split('\n'))
            {
                var l = line.Trim();
                // строки вида "    8.8.8.8" или "    1.1.1.1, 1.0.0.1"
                if (System.Text.RegularExpressions.Regex.IsMatch(l, @"^(\d{1,3}\.){3}\d{1,3}"))
                {
                    foreach (var part in l.Split(','))
                    {
                        var ip = part.Trim();
                        if (IPAddress.TryParse(ip, out _) && !servers.Contains(ip)) servers.Add(ip);
                    }
                }
            }
            return servers.Count > 0 ? string.Join(", ", servers) : "(автоматически / DHCP)";
        }
        catch { return "(не удалось прочитать)"; }
    }
}

/// <summary>Пользовательские скрипты до запуска и после остановки обхода.</summary>
public static class ScriptHooks
{
    public static async Task<(bool Ok, string Output)> RunAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return (false, "файл не найден");

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c \"\"{path}\"\"",
                WorkingDirectory = Path.GetDirectoryName(path) ?? AppPaths.Root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Nokron.Services.Enc.Oem,
                StandardErrorEncoding = Nokron.Services.Enc.Oem,
            };
            using var p = Process.Start(psi)!;
            var output = await p.StandardOutput.ReadToEndAsync();
            output += await p.StandardError.ReadToEndAsync();
            var exited = await Task.Run(() => p.WaitForExit(20000));
            if (!exited) { try { p.Kill(true); } catch { } return (false, "таймаут 20 с"); }
            return (p.ExitCode == 0, $"код {p.ExitCode}" + (string.IsNullOrWhiteSpace(output) ? "" : ", " + output.Trim().Split('\n')[0]));
        }
        catch (Exception ex) { return (false, ex.Message); }
    }
}

/// <summary>Счётчик трафика по активным интерфейсам (байты/с).</summary>
public class TrafficMonitor
{
    private long _prevRx;
    private long _prevTx;
    private DateTime _prevAt = DateTime.MinValue;

    public (double RxPerSec, double TxPerSec, double TotalMb) Sample()
    {
        long rx = 0, tx = 0;
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                try
                {
                    var st = ni.GetIPv4Statistics();
                    rx += st.BytesReceived;
                    tx += st.BytesSent;
                }
                catch { }
            }
        }
        catch { }

        var now = DateTime.UtcNow;
        double rxPerSec = 0, txPerSec = 0;
        if (_prevAt != DateTime.MinValue)
        {
            var dt = (now - _prevAt).TotalSeconds;
            if (dt > 0.05)
            {
                rxPerSec = Math.Max(0, (rx - _prevRx) / dt);
                txPerSec = Math.Max(0, (tx - _prevTx) / dt);
            }
        }
        _prevRx = rx; _prevTx = tx; _prevAt = now;

        return (rxPerSec, txPerSec, (rx + tx) / 1024.0 / 1024.0);
    }
}

/// <summary>Обнаружение активного VPN — с ним обход DPI обычно только мешает.</summary>
public static class VpnDetector
{
    public static List<string> ActiveVpns()
    {
        var found = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                var n = ni.Name + " " + ni.Description;
                foreach (var marker in new[] { "vpn", "wireguard", "tap-", "tun", "openvpn", "amnezia", "tailscale", "zerotier", "outline", "wintun", "proton" })
                {
                    if (n.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!found.Contains(ni.Name)) found.Add(ni.Name);
                        break;
                    }
                }
            }
        }
        catch { }

        foreach (var proc in new[] { "openvpn", "wireguard", "amneziawg", "tailscale", "zerotier", "outline", "protonvpn", "windscribe" })
        {
            try
            {
                if (Process.GetProcessesByName(proc).Length > 0 && !found.Contains(proc + ".exe"))
                    found.Add(proc + ".exe");
            }
            catch { }
        }
        return found;
    }
}

/// <summary>Версия движка winws и аптайм текущего запуска.</summary>
public static class EngineInfo
{
    public static string WinwsVersion()
    {
        try
        {
            var path = Path.Combine(AppPaths.Root, "winws.exe");
            if (!File.Exists(path)) return "winws.exe не найден";
            var info = FileVersionInfo.GetVersionInfo(path);
            var v = info.FileVersion;
            var size = new FileInfo(path).Length / 1024;
            return string.IsNullOrWhiteSpace(v) ? $"winws.exe ({size} КБ)" : $"{v} ({size} КБ)";
        }
        catch { return "неизвестно"; }
    }

    public static int RunningWinwsCount() => Process.GetProcessesByName("winws").Length;

    public static string FormatUptime(TimeSpan t)
    {
        if (t.TotalSeconds < 1) return "—";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours} ч {t.Minutes:00} мин";
        if (t.TotalMinutes >= 1) return $"{t.Minutes} мин {t.Seconds:00} с";
        return $"{t.Seconds} с";
    }
}