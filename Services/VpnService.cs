using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>
/// Универсальная поддержка VPN: Nokron умеет запустить любое установленное
/// VPN-приложение (из списка известных или по пользовательскому пути) и
/// показывает состояние туннеля по сетевым адаптерам.
/// </summary>
public class VpnService
{
    public Action<string> Log { get; set; } = _ => { };

    /// <summary>Известные VPN-клиенты и их типовые пути установки.</summary>
    public static readonly (string Name, string[] Paths)[] Known =
    {
        ("Amnezia VPN", new[] { @"C:\Program Files\AmneziaVPN\AmneziaVPN.exe", @"C:\Program Files (x86)\AmneziaVPN\AmneziaVPN.exe" }),
        ("WireGuard", new[] { @"C:\Program Files\WireGuard\wireguard.exe", @"C:\Program Files (x86)\WireGuard\wireguard.exe" }),
        ("OpenVPN GUI", new[] { @"C:\Program Files\OpenVPN\bin\openvpn-gui.exe", @"C:\Program Files\OpenVPN\openvpn-gui.exe" }),
        ("NordVPN", new[] { @"C:\Program Files\NordVPN\NordVPN.exe", @"C:\Program Files (x86)\NordVPN\NordVPN.exe" }),
        ("ExpressVPN", new[] { @"C:\Program Files\ExpressVPN\ExpressVPN.exe", @"C:\Program Files (x86)\ExpressVPN\ExpressVPN.exe" }),
        ("ProtonVPN", new[] { @"C:\Program Files\Proton\VPN\ProtonVPN.exe", @"C:\Program Files (x86)\ProtonVPN\ProtonVPN.exe" }),
        ("Windscribe", new[] { @"C:\Program Files\Windscribe\Windscribe.exe", @"C:\Program Files (x86)\Windscribe\Windscribe.exe" }),
        ("Tailscale", new[] { @"C:\Program Files\Tailscale\tailscale-ipn.exe" }),
        ("Outline", new[] { @"C:\Program Files\Outline\Outline.exe", @"C:\Program Files (x86)\Outline\Outline.exe" }),
        ("Mullvad", new[] { @"C:\Program Files\Mullvad VPN\Mullvad VPN.exe" }),
        ("Surfshark", new[] { @"C:\Program Files\Surfshark\Surfshark.exe" }),
    };

    /// <summary>Выбранный пользователем VPN (имя из списка или путь к exe).</summary>
    public string Selected { get; set; } = "Amnezia VPN";

    /// <summary>Путь к пользовательскому exe, если Selected — это путь.</summary>
    public string CustomExe { get; set; } = string.Empty;

    public bool Installed => ResolveExe() != null;

    public string ExePath()
    {
        var p = ResolveExe();
        return p ?? string.Empty;
    }

    private string? ResolveExe()
    {
        // пользовательский путь имеет приоритет
        if (!string.IsNullOrWhiteSpace(CustomExe) && File.Exists(CustomExe))
            return CustomExe;

        foreach (var (name, paths) in Known)
        {
            if (!string.IsNullOrWhiteSpace(Selected) && !name.Equals(Selected, StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var path in paths)
                if (File.Exists(path)) return path;
        }

        if (File.Exists(Selected)) return Selected;
        return null;
    }

    /// <summary>Какой VPN активен сейчас (по сетевым адаптерам и процессам).</summary>
    public bool IsConnected()
    {
        try
        {
            return VpnDetector.ActiveVpns().Count > 0;
        }
        catch { return false; }
    }

    /// <summary>Запуск VPN-приложения.</summary>
    public void Launch()
    {
        var exe = ResolveExe();
        if (exe == null)
        {
            Log("[ERR] VPN: выбранное приложение не найдено");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo { FileName = exe, UseShellExecute = true });
            Log($"[{DateTime.Now:HH:mm:ss}] VPN: запущено {Path.GetFileName(exe)}");
        }
        catch (Exception ex)
        {
            Log($"[ERR] VPN: {ex.Message}");
        }
    }

    public string StatusText()
    {
        var active = VpnDetector.ActiveVpns();
        if (active.Count > 0) return "VPN активен (" + string.Join(", ", active.Take(2)) + ")";
        var exe = ResolveExe();
        return exe == null ? "VPN не выбран: нажмите, чтобы настроить" : "VPN выключен: нажмите, чтобы запустить " + Path.GetFileName(exe);
    }
}
