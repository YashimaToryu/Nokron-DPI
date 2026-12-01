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
    }

    /// <summary>Всплывающее уведомление в трее (падение, автопереподключение, смена профиля).</summary>
    public void Notify(string title, string text, bool warning = false)
    {
        try
        {
            _icon.BalloonTipTitle = title;
            _icon.BalloonTipText = text;
            _icon.BalloonTipIcon = warning ? ToolTipIcon.Warning : ToolTipIcon.Info;
            _icon.ShowBalloonTip(5000);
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