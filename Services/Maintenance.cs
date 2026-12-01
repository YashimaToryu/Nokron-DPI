using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Text.Json;

namespace Nokron.Services;

/// <summary>
/// «Заменить активные фейки»: подменяет ACTIVE_DISCORD_UDP.bin / ACTIVE_GAME_UDP.bin
/// одним из доступных .bin-файлов (как пункт 7 наших инструментов).
/// </summary>
public class FakeSwapper
{
    public Action<string> Log { get; set; } = _ => { };
    private readonly string _binDir;
    private readonly string _statePath;

    public FakeSwapper()
    {
        _binDir = Path.Combine(AppPaths.Root, "fakes");
        _statePath = Path.Combine(AppPaths.UserData, "fakes.json");
    }

    public List<string> Candidates()
    {
        if (!Directory.Exists(_binDir)) return new List<string>();
        return Directory.GetFiles(_binDir, "*.bin")
            .Select(Path.GetFileName).Where(f => f != null).Cast<string>()
            .Where(f => !f.StartsWith("ACTIVE_", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f).ToList();
    }

    public string? CurrentFake()
    {
        try
        {
            if (!File.Exists(_statePath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(_statePath));
            return doc.RootElement.TryGetProperty("fake", out var v) ? v.GetString() : null;
        }
        catch { return null; }
    }

    /// <summary>Ставит следующий по списку фейк. Возвращает имя выбранного файла.</summary>
    public (bool Ok, string Message) ReplaceWithNext()
    {
        var candidates = Candidates();
        if (candidates.Count == 0)
            return (false, "В папке bin нет .bin-файлов для подмены");

        var current = CurrentFake();
        var idx = current == null ? -1 : candidates.IndexOf(current);
        var next = candidates[(idx + 1) % candidates.Count];

        return Apply(next);
    }

    public (bool Ok, string Message) Apply(string candidate)
    {
        try
        {
            var src = Path.Combine(_binDir, candidate);
            if (!File.Exists(src)) return (false, "Файл не найден: " + src);

            foreach (var target in new[] { "ACTIVE_DISCORD_UDP.bin", "ACTIVE_GAME_UDP.bin" })
            {
                var dst = Path.Combine(_binDir, target);
                try
                {
                    if (File.Exists(dst))
                    {
                        var bak = dst + ".bak";
                        if (!File.Exists(bak)) File.Copy(dst, bak, true);
                    }
                    File.Copy(src, dst, true);
                }
                catch (Exception ex)
                {
                    Log($"[!] Не удалось подменить {target}: {ex.Message}");
                }
            }

            try
            {
                File.WriteAllText(_statePath, JsonSerializer.Serialize(new { fake = candidate, updated = DateTime.Now }),
                    new UTF8Encoding(false));
            }
            catch { }

            var msg = $"Активный фейк заменён на {candidate}";
            Log($"[{DateTime.Now:HH:mm:ss}] {msg} (переподключитесь, чтобы применить)");
            return (true, msg);
        }
        catch (Exception ex)
        {
            Log($"[ERR] FakeSwapper: {ex.Message}");
            return (false, "Ошибка подмены фейка: " + ex.Message);
        }
    }
}

/// <summary>Проверка обновлений (пункты 6 и 10 наших инструментов).</summary>
public class UpdateChecker
{
    public Action<string> Log { get; set; } = _ => { };
    private const string RepoApi = "https://api.github.com/repos/YashimaToryu/Nokron-DPI/releases/latest";
    private const string ReleasesUrl = "https://github.com/YashimaToryu/Nokron-DPI/releases";

    public async Task<string> CheckAsync(CancellationToken ct = default)
    {
        try
        {
            using var http = new System.Net.Http.HttpClient();
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Nokron");
            http.Timeout = TimeSpan.FromSeconds(15);
            var json = await http.GetStringAsync(RepoApi, ct);
            using var doc = JsonDocument.Parse(json);
            var tag = doc.RootElement.TryGetProperty("tag_name", out var t) ? t.GetString() : "?";
            var published = doc.RootElement.TryGetProperty("published_at", out var p) ? p.GetString() : "?";

            var local = File.Exists(Path.Combine(AppPaths.Root, "winws.exe"))
                ? FileVersion(Path.Combine(AppPaths.Root, "winws.exe")) : "?";

            var msg = $"Последний релиз: {tag} (опубликован {published}). Версия движка: {local}. " +
                        $"Скачать вручную: {ReleasesUrl}";
            Log($"[{DateTime.Now:HH:mm:ss}] Проверка обновлений: {msg}");
            return msg;
        }
        catch (Exception ex)
        {
            Log($"[ERR] Проверка обновлений не удалась: {ex.Message}");
            return "Не удалось проверить обновления: " + ex.Message;
        }
    }

    private static string FileVersion(string path)
    {
        try
        {
            var vi = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
            return string.IsNullOrWhiteSpace(vi.FileVersion) ? "неизвестно" : vi.FileVersion;
        }
        catch { return "неизвестно"; }
    }
}
