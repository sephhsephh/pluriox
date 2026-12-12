using System.Drawing;
using System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;

namespace Pluriox;

/// <summary>A system-tray icon with Show/Exit, used when "minimize to tray" is on.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private readonly Icon _winIcon;
    private bool _balloonShown;
    private bool _inTray;

    public TrayIcon(Action onShow, Action onExit)
    {
        _winIcon = BuildIcon();
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Show Pluriox", null, (_, _) => onShow());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => onExit());

        _icon = new Forms.NotifyIcon
        {
            Icon = _winIcon,
            Text = "Pluriox",
            ContextMenuStrip = menu,
            Visible = false,
        };
        _icon.DoubleClick += (_, _) => onShow();
        _icon.BalloonTipClicked += (_, _) => onShow();
    }

    /// <summary>A Windows notification that needs attention. Works whether or not Pluriox is in the tray.</summary>
    public void Alert(string title, string text)
    {
        bool wasVisible = _icon.Visible;
        _icon.Visible = true;
        _icon.ShowBalloonTip(6000, title, text, Forms.ToolTipIcon.Warning);
        if (wasVisible) return;
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        t.Tick += (_, _) => { t.Stop(); if (!_inTray) _icon.Visible = false; };
        t.Start();
    }

    /// <summary>Shows the tray icon (and a one-time hint the first time).</summary>
    public void Show()
    {
        _inTray = true;
        _icon.Visible = true;
        if (!_balloonShown)
        {
            _balloonShown = true;
            _icon.ShowBalloonTip(2500, "Pluriox", "Still running — double-click the tray icon to reopen.", Forms.ToolTipIcon.Info);
        }
    }

    public void Hide() { _inTray = false; _icon.Visible = false; }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _winIcon.Dispose();
    }

    /// <summary>Draws the "P" logo (violet→cyan rounded square) so the tray icon matches the app.</summary>
    private static Icon BuildIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var rect = new Rectangle(0, 0, 31, 31);
            using var grad = new LinearGradientBrush(rect, Color.FromArgb(0x8B, 0x5C, 0xF6), Color.FromArgb(0x22, 0xD3, 0xEE), 45f);
            using var path = Rounded(rect, 8);
            g.FillPath(grad, path);
            using var font = new Font("Segoe UI", 19f, FontStyle.Bold, GraphicsUnit.Pixel);
            using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("P", font, Brushes.White, new RectangleF(0, -1, 32, 32), fmt);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    private static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        int d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
