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
