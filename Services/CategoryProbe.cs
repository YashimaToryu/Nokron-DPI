using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>Статистика задержек: среднее, p95, джиттер. Считается ядром на Rust.</summary>
public class LatencyStats
{
    public List<long> Samples { get; } = new();
    public int Failures { get; set; }

    private LatencySummary? _summary;
    private int _summaryFor = -1;

    /// <summary>Сводка по текущим замерам (кэшируется до изменения набора).</summary>
    public LatencySummary Summary
    {
        get
        {
            if (_summary == null || _summaryFor != Samples.Count)
            {
                _summary = RustBridge.LatencyStats(Samples);
                _summaryFor = Samples.Count;
            }
            return _summary;
        }
    }

    public long Avg => Samples.Count == 0 ? 0 : (long)Math.Round(Summary.Mean);
    public long Min => Summary.Min;
    public long Max => Summary.Max;
    public double Jitter => Summary.Jitter;

    /// <summary>95-й перцентиль: значение, ниже которого 95% замеров.</summary>
    public long P95 => Summary.P95;

    public int Successes => Samples.Count;
    public string Text => Samples.Count == 0 ? "—" : $"{Avg} мс (p95: {Summary.P95} мс)";
}

/// <summary>Замеры для трёх категорий: голос Discord (UDP), сервер игры (UDP/TCP), YouTube (TLS).</summary>
public static class CategoryProbe
{
    // UDP-RTT через STUN — честный прокси для «UDP-путь до голоса/игрового сервера».
    private static readonly (string Host, int Port)[] Stun =
    {
        ("stun.l.google.com", 19302),
        ("stun1.l.google.com", 19302),
    };

    public static async Task<LatencyStats> MeasureUdpAsync(int samples = 5, int timeoutMs = 2000, CancellationToken ct = default)
    {
        var stats = new LatencyStats();
        for (int i = 0; i < samples; i++)
        {
            ct.ThrowIfCancellationRequested();
            var ms = await StunRttAsync(timeoutMs);
            if (ms >= 0) stats.Samples.Add(ms);
            else stats.Failures++;
        }
        return stats;
    }

    private static async Task<long> StunRttAsync(int timeoutMs)
    {
        foreach (var (host, port) in Stun)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var udp = new UdpClient();
                var request = BuildStun();
                await udp.SendAsync(request, request.Length, host, port);
                using var cts = new CancellationTokenSource(timeoutMs);
                var task = udp.ReceiveAsync(cts.Token).AsTask();
                var done = await Task.WhenAny(task, Task.Delay(timeoutMs));
                if (done != task) continue;
                var response = await task;
                sw.Stop();
                if (response.Buffer.Length >= 20 && response.Buffer[0] == 0x01) return sw.ElapsedMilliseconds;
            }
            catch { }
        }
        return -1;
    }

    private static byte[] BuildStun()
    {
        var buf = new byte[20];
        buf[0] = 0x00; buf[1] = 0x01;
        buf[4] = 0x21; buf[5] = 0x12; buf[6] = 0xA4; buf[7] = 0x42;
        var rnd = new Random();
        for (int i = 8; i < 20; i++) buf[i] = (byte)rnd.Next(256);
        return buf;
    }

    public static async Task<LatencyStats> MeasureTcpAsync(List<(string Host, int Port)> targets, int samples = 5, CancellationToken ct = default)
    {
        var stats = new LatencyStats();
        if (targets.Count == 0) return stats;
        for (int i = 0; i < samples; i++)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var (host, port) in targets)
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    using var tcp = new TcpClient();
                    using var cts = new CancellationTokenSource(3000);
                    await tcp.ConnectAsync(host, port, cts.Token);
                    sw.Stop();
                    stats.Samples.Add(sw.ElapsedMilliseconds);
                    break;
                }
                catch { stats.Failures++; }
            }
        }
        return stats;
    }

    public static async Task<LatencyStats> MeasureTlsAsync(string host, int samples = 5, CancellationToken ct = default)
    {
        var stats = new LatencyStats();
        for (int i = 0; i < samples; i++)
        {
            ct.ThrowIfCancellationRequested();
            var (ok, ms, _) = await TlsProbe.HandshakeAsync(host, 443, 5000);
            if (ok) stats.Samples.Add(ms);
            else stats.Failures++;
        }
        return stats;
    }
}

/// <summary>Результат одной категории в автоподборе.</summary>
public class CategoryResult
{
    public string Title { get; set; } = string.Empty;
    public string Icon { get; set; } = string.Empty;
    public bool Ok { get; set; }
    public LatencyStats Stats { get; set; } = new();
    public string Strategy { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;

    public string ValueText => Ok ? $"{Stats.Avg} мс (p95: {Stats.P95} мс)" : "не отвечает";
    public string Mark => Ok ? "✅" : "❌";
}
