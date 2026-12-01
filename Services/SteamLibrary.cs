using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace Nokron.Services;

public class GameEntry
{
    public int AppId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string InstallDir { get; set; } = string.Empty;
    public string LibraryPath { get; set; } = string.Empty;

    public string Display => Name + "  (appid " + AppId + ")";
    public string SteamUrl => "steam://rungameid/" + AppId;
}

/// <summary>Найденное сетевое подключение процесса игры.</summary>
public class NetEndpoint
{
    public string Proto { get; init; } = "TCP";
    public string Host { get; init; } = string.Empty;
    public int Port { get; init; }
    public string Text => Host + ":" + Port;
    public bool IsWeb => Port == 80 || Port == 443 || Port == 8080 || Port == 8443;
    public override string ToString() => Proto + " " + Text;
}

/// <summary>Ищет установленные игры Steam в библиотеках.</summary>
public static class SteamLibrary
{
    public static string? FindSteamPath()
    {
        foreach (var key in new[]
        {
            @"HKEY_CURRENT_USER\Software\Valve\Steam",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Valve\Steam",
        })
        {
            try
            {
                var v = Microsoft.Win32.Registry.GetValue(key, "SteamPath", null) as string
                     ?? Microsoft.Win32.Registry.GetValue(key, "InstallPath", null) as string;
                if (!string.IsNullOrWhiteSpace(v) && Directory.Exists(v)) return v;
            }
            catch { }
        }
        foreach (var guess in new[] { @"C:\Program Files (x86)\Steam", @"C:\Program Files\Steam", @"D:\Steam", @"D:\SteamLibrary" })
            if (Directory.Exists(Path.Combine(guess, "steamapps"))) return guess;
        return null;
    }

    public static List<string> GetLibraries()
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var steam = FindSteamPath();
        if (steam == null) return result;

        void Add(string path)
        {
            string full;
            try { full = Path.GetFullPath(path).TrimEnd('\\', '/'); }
            catch { return; }
            if (!Directory.Exists(Path.Combine(full, "steamapps"))) return;
            if (seen.Add(full)) result.Add(full);
        }

        Add(steam);

        var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdf))
        {
            try
            {
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                    Add(m.Groups[1].Value.Replace("\\\\", "\\").Replace("/", "\\"));
            }
            catch { }
        }
        return result;
    }

    /// <summary>Приложения Steam, которые не являются играми и не должны попадать в список.</summary>
    private static readonly HashSet<int> NonGameAppIds = new()
    {
        228980,   // Steamworks Common Redistributables
        431960,   // Wallpaper Engine
        404790,   // Godot Engine
        250820,   // SteamVR
        1391110,  // Steam Linux Runtime
        1070560,  // Steam Linux Runtime - Soldier
        1628350,  // Steam Linux Runtime - Sniper
        365670,   // Blender
    };

    private static readonly string[] NonGameNameParts =
    {
        "steamworks common", "wallpaper engine", "godot engine", "steamvr", "linux runtime",
        "redistributable", "dedicated server", "soundtrack", "blender", "proton",
        "steam audio", "sdk", "tool",
    };

    private static bool IsNotAGame(int appId, string name)
    {
        if (NonGameAppIds.Contains(appId)) return true;
        foreach (var part in NonGameNameParts)
            if (name.Contains(part, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static List<GameEntry> GetInstalledGames()
    {
        var games = new List<GameEntry>();
        foreach (var lib in GetLibraries())
        {
            var appsDir = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(appsDir)) continue;
            IEnumerable<string> manifests;
            try { manifests = Directory.GetFiles(appsDir, "appmanifest_*.acf"); }
            catch { continue; }

            foreach (var file in manifests)
            {
                try
                {
                    var acf = File.ReadAllText(file);
                    var name = Value(acf, "name");
                    var appId = Value(acf, "appid");
                    var dir = Value(acf, "installdir");
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(appId)) continue;
                    if (!int.TryParse(appId, out var id)) continue;

                    var install = string.IsNullOrWhiteSpace(dir) ? string.Empty : Path.Combine(appsDir, "common", dir);
                    if (IsNotAGame(id, name)) continue;
                    games.Add(new GameEntry { AppId = id, Name = name, InstallDir = install, LibraryPath = lib });
                }
                catch { }
            }
        }

        var unique = new Dictionary<int, GameEntry>();
        foreach (var g in games)
            if (!unique.ContainsKey(g.AppId)) unique[g.AppId] = g;
        return unique.Values.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static string Value(string acf, string key)
    {
        var m = Regex.Match(acf, "\"" + key + "\"\\s+\"([^\"]*)\"", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : string.Empty;
    }

    /// <summary>
    /// Процессы игры. Ищем по каталогу установки и по именам exe во всех подпапках:
    /// у части игр (например, ELDEN RING) исполняемый файл лежит в Game/,
    /// а EAC-защищённые процессы вообще не отдают путь (MainModule недоступен).
    /// </summary>
    public static List<Process> FindGameProcesses(GameEntry game)
    {
        var result = new List<Process>();
        var root = game.InstallDir.TrimEnd('\\');
        var exeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            if (Directory.Exists(root))
            {
                foreach (var f in Directory.EnumerateFiles(root, "*.exe", SearchOption.AllDirectories))
                {
                    var name = Path.GetFileNameWithoutExtension(f);
                    if (name.Contains("unins", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.Contains("crash", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.Contains("vcredist", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.Contains("dxsetup", StringComparison.OrdinalIgnoreCase)) continue;
                    exeNames.Add(name);
                }
            }
        }
        catch { }

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                string? path = null;
                try { path = p.MainModule?.FileName; } catch { }

                var matched = false;
                if (!string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(root) &&
                    path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    matched = true;

                if (!matched && exeNames.Contains(p.ProcessName)) matched = true;

                if (matched) result.Add(p);
                else p.Dispose();
            }
            catch { try { p.Dispose(); } catch { } }
        }
        return result;
    }
}

/// <summary>Сетевые подключения процесса (через netstat -ano) — с указанием протокола.</summary>
public static class NetConnections
{
    public static async Task<List<NetEndpoint>> GetRemoteEndpointsAsync(int pid)
    {
        var result = new List<NetEndpoint>();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "netstat.exe",
                Arguments = "-ano",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            var text = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();

            foreach (var line in text.Split('\n'))
            {
                var cols = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (cols.Length < 4) continue;
                if (!cols[^1].Trim().Equals(pid.ToString(), StringComparison.Ordinal)) continue;
                var proto = cols[0].ToUpperInvariant();
                if (proto != "TCP" && proto != "UDP") continue;

                var remote = cols[2];
                var idx = remote.LastIndexOf(':');
                if (idx <= 0) continue;
                var host = remote.Substring(0, idx).Trim('[', ']');
                var portStr = remote.Substring(idx + 1);
                if (!int.TryParse(portStr, out var port) || port == 0) continue;
                if (host is "0.0.0.0" or "*" or "::" or "127.0.0.1" or "::1") continue;
                if (host.StartsWith("192.168.") || host.StartsWith("10.") || host.StartsWith("169.254.")) continue;

                if (!result.Any(e => e.Proto == proto && e.Host == host && e.Port == port))
                    result.Add(new NetEndpoint { Proto = proto, Host = host, Port = port });
            }
        }
        catch { }
        return result;
    }
}