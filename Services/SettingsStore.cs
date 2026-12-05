using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace Nokron.Services;

public class AppSettings
{
    public int GameFilterMode { get; set; } = 0;
    public bool IpsetFilter { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool AutoCheckUpdates { get; set; } = true;
    public bool StartWithWindows { get; set; }
    public string CustomTarget { get; set; } = string.Empty;
    public string PreScript { get; set; } = string.Empty;
    public string PostScript { get; set; } = string.Empty;
    public bool RunPreScript { get; set; }
    public bool RunPostScript { get; set; }
    public bool ConfirmOnExit { get; set; } = true;
    public bool TestThroughVpn { get; set; }
    public bool AutoFailover { get; set; }
    public int QosThrottleMbps { get; set; } = 5;
    public bool QosThrottleEnabled { get; set; } = true;
    public bool QosReduceDesync { get; set; }
    public string SniDonor { get; set; } = "www.google.com";
    public bool QuicExcludeVpn { get; set; }
    public bool MicaEnabled { get; set; }
    public bool SafeGameMode { get; set; }
    public bool AutoGameWatch { get; set; } = true;
    public string ProviderName { get; set; } = "";
    public bool CascadeEnabled { get; set; } = true;
    public bool AutoHostlist { get; set; } = true;
    public int BestTtl { get; set; }
    public int MtuSize { get; set; } = 1500;
    public int PrivacyMode { get; set; }
    public string VpnSelected { get; set; } = "Amnezia VPN";
    public string VpnCustomExe { get; set; } = "";
    public bool AnonymizeReports { get; set; } = true;
    public bool PresentationMode { get; set; }
    public int LogDaysIndex { get; set; } = 1;
    public string ProviderDetected { get; set; } = "";
    public string AnticheatProcesses { get; set; } =
        "valorant.exe, vgc.exe, riotclient.exe, escapefromtarkov.exe, BEService.exe, EasyAntiCheat.exe, fortniteclient-win64-shipping.exe";
}

public static class SettingsStore
{
    private static string FilePath => AppPaths.SettingsFile;

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new AppSettings();
            var json = File.ReadAllText(FilePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
        }
        catch { return new AppSettings(); }
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            var json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(FilePath, json, new UTF8Encoding(false));
        }
        catch { }
    }
}