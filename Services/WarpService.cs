using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;

namespace Nokron.Services;

/// <summary>
/// Cloudflare WARP: управление уже установленным клиентом через warp-cli.
/// Свой туннель мы не поднимаем — это чужой клиент и чужая инфраструктура,
/// но Nokron может включать, выключать и показывать его состояние.
/// </summary>
public class WarpService
{
    public Action<string> Log { get; set; } = _ => { };

    private static readonly string[] Candidates =
    {
        @"C:\Program Files\Cloudflare\Cloudflare WARP\warp-cli.exe",
        @"C:\Program Files (x86)\Cloudflare\Cloudflare WARP\warp-cli.exe",
    };

    public string? CliPath { get; private set; }

    public bool Installed => Find() != null;

    private string? Find()
    {
        if (CliPath != null && File.Exists(CliPath)) return CliPath;
        foreach (var path in Candidates)
            if (File.Exists(path)) { CliPath = path; return path; }

        try
        {
            var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            foreach (var dir in Directory.GetDirectories(pf, "Cloudflare*"))
            {
                var exe = Directory.GetFiles(dir, "warp-cli.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (exe != null) { CliPath = exe; return exe; }
            }
        }
        catch { }
        return null;
    }

    public async Task<string> StatusAsync()
    {
        var cli = Find();
        if (cli == null) return "не установлен";
        var (ok, text) = await Run(cli, "status");
        if (!ok && string.IsNullOrWhiteSpace(text)) return "не удалось получить статус";
        var line = text.Split('\n').FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "неизвестно";
        return line;
    }

    public async Task<(bool Ok, string Message)> ConnectAsync()
    {
        var cli = Find();
        if (cli == null) return (false, "Cloudflare WARP не установлен.");
        var (ok, text) = await Run(cli, "connect");
        Log($"[{DateTime.Now:HH:mm:ss}] WARP connect: {(ok ? "ок" : FirstLine(text))}");
        return (ok, ok ? "WARP подключается…" : "Не удалось: " + FirstLine(text));
    }

    /// <summary>Регистрация клиента в сети Cloudflare (нужна при первом запуске).</summary>
    public async Task<(bool Ok, string Message)> RegisterAsync()
    {
        var cli = Find();
        if (cli == null) return (false, "Cloudflare WARP не установлен.");
        var (ok, text) = await Run(cli, "--accept-tos", "registration", "new");
        Log($"[{DateTime.Now:HH:mm:ss}] WARP registration: {(ok ? "ок" : FirstLine(text))}");
        return (ok, ok ? "WARP зарегистрирован." : "Не удалось зарегистрировать: " + FirstLine(text));
    }

    /// <summary>Нужна ли регистрация (клиент ещё не в сети Cloudflare).</summary>
    public async Task<bool> NeedsRegistrationAsync()
    {
        var cli = Find();
        if (cli == null) return false;
        var (_, status) = await Run(cli, "registration", "show");
        return string.IsNullOrWhiteSpace(status) || status.Contains("Missing", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Проверка связи после подключения (не даёт оставить пользователя без интернета).</summary>
    public async Task<bool> HasInternetAsync()
    {
        var (ok, _, _) = await TlsProbe.HandshakeAsync("github.com", 443, 5000);
        return ok;
    }

    public async Task<(bool Ok, string Message)> DisconnectAsync()
    {
        var cli = Find();
        if (cli == null) return (false, "WARP не установлен.");
        var (ok, text) = await Run(cli, "disconnect");
        Log($"[{DateTime.Now:HH:mm:ss}] WARP disconnect: {(ok ? "ок" : FirstLine(text))}");
        return (ok, ok ? "WARP отключён." : "Не удалось: " + FirstLine(text));
    }

    public async Task<(bool Ok, string Message)> SetModeAsync(string mode)
    {
        var cli = Find();
        if (cli == null) return (false, "WARP не установлен.");
        var (ok, text) = await Run(cli, "mode", mode);
        return (ok, ok ? $"Режим WARP: {mode}." : "Не удалось: " + FirstLine(text));
    }

    private static async Task<(bool Ok, string Text)> Run(string exe, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var p = Process.Start(psi)!;
            var text = await p.StandardOutput.ReadToEndAsync();
            text += await p.StandardError.ReadToEndAsync();
            var exited = await Task.Run(() => p.WaitForExit(15000));
            if (!exited) { try { p.Kill(true); } catch { } return (false, "таймаут"); }
            return (p.ExitCode == 0, text.Trim());
        }
        catch (Exception ex) { return (false, ex.Message); }
    }

    private static string FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "(нет вывода)";
        foreach (var l in text.Split('\n'))
            if (!string.IsNullOrWhiteSpace(l)) return l.Trim();
        return text.Trim();
    }
}
