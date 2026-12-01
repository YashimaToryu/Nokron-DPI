using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>Проверка целостности файлов: наличие, архитектура, размер.</summary>
public static class IntegrityCheck
{
    public class Item
    {
        public string Name = string.Empty;
        public bool Ok;
        public string Detail = string.Empty;
        public string Line => $"[{(Ok ? "V" : "X")}] {Name}: {Detail}";
    }

    public static List<Item> Run()
    {
        var items = new List<Item>();
        var root = AppPaths.Root;

        items.Add(CheckExe(Path.Combine(root, "winws.exe"), "winws.exe", required: true));
        items.Add(CheckFile(Path.Combine(root, "cygwin1.dll"), "cygwin1.dll", 1_000_000));
        items.Add(CheckFile(Path.Combine(root, "WinDivert.dll"), "WinDivert.dll", 10_000));
        items.Add(CheckFile(Path.Combine(root, "WinDivert64.sys"), "WinDivert64.sys", 10_000));

        var lists = Path.Combine(root, "lists");
        items.Add(CheckFile(Path.Combine(lists, "list-general.txt"), "lists\\list-general.txt", 10));
        items.Add(CheckFile(Path.Combine(lists, "list-google.txt"), "lists\\list-google.txt", 10));
        items.Add(CheckFile(Path.Combine(lists, "ipset-all.txt"), "lists\\ipset-all.txt", 1000));

        var strategies = Path.Combine(root, "strategies");
        var count = Directory.Exists(strategies) ? Directory.GetFiles(strategies, "*.bat").Length : 0;
        items.Add(new Item
        {
            Name = "Стратегии",
            Ok = count > 0,
            Detail = count > 0 ? $"{count} .bat-файлов" : "папка strategies пуста",
        });

        var fakes = Path.Combine(root, "fakes");
        var bins = Directory.Exists(fakes) ? Directory.GetFiles(fakes, "*.bin").Length : 0;
        items.Add(new Item
        {
            Name = "Фейковые пакеты",
            Ok = bins > 0,
            Detail = bins > 0 ? $"{bins} .bin-файлов" : "папка fakes пуста",
        });

        return items;
    }

    private static Item CheckFile(string path, string name, long minSize)
    {
        try
        {
            if (!File.Exists(path))
                return new Item { Name = name, Ok = false, Detail = "файл отсутствует" };
            var size = new FileInfo(path).Length;
            return new Item
            {
                Name = name,
                Ok = size >= minSize,
                Detail = size >= minSize ? (size < 1024 ? $"{size} байт" : $"{size / 1024} КБ") : $"подозрительно мал ({size} байт)",
            };
        }
        catch (Exception ex) { return new Item { Name = name, Ok = false, Detail = ex.Message }; }
    }

    private static Item CheckExe(string path, string name, bool required)
    {
        try
        {
            if (!File.Exists(path))
                return new Item { Name = name, Ok = !required, Detail = "файл отсутствует" };

            var size = new FileInfo(path).Length;
            var arch = PeArchitecture(path);
            var ok = size > 50_000 && arch == "x64";
            return new Item
            {
                Name = name,
                Ok = ok,
                Detail = $"{size / 1024} КБ, архитектура {arch}" + (ok ? "" : " — нужен x64"),
            };
        }
        catch (Exception ex) { return new Item { Name = name, Ok = false, Detail = ex.Message }; }
    }

    /// <summary>Читает PE-заголовок и возвращает архитектуру.</summary>
    public static string PeArchitecture(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);
            if (br.ReadUInt16() != 0x5A4D) return "не EXE";
            fs.Seek(0x3C, SeekOrigin.Begin);
            var peOffset = br.ReadInt32();
            if (peOffset <= 0 || peOffset > fs.Length - 6) return "не EXE";
            fs.Seek(peOffset, SeekOrigin.Begin);
            if (br.ReadUInt32() != 0x00004550) return "не EXE";
            var machine = br.ReadUInt16();
            return machine switch
            {
                0x8664 => "x64",
                0x014C => "x86",
                0xAA64 => "ARM64",
                _ => "0x" + machine.ToString("X4"),
            };
        }
        catch { return "неизвестно"; }
    }
}

/// <summary>Поиск конфликтующих программ: другие обходчики, VPN, службы.</summary>
public static class ConflictDetector
{
    public static List<string> Detect(bool includeVpn = true)
    {
        var result = new List<string>();

        var others = new[] { "goodbyedpi", "GoodbyeDPI", "winws", "nokron", "ciadpi", "spoofdpi", "byedpi", "trollstore" };
        foreach (var name in others.Distinct())
        {
            try
            {
                var procs = Process.GetProcessesByName(name);
                if (procs.Length == 0) continue;
                foreach (var pr in procs)
                {
                    string path = string.Empty;
                    try { path = pr.MainModule?.FileName ?? string.Empty; } catch { }
                    var ours = !string.IsNullOrEmpty(path) &&
                               path.StartsWith(AppPaths.Root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
                    var oldOurs = !string.IsNullOrEmpty(path) &&
                                  path.Contains(@"Nokron\\payload-", StringComparison.OrdinalIgnoreCase);
                    var tag = ours ? " — наш" : oldOurs
                        ? " — наш экземпляр из прошлой версии, остановите его и запустите заново"
                        : " — ЧУЖОЙ: " + path;
                    result.Add($"процесс {name}.exe (pid {pr.Id}){tag}");
                }
            }
            catch { }
        }

        foreach (var svc in new[] { "nokron", "windivert" })
        {
            try
            {
                var psi = new ProcessStartInfo("sc.exe", "query " + svc)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                };
                using var p = Process.Start(psi)!;
                var text = p.StandardOutput.ReadToEnd();
                p.WaitForExit(3000);

                if (text.Contains("RUNNING", StringComparison.OrdinalIgnoreCase))
                    result.Add(svc == "windivert" ? "служба windivert работает (это нормально)" : "служба nokron работает — может дублировать обход");
            }
            catch { }
        }

        if (includeVpn)
            foreach (var vpn in VpnDetector.ActiveVpns())
                result.Add("VPN: " + vpn);

        try
        {
            var hosts = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "drivers", "etc", "hosts");
            if (File.Exists(hosts))
            {
                var text = File.ReadAllText(hosts);
                foreach (var marker in new[] { "youtube.com", "discord.com", "youtu.be", "instagram.com" })
                    if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                        result.Add("в hosts есть записи для " + marker);
            }
        }
        catch { }

        if (result.Count == 0) result.Add("конфликтов не найдено");
        return result;
    }
}

/// <summary>Сбор диагностического отчёта в zip для отправки разработчику.</summary>
public static class DiagnosticReport
{
    public static string Build(IEnumerable<string> logLines, IEnumerable<string> integrity, IEnumerable<string> conflicts, string settingsJson)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var dir = Path.Combine(AppPaths.UserData, "reports");
        Directory.CreateDirectory(dir);
        var zipPath = Path.Combine(dir, $"nokron-report-{stamp}.zip");
        var temp = Path.Combine(Path.GetTempPath(), "nokron-report-" + stamp);
        Directory.CreateDirectory(temp);

        void Write(string name, string content) =>
            File.WriteAllText(Path.Combine(temp, name), content, new UTF8Encoding(false));

        var sb = new StringBuilder();
        sb.AppendLine("Nokron DPI — диагностический отчёт");
        sb.AppendLine("Дата: " + DateTime.Now.ToString("u"));
        sb.AppendLine("ОС: " + Environment.OSVersion.VersionString + " (" + (Environment.Is64BitOperatingSystem ? "x64" : "x86") + ")");
        sb.AppendLine(".NET: " + Environment.Version);
        sb.AppendLine("Папка: " + AppPaths.Root);
        sb.AppendLine("Настройки: " + AppPaths.SettingsFile);
        sb.AppendLine("Движок: " + EngineInfo.WinwsVersion());
        sb.AppendLine("Процессов winws: " + EngineInfo.RunningWinwsCount());
        sb.AppendLine();
        sb.AppendLine("=== Целостность ===");
        foreach (var line in integrity) sb.AppendLine(line);
        sb.AppendLine();
        sb.AppendLine("=== Конфликты ===");
        foreach (var line in conflicts) sb.AppendLine(line);
        Write("system.txt", sb.ToString());
        Write("settings.json", settingsJson);
        Write("log.txt", string.Join(Environment.NewLine, logLines));

        try
        {
            var strategies = Path.Combine(AppPaths.Root, "strategies");
            if (Directory.Exists(strategies))
                Write("strategies.txt", string.Join(Environment.NewLine, Directory.GetFiles(strategies, "*.bat").Select(Path.GetFileName)));
        }
        catch { }

        try
        {
            if (File.Exists(zipPath)) File.Delete(zipPath);
            ZipFile.CreateFromDirectory(temp, zipPath, CompressionLevel.Optimal, false);
        }
        finally { try { Directory.Delete(temp, true); } catch { } }

        return zipPath;
    }
}

/// <summary>Задержка до ключевых ресурсов (TCP-хендшейк, работает даже когда ICMP режут).</summary>
public static class LatencyTest
{
    private static readonly (string Name, string Host, int Port)[] Targets =
    {
        ("YouTube", "www.youtube.com", 443),
        ("Discord", "discord.com", 443),
        ("Google", "www.google.com", 443),
    };

    public static async Task<string> MeasureAsync()
    {
        var parts = new List<string>();
        foreach (var (name, host, port) in Targets)
        {
            var ms = await TcpPingAsync(host, port, 2500);
            parts.Add(ms >= 0 ? $"{name} {ms} мс" : $"{name} —");
        }
        return string.Join(" · ", parts);
    }

    private static async Task<long> TcpPingAsync(string host, int port, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var client = new TcpClient();
            using var cts = new System.Threading.CancellationTokenSource(timeoutMs);
            await client.ConnectAsync(host, port, cts.Token);
            sw.Stop();
            return sw.ElapsedMilliseconds;
        }
        catch { return -1; }
    }
}

/// <summary>Готовые наборы доменов для быстрого добавления.</summary>
public static class DomainTemplates
{
    public static readonly (string Key, string Title, string[] Domains)[] All =
    {
        ("youtube", "YouTube", new[] { "youtube.com", "youtu.be", "googlevideo.com", "ytimg.com", "ggpht.com" }),
        ("discord", "Discord", new[] { "discord.com", "discord.gg", "discordapp.com", "discordapp.net", "discord.media" }),
        ("twitch", "Twitch", new[] { "twitch.tv", "ttvnw.net", "jtvnw.net", "live-video.net" }),
        ("telegram", "Telegram", new[] { "telegram.org", "t.me", "telesco.pe", "telegram.me" }),
        ("instagram", "Instagram", new[] { "instagram.com", "cdninstagram.com", "fbcdn.net" }),
        ("steam", "Steam", new[] { "steampowered.com", "steamcommunity.com", "steamstatic.com", "steamusercontent.com" }),
    };
}
