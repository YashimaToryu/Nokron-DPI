using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>
/// Маскировка SNI: вместо ECH (который в РФ блокируется) подставляем в фейковый
/// TLS-пакет имя разрешённого сайта-«донора». DPI видит обращение к Google/Яндекс
/// и пропускает пакет, а реальное соединение идёт к нужному серверу.
/// Здесь же — автоподбор донора: перебираем кандидатов и меряем, с каким
/// рукопожатие к заблокированному ресурсу проходит стабильнее.
/// </summary>
public class SniMaskService
{
    public Action<string> Log { get; set; } = _ => { };

    /// <summary>Популярные «доноры»: чем обычнее домен, тем меньше подозрений у DPI.</summary>
    public static readonly (string Domain, string Title)[] Candidates =
    {
        ("www.google.com", "Google"),
        ("ya.ru", "Яндекс"),
        ("vk.com", "ВКонтакте"),
        ("mail.ru", "Mail.ru"),
        ("cloudflare.com", "Cloudflare"),
        ("www.sberbank.ru", "Сбербанк"),
        ("www.wildberries.ru", "Wildberries"),
    };

    /// <summary>Цель проверки: ресурс, который обычно режут.</summary>
    private static readonly string[] Targets = { "discord.com", "www.youtube.com" };

    public class DonorResult
    {
        public string Donor { get; set; } = string.Empty;
        public int Successes { get; set; }
        public int Attempts { get; set; }
        public long P95 { get; set; }
        public long Avg { get; set; }

        public bool Ok => Successes > 0;
        public string Line => $"{Donor}: {Successes}/{Attempts}, p95 {P95} мс";
    }

    private readonly DpiService _svc;
    private readonly List<long> _latencies = new();

    public SniMaskService(DpiService svc) { _svc = svc; }

    /// <summary>Проверка одного донора: поднимаем стратегию с этим донором и меряем TLS.</summary>
    public async Task<DonorResult> TestDonorAsync(string donor, CancellationToken ct)
    {
        var result = new DonorResult { Donor = donor };
        var lat = new List<long>();

        _svc.FakeSniDonor = donor;
        var started = await _svc.StartAsync(DpiService.BuiltinSniStrategyName);
        if (!started)
        {
            result.Attempts = Targets.Length;
            await _svc.StopAsync();
            return result;
        }

        try
        {
            await Task.Delay(700, ct);
            foreach (var target in Targets)
            {
                ct.ThrowIfCancellationRequested();
                var (ok, ms, _) = await TlsProbe.HandshakeAsync(target, 443, 5000);
                result.Attempts++;
                if (ok)
                {
                    result.Successes++;
                    lat.Add(ms);
                }
            }
        }
        finally
        {
            await _svc.StopAsync();
            await Task.Delay(1200, ct);
        }

        if (lat.Count > 0)
        {
            result.Avg = (long)lat.Average();
            var sorted = lat.OrderBy(x => x).ToList();
            result.P95 = sorted[Math.Clamp((int)Math.Ceiling(sorted.Count * 0.95) - 1, 0, sorted.Count - 1)];
        }
        Log($"[{DateTime.Now:HH:mm:ss}] донор {result.Line}");
        return result;
    }

    /// <summary>Перебор всех кандидатов: выбираем лучший по числу успехов и задержке.</summary>
    public async Task<(string Best, List<DonorResult> All)> AutoPickAsync(CancellationToken ct)
    {
        var all = new List<DonorResult>();
        foreach (var (domain, title) in Candidates)
        {
            ct.ThrowIfCancellationRequested();
            Log($"[{DateTime.Now:HH:mm:ss}] проверяю донора «{title}» ({domain})…");
            var r = await TestDonorAsync(domain, ct);
            all.Add(r);
        }

        var best = all.Where(r => r.Ok)
                      .OrderByDescending(r => r.Successes)
                      .ThenBy(r => r.P95)
                      .FirstOrDefault();

        return (best?.Donor ?? Candidates[0].Domain, all);
    }

    /// <summary>Проверка текущего донора без перебора.</summary>
    public Task<DonorResult> VerifyAsync(string donor, CancellationToken ct) => TestDonorAsync(donor, ct);
}
