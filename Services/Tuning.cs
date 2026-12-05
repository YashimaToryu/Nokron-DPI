using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>
/// Тонкая настройка под провайдера: MTU, TTL для фейков, пересборка fake-пакета
/// под нужный SNI и прогноз успешности стратегий по накопленной статистике.
/// </summary>
public static class Tuning
{
    // ---------- MTU ----------
    public static async Task<int> DetectMtuAsync(string host = "8.8.8.8", int timeoutMs = 1200)
    {
        try
        {
            using var ping = new Ping();
            var options = new PingOptions(64, true);

            // от большого к меньшему: первый успешный размер и есть MTU (плюс заголовки)
            for (int size = 1472; size >= 1200; size -= 4)
            {
                var reply = await ping.SendPingAsync(host, timeoutMs, new byte[size], options);
                if (reply.Status == IPStatus.Success)
                    return size + 28;   // IP + ICMP заголовки
            }
        }
        catch { }
        return 1500;
    }

    // ---------- fake-пакет под нужный SNI ----------
    /// <summary>
    /// Делает копию готового ClientHello и подменяет в ней имя сервера на донора.
    /// Длина должна совпадать: SNI-поле не пересобираем, чтобы не ломать структуру.
    /// </summary>
    public static (bool Ok, string Message) RewriteSni(string sourceFile, string donor, string targetFile)
    {
        try
        {
            // Быстрое ядро на Rust; при его отсутствии — прежняя C#-реализация.
            var fast = RustBridge.RewriteSni(sourceFile, donor, targetFile);
            if (fast != null) return (fast.Ok, fast.Message);

            if (!File.Exists(sourceFile)) return (false, "исходный fake-пакет не найден");
            var data = File.ReadAllBytes(sourceFile);

            // ищем расширение SNI: 00 00, затем длина блока, тип 0, длина, имя
            for (int i = 0; i + 9 < data.Length; i++)
            {
                if (data[i] != 0 || data[i + 1] != 0) continue;   // extension_type = server_name
                int len = (data[i + 2] << 8) | data[i + 3];
                if (len <= 0 || i + 4 + len > data.Length) continue;
                if (data[i + 4] != 0) continue;                    // name_type = host_name
                int nameLen = (data[i + 5] << 8) | data[i + 6];
                if (nameLen <= 0 || i + 7 + nameLen > data.Length) continue;

                var current = System.Text.Encoding.ASCII.GetString(data, i + 7, nameLen);
                if (!current.Contains('.')) continue;

                if (donor.Length > nameLen) return (false, $"донор {donor} длиннее исходного имени ({nameLen} байт)");
                var bytes = System.Text.Encoding.ASCII.GetBytes(donor.PadRight(nameLen, '.').Substring(0, nameLen));
                Array.Copy(bytes, 0, data, i + 7, nameLen);

                File.WriteAllBytes(targetFile, data);
                return (true, $"SNI заменён: {current} -> {donor} ({nameLen} байт)");
            }
            return (false, "в файле не найдено поле SNI");
        }
        catch (Exception ex) { return (false, "ошибка: " + ex.Message); }
    }

    // ---------- прогноз успешности ----------
    /// <summary>
    /// Простая эвристика вместо ML: история по провайдеру, тип профиля и время суток.
    /// Возвращает 0..100 — ожидаемую вероятность успеха.
    /// </summary>
    public static double Predict(string strategy, string? provider)
    {
        // Собираем факты здесь, арифметику делает ядро на Rust.
        var best = ProviderHistory.BestFor(provider) ?? "";
        var preset = ProviderProfile.For(provider)?.Preferred;
        var stats = StrategyStats.Get(strategy);
        var attempts = stats?.Attempts ?? 0;
        var successes = stats?.Successes ?? 0;

        var fast = RustBridge.Predict(strategy, best, preset, attempts, successes, DateTime.Now.Hour);
        if (fast != null) return Math.Clamp(fast.Value, 0, 100);

        double score = 50;

        if (!string.IsNullOrEmpty(best))
        {
            if (strategy == best) score += 25;
            else if (strategy.Contains("FAKE", StringComparison.OrdinalIgnoreCase) &&
                     best.Contains("FAKE", StringComparison.OrdinalIgnoreCase)) score += 8;
        }

        var presetProfile = ProviderProfile.For(provider);
        if (presetProfile != null)
        {
            var index = Array.FindIndex(presetProfile.Preferred, p => p == strategy);
            if (index == 0) score += 15;
            else if (index == 1) score += 10;
            else if (index > 1) score += 5;
        }

        if (stats != null && stats.Attempts >= 3)
        {
            var rate = (double)stats.Successes / stats.Attempts;
            score = score * 0.5 + rate * 100 * 0.5;
        }

        // вечером DPI обычно активнее: профили с fake чуть выигрывают
        var hour = DateTime.Now.Hour;
        if (hour >= 18 && hour <= 23 && strategy.Contains("FAKE", StringComparison.OrdinalIgnoreCase))
            score += 4;

        return Math.Clamp(score, 0, 100);
    }
}

/// <summary>Статистика по стратегиям: сколько раз пробовали, сколько удачно, средняя задержка.</summary>
public static class StrategyStats
{
    public class Row
    {
        public int Attempts { get; set; }
        public int Successes { get; set; }
        public double AvgMs { get; set; }
        public DateTime LastUsed { get; set; }
    }

    private static string FilePath => Path.Combine(AppPaths.UserData, "strategy-stats.json");
    private static readonly object Gate = new();

    private static Dictionary<string, Row> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new Dictionary<string, Row>();
            return System.Text.Json.JsonSerializer
                .Deserialize<Dictionary<string, Row>>(File.ReadAllText(FilePath)) ?? new Dictionary<string, Row>();
        }
        catch { return new Dictionary<string, Row>(); }
    }

    private static void Save(Dictionary<string, Row> data)
    {
        try
        {
            File.WriteAllText(FilePath,
                System.Text.Json.JsonSerializer.Serialize(data, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }),
                new System.Text.UTF8Encoding(false));
        }
        catch { }
    }

    public static void Record(string strategy, bool ok, long ms)
    {
        lock (Gate)
        {
            var all = Load();
            if (!all.TryGetValue(strategy, out var row)) { row = new Row(); all[strategy] = row; }
            row.Attempts++;
            if (ok) row.Successes++;
            row.AvgMs = row.AvgMs == 0 ? ms : (row.AvgMs * (row.Attempts - 1) + ms) / row.Attempts;
            row.LastUsed = DateTime.Now;
            Save(all);
        }
    }

    public static Row? Get(string strategy)
    {
        var all = Load();
        return all.TryGetValue(strategy, out var row) ? row : null;
    }

    public static string Describe()
    {
        var all = Load();
        if (all.Count == 0) return "статистики пока нет — она появится после первых подборов";
        return string.Join("\n", all.OrderByDescending(kv => kv.Value.Attempts).Take(10).Select(kv =>
        {
            var r = kv.Value;
            var rate = r.Attempts == 0 ? 0 : r.Successes * 100.0 / r.Attempts;
            return $"{kv.Key,-34} {r.Successes}/{r.Attempts} ({rate:0}%), {r.AvgMs:0} мс";
        }));
    }
}
