using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>
/// Установка/удаление/статус службы Windows для winws (пункты 1-3 наших инструментов).
/// </summary>
public class ServiceManager
{
    public const string ServiceName = "nokron";
    public Action<string> Log { get; set; } = _ => { };
    private readonly DpiService _svc;

    public ServiceManager(DpiService svc) { _svc = svc; }

    public string ScriptPath => Path.Combine(DpiService.BaseDir, "service_winws.bat");

    /// <summary>Создаёт bat-файл, который запускает winws с текущими параметрами (для службы).</summary>
    public string WriteServiceScript()
    {
        var winws = Path.Combine(DpiService.BaseDir, "winws.exe");
        var content = new StringBuilder();
        content.AppendLine("@echo off");
        content.AppendLine("cd /d \"" + DpiService.BaseDir.TrimEnd('\\') + "\"");
        content.AppendLine("\"" + winws + "\" " + _svc.BuildListsStrategyArgs());
        File.WriteAllText(ScriptPath, content.ToString(), new UTF8Encoding(false));
        return ScriptPath;
    }

    public async Task<(bool Ok, string Output)> StatusAsync() => await Sc("query " + ServiceName);

    /// <summary>Останавливает службу zapret (для честных замеров автоподбора).</summary>
    public async Task<(bool Ok, string Output)> StopServiceAsync() => await Sc("stop " + ServiceName);

    /// <summary>Запускает службу zapret обратно.</summary>
    public async Task<(bool Ok, string Output)> StartServiceAsync() => await Sc("start " + ServiceName);

    /// <summary>Установлена ли служба zapret (неважно, чья).</summary>
    public async Task<bool> ExistsAsync()
    {
        var (ok, output) = await StatusAsync();
        return ok && output.Contains(ServiceName, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Запущена ли служба zapret.</summary>
    public async Task<bool> IsRunningAsync()
    {
        var (ok, output) = await StatusAsync();
        if (!ok || !output.Contains(ServiceName, StringComparison.OrdinalIgnoreCase)) return false;
        return output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase) ||
               output.Contains("РАБОТАЕТ", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<(bool Ok, string Message)> InstallAsync()
    {
        try
        {
            var script = WriteServiceScript();
            Log($"[{DateTime.Now:HH:mm:ss}] Установка службы «{ServiceName}» (скрипт: {script})");

            await Sc("stop " + ServiceName);
            await Sc("delete " + ServiceName);

            var binPath = $"cmd.exe /c \"{script}\"";
            var (ok, output) = await Sc($"create {ServiceName} binPath= \"{binPath}\" start= auto DisplayName= \"Nokron DPI bypass\"");
            if (!ok)
            {
                Log($"[ERR] sc create: {output}");
                return (false, "Не удалось создать службу: " + FirstLine(output));
            }
            await Sc($"description {ServiceName} \"Обход DPI (winws). Управляется приложением Nokron DPI.\"");
            var (okStart, outStart) = await Sc("start " + ServiceName);
            if (!okStart && !outStart.Contains("уже запущена", StringComparison.OrdinalIgnoreCase) && !outStart.Contains("already", StringComparison.OrdinalIgnoreCase))
                Log($"[!] Служба создана, но не запустилась: {FirstLine(outStart)}");

            var msg = okStart ? "Служба установлена и запущена" : "Служба установлена (запуск не подтверждён)";
            Log($"[{DateTime.Now:HH:mm:ss}] {msg}");
            return (true, msg);
        }
        catch (Exception ex)
        {
            Log($"[ERR] InstallAsync: {ex.Message}");
            return (false, "Ошибка установки службы: " + ex.Message);
        }
    }

    public async Task<(bool Ok, string Message)> RemoveAsync()
    {
        try
        {
            Log($"[{DateTime.Now:HH:mm:ss}] Удаление службы «{ServiceName}»");
            var path = await GetBinaryPathAsync();
            if (!string.IsNullOrEmpty(path) &&
                !path.Contains(DpiService.BaseDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                Log($"[!] Служба nokron принадлежит другой установке: {path}");
            }
            await Sc("stop " + ServiceName);
            var (ok, output) = await Sc("delete " + ServiceName);
            if (!ok)
            {
                Log($"[!] sc delete: {output}");
                return (false, "Служба не удалена: " + FirstLine(output) + " (возможно, она не установлена)");
            }
            Log($"[{DateTime.Now:HH:mm:ss}] Служба удалена");
            return (true, "Служба удалена");
        }
        catch (Exception ex)
        {
            Log($"[ERR] RemoveAsync: {ex.Message}");
            return (false, "Ошибка удаления службы: " + ex.Message);
        }
    }

    public async Task<string> DescribeStatusAsync()
    {
        var (ok, output) = await StatusAsync();
        var installed = ok && output.Contains(ServiceName, StringComparison.OrdinalIgnoreCase);
        var running = output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase) ||
                      output.Contains("РАБОТАЕТ", StringComparison.OrdinalIgnoreCase);

        string text;
        if (!installed)
        {
            text = "Служба nokron не установлена";
        }
        else
        {
            var path = await GetBinaryPathAsync();
            var ours = !string.IsNullOrEmpty(path) &&
                       path.Contains(DpiService.BaseDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            text = running ? "Служба nokron установлена и РАБОТАЕТ" : "Служба nokron установлена, но остановлена";
            if (!string.IsNullOrEmpty(path)) text += $". Путь: {path}";
            if (!ours)
            {
                text += " — ВНИМАНИЕ: служба указывает на другую установку nokron (не на это приложение). " +
                        "Она может перехватывать трафик параллельно.";
                Log($"[!] Служба nokron относится к другой установке: {path}");
            }
        }
        Log($"[{DateTime.Now:HH:mm:ss}] {text}");
        return text;
    }

    /// <summary>Возвращает BINARY_PATH_NAME службы zapret (или пустую строку).</summary>
    public async Task<string> GetBinaryPathAsync()
    {
        var (ok, output) = await Sc("qc " + ServiceName);
        if (!ok) { Log($"[!] sc qc nokron: {FirstLine(output)}"); return string.Empty; }

        var m = System.Text.RegularExpressions.Regex.Match(
            output,
            @"(?:BINARY_PATH_NAME|BINARY_PATH|ПУТЬ_К_ДВОИЧНОМУ_ФАЙЛУ)\s*:\s*(.+)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (m.Success)
        {
            var value = m.Groups[1].Value.Trim();
            if (!string.IsNullOrEmpty(value)) return value;
        }

        Log("[!] Не удалось разобрать путь службы nokron. Вывод sc qc: " +
            (output.Length > 300 ? output.Substring(0, 300) + "…" : output));
        return string.Empty;
    }

    private static async Task<(bool Ok, string Output)> Sc(string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "sc.exe",
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Nokron.Services.Enc.Oem,
                StandardErrorEncoding = Nokron.Services.Enc.Oem,
            };
            using var p = Process.Start(psi)!;
            var text = await p.StandardOutput.ReadToEndAsync();
            text += await p.StandardError.ReadToEndAsync();
            await p.WaitForExitAsync();
            return (p.ExitCode == 0, text);
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "(нет вывода)";
        var line = text.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? text;
        return line.Trim();
    }
}
