using System;
using System.Diagnostics;
using System.Net.Sockets;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Nokron.Services;

public enum TargetKind { Http, Tcp }

/// <summary>
/// Адрес для проверки: http(s)-ссылка либо host:port (игровой сервер / любой TCP-сервис).
/// </summary>
public class TargetSpec
{
    public string Raw { get; private init; } = string.Empty;
    public TargetKind Kind { get; private init; }
    public string Url { get; private init; } = string.Empty;
    public string Host { get; private init; } = string.Empty;
    public int Port { get; private init; }

    public string Description => Kind == TargetKind.Http ? $"HTTPS {Host}" : $"TCP {Host}:{Port}";

    public static TargetSpec Parse(string input)
    {
        var s = (input ?? string.Empty).Trim().Trim('"', '\'');
        if (s.Length == 0) throw new ArgumentException("Пустой адрес");

        // Основной разбор — быстрым ядром на Rust; C#-логика ниже остаётся резервом.
        var fast = RustBridge.ParseTarget(s);
        if (fast != null)
        {
            if (!string.IsNullOrEmpty(fast.Error)) throw new ArgumentException(fast.Error);
            if (!string.IsNullOrEmpty(fast.Host))
            {
                if (fast.Kind == "tcp")
                    return new TargetSpec { Raw = s, Kind = TargetKind.Tcp, Host = fast.Host, Port = fast.Port };
                return new TargetSpec { Raw = s, Kind = TargetKind.Http, Url = fast.Url, Host = fast.Host, Port = fast.Port };
            }
        }

        if (Regex.IsMatch(s, @"^https?://", RegexOptions.IgnoreCase))
        {
            var uri = new Uri(s);
            var https = uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
            if (uri.Port <= 0) throw new ArgumentException("Не удалось определить порт");
            return new TargetSpec
            {
                Raw = s,
                Kind = https ? TargetKind.Http : TargetKind.Http,
                Url = s,
                Host = uri.Host,
                Port = uri.Port,
            };
        }

        // host:port (в т.ч. 1.2.3.4:27015)
        var m = Regex.Match(s, @"^(?<host>[^:/\s]+):(?<port>\d{1,5})$");
        if (m.Success)
        {
            var port = int.Parse(m.Groups["port"].Value);
            if (port is < 1 or > 65535) throw new ArgumentException("Порт вне диапазона 1-65535");
            return new TargetSpec { Raw = s, Kind = TargetKind.Tcp, Host = m.Groups["host"].Value, Port = port };
        }

        // просто домен/адрес
        if (s.Contains(' ') || !s.Contains('.')) throw new ArgumentException("Не похоже на адрес сайта или host:port");
        return new TargetSpec { Raw = s, Kind = TargetKind.Http, Url = "https://" + s, Host = s, Port = 443 };
    }
}

public static class TargetProbe
{
    private static HttpClient NewClient() =>
        new(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.Zero,
        })
        { Timeout = TimeSpan.FromSeconds(6) };

    public static async Task<(bool Ok, long Ms, string Error)> CheckAsync(TargetSpec spec, CancellationToken ct)
    {
        return spec.Kind == TargetKind.Http ? await HttpAsync(spec, ct) : await TcpAsync(spec, ct);
    }

    private static async Task<(bool Ok, long Ms, string Error)> HttpAsync(TargetSpec spec, CancellationToken ct)
    {
        // Основная проверка — ядро на Rust (TLS + запрос + разбор ответа), без накладных расходов .NET.
        var fast = await Task.Run(() => RustBridge.HttpProbe(spec.Host, spec.Port, 7000), ct);
        if (fast != null) return (fast.Ok, fast.Ms, fast.Error);

        var sw = Stopwatch.StartNew();
        try
        {
            using var client = NewClient();
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(7));
            using var resp = await client.GetAsync(spec.Url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if ((int)resp.StatusCode >= 500) { sw.Stop(); return (false, sw.ElapsedMilliseconds, "HTTP " + (int)resp.StatusCode); }
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            var buf = new byte[4096];
            var read = await stream.ReadAsync(buf, cts.Token);
            sw.Stop();
            var ok = read > 0 || (int)resp.StatusCode == 204;
            return (ok, sw.ElapsedMilliseconds, ok ? "" : "пустой ответ");
        }
        catch (TaskCanceledException) { sw.Stop(); return (false, sw.ElapsedMilliseconds, "таймаут"); }
        catch (Exception ex) { sw.Stop(); return (false, sw.ElapsedMilliseconds, Short(ex)); }
    }

    private static async Task<(bool Ok, long Ms, string Error)> TcpAsync(TargetSpec spec, CancellationToken ct)
    {
        // Основная проверка — ядро на Rust.
        var fast = await Task.Run(() => RustBridge.TcpProbe(spec.Host, spec.Port, 5000), ct);
        if (fast != null) return (fast.Ok, fast.Ms, fast.Error);

        var sw = Stopwatch.StartNew();
        try
        {
            using var client = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(5));
            await client.ConnectAsync(spec.Host, spec.Port, cts.Token);
            sw.Stop();
            return (client.Connected, sw.ElapsedMilliseconds, client.Connected ? "" : "нет соединения");
        }
        catch (TaskCanceledException) { sw.Stop(); return (false, sw.ElapsedMilliseconds, "таймаут"); }
        catch (Exception ex) { sw.Stop(); return (false, sw.ElapsedMilliseconds, Short(ex)); }
    }

    private static string Short(Exception ex)
    {
        var msg = ex.InnerException?.Message ?? ex.Message;
        return msg.Length > 90 ? msg.Substring(0, 90) + "…" : msg;
    }
}