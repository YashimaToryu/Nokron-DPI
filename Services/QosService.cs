using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>
/// QoS Lite на уровне Windows: политики для игр (DSCP) и ограничение скорости
/// фоновым программам через New-NetQosPolicy. Правила помечаются префиксом Nokron_,
/// поэтому их легко снять все сразу.
/// </summary>
public class QosService
{
    public const string Prefix = "Nokron_";

    public Action<string> Log { get; set; } = _ => { };

    // Игры и голос — им приоритет
    public static readonly string[] GameProcesses =
    {
        "steam.exe", "steamwebhelper.exe", "discord.exe", "darksoulsiii.exe", "eldenring.exe",
        "spacemarine2.exe", "dota2.exe", "cs2.exe", "valorant.exe", "deadlock.exe",
        "warhammer 40000 space marine 2.exe",
    };

    // Фон — его придерживаем
    public static readonly string[] BackgroundProcesses =
    {
        "chrome.exe", "msedge.exe", "firefox.exe", "opera.exe", "brave.exe",
        "wuauclt.exe", "usoclient.exe", "trustedinstaller.exe",
        "qbittorrent.exe", "utorrent.exe", "transmission-qt.exe", "deluge.exe",
        "onedrive.exe", "dropbox.exe", "steamwebhelper.exe",
    };

    private static async Task<(bool Ok, string Output)> Ps(string script)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + script.Replace("\"", "\\\"") + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi)!;
            var output = await p.StandardOutput.ReadToEndAsync();
            output += await p.StandardError.ReadToEndAsync();
            var exited = await Task.Run(() => p.WaitForExit(25000));
            if (!exited) { try { p.Kill(true); } catch { } return (false, "таймаут"); }
            return (p.ExitCode == 0, output.Trim());
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    /// <summary>Игры получают DSCP EF (46), чтобы роутер мог отдать им приоритет.</summary>
    public async Task<(bool Ok, string Message)> ApplyPriorityAsync()
    {
        var okCount = 0;
        var problems = new List<string>();

        foreach (var proc in GameProcesses.Distinct())
        {
            var name = Prefix + "prio_" + Path.GetFileNameWithoutExtension(proc);
            var script =
                $"Remove-NetQosPolicy -Name '{name}' -Confirm:$false -ErrorAction SilentlyContinue; " +
                $"New-NetQosPolicy -Name '{name}' -AppPathNameMatchCondition '{proc}' -DSCPAction 46 -NetworkProfile All -ErrorAction Stop | Out-Null; 'OK'";
            var (ok, output) = await Ps(script);
            if (ok && output.Contains("OK")) okCount++;
            else problems.Add(proc + ": " + FirstLine(output));
        }

        var msg = okCount > 0
            ? $"Приоритет игр включён для {okCount} процессов (DSCP 46)."
            : "Не удалось применить правила приоритета.";
        if (problems.Count > 0) msg += " Проблемы: " + string.Join("; ", problems.Take(3));
        Log($"[{DateTime.Now:HH:mm:ss}] QoS: {msg}");
        return (okCount > 0, msg);
    }

    /// <summary>Ограничение скорости фоновым программам.</summary>
    public async Task<(bool Ok, string Message)> ApplyThrottleAsync(int mbps, IReadOnlyList<string>? extra = null)
    {
        var list = BackgroundProcesses.Distinct().ToList();
        if (extra != null)
            foreach (var e in extra.Where(e => !string.IsNullOrWhiteSpace(e)))
                if (!list.Contains(e, StringComparer.OrdinalIgnoreCase)) list.Add(e);

        var bits = Math.Max(1, mbps) * 1_000_000L;
        var okCount = 0;
        var problems = new List<string>();

        foreach (var proc in list)
        {
            var name = Prefix + "thr_" + Path.GetFileNameWithoutExtension(proc);
            var script =
                $"Remove-NetQosPolicy -Name '{name}' -Confirm:$false -ErrorAction SilentlyContinue; " +
                $"New-NetQosPolicy -Name '{name}' -AppPathNameMatchCondition '{proc}' -ThrottleRateActionBitsPerSecond {bits} -NetworkProfile All -ErrorAction Stop | Out-Null; 'OK'";
            var (ok, output) = await Ps(script);
            if (ok && output.Contains("OK")) okCount++;
            else problems.Add(proc + ": " + FirstLine(output));
        }

        var msg = okCount > 0
            ? $"Ограничение {mbps} Мбит/с включено для {okCount} фоновых программ."
            : "Не удалось применить ограничение.";
        if (problems.Count > 0) msg += " Проблемы: " + string.Join("; ", problems.Take(3));
        Log($"[{DateTime.Now:HH:mm:ss}] QoS: {msg}");
        return (okCount > 0, msg);
    }

    public async Task<(bool Ok, string Message)> RemoveAllAsync()
    {
        var script =
            "Get-NetQosPolicy -ErrorAction SilentlyContinue | " +
            $"Where-Object {{ $_.Name -like '{Prefix}*' }} | Remove-NetQosPolicy -Confirm:$false -ErrorAction SilentlyContinue; 'OK'";
        var (ok, output) = await Ps(script);
        var left = await ListAsync();
        var gone = left.Contains("нет", StringComparison.OrdinalIgnoreCase);
        var msg = ok && gone
            ? "Все правила Nokron DPI удалены."
            : ok
                ? "Удаление выполнено, но остались правила: " + left
                : "Не удалось удалить правила: " + FirstLine(output);
        Log($"[{DateTime.Now:HH:mm:ss}] QoS: {msg}");
        return (ok, msg);
    }

    public async Task<string> ListAsync()
    {
        var script =
            "Get-NetQosPolicy -ErrorAction SilentlyContinue | " +
            $"Where-Object {{ $_.Name -like '{Prefix}*' }} | ForEach-Object {{ $_.Name }}";
        var (_, output) = await Ps(script);
        return string.IsNullOrWhiteSpace(output) ? "правил Nokron DPI нет" : output.Trim();
    }

    /// <summary>Какие игры/голос сейчас запущены.</summary>
    public static List<string> RunningGames()
    {
        var result = new List<string>();
        foreach (var name in GameProcesses)
        {
            var bare = Path.GetFileNameWithoutExtension(name);
            try
            {
                if (Process.GetProcessesByName(bare).Length > 0) result.Add(name);
            }
            catch { }
        }
        try
        {
            if (Process.GetProcessesByName("steam").Length > 0 && !result.Contains("steam.exe")) result.Add("steam.exe");
        }
        catch { }
        return result;
    }

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "(нет вывода)";
        var line = text.Split('\n').FirstOrDefault(l => !string.IsNullOrWhiteSpace(l)) ?? text;
        return line.Length > 120 ? line.Substring(0, 120) + "…" : line.Trim();
    }
}
