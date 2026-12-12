using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Pluriox;

/// <summary>A running Roblox player process, as shown in the list.</summary>
public sealed class ClientRow
{
    public int Pid { get; init; }
    public string Started { get; init; } = "";
    public string Memory { get; init; } = "";
    public string Title { get; init; } = "";
}

/// <summary>Finds, closes and arranges Roblox player windows.</summary>
public static class RobloxClients
{
    private const string ProcessName = "RobloxPlayerBeta";

    public static int Count()
    {
        var procs = Process.GetProcessesByName(ProcessName);
        foreach (var p in procs) p.Dispose();
        return procs.Length;
    }

    public static List<ClientRow> List()
    {
        var rows = new List<ClientRow>();
        foreach (var p in Process.GetProcessesByName(ProcessName))
        {
            using (p)
            {
                try
                {
                    rows.Add(new ClientRow
                    {
                        Pid = p.Id,
                        Started = p.StartTime.ToString("HH:mm:ss"),
                        Memory = $"{p.WorkingSet64 / (1024 * 1024):N0} MB",
                        Title = string.IsNullOrWhiteSpace(p.MainWindowTitle) ? "(starting…)" : p.MainWindowTitle,
                    });
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Process exited while we were reading it.
                }
            }
        }
        return rows.OrderBy(r => r.Started).ToList();
    }

    public static void Close(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.ProcessName.Equals(ProcessName, StringComparison.OrdinalIgnoreCase))
                p.Kill();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
    }

    public static void CloseAll()
    {
        foreach (var p in Process.GetProcessesByName(ProcessName))
        {
            using (p)
            {
                try { p.Kill(); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
    }

    /// <summary>Arranges all Roblox windows in a grid on the main screen.</summary>
    public static int Tile()
    {
        var handles = new List<IntPtr>();
        foreach (var p in Process.GetProcessesByName(ProcessName))
        {
            using (p)
            {
                try { if (p.MainWindowHandle != IntPtr.Zero) handles.Add(p.MainWindowHandle); }
                catch (InvalidOperationException) { }
            }
        }
        if (handles.Count == 0) return 0;

        var area = new RECT();
        SystemParametersInfo(SPI_GETWORKAREA, 0, ref area, 0);
        int w = area.Right - area.Left, h = area.Bottom - area.Top;

        int cols = (int)Math.Ceiling(Math.Sqrt(handles.Count));
        int rows = (int)Math.Ceiling(handles.Count / (double)cols);
        int cw = w / cols, ch = h / rows;

        for (int i = 0; i < handles.Count; i++)
        {
            int x = area.Left + (i % cols) * cw;
            int y = area.Top + (i / cols) * ch;
            ShowWindow(handles[i], SW_RESTORE);
            SetWindowPos(handles[i], IntPtr.Zero, x, y, cw, ch, SWP_NOZORDER | SWP_NOACTIVATE);
        }
        return handles.Count;
    }

    // --- Win32 ---
    private const int SPI_GETWORKAREA = 0x0030;
    private const int SW_RESTORE = 9;
    private const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(int uiAction, int uiParam, ref RECT pvParam, int fWinIni);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);
}
