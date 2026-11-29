using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;

namespace ZapretGUI.Services;

/// <summary>
/// Распаковка встроенного payload (winws, драйвер, стратегии, списки, фейки)
/// для сборки «всё в одном exe». Если payload не встроен — приложение работает
/// из своей папки как обычная сборка.
/// Распаковка идёт во временную папку и переносится целиком, чтобы не оставлять
/// недособранные каталоги при сбое или закрытии приложения.
/// </summary>
public static class PayloadExtractor
{
    private const string ResourceNameHint = "payload.zip";

    public static bool HasEmbeddedPayload()
    {
        try
        {
            return Assembly.GetExecutingAssembly().GetManifestResourceNames()
                .Any(n => n.EndsWith(ResourceNameHint, StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    /// <summary>Возвращает папку с распакованным payload (или текущую папку приложения).</summary>
    public static string EnsureExtracted(Action<string>? log = null)
    {
        var asm = Assembly.GetExecutingAssembly();
        var name = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith(ResourceNameHint, StringComparison.OrdinalIgnoreCase));
        if (name == null) return AppPaths.Root;   // обычная сборка

        using var stream = asm.GetManifestResourceStream(name)!;
        var stamp = asm.GetName().Version?.ToString() ?? "1.0.0";
        var folder = "payload-" + stamp + "-" + stream.Length;
        var parent = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZapretGUI");
        var target = Path.Combine(parent, folder);
        var marker = Path.Combine(target, ".unpacked");

        if (File.Exists(marker) && File.Exists(Path.Combine(target, "winws.exe")))
        {
            log?.Invoke("payload уже распакован: " + target);
            CleanupOld(parent, target, log);
            return target;
        }

        log?.Invoke("распаковываю встроенные файлы в " + target);
        Directory.CreateDirectory(parent);

        var temp = target + ".tmp";
        try
        {
            if (Directory.Exists(temp)) Directory.Delete(temp, true);
            Directory.CreateDirectory(temp);

            using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                foreach (var entry in zip.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;   // папка
                    var dest = Path.Combine(temp, entry.FullName.Replace('/', '\\'));
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    entry.ExtractToFile(dest, overwrite: true);
                }
            }

            File.WriteAllText(Path.Combine(temp, ".unpacked"), stamp + "|" + DateTime.Now.ToString("u"));

            if (Directory.Exists(target)) Directory.Delete(target, true);
            Directory.Move(temp, target);
            log?.Invoke("распаковка завершена");
        }
        catch (Exception ex)
        {
            log?.Invoke("ошибка распаковки: " + ex.Message);
            try { if (Directory.Exists(temp)) Directory.Delete(temp, true); } catch { }
            throw;
        }

        CleanupOld(parent, target, log);
        return target;
    }

    /// <summary>Удаляет старые/недособранные каталоги payload-*, но не тот, на который ссылается драйвер WinDivert.</summary>
    private static void CleanupOld(string parent, string keep, Action<string>? log)
    {
        var driverPath = ReadWindivertImagePath();
        try
        {
            foreach (var dir in Directory.GetDirectories(parent, "payload-*"))
            {
                if (string.Equals(dir.TrimEnd('\\'), keep.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) continue;

                // драйвер ставится из папки, где лежит winws.exe: если windivert указывает сюда — не трогаем
                if (!string.IsNullOrEmpty(driverPath) &&
                    driverPath.Contains(dir, StringComparison.OrdinalIgnoreCase))
                {
                    log?.Invoke("оставлен payload, на который ссылается драйвер WinDivert: " + Path.GetFileName(dir));
                    continue;
                }

                try
                {
                    Directory.Delete(dir, true);
                    log?.Invoke("удалён старый payload: " + Path.GetFileName(dir));
                }
                catch { }
            }
        }
        catch { }
    }

    private static string ReadWindivertImagePath()
    {
        try
        {
            return (Microsoft.Win32.Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\windivert",
                "ImagePath", null) as string) ?? string.Empty;
        }
        catch { return string.Empty; }
    }
}