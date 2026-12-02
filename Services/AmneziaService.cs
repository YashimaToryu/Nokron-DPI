using System;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>
/// Amnezia VPN: у клиента нет публичного CLI, поэтому Nokron запускает
/// установленное приложение (само подключит последнюю локацию) и следит
/// за состоянием туннеля по сетевому адаптеру WireGuard "AmneziaVPN".
/// </summary>
public class AmneziaService
{
    public Action<string> Log { get; set; } = _ => { };

    private static readonly string[] ExeCandidates =
    {
        @"C:\Program Files\AmneziaVPN\AmneziaVPN.exe",
        @"C:\Program Files (x86)\AmneziaVPN\AmneziaVPN.exe",
    };

    public bool Installed
    {
        get
        {
            foreach (var p in ExeCandidates)
                if (File.Exists(p)) return true;
            return false;
        }
    }

    public string ExePath()
    {
        foreach (var p in ExeCandidates)
            if (File.Exists(p)) return p;
        return ExeCandidates[0];
    }

    /// <summary>Туннель Amnezia поднят (адаптер WireGuard с именем AmneziaVPN в состоянии Up).</summary>
    public bool IsConnected()
    {
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel &&
                    ni.Name.Equals("AmneziaVPN", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (ni.Name.Contains("Amnezia", StringComparison.OrdinalIgnoreCase) &&
                    ni.Description.Contains("WireGuard", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        catch { }
        return false;
    }

    /// <summary>Запуск клиента Amnezia (пользователь выбирает локацию и подключает в его окне).</summary>
    public void Launch()
    {
        try
        {
            var exe = ExePath();
            if (!File.Exists(exe)) return;
            Process.Start(new ProcessStartInfo { FileName = exe, UseShellExecute = true });
            Log($"[{DateTime.Now:HH:mm:ss}] AmneziaVPN: клиент запущен.");
        }
        catch (Exception ex)
        {
            Log($"[ERR] AmneziaVPN: {ex.Message}");
        }
    }

    /// <summary>Статус для интерфейса.</summary>
    public string StatusText() => IsConnected() ? "Amnezia VPN активен" : "Amnezia VPN выключен";
}
