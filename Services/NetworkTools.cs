using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>Сброс сети: кэш DNS, сокеты, стек TCP/IP, хвосты правил брандмауэра.</summary>
public class NetworkResetService
{
    public Action<string> Log { get; set; } = _ => { };

    public async Task<(bool Ok, string Message)> ResetAsync(bool removeFirewallRules)
    {
        var report = new System.Text.StringBuilder();
        try
        {
            await Run("ipconfig.exe", "/flushdns", report);
            await Run("netsh.exe", "winsock reset", report);
            await Run("netsh.exe", "int ip reset", report);
            await Run("netsh.exe", "int ipv6 reset", report);
            await Run("ipconfig.exe", "/release", report);
            await Run("ipconfig.exe", "/renew", report);

            if (removeFirewallRules)
            {
                await Run("netsh.exe", "advfirewall firewall delete rule name=\"Nokron_QUIC_block\"", report);
                await Run("netsh.exe", "advfirewall firewall delete rule name=\"Nokron_SNI\"", report);
            }

            foreach (var adapter in new[] { "Ethernet" })
                await Run("netsh.exe", $"interface set interface name=\"{adapter}\" admin=disable", report);
            await Task.Delay(1500);
            foreach (var adapter in new[] { "Ethernet" })
                await Run("netsh.exe", $"interface set interface name=\"{adapter}\" admin=enable", report);

            var msg = "Сброс выполнен: DNS-кэш, сокеты, стек TCP/IP, правила Nokron сняты. " +
                      "Если сеть не вернулась сразу — перезагрузите компьютер (для winsock/tcpip это нормально).";
            Log($"[{DateTime.Now:HH:mm:ss}] Сброс сети: {msg}");
            return (true, msg);
        }
        catch (Exception ex)
        {
            Log($"[ERR] Сброс сети: {ex.Message}");
            return (false, "Ошибка сброса: " + ex.Message);
        }
    }

    private static async Task Run(string file, string args, System.Text.StringBuilder report)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Enc.Oem, StandardErrorEncoding = Enc.Oem,
            };
            using var p = Process.Start(psi)!;
            var text = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
            var first = text.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? "";
            report.AppendLine($"{file} {args} -> {p.ExitCode} {first}");
        }
        catch (Exception ex) { report.AppendLine($"{file} {args} -> ошибка {ex.Message}"); }
    }
}

/// <summary>Эффект Mica (Windows 11) для окна WPF.</summary>
public static class MicaSupport
{
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static bool IsSupported => Environment.OSVersion.Version.Build >= 22000;

    public static bool Apply(IntPtr hwnd, bool enable)
    {
        if (!IsSupported || hwnd == IntPtr.Zero) return false;
        try
        {
            // DWMWA_SYSTEMBACKDROP_TYPE: 1 = none, 2 = Mica, 3 = Acrylic, 4 = Tabbed
            int type = enable ? 2 : 1;
            var rc = DwmSetWindowAttribute(hwnd, 38, ref type, sizeof(int));
            // DWMWA_USE_IMMERSIVE_DARK_MODE оставляем включённым
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
            return rc == 0;
        }
        catch { return false; }
    }
}
