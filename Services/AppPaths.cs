using System;
using System.IO;

namespace Nokron.Services;

/// <summary>
/// Пути приложения.
/// Root      — рабочая папка с winws/стратегиями/списками: рядом с exe (обычная сборка)
///             либо папка распакованного payload («всё в одном exe»). Может меняться
///             при обновлении, поэтому НЕ годится для настроек.
/// UserData  — постоянная папка для settings.json и служебного состояния.
///             Не пересоздаётся при обновлении, поэтому настройки не сбрасываются.
/// </summary>
public static class AppPaths
{
    private static string _root = AppDomain.CurrentDomain.BaseDirectory;

    public static string Root
    {
        get => _root;
        set
        {
            _root = value;
            try { Directory.CreateDirectory(_root); } catch { }
        }
    }

    /// <summary>Постоянное хранилище настроек: %LOCALAPPDATA%\Nokron.</summary>
    public static string UserData
    {
        get
        {
            var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var path = Path.Combine(baseDir, "Nokron");
            return path;
        }
    }

    /// <summary>Файл настроек в постоянной папке.</summary>
    public static string SettingsFile => Path.Combine(UserData, "settings.json");

    public static string Combine(params string[] parts)
    {
        var all = new string[parts.Length + 1];
        all[0] = _root;
        Array.Copy(parts, 0, all, 1, parts.Length);
        return Path.Combine(all);
    }

    public static bool IsDefaultLocation =>
        string.Equals(_root.TrimEnd('\\'), AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'),
            StringComparison.OrdinalIgnoreCase);
}