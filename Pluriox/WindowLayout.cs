namespace Pluriox;

public enum Arrangement { Grid, MainFocus, SideBySide, Stacked,
    /// <summary>Each account goes back to wherever you last put its window (learned as you move them).</summary>
    MyLayout }

/// <summary>Where one account's window goes in "My layout" (outer window rect, screen pixels).</summary>
public sealed class SavedSpot
{
    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; }
    public int H { get; set; }
    public bool Maximized { get; set; }
}

public sealed class LayoutSettings
{
    public Arrangement Kind { get; set; } = Arrangement.Grid;
    public int MonitorIndex { get; set; }
    public int Gap { get; set; } = 4;
    /// <summary>Re-arrange automatically whenever a client opens or closes.</summary>
    public bool AutoArrange { get; set; }
    /// <summary>Rename each Roblox window to its account ("Roblox - Alt 1") so you can tell them apart in the taskbar.</summary>
    public bool LabelWindows { get; set; } = true;
    /// <summary>"My layout": account label → where its window goes.</summary>
    public Dictionary<string, SavedSpot> Spots { get; set; } = [];
}

public sealed record MonitorInfo(int Index, Native.RECT Work, bool Primary)
{
    public override string ToString() =>
        $"Screen {Index + 1}{(Primary ? " (main)" : "")} - {Work.Right - Work.Left}x{Work.Bottom - Work.Top}";
}

/// <summary>Arranges Roblox windows on one screen so you can see every account at once.</summary>
public static class WindowLayout
{
    public static List<MonitorInfo> Monitors()
    {
        var list = new List<MonitorInfo>();
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref Native.RECT _, IntPtr _) =>
        {
            var mi = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
            if (Native.GetMonitorInfo(h, ref mi)) list.Add(new MonitorInfo(0, mi.rcWork, (mi.dwFlags & 1) != 0));
            return true;
        }, IntPtr.Zero);
        // Primary first, then left to right.
        return list.OrderByDescending(m => m.Primary).ThenBy(m => m.Work.Left)
                   .Select((m, i) => m with { Index = i }).ToList();
    }

    /// <summary>Arranges windows. The main account (if any) is first in <paramref name="windows"/>.</summary>
    public static int Arrange(IReadOnlyList<IntPtr> windows, LayoutSettings s)
    {
        var wins = windows.Where(Native.IsWindow).ToList();
        if (wins.Count == 0) return 0;

        var monitors = Monitors();
        var area = monitors.Count == 0 ? new Native.RECT { Right = 1920, Bottom = 1080 }
                 : monitors[Math.Clamp(s.MonitorIndex, 0, monitors.Count - 1)].Work;
        int g = Math.Clamp(s.Gap, 0, 40);
        int W = area.Right - area.Left, H = area.Bottom - area.Top;

        var rects = new List<(int x, int y, int w, int h)>();
        int n = wins.Count;
        switch (s.Kind)
        {
            case Arrangement.MainFocus when n > 1:
            {
                // Main window takes ~2/3 on the left; the rest stack in a column (or two) on the right.
                int mainW = (int)(W * 0.66);
                rects.Add((0, 0, mainW, H));
                int rest = n - 1;
                int cols = rest > 4 ? 2 : 1;
                int rows = (int)Math.Ceiling(rest / (double)cols);
                int cw = (W - mainW) / cols, ch = H / rows;
                for (int i = 0; i < rest; i++) rects.Add((mainW + (i / rows) * cw, (i % rows) * ch, cw, ch));
                break;
            }
            case Arrangement.SideBySide:
            {
                int cw = W / n;
                for (int i = 0; i < n; i++) rects.Add((i * cw, 0, cw, H));
                break;
            }
            case Arrangement.Stacked:
            {
                int ch = H / n;
                for (int i = 0; i < n; i++) rects.Add((0, i * ch, W, ch));
                break;
            }
            default:
            {
                // Grid that best matches the screen's shape.
                int cols = (int)Math.Ceiling(Math.Sqrt(n * (W / (double)H) / (16.0 / 9.0)));
                cols = Math.Clamp(cols, 1, n);
                int rows = (int)Math.Ceiling(n / (double)cols);
                int cw = W / cols, ch = H / rows;
                for (int i = 0; i < n; i++) rects.Add(((i % cols) * cw, (i / cols) * ch, cw, ch));
                break;
            }
        }

        for (int i = 0; i < n; i++)
        {
            var (x, y, w, h) = rects[i];
            Native.ShowWindow(wins[i], Native.SW_RESTORE);
            Native.SetWindowPos(wins[i], IntPtr.Zero, area.Left + x + g / 2, area.Top + y + g / 2,
                Math.Max(200, w - g), Math.Max(150, h - g), Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        }
        return n;
    }

    /// <summary>Where a window is now, or null if it's minimized or gone.</summary>
    public static SavedSpot? Where(IntPtr hwnd)
    {
        if (!Native.IsWindow(hwnd) || Native.IsIconic(hwnd)) return null;
        if (!Native.GetWindowRect(hwnd, out var r)) return null;
        return new SavedSpot { X = r.Left, Y = r.Top, W = r.Right - r.Left, H = r.Bottom - r.Top, Maximized = Native.IsZoomed(hwnd) };
    }

    public static bool Same(SavedSpot a, SavedSpot b, int tolerance = 6) =>
        a.Maximized == b.Maximized
        && (a.Maximized
            ? Math.Abs(a.X + a.W / 2 - (b.X + b.W / 2)) < 200 && Math.Abs(a.Y + a.H / 2 - (b.Y + b.H / 2)) < 200 // same screen
            : Math.Abs(a.X - b.X) <= tolerance && Math.Abs(a.Y - b.Y) <= tolerance
              && Math.Abs(a.W - b.W) <= tolerance && Math.Abs(a.H - b.H) <= tolerance);

    /// <summary>Puts a window at a saved spot. Returns false if it was already there.</summary>
    public static bool Place(IntPtr hwnd, SavedSpot spot)
    {
        if (!Native.IsWindow(hwnd)) return false;
        var now = Where(hwnd);
        if (now != null && Same(now, spot)) return false;
        if (Native.IsIconic(hwnd) || Native.IsZoomed(hwnd)) Native.ShowWindow(hwnd, Native.SW_SHOWNOACTIVATE);
        if (spot.Maximized)
        {
            // Move onto the right screen first; maximizing then fills that screen.
            Native.SetWindowPos(hwnd, IntPtr.Zero, spot.X + spot.W / 4, spot.Y + spot.H / 4, spot.W / 2, spot.H / 2,
                Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
            Native.ShowWindow(hwnd, Native.SW_MAXIMIZE);
        }
        else
        {
            Native.SetWindowPos(hwnd, IntPtr.Zero, spot.X, spot.Y, spot.W, spot.H, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        }
        return true;
    }

    public static void Focus(IntPtr hwnd)
    {
        if (!Native.IsWindow(hwnd)) return;
        if (Native.IsIconic(hwnd)) Native.ShowWindow(hwnd, Native.SW_RESTORE);
        Native.ForceForeground(hwnd);
    }

    public static void Minimize(IntPtr hwnd)
    {
        if (Native.IsWindow(hwnd)) Native.ShowWindow(hwnd, Native.SW_SHOWMINNOACTIVE);
    }

    /// <summary>Sets the window title (shown in the taskbar and Alt+Tab) if it differs.</summary>
    public static void Label(IntPtr hwnd, string title)
    {
        if (!Native.IsWindow(hwnd)) return;
        var sb = new System.Text.StringBuilder(256);
        Native.GetWindowText(hwnd, sb, sb.Capacity);
        if (sb.ToString() != title) Native.SetWindowText(hwnd, title);
    }
}
