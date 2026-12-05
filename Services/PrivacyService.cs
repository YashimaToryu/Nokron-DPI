using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>
/// Приватность: самопроверка утечек, прозрачность сетевой активности,
/// учёт локальных данных, анонимизация отчётов.
/// </summary>
public static class PrivacyService
{
    // ---------- счётчики обращений наружу ----------
    public static int UpdateChecks, DohQueries, DonorChecks, StunProbes, LeakChecks;

    public static void Count(string kind)
    {
        switch (kind)
        {
            case "update": Interlocked.Increment(ref UpdateChecks); break;
            case "doh": Interlocked.Increment(ref DohQueries); break;
            case "donor": Interlocked.Increment(ref DonorChecks); break;
            case "stun": Interlocked.Increment(ref StunProbes); break;
            case "leak": Interlocked.Increment(ref LeakChecks); break;
        }
    }

    public static string CountersText =>
        $"проверок обновлений: {UpdateChecks}, DoH-запросов: {DohQueries}, " +
        $"проверок донора: {DonorChecks}, STUN-проб: {StunProbes}";

    // ---------- 1. Самопроверка утечек ----------
    public class LeakResult
    {
        public string Name { get; init; } = string.Empty;
        public string State { get; set; } = "unknown";   // ok / warn / bad / unknown
        public string Detail { get; set; } = string.Empty;
        public string Fix { get; set; } = string.Empty;
        public string Icon => State switch
        {
            "ok" => "🟢",
            "warn" => "🟡",
            "bad" => "🔴",
            _ => "⚪",
        };
    }

    public static async Task<List<LeakResult>> CheckLeaksAsync(CancellationToken ct = default)
    {
        var list = new List<LeakResult>();
        Count("leak");

        // IP: какой адрес виден снаружи
        var ip = new LeakResult { Name = "Внешний IP" };
        try
        {
            using var http = NewClient(TimeSpan.FromSeconds(8));
            var text = (await http.GetStringAsync("https://api.ipify.org", ct)).Trim();
            var ok = IPAddress.TryParse(text, out var addr);
            ip.Detail = ok ? $"виден адрес {MaskIp(text)}" : "не удалось получить адрес";
            var isPrivate = ok && IsPrivate(addr!);
            ip.State = ok ? (isPrivate ? "warn" : "ok") : "unknown";
            if (isPrivate) ip.Detail += " (локальный адрес — проверьте VPN)";
        }
        catch { ip.State = "unknown"; ip.Detail = "сервис недоступен или запрос заблокирован"; }
        list.Add(ip);

        // DNS: системные серверы и шифрование
        var dns = new LeakResult { Name = "DNS-запросы" };
        try
        {
            var servers = DnsCheck.ReadDnsServers();
            var doh = new DohService().DohState();
            var encrypted = doh.Contains("включён", StringComparison.OrdinalIgnoreCase);
            dns.State = encrypted ? "ok" : (servers.Contains("1.1.1.1") ? "warn" : "bad");
            dns.Detail = encrypted
                ? $"DNS шифруется: {servers}"
                : $"DNS идёт открыто: {servers}";
            dns.Fix = encrypted ? "" : "Вкладка «Невидимость» → включить DoH";
        }
        catch { dns.State = "unknown"; dns.Detail = "не удалось прочитать настройки DNS"; }
        list.Add(dns);

        // IPv6
        var v6 = new LeakResult { Name = "IPv6" };
        try
        {
            var global = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetworkV6 && !a.IsIPv6LinkLocal && !IPAddress.IsLoopback(a))
                .ToList();

            v6.State = global.Count == 0 ? "ok" : "warn";
            v6.Detail = global.Count == 0
                ? "глобальных IPv6-адресов нет"
                : $"активен {MaskIp(global[0].ToString())} — трафик может идти мимо обхода";
            v6.Fix = global.Count == 0 ? "" : "Отключите IPv6 в свойствах адаптера";
        }
        catch { v6.State = "unknown"; }
        list.Add(v6);

        // WebRTC без браузера не проверить — честно говорим об этом
        list.Add(new LeakResult
        {
            Name = "WebRTC",
            State = "unknown",
            Detail = "проверяется только в браузере: browserleaks.com/webrtc",
            Fix = "Отключите WebRTC в браузере (флаг или расширение)",
        });

        return list;
    }

    private static HttpClient NewClient(TimeSpan timeout)
    {
        var c = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { Timeout = timeout };
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Nokron");
        return c;
    }

    public static bool IsPrivate(IPAddress a)
    {
        var b = a.GetAddressBytes();
        if (b.Length != 4) return a.IsIPv6LinkLocal || a.IsIPv6SiteLocal;
        return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || b[0] == 127;
    }

    /// <summary>Маскирование IP для показа и отчётов.</summary>
    public static string MaskIp(string ip)
    {
        if (string.IsNullOrWhiteSpace(ip)) return ip;
        var parts = ip.Split('.');
        if (parts.Length == 4) return $"{parts[0]}.{parts[1]}.x.x";
        var idx = ip.LastIndexOf(':');
        return idx > 0 ? ip[..idx] + ":x" : ip;
    }

    // ---------- 2. Своя сетевая активность ----------
    public static async Task<List<string>> OwnConnectionsAsync()
    {
        var lines = new List<string>();
        try
        {
            var pid = Environment.ProcessId;
            var endpoints = await NetConnections.GetRemoteEndpointsAsync(pid);
            foreach (var e in endpoints.Take(20))
                lines.Add($"{e.Proto} {e.Host}:{e.Port}");
        }
        catch { }
        return lines;
    }

    // ---------- 3. Локальные данные ----------
    public class DataStat
    {
        public string Name { get; init; } = string.Empty;
        public long Bytes { get; set; }
        public int Files { get; set; }
    }

    public static List<DataStat> LocalData()
    {
        var root = AppPaths.UserData;
        long SizeOf(string dir, string pattern, out int count)
        {
            count = 0;
            try
            {
                if (!Directory.Exists(dir)) return 0;
                var files = Directory.GetFiles(dir, pattern, SearchOption.AllDirectories);
                count = files.Length;
                return files.Sum(f => new FileInfo(f).Length);
            }
            catch { return 0; }
        }

        var logs = new DataStat { Name = "Логи" };
        logs.Bytes = SizeOf(Path.Combine(root, "logs"), "*", out var lc);
        logs.Bytes += SizeOf(root, "*.log", out var lc2);
        logs.Files = lc + lc2;

        var cache = new DataStat { Name = "Кэш серверов игр" };
        var cacheFile = Path.Combine(root, "game-servers.json");
        if (File.Exists(cacheFile)) { cache.Bytes = new FileInfo(cacheFile).Length; cache.Files = 1; }

        var history = new DataStat { Name = "История провайдеров" };
        var histFile = Path.Combine(root, "provider-history.json");
        if (File.Exists(histFile)) { history.Bytes = new FileInfo(histFile).Length; history.Files = 1; }

        var settings = new DataStat { Name = "Настройки" };
        var setFile = Path.Combine(root, "settings.json");
        if (File.Exists(setFile)) { settings.Bytes = new FileInfo(setFile).Length; settings.Files = 1; }

        var reports = new DataStat { Name = "Отчёты" };
        reports.Bytes = SizeOf(Path.Combine(root, "reports"), "*", out var rc);
        reports.Files = rc;

        return new List<DataStat> { logs, cache, history, settings, reports };
    }

    /// <summary>Очистка: логи старше N дней, кэш, история, отчёты.</summary>
    public static (int Removed, long Freed) Purge(int logDays, TimeSpan cacheMaxAge)
    {
        var removed = 0;
        long freed = 0;
        var root = AppPaths.UserData;

        void Kill(string path)
        {
            try
            {
                var len = new FileInfo(path).Length;
                File.Delete(path);
                removed++;
                freed += len;
            }
            catch { }
        }

        try
        {
            var cutoff = DateTime.Now.AddDays(-Math.Max(1, logDays));
            foreach (var dir in new[] { Path.Combine(root, "logs"), root })
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var f in Directory.GetFiles(dir, "*.log").Concat(Directory.GetFiles(dir, "*.txt")))
                {
                    try { if (File.GetLastWriteTime(f) < cutoff) Kill(f); } catch { }
                }
            }

            var (_, cacheRemoved) = GameServerCache.Cleanup(cacheMaxAge);
            removed += cacheRemoved;

            foreach (var f in Directory.GetFiles(Path.Combine(root, "reports"), "*.zip"))
            {
                try { if (File.GetLastWriteTime(f) < cutoff) Kill(f); } catch { }
            }
        }
        catch { }

        return (removed, freed);
    }

    // ---------- 4. Режимы приватности ----------
    public enum Mode { Normal, Strict, Isolation }

    /// <summary>Разрешены ли внешние запросы (обновления, донор, проверки).</summary>
    public static bool AllowNetwork(Mode mode) => mode != Mode.Isolation;

    // ---------- 5. Анонимизация ----------
    /// <summary>
    /// Скрывает IP (IPv4/IPv6), MAC-адреса, имена пользователя в путях и адреса серверов.
    /// Основная работа — в ядре на Rust; если DLL недоступна, работает резервный вариант на C#.
    /// </summary>
    public static string Anonymize(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;

        var viaRust = RustBridge.Anonymize(text);
        if (!ReferenceEquals(viaRust, text) && !string.IsNullOrEmpty(viaRust)) return viaRust;

        try
        {
            text = System.Text.RegularExpressions.Regex.Replace(text,
                @"\b(?:\d{1,3}\.){3}\d{1,3}\b", "[IP_REDACTED]");
            text = System.Text.RegularExpressions.Regex.Replace(text,
                @"\b([0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}\b", "[MAC_REDACTED]");
            text = System.Text.RegularExpressions.Regex.Replace(text,
                @"[A-Za-z]:\\Users\\[^\\\s]+", @"C:\Users\[USER]");
            // длинные хвосты адресов серверов превращаем в короткий хэш
            text = System.Text.RegularExpressions.Regex.Replace(text,
                @"\b(\d{1,3}\.){3}\d{1,3}:\d{2,5}\b", m => "SRV_" + H(m.Value));
            return text;
        }
        catch { return text; }
    }

    private static string H(string s)
    {
        var hash = 17;
        foreach (var ch in s) hash = hash * 31 + ch;
        return Math.Abs(hash).ToString("X6");
    }
}
