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
/// </summary>
public static class PayloadExtractor
{
    private const string ResourceName = "ZapretGUI.payload.zip";

    public static bool HasEmbeddedPayload()
    {
        try
        {
            return Assembly.GetExecutingAssembly().GetManifestResourceNames()
                .Any(n => n.EndsWith("payload.zip", StringComparison.OrdinalIgnoreCase));
        }
        catch { return false; }
    }

    /// <summary>Возвращает папку с распакованным payload (или текущую папку приложения).</summary>
    public static string EnsureExtracted(Action<string>? log = null)
    {
        var asm = Assembly.GetExecutingAssembly();
        var name = asm.GetManifestResourceNames()
            .FirstOrDefault(n => n.EndsWith("payload.zip", StringComparison.OrdinalIgnoreCase));
        if (name == null) return AppPaths.Root;   // обычная сборка

        using var stream = asm.GetManifestResourceStream(name)!;
        var stamp = asm.GetName().Version?.ToString() ?? "1.0.0";
        var folder = "payload-" + stamp + "-" + stream.Length;
        var target = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "ZapretGUI", folder);
        var marker = Path.Combine(target, ".unpacked");

        if (File.Exists(marker) && File.Exists(Path.Combine(target, "winws.exe")))
        {
            log?.Invoke($"payload уже распакован: {target}");
            return target;
        }

        log?.Invoke($"распаковываю встроенные файлы в {target}");
        Directory.CreateDirectory(target);

        using (var zip = new ZipArchive(stream, ZipArchiveMode.Read))
        {
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;   // папка
                var dest = Path.Combine(target, entry.FullName.Replace('/', '\\'));
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest, overwrite: true);
            }
        }

        File.WriteAllText(marker, stamp + "|" + DateTime.Now.ToString("u"));
        log?.Invoke("распаковка завершена");
        return target;
    }
}