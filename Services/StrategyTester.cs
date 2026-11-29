using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretGUI.Services;

public class StrategyTestResult
{
    public string FileName { get; set; } = string.Empty;
    public int Passed { get; set; }
    public int Total { get; set; }
    public long AvgMs { get; set; }
    public bool StartFailed { get; set; }
    public List<string> PassedHosts { get; } = new();

    public bool Success => !StartFailed && Total > 0 && Passed == Total;
    public bool Partial => !StartFailed && Passed > 0 && Passed < Total;

    public string Summary
    {
        get
        {
            if (StartFailed) return "не запустилась";
            if (Passed == 0) return "0 из " + Total + " — нет доступа";
            var hosts = string.Join(", ", PassedHosts);
            var mark = Success ? "✓" : "~";
            return $"{mark} {Passed}/{Total} ({AvgMs} мс): {hosts}";
        }
    }
}

/// <summary>
/// Автоподбор: последовательно включает каждую стратегию, проверяет доступность
/// заблокированных ресурсов и выбирает лучшую по числу успешных проверок и скорости.
/// </summary>
public class StrategyTester
{
    public Action<string> Log { get; set; } = _ => { };
    public Action<int, int, string>? Progress { get; set; }

    private readonly ZapretService _svc;

    // Проверочные адреса: контрольный (интернет вообще есть) + ресурсы, которые обычно режет DPI.
    private static readonly (string Url, string Name)[] Targets =
    {
        ("https://www.google.com/generate_204", "google"),
        ("https://www.youtube.com/generate_204", "youtube"),
        ("https://i.ytimg.com/vi/dQw4w9WgXcQ/hqdefault.jpg", "youtube-cdn"),
        ("https://discord.com/api/v9/gateway", "discord"),
        ("https://cdn.discordapp.com/embed/avatars/0.png", "discord-cdn"),
    };

    public StrategyTester(ZapretService svc) { _svc = svc; }

    public async Task<List<StrategyTestResult>> RunAllAsync(IReadOnlyList<string> strategies, CancellationToken ct)
    {
        var results = new List<StrategyTestResult>();
        for (int i = 0; i < strategies.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var name = strategies[i];
            Progress?.Invoke(i, strategies.Count, $"Проверяю {name} ({i + 1} из {strategies.Count})…");
            Log($"[{DateTime.Now:HH:mm:ss}] Автоподбор: тест «{name}» ({i + 1}/{strategies.Count})");
            var r = await TestOneAsync(name, ct);
            results.Add(r);
            Log($"[{DateTime.Now:HH:mm:ss}]   результат: {r.Summary}");
        }
        return results;
    }

    public async Task<StrategyTestResult> TestOneAsync(string strategy, CancellationToken ct)
    {
        var result = new StrategyTestResult { FileName = strategy, Total = Targets.Length };
        try
        {
            await _svc.StopAsync();
            ct.ThrowIfCancellationRequested();

            var started = await _svc.StartAsync(strategy);
            if (!started)
            {
                result.StartFailed = true;
                await _svc.StopAsync();
                return result;
            }

            // дать winws поднять фильтр WinDivert
            await Task.Delay(2500, ct);

            var tasks = Targets.Select(t => ProbeAsync(t.Url, t.Name, ct)).ToArray();
            var probeResults = await Task.WhenAll(tasks);

            long totalMs = 0;
            int counted = 0;
            for (int i = 0; i < probeResults.Length; i++)
            {
                if (probeResults[i].Ok)
                {
                    result.Passed++;
                    result.PassedHosts.Add(Targets[i].Name);
                    totalMs += probeResults[i].Ms;
                    counted++;
                }
            }
            result.AvgMs = counted > 0 ? totalMs / counted : 0;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Log($"[ERR] Тест «{strategy}»: {ex.Message}");
            result.StartFailed = true;
        }
        finally
        {
            try { await _svc.StopAsync(); } catch { }
        }
        return result;
    }

    private static async Task<(bool Ok, long Ms)> ProbeAsync(string url, string name, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = true,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                PooledConnectionLifetime = TimeSpan.Zero,
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(7));
            using var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if ((int)resp.StatusCode >= 500) { sw.Stop(); return (false, sw.ElapsedMilliseconds); }

            // Важно: DPI часто рвёт соединение уже после handshake — читаем реальный ответ,
            // чтобы «200, но пусто» не считалось успехом.
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            var buffer = new byte[4096];
            var read = await stream.ReadAsync(buffer, cts.Token);
            sw.Stop();
            return (read > 0 || (int)resp.StatusCode == 204, sw.ElapsedMilliseconds);
        }
        catch
        {
            sw.Stop();
            return (false, sw.ElapsedMilliseconds);
        }
    }

    public static StrategyTestResult? PickBest(IEnumerable<StrategyTestResult> results)
    {
        return results
            .Where(r => r.Passed > 0)
            .OrderByDescending(r => r.Passed)
            .ThenBy(r => r.AvgMs)
            .FirstOrDefault();
    }

    /// <summary>Фоновая проверка доступности без включения наших стратегий.</summary>
    public async Task<(int Passed, int Total)> BaselineAsync(CancellationToken ct)
    {
        var tasks = Targets.Select(t => ProbeAsync(t.Url, t.Name, ct)).ToArray();
        var res = await Task.WhenAll(tasks);
        return (res.Count(r => r.Ok), res.Length);
    }

    /// <summary>
    /// Подбор стратегии под конкретный адрес (сайт или игровой сервер host:port):
    /// включает каждую стратегию, проверяет именно этот адрес и запоминает результат.
    /// </summary>
    public async Task<List<CustomTargetResult>> RunForTargetAsync(
        IReadOnlyList<string> strategies, TargetSpec spec, CancellationToken ct)
        => await RunForTargetsAsync(strategies, new[] { spec }, ct);

    /// <summary>
    /// Подбор стратегии под набор адресов (например серверы игры): стратегия считается рабочей,
    /// если открылся хотя бы один из адресов.
    /// </summary>
    public async Task<List<CustomTargetResult>> RunForTargetsAsync(
        IReadOnlyList<string> strategies, IReadOnlyList<TargetSpec> specs, CancellationToken ct)
    {
        var results = new List<CustomTargetResult>();
        if (specs.Count == 0) return results;
        var label = specs.Count == 1 ? specs[0].Description : $"{specs.Count} адрес(ов) игры";

        for (int i = 0; i < strategies.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var name = strategies[i];
            Progress?.Invoke(i, strategies.Count, $"Проверяю {name} ({i + 1} из {strategies.Count}) — {label}…");
            Log($"[{DateTime.Now:HH:mm:ss}] Подбор под {label}: тест «{name}» ({i + 1}/{strategies.Count})");

            var r = new CustomTargetResult { FileName = name, Target = label };
            try
            {
                await _svc.StopAsync();
                var started = await _svc.StartAsync(name);
                if (!started)
                {
                    r.Error = "стратегия не запустилась";
                }
                else
                {
                    await Task.Delay(1400, ct);
                    var tasks = specs.Select(s => TargetProbe.CheckAsync(s, ct)).ToArray();
                    var checks = await Task.WhenAll(tasks);
                    for (int k = 0; k < checks.Length; k++)
                    {
                        if (checks[k].Ok && (!r.Ok || checks[k].Ms < r.Ms))
                        {
                            r.Ok = true;
                            r.Ms = checks[k].Ms;
                            r.Target = specs[k].Description;
                        }
                    }
                    if (!r.Ok) r.Error = checks.FirstOrDefault().Error;
                }
            }
            catch (OperationCanceledException) { await _svc.StopAsync(); throw; }
            catch (Exception ex) { r.Error = ex.Message; }
            finally
            {
                try { await _svc.StopAsync(); } catch { }
            }

            results.Add(r);
            Log($"[{DateTime.Now:HH:mm:ss}]   {(r.Ok ? $"РАБОТАЕТ ({r.Target})" : "не подошла")}" +
                (r.Ok ? $", {r.Ms} мс" : string.IsNullOrEmpty(r.Error) ? "" : " — " + r.Error));
        }
        return results;
    }

    public static CustomTargetResult? PickBestTarget(List<CustomTargetResult> results) =>
        results.Where(r => r.Ok).OrderBy(r => r.Ms).FirstOrDefault();
}

public class CustomTargetResult
{
    public string FileName { get; set; } = string.Empty;
    public string Target { get; set; } = string.Empty;
    public bool Ok { get; set; }
    public long Ms { get; set; }
    public string Error { get; set; } = string.Empty;

    public string Line => Ok
        ? $"{FileName} — работает, {Ms} мс"
        : $"{FileName} — не работает" + (string.IsNullOrEmpty(Error) ? "" : " (" + Error + ")");
}
