using System;
using System.IO;
using System.Text;
using System.Text.Json;

namespace ZapretGUI.Services;

public class AppSettings
{
    public int GameFilterMode { get; set; } = 0;
    public bool IpsetFilter { get; set; } = true;
    public bool MinimizeToTray { get; set; } = true;
    public bool AutoCheckUpdates { get; set; } = true;
    public bool StartWithWindows { get; set; }
    public string CustomTarget { get; set; } = string.Empty;
}

public static class SettingsStore
{
    private static string FilePath => Path.Combine(AppPaths.Root, "settings.json");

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