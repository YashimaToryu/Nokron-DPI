using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace Nokron.Services;

/// <summary>
/// Мост к быстрому ядру на Rust (nokron_core.dll): замеры TCP/UDP и анализ журнала.
/// Если DLL рядом нет — методы возвращают -1 / пустой JSON, программа работает как раньше.
/// </summary>
public static class RustBridge
{
    private static bool _loaded;
    private static bool _attempted;

    private static bool EnsureLoaded()
    {
        if (_attempted) return _loaded;
        _attempted = true;
        try
        {
            // рядом с exe или рядом с dll программы
            var candidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "nokron_core.dll"),
                Path.Combine(AppPaths.Root, "nokron_core.dll"),
            };
            foreach (var path in candidates)
            {
                if (File.Exists(path))
                {
                    _loaded = NativeLibrary.Load(path) != IntPtr.Zero;
                    break;
                }
            }
        }
        catch { _loaded = false; }
        return _loaded;
    }

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern long nokron_measure_tcp([MarshalAs(UnmanagedType.LPUTF8Str)] string host, ushort port, uint timeoutMs);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern long nokron_measure_udp([MarshalAs(UnmanagedType.LPUTF8Str)] string host, ushort port, uint timeoutMs);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nokron_parse_log([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nokron_latency_stats(long[] samples, UIntPtr len);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nokron_normalize_domains([MarshalAs(UnmanagedType.LPUTF8Str)] string input);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nokron_anonymize([MarshalAs(UnmanagedType.LPUTF8Str)] string input);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nokron_parse_target([MarshalAs(UnmanagedType.LPUTF8Str)] string input);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nokron_score_strategy(long[] times, UIntPtr len, uint probes, uint ok);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nokron_score_game(long[] latencies, UIntPtr len, uint failures);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nokron_order_smart(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string items,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string histBest,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string histScores,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string preset);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nokron_predict(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string strategy,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string best,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string presetList,
        uint attempts, uint successes, uint hour);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nokron_rewrite_sni(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string source,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string donor,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string target);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nokron_prune_endpoints(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string endpoints,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string lastSeen,
        long updatedMs, long nowMs, long maxAgeMs, long freshMs, UIntPtr maxEndpoints);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nokron_normalize_domain([MarshalAs(UnmanagedType.LPUTF8Str)] string input);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nokron_http_probe(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string host, ushort port, uint timeoutMs);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nokron_tcp_probe(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string host, ushort port, uint timeoutMs);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr nokron_parse_http_headers([MarshalAs(UnmanagedType.LPUTF8Str)] string head);

    [DllImport("nokron_core.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern void nokron_free_string(IntPtr ptr);

    /// <summary>Читает C-строку (UTF-8) и освобождает память через nokron_free_string.</summary>
    private static string ConsumeString(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return "";
        try
        {
            var bytes = new List<byte>();
            for (var i = 0; ; i++)
            {
                var b = Marshal.ReadByte(ptr, i);
                if (b == 0) break;
                bytes.Add(b);
            }
            return Encoding.UTF8.GetString(bytes.ToArray());
        }
        finally { nokron_free_string(ptr); }
    }

    /// <summary>Замер TCP-connect в миллисекундах (Rust). -1 = недоступно/ошибка.</summary>
    public static long MeasureTcp(string host, ushort port, uint timeoutMs = 4000)
    {
        if (!EnsureLoaded()) return -1;
        try { return nokron_measure_tcp(host, port, timeoutMs); }
        catch { return -1; }
    }

    /// <summary>STUN UDP-RTT в миллисекундах (Rust). -1 = недоступно/ошибка.</summary>
    public static long MeasureUdp(string host, ushort port = 3478, uint timeoutMs = 3000)
    {
        if (!EnsureLoaded()) return -1;
        try { return nokron_measure_udp(host, port, timeoutMs); }
        catch { return -1; }
    }

    /// <summary>Анализ журнала на Rust: JSON {total, errors, warnings, first, last}.</summary>
    public static string ParseLog(string path)
    {
        if (!EnsureLoaded()) return "{}";
        try
        {
            var ptr = nokron_parse_log(path);
            if (ptr == IntPtr.Zero) return "{}";
            try
            {
                var bytes = new List<byte>();
                for (var i = 0; ; i++)
                {
                    var b = Marshal.ReadByte(ptr, i);
                    if (b == 0) break;
                    bytes.Add(b);
                }
                return Encoding.UTF8.GetString(bytes.ToArray());
            }
            finally { nokron_free_string(ptr); }
        }
        catch { return "{}"; }
    }

    /// <summary>Сводка задержек из ядра на Rust. При отсутствии DLL считает в C#.</summary>
    public static LatencySummary LatencyStats(IReadOnlyList<long> samples)
    {
        if (samples.Count == 0) return LatencySummary.Empty;

        if (EnsureLoaded())
        {
            try
            {
                var arr = new long[samples.Count];
                for (var i = 0; i < arr.Length; i++) arr[i] = samples[i];
                var json = ConsumeString(nokron_latency_stats(arr, (UIntPtr)(uint)arr.Length));
                var parsed = LatencySummary.Parse(json);
                if (parsed.N > 0) return parsed;
                if (arr.All(x => x < 0)) return LatencySummary.Empty;
            }
            catch { /* падаем в C#-расчёт */ }
        }

        return LatencySummary.Compute(samples);
    }

    /// <summary>Разбор и проверка списка доменов на Rust: JSON {total, valid, duplicates, invalid[]}.</summary>
    public static string NormalizeDomains(string input)
    {
        if (!EnsureLoaded()) return "{}";
        try { return ConsumeString(nokron_normalize_domains(input ?? "")); }
        catch { return "{}"; }
    }

    /// <summary>Разбор списка доменов через ядро на Rust с резервом на C#.</summary>
    public static DomainScan ScanDomains(string input)
    {
        if (EnsureLoaded())
        {
            try
            {
                var scan = DomainScan.Parse(NormalizeDomains(input ?? ""));
                if (scan != null) return scan;
            }
            catch { /* ниже резервный разбор */ }
        }
        return DomainScan.Compute(input ?? "");
    }

    /// <summary>Анонимизация отчёта (IP, MAC, IPv6, пути, ip:port) на Rust.</summary>
    public static string Anonymize(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (!EnsureLoaded()) return text;
        try
        {
            var result = ConsumeString(nokron_anonymize(text));
            return string.IsNullOrEmpty(result) ? text : result;
        }
        catch { return text; }
    }

    /// <summary>Разбор адреса цели (сайт или host:port) на Rust. null — если не удалось или DLL нет.</summary>
    public static Nokron.Services.TargetParse? ParseTarget(string input)
    {
        if (!EnsureLoaded()) return null;
        try
        {
            var json = ConsumeString(nokron_parse_target(input ?? ""));
            return Nokron.Services.TargetParse.Parse(json);
        }
        catch { return null; }
    }

    /// <summary>Последняя ошибка вызова Rust (для диагностики).</summary>
    public static string LastError = "";

    /// <summary>Оценка стратегии на Rust. null — если DLL нет или формат не распознан.</summary>
    public static Nokron.Services.StrategyScoreResult? ScoreStrategy(IReadOnlyList<long> times, int probes, int ok)
    {
        if (!EnsureLoaded()) return null;
        try
        {
            var arr = new long[times.Count];
            for (var i = 0; i < arr.Length; i++) arr[i] = times[i];
            var json = ConsumeString(nokron_score_strategy(arr, (UIntPtr)(uint)arr.Length, (uint)probes, (uint)ok));
            LastError = "json=" + json;
            return Nokron.Services.StrategyScoreResult.Parse(json);
        }
        catch (Exception ex) { LastError = ex.GetType().Name + ": " + ex.Message; return null; }
    }

    /// <summary>Игровая оценка стратегии на Rust. null — если DLL нет или формат не распознан.</summary>
    public static Nokron.Services.GameScoreResult? ScoreGame(IReadOnlyList<long> latencies, int failures)
    {
        if (!EnsureLoaded()) return null;
        try
        {
            var arr = new long[latencies.Count];
            for (var i = 0; i < arr.Length; i++) arr[i] = latencies[i];
            var json = ConsumeString(nokron_score_game(arr, (UIntPtr)(uint)arr.Length, (uint)failures));
            LastError = "json=" + json;
            return Nokron.Services.GameScoreResult.Parse(json);
        }
        catch (Exception ex) { LastError = ex.GetType().Name + ": " + ex.Message; return null; }
    }

    /// <summary>Перестановка стратегий на Rust. null — если DLL нет.</summary>
    public static List<string>? OrderSmart(
        IReadOnlyList<string> items, string? histBest, IEnumerable<KeyValuePair<string, int>>? histScores, IReadOnlyList<string>? preset)
    {
        if (!EnsureLoaded()) return null;
        try
        {
            var itemsText = string.Join("\n", items);
            var scoresText = string.Join("\n", (histScores ?? Enumerable.Empty<KeyValuePair<string, int>>())
                .Select(kv => kv.Key + "\t" + kv.Value));
            var presetText = string.Join("\n", preset ?? Array.Empty<string>());
            var outText = ConsumeString(nokron_order_smart(itemsText, histBest ?? "", scoresText, presetText));
            if (string.IsNullOrEmpty(outText)) return null;
            return outText.Split('\n').Where(s => s.Length > 0).ToList();
        }
        catch { return null; }
    }

    /// <summary>
    /// Прогноз успешности стратегии 0..100 на Rust. null — если DLL нет.
    /// Все входные факты уже посчитаны в C# (история, пресет, статистика).
    /// </summary>
    public static double? Predict(string strategy, string? providerBest, IEnumerable<string>? preset, int attempts, int successes, int hour)
    {
        if (!EnsureLoaded()) return null;
        try
        {
            var presetText = string.Join("\n", preset ?? Array.Empty<string>());
            var json = ConsumeString(nokron_predict(strategy ?? "", providerBest ?? "", presetText,
                (uint)Math.Max(0, attempts), (uint)Math.Max(0, successes), (uint)Math.Max(0, hour)));
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("score", out var s)) return s.GetDouble();
            return null;
        }
        catch (Exception ex) { LastError = ex.GetType().Name + ": " + ex.Message; return null; }
    }

    /// <summary>Подмена SNI в готовом fake-пакете на Rust. null — если DLL нет.</summary>
    public static SniRewriteResult? RewriteSni(string sourceFile, string donor, string targetFile)
    {
        if (!EnsureLoaded()) return null;
        try
        {
            var json = ConsumeString(nokron_rewrite_sni(sourceFile ?? "", donor ?? "", targetFile ?? ""));
            return SniRewriteResult.Parse(json);
        }
        catch (Exception ex) { LastError = ex.GetType().Name + ": " + ex.Message; return null; }
    }

    /// <summary>Чистка адресов сервера игры на Rust. null — если DLL нет.</summary>
    public static List<string>? PruneEndpoints(
        IReadOnlyList<string> endpoints,
        IReadOnlyDictionary<string, DateTime> lastSeen,
        DateTime updated,
        DateTime now,
        TimeSpan maxAge,
        TimeSpan fresh,
        int maxEndpoints)
    {
        if (!EnsureLoaded()) return null;
        try
        {
            var epsText = string.Join("\n", endpoints);
            var seenText = string.Join("\n", lastSeen.Select(kv => kv.Key + "\t" + new DateTimeOffset(kv.Value).ToUnixTimeMilliseconds()));
            var json = ConsumeString(nokron_prune_endpoints(epsText, seenText,
                new DateTimeOffset(updated).ToUnixTimeMilliseconds(),
                new DateTimeOffset(now).ToUnixTimeMilliseconds(),
                (long)maxAge.TotalMilliseconds,
                (long)fresh.TotalMilliseconds,
                (UIntPtr)(uint)maxEndpoints));
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("endpoints", out var arr) || arr.ValueKind != System.Text.Json.JsonValueKind.Array)
                return null;
            var result = new List<string>();
            foreach (var item in arr.EnumerateArray()) result.Add(item.GetString() ?? "");
            return result;
        }
        catch (Exception ex) { LastError = ex.GetType().Name + ": " + ex.Message; return null; }
    }

    /// <summary>Нормализация одного домена на Rust. null — если DLL нет.</summary>
    public static string? NormalizeDomain(string input)
    {
        if (!EnsureLoaded()) return null;
        try { return ConsumeString(nokron_normalize_domain(input ?? "")); }
        catch { return null; }
    }

    /// <summary>HTTPS-проверка цели силами ядра (TLS + запрос + разбор ответа).</summary>
    public static ProbeResult? HttpProbe(string host, int port, uint timeoutMs = 7000)
    {
        if (!EnsureLoaded()) return null;
        if (string.IsNullOrWhiteSpace(host) || port < 1 || port > 65535) return null;
        try { return ProbeResult.Parse(ConsumeString(nokron_http_probe(host, (ushort)port, timeoutMs))); }
        catch (Exception ex) { LastError = ex.GetType().Name + ": " + ex.Message; return null; }
    }

    /// <summary>TCP-проверка цели силами ядра (только установка соединения).</summary>
    public static ProbeResult? TcpProbe(string host, int port, uint timeoutMs = 5000)
    {
        if (!EnsureLoaded()) return null;
        if (string.IsNullOrWhiteSpace(host) || port < 1 || port > 65535) return null;
        try { return ProbeResult.Parse(ConsumeString(nokron_tcp_probe(host, (ushort)port, timeoutMs))); }
        catch (Exception ex) { LastError = ex.GetType().Name + ": " + ex.Message; return null; }
    }

    /// <summary>Разбор шапки HTTP-ответа: статус, Server, Content-Type, Location.</summary>
    public static HttpHeaderInfo? ParseHttpHeaders(string head)
    {
        if (!EnsureLoaded() || string.IsNullOrEmpty(head)) return null;
        try { return HttpHeaderInfo.Parse(ConsumeString(nokron_parse_http_headers(head))); }
        catch { return null; }
    }
}

/// <summary>Итог сетевой проверки цели из ядра на Rust.</summary>
public sealed class ProbeResult
{
    public bool Ok { get; init; }
    public long Ms { get; init; }
    public string Error { get; init; } = string.Empty;

    public static ProbeResult? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "{}") return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (!r.TryGetProperty("ok", out var ok)) return null;
            return new ProbeResult
            {
                Ok = ok.GetBoolean(),
                Ms = r.TryGetProperty("ms", out var ms) && ms.TryGetInt64(out var m) ? m : 0,
                Error = r.TryGetProperty("error", out var e) ? (e.GetString() ?? "") : "",
            };
        }
        catch { return null; }
    }
}

/// <summary>Разобранные заголовки HTTP-ответа.</summary>
public sealed class HttpHeaderInfo
{
    public int Status { get; init; }
    public string Server { get; init; } = string.Empty;
    public string ContentType { get; init; } = string.Empty;
    public string Location { get; init; } = string.Empty;

    public static HttpHeaderInfo? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "{}") return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (!r.TryGetProperty("status", out var st)) return null;
            return new HttpHeaderInfo
            {
                Status = st.TryGetInt32(out var s) ? s : 0,
                Server = r.TryGetProperty("server", out var sv) ? (sv.GetString() ?? "") : "",
                ContentType = r.TryGetProperty("content_type", out var ct) ? (ct.GetString() ?? "") : "",
                Location = r.TryGetProperty("location", out var lo) ? (lo.GetString() ?? "") : "",
            };
        }
        catch { return null; }
    }
}

/// <summary>Результат подмены SNI из ядра на Rust.</summary>
public sealed class SniRewriteResult
{
    public bool Ok { get; init; }
    public string Message { get; init; } = string.Empty;

    public static SniRewriteResult? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "{}") return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (!r.TryGetProperty("ok", out var ok)) return null;
            return new SniRewriteResult
            {
                Ok = ok.GetBoolean(),
                Message = r.TryGetProperty("message", out var m) ? (m.GetString() ?? "") : "",
            };
        }
        catch { return null; }
    }
}

/// <summary>Сводка по замерам задержек: минимум, максимум, среднее, p50, p95, джиттер.</summary>
public sealed class LatencySummary
{
    public static readonly LatencySummary Empty = new();

    public int N { get; init; }
    public long Min { get; init; }
    public long Max { get; init; }
    public double Mean { get; init; }
    public long P50 { get; init; }
    public long P95 { get; init; }
    public double Jitter { get; init; }

    /// <summary>Разбор JSON от ядра на Rust.</summary>
    public static LatencySummary Parse(string json)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (!r.TryGetProperty("n", out var nEl)) return Empty;
            return new LatencySummary
            {
                N = nEl.GetInt32(),
                Min = r.TryGetProperty("min", out var a) ? a.GetInt64() : 0,
                Max = r.TryGetProperty("max", out var b) ? b.GetInt64() : 0,
                Mean = r.TryGetProperty("mean", out var c) ? c.GetDouble() : 0,
                P50 = r.TryGetProperty("p50", out var d) ? d.GetInt64() : 0,
                P95 = r.TryGetProperty("p95", out var e) ? e.GetInt64() : 0,
                Jitter = r.TryGetProperty("jitter", out var f) ? f.GetDouble() : 0,
            };
        }
        catch { return Empty; }
    }

    /// <summary>Резервный расчёт на C#, если DLL недоступна.</summary>
    public static LatencySummary Compute(IReadOnlyList<long> samples)
    {
        var v = samples.Where(x => x >= 0).OrderBy(x => x).ToList();
        if (v.Count == 0) return Empty;

        var mean = v.Average();
        var idx95 = (int)Math.Ceiling(v.Count * 0.95) - 1;
        var idx50 = (int)Math.Ceiling(v.Count * 0.5) - 1;

        return new LatencySummary
        {
            N = v.Count,
            Min = v[0],
            Max = v[^1],
            Mean = mean,
            P50 = v[Math.Clamp(idx50, 0, v.Count - 1)],
            P95 = v[Math.Clamp(idx95, 0, v.Count - 1)],
            Jitter = v.Select(x => Math.Abs(x - mean)).Average(),
        };
    }
}

/// <summary>Разбор списка доменов: сколько всего, сколько годных, дублей и что не подошло.</summary>
public sealed class DomainScan
{
    public int Total { get; init; }
    public int Valid { get; init; }
    public int Duplicates { get; init; }
    public List<string> Invalid { get; init; } = new();

    /// <summary>Очищенные домены без дублей — в исходном порядке.</summary>
    public List<string> Normalized { get; init; } = new();

    /// <summary>Разбор JSON от ядра на Rust. null — если формат не распознан.</summary>
    public static DomainScan? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "{}") return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (!r.TryGetProperty("total", out var totalEl)) return null;

            var invalid = new List<string>();
            if (r.TryGetProperty("invalid", out var invEl) && invEl.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var item in invEl.EnumerateArray())
                    invalid.Add(item.GetString() ?? "");

            var normalized = new List<string>();
            if (r.TryGetProperty("normalized", out var normEl) && normEl.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var item in normEl.EnumerateArray())
                    normalized.Add(item.GetString() ?? "");

            return new DomainScan
            {
                Total = totalEl.GetInt32(),
                Valid = r.TryGetProperty("valid", out var v) ? v.GetInt32() : 0,
                Duplicates = r.TryGetProperty("duplicates", out var d) ? d.GetInt32() : 0,
                Invalid = invalid,
                Normalized = normalized,
            };
        }
        catch { return null; }
    }

    /// <summary>Резервный разбор на C#, если ядро на Rust недоступно.</summary>
    public static DomainScan Compute(string input)
    {
        var scan = new DomainScan();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var total = 0;
        var valid = 0;
        var dups = 0;
        var invalid = new List<string>();
        var normalized = new List<string>();

        foreach (var raw in (input ?? "").Split('\n'))
        {
            var line = raw.Trim().TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith("#")) continue;
            total++;

            var host = ListEditor.Normalize(line);
            if (host.Length == 0 || !host.Contains('.'))
            {
                invalid.Add(line);
                continue;
            }
            valid++;
            if (!seen.Add(host))
            {
                dups++;
                continue;
            }
            normalized.Add(host);
        }

        return new DomainScan
        {
            Total = total,
            Valid = valid,
            Duplicates = dups,
            Invalid = invalid,
            Normalized = normalized,
        };
    }
}

/// <summary>Разобранный адрес цели (результат ядра на Rust).</summary>
public sealed class TargetParse
{
    public string Kind { get; init; } = string.Empty;   // "http" | "tcp"
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; }
    public string Url { get; init; } = string.Empty;
    public string? Error { get; init; }

    public static TargetParse? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "{}") return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.TryGetProperty("error", out var err))
                return new TargetParse { Error = err.GetString() ?? "" };
            if (!r.TryGetProperty("host", out var hostEl)) return null;
            return new TargetParse
            {
                Kind = r.TryGetProperty("kind", out var k) ? (k.GetString() ?? "") : "",
                Host = hostEl.GetString() ?? "",
                Port = r.TryGetProperty("port", out var p) ? p.GetInt32() : 0,
                Url = r.TryGetProperty("url", out var u) ? (u.GetString() ?? "") : "",
            };
        }
        catch { return null; }
    }
}

/// <summary>Оценка стратегии из ядра на Rust.</summary>
public sealed class StrategyScoreResult
{
    public int Successes { get; init; }
    public int Availability { get; init; }
    public int Speed { get; init; }
    public int Stability { get; init; }
    public int Total { get; init; }
    public long Latency { get; init; }
    public double Jitter { get; init; }

    public static StrategyScoreResult? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "{}") return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (!r.TryGetProperty("total", out var t)) return null;
            return new StrategyScoreResult
            {
                Successes = r.TryGetProperty("successes", out var s) ? s.GetInt32() : 0,
                Availability = r.TryGetProperty("availability", out var a) ? a.GetInt32() : 0,
                Speed = r.TryGetProperty("speed", out var sp) ? sp.GetInt32() : 0,
                Stability = r.TryGetProperty("stability", out var st) ? st.GetInt32() : 0,
                Total = t.GetInt32(),
                Latency = r.TryGetProperty("latency", out var l) ? l.GetInt64() : 0,
                Jitter = r.TryGetProperty("jitter", out var j) ? j.GetDouble() : 0,
            };
        }
        catch { return null; }
    }
}

/// <summary>Игровая оценка стратегии из ядра на Rust.</summary>
public sealed class GameScoreResult
{
    public int Sent { get; init; }
    public int Received { get; init; }
    public double Loss { get; init; }
    public long P50 { get; init; }
    public long P95 { get; init; }
    public double Jitter { get; init; }
    public bool Disqualified { get; init; }
    public string Reason { get; init; } = string.Empty;
    public int Total { get; init; }

    public static GameScoreResult? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "{}") return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (!r.TryGetProperty("total", out var t)) return null;
            return new GameScoreResult
            {
                Sent = r.TryGetProperty("sent", out var s) ? s.GetInt32() : 0,
                Received = r.TryGetProperty("received", out var rc) ? rc.GetInt32() : 0,
                Loss = r.TryGetProperty("loss", out var lo) ? lo.GetDouble() : 0,
                P50 = r.TryGetProperty("p50", out var p50) ? p50.GetInt64() : 0,
                P95 = r.TryGetProperty("p95", out var p95) ? p95.GetInt64() : 0,
                Jitter = r.TryGetProperty("jitter", out var j) ? j.GetDouble() : 0,
                Disqualified = r.TryGetProperty("disqualified", out var d) && d.GetBoolean(),
                Reason = r.TryGetProperty("reason", out var rs) ? (rs.GetString() ?? "") : "",
                Total = t.GetInt32(),
            };
        }
        catch { return null; }
    }
}
