using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>Оценка стратегии: доступность + скорость + стабильность (0..100).</summary>
public class StrategyScore
{
    public string Strategy { get; set; } = string.Empty;

    /// <summary>50 баллов — TLS-хендшейк прошёл (именно его ломает DPI).</summary>
    public int Availability { get; set; }

    /// <summary>30 баллов — задержка ниже порога.</summary>
    public int Speed { get; set; }

    /// <summary>20 баллов — стабильность серии и низкий джиттер.</summary>
    public int Stability { get; set; }

    public long LatencyMs { get; set; }
    public double JitterMs { get; set; }
    public int Successes { get; set; }
    public int Probes { get; set; } = 5;

    public int Total => Availability + Speed + Stability;

    public string Grade => Total >= 90 ? "отлично" : Total >= 70 ? "хорошо" : Total >= 50 ? "сойдёт" : "плохо";

    public string Line =>
        $"{Strategy}: {Total}/100 ({Grade}) — доступность {Availability}/50, скорость {Speed}/30, стабильность {Stability}/20, " +
        $"{LatencyMs} мс, джиттер {JitterMs:0} мс, успешно {Successes}/{Probes}";
}

/// <summary>TLS-проба: TCP + реальный TLS Client Hello с нужным SNI.</summary>
public static class TlsProbe
{
    public static async Task<(bool Ok, long Ms, string Error)> HandshakeAsync(string host, int port = 443, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var tcp = new TcpClient();
            using var ctsTimeout = new CancellationTokenSource(timeoutMs);
            await tcp.ConnectAsync(host, port, ctsTimeout.Token);

            using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
            using var cts2 = new CancellationTokenSource(timeoutMs);
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = host,                       // SNI уходит именно здесь
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            };
            await ssl.AuthenticateAsClientAsync(options, cts2.Token);
            sw.Stop();
            return (ssl.IsAuthenticated, sw.ElapsedMilliseconds, ssl.IsAuthenticated ? "" : "не аутентифицирован");
        }
        catch (Exception ex)
        {
            sw.Stop();
            return (false, sw.ElapsedMilliseconds, ex is OperationCanceledException ? "таймаут TLS" : ex.Message);
        }
    }
}

/// <summary>
/// Умный подбор: баллы 0..100, серия проверок для стабильности и джиттера,
/// сортировка по «дешевизне», пауза между переключениями, обучение по провайдеру.
/// </summary>
public static class SmartScore
{
    public const int Probes = 5;

    /// <summary>Полная проверка одной стратегии: 5 TLS-хендшейков, среднее и джиттер.</summary>
    public static async Task<StrategyScore> EvaluateAsync(string strategy, string host, CancellationToken ct)
    {
        var score = new StrategyScore { Strategy = strategy };
        var times = new List<long>();
        var ok = 0;

        for (int i = 0; i < Probes; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (success, ms, _) = await TlsProbe.HandshakeAsync(host, 443, 5000);
            if (success)
            {
                ok++;
                times.Add(ms);
            }
            await Task.Delay(120, ct);   // не долбим сервер
        }

        score.Successes = ok;
        score.Availability = ok > 0 ? 50 : 0;

        if (times.Count > 0)
        {
            score.LatencyMs = (long)times.Average();
            // джиттер — среднее абсолютное отклонение от среднего
            score.JitterMs = times.Average(t => Math.Abs(t - score.LatencyMs));

            // скорость: 30 баллов при <150 мс, 0 при >600 мс
            var speed = (600 - score.LatencyMs) / 450.0 * 30.0;
            score.Speed = (int)Math.Clamp(speed, 0, 30);

            // стабильность: доля успешных (до 20) минус штраф за джиттер
            var stability = ok / (double)Probes * 20.0 - Math.Min(10, score.JitterMs / 15.0);
            score.Stability = (int)Math.Clamp(stability, 0, 20);
        }

        return score;
    }

    /// <summary>
    /// Умная очередь: сначала прошлый лучший, затем известные хорошие, затем «дешёвые»
    /// (SIMPLE/FAKE/AUTO), в конце «тяжёлые» (EXP/мультисплит).
    /// </summary>
    public static List<string> OrderSmart(IEnumerable<string> strategies, string? providerKey)
    {
        var list = strategies.ToList();
        var history = ProviderHistory.Get(providerKey);
        var result = new List<string>();

        void Take(string name)
        {
            if (list.Remove(name)) result.Add(name);
        }

        if (history?.Best != null) Take(history.Best);

        foreach (var kv in history?.Scores?.OrderByDescending(k => k.Value).Select(k => k.Key) ?? Enumerable.Empty<string>())
            Take(kv);

        foreach (var s in list.Where(s => s.Contains("SIMPLE", StringComparison.OrdinalIgnoreCase)
                                       || s.Contains("FAKE", StringComparison.OrdinalIgnoreCase)
                                       || s.Contains("AUTO", StringComparison.OrdinalIgnoreCase)).ToList())
            Take(s);

        foreach (var s in list.Where(s => s.Contains("ALT", StringComparison.OrdinalIgnoreCase)).ToList())
            Take(s);

        result.AddRange(list);
        return result;
    }

    public static bool IsHeavy(string name) =>
        name.Contains("EXP", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("SIMPLE FAKE ALT2", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Локальная история: провайдер (локальная подсеть) → лучшая стратегия и баллы.</summary>
public static class ProviderHistory
{
    public class Record
    {
        public string? Best { get; set; }
        public Dictionary<string, int> Scores { get; set; } = new();
        public DateTime Updated { get; set; }
    }

    private static string FilePath => Path.Combine(AppPaths.UserData, "provider-history.json");

    private static Dictionary<string, Record> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new Dictionary<string, Record>();
            return JsonSerializer.Deserialize<Dictionary<string, Record>>(File.ReadAllText(FilePath, Encoding.UTF8))
                   ?? new Dictionary<string, Record>();
        }
        catch { return new Dictionary<string, Record>(); }
    }

    private static void Save(Dictionary<string, Record> data)
    {
        try
        {
            File.WriteAllText(FilePath, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
        }
        catch { }
    }

    /// <summary>Ключ провайдера: локальный адрес в подсети /24 (меняется вместе с сетью).</summary>
    public static string ProviderKey()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                var name = ni.Name + " " + ni.Description;
                if (name.Contains("vpn", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("wireguard", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("tunnel", StringComparison.OrdinalIgnoreCase)) continue;

                foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var bytes = addr.Address.GetAddressBytes();
                    return $"{bytes[0]}.{bytes[1]}.{bytes[2]}.0/24";
                }
            }
        }
        catch { }
        return "unknown";
    }

    public static Record? Get(string? key)
    {
        if (string.IsNullOrEmpty(key)) return null;
        var data = Load();
        return data.TryGetValue(key, out var rec) ? rec : null;
    }

    public static void SaveResult(string key, string strategy, int score)
    {
        var data = Load();
        if (!data.TryGetValue(key, out var rec))
        {
            rec = new Record();
            data[key] = rec;
        }
        rec.Scores[strategy] = Math.Max(score, rec.Scores.TryGetValue(strategy, out var old) ? old : 0);
        var best = rec.Scores.OrderByDescending(k => k.Value).First();
        rec.Best = best.Key;
        rec.Updated = DateTime.Now;
        Save(data);
    }

    public static string? BestFor(string key) => Get(key)?.Best;
}

/// <summary>«Золотой профиль»: сохранённая проверенная комбинация для провайдера.</summary>
public class GoldenProfile
{
    public string Provider { get; set; } = string.Empty;
    public string Strategy { get; set; } = string.Empty;
    public int Score { get; set; }
    public DateTime Saved { get; set; }

    private static string FilePath => Path.Combine(AppPaths.UserData, "golden-profile.json");

    public static GoldenProfile? Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return null;
            return JsonSerializer.Deserialize<GoldenProfile>(File.ReadAllText(FilePath, Encoding.UTF8));
        }
        catch { return null; }
    }

    public static void Save(GoldenProfile profile)
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(profile, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false)); }
        catch { }
    }

    public static void Clear()
    {
        try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { }
    }
}

/// <summary>Сторожевой монитор: тихо проверяет TLS и сообщает о деградации.</summary>
public class HealthWatchdog
{
    private readonly List<bool> _window = new();
    private readonly List<long> _latencies = new();
    private DateTime _started = DateTime.Now;

    public int WindowSize { get; set; } = 5;
    public double ErrorThreshold { get; set; } = 0.2;

    public void Reset()
    {
        _window.Clear();
        _latencies.Clear();
        _started = DateTime.Now;
    }

    /// <summary>Возвращает true, если за окно доля ошибок превысила порог.</summary>
    public (bool Degraded, double ErrorRate, long AvgMs) AddSample(bool ok, long ms)
    {
        _window.Add(ok);
        if (ok) _latencies.Add(ms);
        while (_window.Count > WindowSize) _window.RemoveAt(0);
        while (_latencies.Count > WindowSize * 3) _latencies.RemoveAt(0);

        var errorRate = _window.Count == 0 ? 0 : _window.Count(x => !x) / (double)_window.Count;
        var avg = _latencies.Count == 0 ? 0 : (long)_latencies.Average();
        var degraded = _window.Count >= 3 && errorRate >= ErrorThreshold;
        return (degraded, errorRate, avg);
    }
}