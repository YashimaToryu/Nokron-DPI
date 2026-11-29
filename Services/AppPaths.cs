using System;
using System.IO;

namespace ZapretGUI.Services;

/// <summary>
/// Рабочая папка приложения: рядом с exe (обычная сборка) либо во временной папке,
/// куда распаковывается встроенный payload (сборка «всё в одном exe»).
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