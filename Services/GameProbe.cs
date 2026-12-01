using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>Результат проверки одного признака у стратегии.</summary>
public class CheckResult
{
    /// <summary>Подтверждено (реальная проверка прошла) либо частично (косвенный признак).</summary>
    public bool Ok { get; set; }

    /// <summary>Косвенный успех: UDP-путь живой, но серверы именно игры не проверены.</summary>
    public bool Partial { get; set; }

    public long Ms { get; set; }
    public string Note { get; set; } = string.Empty;

    public string Mark => Ok ? "✓" : Partial ? "~" : "—";
}

/// <summary>Строка матрицы: как конкретная стратегия справляется с игрой, YouTube и Discord.</summary>
public class GameStrategyReport
{
    public string FileName { get; set; } = string.Empty;
    public CheckResult Game { get; set; } = new();
    public CheckResult YouTube { get; set; } = new();
    public CheckResult Discord { get; set; } = new();

    public string GameText => Game.Mark + (Game.Ok || Game.Partial ? $" {Game.Ms} мс" : "");
    public string YoutubeText => YouTube.Mark + (YouTube.Ok ? $" {YouTube.Ms} мс" : "");
    public string DiscordText => Discord.Mark + (Discord.Ok ? $" {Discord.Ms} мс" : "");

    /// <summary>Игра весит больше всего, частичный результат — меньше.</summary>
    public int Score => (Game.Ok ? 100 : Game.Partial ? 40 : 0) + (YouTube.Ok ? 10 : 0) + (Discord.Ok ? 10 : 0);

    public string Verdict =>
        Game.Ok && YouTube.Ok && Discord.Ok ? "всё работает"
        : Game.Ok ? "игра подтверждена" + (YouTube.Ok || Discord.Ok ? ", медиа частично" : "")
        : Game.Partial ? "UDP живой, серверы игры не проверены"
        : YouTube.Ok && Discord.Ok ? "медиа работает, игра нет"
        : YouTube.Ok || Discord.Ok ? "медиа частично"
        : "не работает";
}

/// <summary>
/// Проверки доступности для подбора стратегии под игру.
/// TCP — обычный коннект, UDP — реальный STUN-запрос (единственный надёжный способ
/// проверить, что UDP-путь до игровых серверов живой).
/// </summary>
public static class GameProbe
{
    // Публичные STUN-серверы: ответ означает, что UDP наружу проходит.
    private static readonly (string Host, int Port)[] StunServers =
    {
        ("stun.l.google.com", 19302),
        ("stun1.l.google.com", 19302),
        ("stun.cloudflare.com", 3478),
    };

    private static readonly (string Name, string Url)[] WebTargets =
    {
        ("youtube", "https://www.youtube.com/generate_204"),
        ("discord", "https://discord.com/api/v9/gateway"),
    };

    /// <summary>STUN binding request: 20 байт, ответ = UDP наружу работает.</summary>
    public static async Task<CheckResult> StunAsync(int timeoutMs = 2500)
    {
        foreach (var (host, port) in StunServers)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                using var udp = new UdpClient();
                udp.Client.ReceiveTimeout = timeoutMs;
                var request = BuildStunRequest();
                await udp.SendAsync(request, request.Length, host, port);

                using var cts = new CancellationTokenSource(timeoutMs);
                var receiveTask = udp.ReceiveAsync(cts.Token).AsTask();
                var completed = await Task.WhenAny(receiveTask, Task.Delay(timeoutMs));
                if (completed != receiveTask) continue;

                var response = await receiveTask;
                sw.Stop();
                if (response.Buffer.Length >= 20 && response.Buffer[0] == 0x01 && response.Buffer[1] == 0x01)
                    return new CheckResult { Ok = true, Ms = sw.ElapsedMilliseconds, Note = "STUN " + host };
            }
            catch { }
        }
        return new CheckResult { Ok = false, Note = "UDP/STUN не отвечает" };
    }

    private static byte[] BuildStunRequest()
    {
        var buf = new byte[20];
        buf[0] = 0x00; buf[1] = 0x01;            // Binding Request
        buf[2] = 0x00; buf[3] = 0x00;            // length 0
        buf[4] = 0x21; buf[5] = 0x12; buf[6] = 0xA4; buf[7] = 0x42; // magic cookie
        var rnd = new Random();
        for (int i = 8; i < 20; i++) buf[i] = (byte)rnd.Next(256);   // transaction id
        return buf;
    }

    /// <summary>TCP-коннект до host:port — «жив ли сервер логина/матчмейкинга».</summary>
    public static async Task<CheckResult> TcpAsync(string host, int port, int timeoutMs = 2500)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(timeoutMs);
            await client.ConnectAsync(host, port, cts.Token);
            sw.Stop();
            return new CheckResult { Ok = client.Connected, Ms = sw.ElapsedMilliseconds, Note = host + ":" + port };
        }
        catch { return new CheckResult { Ok = false, Note = host + ":" + port + " недоступен" }; }
    }

    /// <summary>HTTPS-проверка (реальное чтение тела, чтобы «200 без данных» не считалось успехом).</summary>
    public static async Task<CheckResult> HttpAsync(string url, int timeoutMs = 6000)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                AllowAutoRedirect = true,
                ConnectTimeout = TimeSpan.FromSeconds(4),
                PooledConnectionLifetime = TimeSpan.Zero,
            };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMilliseconds(timeoutMs) };
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            if ((int)resp.StatusCode >= 500) return new CheckResult { Ok = false, Note = "HTTP " + (int)resp.StatusCode };
            await using var stream = await resp.Content.ReadAsStreamAsync();
            var buf = new byte[2048];
            var read = await stream.ReadAsync(buf);
            sw.Stop();
            var ok = read > 0 || (int)resp.StatusCode == 204;
            return new CheckResult { Ok = ok, Ms = sw.ElapsedMilliseconds, Note = ok ? "" : "пустой ответ" };
        }
        catch (Exception ex)
        {
            return new CheckResult { Ok = false, Note = ex is TaskCanceledException ? "таймаут" : ex.Message };
        }
    }

    /// <summary>Проверка YouTube и Discord одновременно.</summary>
    public static async Task<(CheckResult Youtube, CheckResult Discord)> MediaAsync()
    {
        var tasks = WebTargets.Select(t => HttpAsync(t.Url)).ToArray();
        var results = await Task.WhenAll(tasks);
        return (results[0], results[1]);
    }

    /// <summary>
    /// Проверка «работает ли игра»: сначала живые адреса её процесса (самый точный сигнал),
    /// если их нет — UDP-путь через STUN и доступность Steam.
    /// </summary>
    public static async Task<CheckResult> GameAsync(List<TargetSpec> liveTargets, bool preferUdp)
    {
        if (liveTargets.Count > 0)
        {
            var checks = await Task.WhenAll(liveTargets.Select(t => TcpAsync(t.Host, t.Port)));
            var best = checks.Where(c => c.Ok).OrderBy(c => c.Ms).FirstOrDefault();
            if (best != null) return best;
        }

        var stun = await StunAsync();
        if (stun.Ok)
        {
            stun.Ok = false;
            stun.Partial = true;
            stun.Note = "UDP-путь живой (STUN), но серверы игры не проверялись";
            return stun;
        }

        var steam = await TcpAsync("steamcommunity.com", 443);
        if (steam.Ok)
        {
            steam.Ok = false;
            steam.Partial = true;
            steam.Note = "Steam доступен, UDP не проверен";
            return steam;
        }

        return new CheckResult { Ok = false, Note = "нет доступа к серверам игры" };
    }

    /// <summary>Собирает живые TCP-адреса процесса игры (кроме веб-портов 80/443).</summary>
    public static async Task<List<TargetSpec>> LiveTargetsAsync(GameEntry game)
    {
        var result = new List<TargetSpec>();
        foreach (var proc in SteamLibrary.FindGameProcesses(game))
        {
            var endpoints = await NetConnections.GetRemoteEndpointsAsync(proc.Id);
            foreach (var e in endpoints)
            {
                if (e.Proto != "TCP") continue;
                if (e.Port is 80 or 443 or 8080 or 8443) continue;   // веб/CDN, не серверы игры
                if (result.Any(s => s.Host == e.Host && s.Port == e.Port)) continue;
                try { result.Add(TargetSpec.Parse(e.Text)); } catch { }
                if (result.Count >= 4) return result;
            }
        }
        return result;
    }
}
