using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace ZapretGUI.Services;

/// <summary>
/// Обновление списков: ipset-лист (как «Update IPSet List» в оригинальном GUI)
/// и файл hosts (как «Update Hosts File»).
/// </summary>
public class ListUpdater
{
    public const string IpsetUrl = "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/refs/heads/main/.service/ipset-service.txt";
    public const string HostsUrl = "https://raw.githubusercontent.com/Flowseal/zapret-discord-youtube/refs/heads/main/.service/hosts";

    public Action<string> Log { get; set; } = _ => { };

    private static readonly HttpClient Http = CreateClient();
    private static HttpClient CreateClient()
    {
        var c = new HttpClient(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10) });
        c.Timeout = TimeSpan.FromMinutes(2);
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "ZapretGUI");
        return c;
    }

    /// <summary>Скачивает ipset-лист в lists\ipset-all.txt, сохраняя резервную копию.</summary>
    public async Task<(bool Ok, string Message)> UpdateIpsetAsync(CancellationToken ct = default)
    {
        var listsDir = Path.Combine(AppPaths.Root, "lists");
        Directory.CreateDirectory(listsDir);
        var target = Path.Combine(listsDir, "ipset-all.txt");
        var tmp = target + ".tmp";
        try
        {
            Log($"[{DateTime.Now:HH:mm:ss}] Скачиваю ipset-лист: {IpsetUrl}");
            var bytes = await Http.GetByteArrayAsync(IpsetUrl, ct);
            if (bytes.Length < 1000) throw new Exception($"файл подозрительно мал ({bytes.Length} байт)");
            await File.WriteAllBytesAsync(tmp, bytes, ct);

            if (File.Exists(target))
            {
                var backup = target + ".backup";
                try { File.Copy(target, backup, true); } catch { }
            }
            File.Copy(tmp, target, true);
            File.Delete(tmp);

            var lines = File.ReadAllLines(target).Length;
            var msg = $"ipset-лист обновлён: {lines} строк, {bytes.Length / 1024} КБ";
            Log($"[{DateTime.Now:HH:mm:ss}] {msg}");
            return (true, msg);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            var old = File.Exists(target) ? $" (старый лист сохранён, {new FileInfo(target).Length / 1024} КБ)" : " (файла нет)";
            Log($"[ERR] Обновление ipset-листа не удалось: {ex.Message}{old}");
            return (false, "Ошибка обновления ipset-листа: " + ex.Message + old);
        }
    }

    /// <summary>Скачивает hosts и записывает его в системный файл hosts с резервной копией.</summary>
    public async Task<(bool Ok, string Message)> UpdateHostsAsync(CancellationToken ct = default)
    {
        var hostsPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "drivers", "etc", "hosts");
        try
        {
            Log($"[{DateTime.Now:HH:mm:ss}] Скачиваю hosts: {HostsUrl}");
            var text = await Http.GetStringAsync(HostsUrl, ct);
            if (text.Length < 100) throw new Exception("получен слишком короткий файл");

            if (!File.Exists(hostsPath))
                Log($"[!] Системный файл hosts не найден: {hostsPath} — будет создан.");

            var backup = Path.Combine(AppPaths.Root,
                "hosts.backup_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            try
            {
                if (File.Exists(hostsPath)) File.Copy(hostsPath, backup, true);
                Log($"[{DateTime.Now:HH:mm:ss}] Резервная копия: {backup}");
            }
            catch (Exception ex) { Log($"[!] Не удалось сделать копию hosts: {ex.Message}"); }

            var banner = new StringBuilder();
            banner.AppendLine("# ===== Zapret GUI hosts (обновлено " + DateTime.Now.ToString("u") + ") =====");
            banner.AppendLine("# Источник: " + HostsUrl);
            banner.AppendLine("# Резервная копия прежнего файла: " + backup);
            banner.AppendLine();
            var content = banner + text;

            await File.WriteAllTextAsync(hostsPath, content, new UTF8Encoding(false), ct);
            var lines = content.Split('\n').Length;
            var msg = $"hosts обновлён: {lines} строк";
            Log($"[{DateTime.Now:HH:mm:ss}] {msg} ({hostsPath})");
            return (true, msg);
        }
        catch (UnauthorizedAccessException)
        {
            var msg = "Нет прав для записи hosts. Запустите приложение от имени администратора.";
            Log($"[ERR] {msg}");
            return (false, msg);
        }
        catch (Exception ex)
        {
            Log($"[ERR] Обновление hosts не удалось: {ex.Message}");
            return (false, "Ошибка обновления hosts: " + ex.Message);
        }
    }

    /// <summary>Проверяет наличие и размеры файлов списков.</summary>
    public List<string> DescribeLists()
    {
        var listsDir = Path.Combine(AppPaths.Root, "lists");
        var result = new List<string>();
        if (!Directory.Exists(listsDir))
        {
            result.Add("Папка lists не найдена: " + listsDir);
            return result;
        }
        foreach (var f in Directory.GetFiles(listsDir).OrderBy(f => f))
        {
            var fi = new FileInfo(f);
            var lines = 0;
            try { lines = File.ReadAllLines(f).Length; } catch { }
            result.Add($"{fi.Name} — {lines} строк, {fi.Length / 1024} КБ, изменён {fi.LastWriteTime:dd.MM.yyyy HH:mm}");
        }
        return result;
    }
}
