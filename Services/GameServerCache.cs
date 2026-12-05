using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>
/// Кэш адресов серверов игр. Первый запуск запоминает, куда подключалась игра,
/// дальше эти адреса используются как точные цели проверки даже когда игра закрыта.
/// </summary>
public static class GameServerCache
{
    private class Entry
    {
        public int AppId { get; set; }
        public string Name { get; set; } = string.Empty;
        public List<string> Endpoints { get; set; } = new();

        /// <summary>Когда адрес последний раз отвечал. Пусто — значит не отвечал ни разу.</summary>
        public Dictionary<string, DateTime> LastSeen { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public DateTime Updated { get; set; }
    }

    /// <summary>Сколько живёт адрес без ответа, прежде чем его выбросить.</summary>
    public static TimeSpan MaxAge { get; set; } = TimeSpan.FromDays(14);

    /// <summary>Сколько адресов держим на игру.</summary>
    public const int MaxEndpoints = 8;

    private static string FilePath => Path.Combine(AppPaths.UserData, "game-servers.json");

    private static List<Entry> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new List<Entry>();
            return JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(FilePath, Encoding.UTF8)) ?? new List<Entry>();
        }
        catch { return new List<Entry>(); }
    }

    private static void Save(List<Entry> entries)
    {
        try
        {
            File.WriteAllText(FilePath, JsonSerializer.Serialize(entries, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
        }
        catch { }
    }

    /// <summary>Запомнить найденные адреса игры (объединяет с уже сохранёнными).</summary>
    public static void Remember(GameEntry game, IEnumerable<string> endpoints, IEnumerable<string>? answered = null)
    {
        var list = Load();
        var entry = list.FirstOrDefault(e => e.AppId == game.AppId);
        if (entry == null)
        {
            entry = new Entry { AppId = game.AppId, Name = game.Name };
            list.Add(entry);
        }
        entry.Name = game.Name;
        entry.LastSeen ??= new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);

        foreach (var ep in endpoints)
        {
            if (string.IsNullOrWhiteSpace(ep)) continue;
            if (!entry.Endpoints.Contains(ep, StringComparer.OrdinalIgnoreCase))
                entry.Endpoints.Add(ep);
        }

        if (answered != null)
            foreach (var ep in answered)
                if (!string.IsNullOrWhiteSpace(ep)) entry.LastSeen[ep] = DateTime.Now;

        PruneEntry(entry);
        entry.Updated = DateTime.Now;
        Save(list);
    }

    /// <summary>Убирает из записи адреса, которые не отвечали дольше MaxAge.</summary>
    private static int PruneEntry(Entry entry)
    {
        var now = DateTime.Now;

        // Чистку списка делает ядро на Rust; C# — резерв.
        var fast = RustBridge.PruneEndpoints(
            entry.Endpoints, entry.LastSeen, entry.Updated, now, MaxAge, TimeSpan.FromHours(6), MaxEndpoints);
        if (fast != null)
        {
            var kept = new HashSet<string>(fast, StringComparer.OrdinalIgnoreCase);
            var gone = entry.Endpoints.Where(ep => !kept.Contains(ep)).ToList();
            foreach (var ep in gone) entry.LastSeen.Remove(ep);
            entry.Endpoints = fast;
            return gone.Count;
        }

        var removed2 = 0;

        var dead = entry.Endpoints
            .Where(ep => !entry.LastSeen.TryGetValue(ep, out var seen) || now - seen > MaxAge)
            .ToList();

        // если адрес ни разу не отвечал, но запись совсем свежая — оставляем на один цикл
        if (now - entry.Updated < TimeSpan.FromHours(6))
            dead = dead.Where(ep => entry.LastSeen.ContainsKey(ep)).ToList();

        foreach (var ep in dead)
        {
            entry.Endpoints.RemoveAll(x => x.Equals(ep, StringComparison.OrdinalIgnoreCase));
            entry.LastSeen.Remove(ep);
            removed2++;
        }

        if (entry.Endpoints.Count > MaxEndpoints)
        {
            var keep = entry.Endpoints
                .OrderByDescending(ep => entry.LastSeen.TryGetValue(ep, out var d) ? d : DateTime.MinValue)
                .Take(MaxEndpoints)
                .ToList();
            entry.Endpoints = keep;
        }

        return removed2;
    }

    /// <summary>Полная чистка кэша: устаревшие адреса и записи давно неигранных игр.</summary>
    public static (int Games, int Removed) Cleanup(TimeSpan? gameMaxAge = null)
    {
        var list = Load();
        var removed = 0;
        var limit = gameMaxAge ?? TimeSpan.FromDays(60);

        foreach (var entry in list.ToList())
        {
            removed += PruneEntry(entry);
            if (entry.Endpoints.Count == 0 && DateTime.Now - entry.Updated > limit)
            {
                list.Remove(entry);
                removed++;
            }
        }

        Save(list);
        return (list.Count, removed);
    }

    /// <summary>Сохранённые адреса игры.</summary>
    public static List<string> Get(GameEntry game)
    {
        var list = Load();
        var entry = list.FirstOrDefault(e => e.AppId == game.AppId);
        return entry == null ? new List<string>() : entry.Endpoints.ToList();
    }

    public static string Describe(GameEntry game)
    {
        var eps = Get(game);
        return eps.Count == 0 ? "адреса серверов ещё не запомнены" : $"запомнено адресов: {eps.Count}";
    }
}
