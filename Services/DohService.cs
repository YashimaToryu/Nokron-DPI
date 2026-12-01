using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>
/// ECH (Encrypted Client Hello) и защищённый DNS.
/// Сама программа не умеет включать ECH — это делает браузер. Nokron создаёт условия:
/// поднимает DoH (чтобы провайдер не подменил ключ ECH) и проверяет, что ключи ECH
/// реально публикуются в HTTPS/SVCB-записях DNS.
/// </summary>
public class DohService
{
    public Action<string> Log { get; set; } = _ => { };

    public const string DohUrl = "https://cloudflare-dns.com/dns-query";
    public const string BrowserTestUrl = "https://www.cloudflare.com/ssl/encrypted-sni/";

    private static readonly HttpClient Http = CreateClient();
    private static HttpClient CreateClient()
    {
        var c = new HttpClient(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(8) });
        c.Timeout = TimeSpan.FromSeconds(12);
        c.DefaultRequestHeaders.TryAddWithoutValidation("accept", "application/dns-json");
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Nokron");
        return c;
    }

    public bool IsWindows11OrNewer => Environment.OSVersion.Version.Build >= 22000;

    /// <summary>Какие DNS-серверы сейчас прописаны.</summary>
    public string CurrentDns() => DnsCheck.ReadDnsServers();

    /// <summary>Включён ли DoH у системного резолвера.</summary>
    public string DohState()
    {
        try
        {
            var psi = new ProcessStartInfo("netsh.exe", "dns show encryption")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Nokron.Services.Enc.Oem,
                StandardErrorEncoding = Nokron.Services.Enc.Oem,
            };
            using var p = Process.Start(psi)!;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(4000);
            if (string.IsNullOrWhiteSpace(text)) return "команда недоступна (нужен Windows 11)";
            // не разбираем текст (кодировка консоли разная), а проверяем факты
            var hasServer = text.Contains("1.1.1.1", StringComparison.Ordinal);
            var hasTemplate = text.Contains("https", StringComparison.OrdinalIgnoreCase) ||
                              text.Contains("DoH", StringComparison.OrdinalIgnoreCase);
            return hasServer && hasTemplate
                ? "DoH включён для 1.1.1.1 (Cloudflare)"
                : hasServer ? "DNS 1.1.1.1 задан, шифрование не включено" : "DoH не настроен";
        }
        catch { return "не удалось узнать"; }
    }

    /// <summary>Активный адаптер (без VPN-туннелей).</summary>
    private static string? ActiveAdapter()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                var n = (ni.Name + " " + ni.Description).ToLowerInvariant();
                if (n.Contains("vpn") || n.Contains("wireguard") || n.Contains("tunnel")) continue;
                if (ni.GetIPProperties().GatewayAddresses.Count == 0) continue;
                return ni.Name;
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Включает защищённый DNS так, чтобы это не сломало интернет:
    /// 1) не трогает VPN (при активном VPN DNS менять нельзя — там свой резолвер);
    /// 2) после смены проверяет, что имена реально резолвятся;
    /// 3) если резолв не работает — сразу откатывает всё назад.
    /// </summary>
    public async Task<(bool Ok, string Message)> EnableDohAsync()
    {
        if (VpnDetector.ActiveVpns().Count > 0)
            return (false, "Включён VPN. Менять DNS нельзя: у VPN свой резолвер, и смена DNS на адаптере обрывает интернет. " +
                           "Отключите VPN, включите DoH, затем снова включите VPN.");

        var adapter = ActiveAdapter();
        if (adapter == null) return (false, "Не найден активный сетевой адаптер.");

        var before = await CurrentDnsOfAsync(adapter);
        var steps = new List<string>();
        try
        {
            var (ok1, out1) = await Netsh($"interface ipv4 set dnsservers name=\"{adapter}\" static 1.1.1.1 primary");
            if (!ok1) return (false, "Не удалось задать DNS: " + FirstLine(out1));
            steps.Add("DNS 1.1.1.1 / 1.0.0.1 задан на " + adapter);
            await Netsh($"interface ipv4 add dnsservers name=\"{adapter}\" address=1.0.0.1 index=2");

            if (IsWindows11OrNewer)
            {
                var (ok2, _) = await Netsh($"dns add encryption server=1.1.1.1 dohtemplate={DohUrl} autoupgrade=yes");
                steps.Add(ok2 ? "шифрование DNS (DoH) включено" : "DoH-шаблон не применился, DNS работает без шифрования");
                await Netsh($"dns add encryption server=1.0.0.1 dohtemplate={DohUrl} autoupgrade=yes");
            }

            await Netsh("interface ipconfig flushdns");

            // проверка: имена должны резолвиться
            await Task.Delay(1200);
            var okResolve = await VerifyResolveAsync();
            if (!okResolve)
            {
                await RollbackAsync(adapter, before);
                return (false, "После смены DNS имена перестали резолвиться — всё возвращено как было. " +
                               "Скорее всего, 1.1.1.1 недоступен у вашего провайдера или через текущий VPN.");
            }

            var msg = string.Join("; ", steps) + ". Проверено: имена резолвятся.";
            Log($"[{DateTime.Now:HH:mm:ss}] ECH/DoH: {msg}");
            return (true, msg + " Теперь проверьте ECH и перезапустите браузер.");
        }
        catch (Exception ex)
        {
            await RollbackAsync(adapter, before);
            Log($"[ERR] DoH: {ex.Message}");
            return (false, "Ошибка включения DoH: " + ex.Message + ". Настройки DNS возвращены.");
        }
    }

    private static async Task<bool> VerifyResolveAsync()
    {
        foreach (var host in new[] { "www.google.com", "ya.ru" })
        {
            try
            {
                var addrs = await System.Net.Dns.GetHostAddressesAsync(host);
                if (addrs.Length > 0) return true;
            }
            catch { }
        }
        return false;
    }

    /// <summary>Возврат DNS к прежнему состоянию.</summary>
    private async Task RollbackAsync(string adapter, string before)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(before) || before.Equals("dhcp", StringComparison.OrdinalIgnoreCase))
            {
                await Netsh($"interface ipv4 set dnsservers name=\"{adapter}\" dhcp");
            }
            else
            {
                var parts = before.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (parts.Length > 0)
                {
                    await Netsh($"interface ipv4 set dnsservers name=\"{adapter}\" static {parts[0]} primary");
                    for (int i = 1; i < parts.Length; i++)
                        await Netsh($"interface ipv4 add dnsservers name=\"{adapter}\" address={parts[i]} index={i + 1}");
                }
            }
            await Netsh("interface ipconfig flushdns");
            Log($"[{DateTime.Now:HH:mm:ss}] DNS возвращён: {(string.IsNullOrWhiteSpace(before) ? "автоматически" : before)}");
        }
        catch { }
    }

    /// <summary>Текущие DNS-серверы конкретного адаптера (для отката).</summary>
    private static async Task<string> CurrentDnsOfAsync(string adapter)
    {
        var (ok, output) = await Netsh("interface ipv4 show dnsservers");
        if (!ok) return "dhcp";
        var lines = output.Split('\n');
        var inBlock = false;
        var servers = new List<string>();
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Contains("\"", StringComparison.Ordinal))
            {
                // заголовок вида: "Настройка DNS для интерфейса Ethernet"
                inBlock = line.Contains(adapter, StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (inBlock && System.Text.RegularExpressions.Regex.IsMatch(line, @"^(\d{1,3}\.){3}\d{1,3}"))
                servers.Add(line);
        }
        return servers.Count > 0 ? string.Join(",", servers) : "dhcp";
    }

    public async Task<(bool Ok, string Message)> RestoreDnsAsync()
    {
        var adapter = ActiveAdapter();
        if (adapter == null) return (false, "Не найден активный сетевой адаптер.");
        var (ok, output) = await Netsh($"interface ipv4 set dnsservers name=\"{adapter}\" dhcp");
        Log($"[{DateTime.Now:HH:mm:ss}] DNS возвращён на автоматический: {(ok ? "ок" : output)}");
        return (ok, ok ? "DNS снова получается автоматически от провайдера." : "Не удалось вернуть автоматический DNS: " + FirstLine(output));
    }

    /// <summary>
    /// Проверка, что сервер публикует ключ ECH в HTTPS/SVCB-записи.
    /// Именно этот ключ браузер получает по защищённому DNS и потом шифрует имя сайта.
    /// </summary>
    public async Task<(bool Ok, string Message)> CheckEchAsync(params string[] domains)
    {
        if (domains.Length == 0) domains = new[] { "crypto.cloudflare.com", "defo.ie", "discord.com", "youtube.com" };
        var results = new List<string>();
        var any = false;

        foreach (var domain in domains)
        {
            try
            {
                var url = $"{DohUrl}?name={domain}&type=HTTPS";
                var json = await Http.GetStringAsync(url);
                using var doc = JsonDocument.Parse(json);
                var hasEch = false;
                if (doc.RootElement.TryGetProperty("Answer", out var answers))
                {
                    foreach (var ans in answers.EnumerateArray())
                    {
                        var data = ans.TryGetProperty("data", out var d) ? d.GetString() ?? "" : "";
                        if (data.Contains("ech=", StringComparison.OrdinalIgnoreCase) ||
                            data.Contains("echconfig", StringComparison.OrdinalIgnoreCase))
                        {
                            hasEch = true;
                            break;
                        }
                    }
                }
                results.Add($"{domain}: {(hasEch ? "ключ ECH есть ✓" : "ключа ECH нет —")}");
                if (hasEch) any = true;
            }
            catch (Exception ex)
            {
                results.Add($"{domain}: ошибка запроса ({ex.Message})");
            }
        }

        var msg = string.Join(" · ", results);
        Log($"[{DateTime.Now:HH:mm:ss}] ECH-ключи: {msg}");
        return (any, msg);
    }

    /// <summary>
    /// Проверка «живьём»: доступны ли сайты с включённым ECH при текущей стратегии.
    /// Если DPI режет рукопожатие с ECH, именно эти домены отваливаются первыми.
    /// </summary>
    public async Task<(bool Ok, string Message)> TestEchSitesAsync()
    {
        var targets = new[] { "crypto.cloudflare.com", "defo.ie" };
        var parts = new List<string>();
        var anyOk = false;

        foreach (var host in targets)
        {
            var (ok, ms, err) = await TlsProbe.HandshakeAsync(host, 443, 6000);
            if (ok)
            {
                anyOk = true;
                parts.Add($"{host}: TLS ок, {ms} мс ✓");
            }
            else
            {
                parts.Add($"{host}: не прошло ({err}) —");
            }
        }

        var msg = string.Join(" · ", parts);
        Log($"[{DateTime.Now:HH:mm:ss}] ECH-сайты: {msg}");
        return (anyOk, msg);
    }

    private static async Task<(bool Ok, string Output)> Netsh(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh.exe", args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Nokron.Services.Enc.Oem,
                StandardErrorEncoding = Nokron.Services.Enc.Oem,
            };
            using var p = Process.Start(psi)!;
            var text = await p.StandardOutput.ReadToEndAsync();
            text += await p.StandardError.ReadToEndAsync();
            var exited = await Task.Run(() => p.WaitForExit(10000));
            if (!exited) { try { p.Kill(true); } catch { } return (false, "таймаут"); }
            return (p.ExitCode == 0, text.Trim());
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "(нет вывода)";
        var l = text.Split('\n').FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? text;
        return l.Trim();
    }
}
