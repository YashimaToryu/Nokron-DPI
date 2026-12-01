using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>
/// Режим «QUIC → TCP»: браузеры и часть игр используют QUIC (UDP 443), который DPI
/// анализирует хуже, но и ломает чаще. Блокируем исходящий UDP 443 правилом брандмауэра —
/// клиент сам откатывается на TCP (HTTP/2), где работает наш обход с дроблением.
/// Правило помечено Nokron_QUIC и снимается одной кнопкой.
/// </summary>
public class QuicModeService
{
    private const string RuleName = "Nokron_QUIC_block";
    public Action<string> Log { get; set; } = _ => { };

    /// <summary>Не блокировать QUIC для VPN-интерфейсов (правило вешается только на физический адаптер).</summary>
    public bool ExcludeVpn { get; set; }

    public async Task<(bool Ok, string Message)> EnableAsync()
    {
        await RemoveInternalAsync();   // на всякий случай без дублей

        var iface = string.Empty;
        if (ExcludeVpn)
        {
            var physical = PhysicalAdapter();
            if (!string.IsNullOrWhiteSpace(physical)) iface = $" interfacetype=lan";
        }

        var (ok, output) = await Netsh(
            $"advfirewall firewall add rule name=\"{RuleName}\" dir=out action=block protocol=UDP remoteport=443{iface}");
        if (!ok)
        {
            Log($"[ERR] QUIC: {FirstLine(output)}");
            return (false, "Не удалось создать правило: " + FirstLine(output));
        }
        var msg = ExcludeVpn
            ? "QUIC заблокирован только для локальной сети, VPN его пропускает. Перезапустите браузер."
            : "QUIC заблокирован — браузеры перейдут на TCP. Перезапустите браузер.";
        Log($"[{DateTime.Now:HH:mm:ss}] QUIC: {msg}");
        return (true, msg);
    }

    public async Task<(bool Ok, string Message)> DisableAsync()
    {
        await RemoveInternalAsync();
        var msg = "Блокировка QUIC снята, UDP 443 снова разрешён.";
        Log($"[{DateTime.Now:HH:mm:ss}] QUIC: {msg}");
        return (true, msg);
    }

    private static async Task RemoveInternalAsync()
    {
        await Netsh($"advfirewall firewall delete rule name=\"{RuleName}\"");
    }

    /// <summary>Активно ли правило и сколько TCP-соединений на 443 (доказательство, что трафик идёт TCP).</summary>
    public async Task<(bool Active, int TcpConnections, string Text)> StatusAsync()
    {
        var (_, output) = await Netsh("advfirewall firewall show rule name=all dir=out");
        var active = output.Contains(RuleName, StringComparison.OrdinalIgnoreCase);
        var tcp = CountEstablished443();

        var text = active
            ? $"QUIC заблокирован · трафик на TCP/443 (соединений: {tcp})"
            : $"QUIC разрешён · UDP/443 не заблокирован (TCP-соединений: {tcp})";
        return (active, tcp, text);
    }

    /// <summary>Сколько установленных TCP-соединений на порт 443 — живое доказательство перехода на TCP.</summary>
    public static int CountEstablished443()
    {
        try
        {
            var psi = new ProcessStartInfo("netstat.exe", "-ano")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, StandardErrorEncoding = Enc.Oem,
            };
            using var p = Process.Start(psi)!;
            var text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);

            var count = 0;
            foreach (var line in text.Split('\n'))
            {
                var trimmed = line.Trim();
                if (!trimmed.StartsWith("TCP", StringComparison.OrdinalIgnoreCase)) continue;
                if (!trimmed.Contains("ESTABLISHED", StringComparison.OrdinalIgnoreCase)) continue;
                var cols = trimmed.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (cols.Length < 3) continue;
                var remote = cols[2];
                var idx = remote.LastIndexOf(':');
                if (idx > 0 && remote.EndsWith(":443", StringComparison.Ordinal)) count++;
            }
            return count;
        }
        catch { return 0; }
    }

    private static string PhysicalAdapter()
    {
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                    or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;
                var n = (ni.Name + " " + ni.Description).ToLowerInvariant();
                if (n.Contains("vpn") || n.Contains("wireguard") || n.Contains("tunnel")) continue;
                return ni.Name;
            }
        }
        catch { }
        return string.Empty;
    }

    private static async Task<(bool Ok, string Output)> Netsh(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh.exe", args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Enc.Oem,
                StandardErrorEncoding = Enc.Oem,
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
        foreach (var l in text.Split('\n'))
            if (!string.IsNullOrWhiteSpace(l)) return l.Trim();
        return text.Trim();
    }
}
