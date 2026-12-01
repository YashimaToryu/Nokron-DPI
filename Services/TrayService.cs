using System;
using System.Drawing;
using System.Windows.Forms;

namespace Nokron.Services;

public class TrayService : IDisposable
{
    private readonly NotifyIcon _icon;
    private readonly Action _open;
    private readonly Action _toggle;
    private readonly Action _exit;

    public TrayService(Action open, Action toggle, Action exit)
    {
        _open = open; _toggle = toggle; _exit = exit;
        _icon = new NotifyIcon
        {
            Text = "Nokron DPI",
            Visible = true,
            Icon = CreateIcon(),
        };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Открыть", null, (_, _) => _open());
        menu.Items.Add("Включить/Выключить", null, (_, _) => _toggle());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => _exit());
        _icon.ContextMenuStrip = menu;
        _icon.DoubleClick += (_, _) => _open();
        _icon.BalloonTipClicked += (_, _) => { try { NotifyClicked?.Invoke(_lastKind); } catch { } };
    }

    public enum Kind { Info, Warning, Error }

    /// <summary>Клик по уведомлению (например, чтобы открыть диагностику при ошибке).</summary>
    public event Action<Kind>? NotifyClicked;

    private Kind _lastKind = Kind.Info;

    /// <summary>Всплывающее уведомление в трее: зелёное (инфо), жёлтое (предупреждение), красное (ошибка).</summary>
    public void Notify(string title, string text, bool warning = false)
        => Notify(title, text, warning ? Kind.Warning : Kind.Info);

    public void Notify(string title, string text, Kind kind)
    {
        try
        {
            _lastKind = kind;
            _icon.BalloonTipTitle = title;
            _icon.BalloonTipText = text;
            _icon.BalloonTipIcon = kind switch
            {
                Kind.Error => ToolTipIcon.Error,
                Kind.Warning => ToolTipIcon.Warning,
                _ => ToolTipIcon.Info,
            };
            _icon.ShowBalloonTip(6000);
        }
        catch { }
    }

    private static Icon CreateIcon()
    {
        var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        using var b = new SolidBrush(Color.FromArgb(155, 176, 255));
        g.FillEllipse(b, 4, 4, 24, 24);
        var h = bmp.GetHicon();
        return Icon.FromHandle(h);
    }

    public void UpdateTooltip(string text)
    {
        _icon.Text = text.Length > 63 ? text.Substring(0, 63) : text;
    }

    public void Dispose() { _icon.Visible = false; _icon.Dispose(); }
}