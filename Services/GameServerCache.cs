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
        public DateTime Updated { get; set; }
    }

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
    public static void Remember(GameEntry game, IEnumerable<string> endpoints)
    {
        var list = Load();
        var entry = list.FirstOrDefault(e => e.AppId == game.AppId);
        if (entry == null)
        {
            entry = new Entry { AppId = game.AppId, Name = game.Name };
            list.Add(entry);
        }
        entry.Name = game.Name;
        foreach (var ep in endpoints)
        {
            if (string.IsNullOrWhiteSpace(ep)) continue;
            if (!entry.Endpoints.Contains(ep, StringComparer.OrdinalIgnoreCase))
                entry.Endpoints.Add(ep);
        }
        if (entry.Endpoints.Count > 8)
            entry.Endpoints = entry.Endpoints.Skip(entry.Endpoints.Count - 8).ToList();
        entry.Updated = DateTime.Now;
        Save(list);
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
