using System.Runtime.InteropServices;

namespace Pluriox;

public enum NudgeAction { Jump, RightClick, StepForward }

public sealed class AfkSettings
{
    /// <summary>AFK mode: anti-idle on, alts on maximum savings.</summary>
    public bool Enabled { get; set; }
    /// <summary>Roblox kicks after 20 minutes without input; nudge well before that.</summary>
    public int NudgeEveryMinutes { get; set; } = 15;
    public NudgeAction Action { get; set; } = NudgeAction.Jump;
    /// <summary>Wait until you've stopped typing/moving the mouse for this long before nudging.</summary>
    public int WaitForIdleSeconds { get; set; } = 3;
    public bool IncludeMain { get; set; }
    /// <summary>Click Roblox's "Reconnect" button when a client loses connection (error 277).</summary>
    public bool AutoReconnect { get; set; }
    /// <summary>A client showing Roblox's security check is closed and launched again (the check is never touched).</summary>
    public bool AutoRelaunchOnCheck { get; set; } = true;
    /// <summary>If every client drops at the same moment: close all, then Quick Launch them back into the main's server.</summary>
    public bool MassRestart { get; set; } = true;
    /// <summary>Restart every client (close all, Quick Launch into the main) as soon as any one hits the security check.</summary>
    public bool RestartAllOnCheck { get; set; }
    /// <summary>The optimization profile to go back to when AFK mode is turned off.</summary>
    public OptimizeProfile? ProfileBeforeAfk { get; set; }
}

/// <summary>
/// Stops Roblox's 20-minute idle kick with as little disruption as possible:
/// - A client you're actively using is never nudged (your own input already counts).
/// - Nudges wait for a short pause in your typing/mouse use, then all due clients are done in one
///   quick burst (about a tenth of a second each), and focus and cursor go straight back to where they were.
/// - If you never pause, the nudge happens anyway a few minutes before the kick would.
/// </summary>
public sealed class AntiIdle
{
    private readonly Dictionary<int, DateTime> _lastInput = [];
    private readonly Dictionary<int, DateTime> _lastNudge = [];

    /// <summary>Hard deadline: Roblox kicks at 20 minutes; never wait past 18.5.</summary>
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(18.5);

    public DateTime? LastNudgeAt(int pid) => _lastNudge.TryGetValue(pid, out var t) ? t : null;

    /// <summary>When this client will next be nudged (approximate).</summary>
    public DateTime NextNudge(int pid, AfkSettings s) =>
        (_lastInput.TryGetValue(pid, out var t) ? t : DateTime.Now) + TimeSpan.FromMinutes(s.NudgeEveryMinutes);

    /// <summary>
    /// Call about once a second. <paramref name="clients"/> are the clients to keep alive.
    /// Returns how many clients were nudged this tick.
    /// </summary>
    public int Tick(IReadOnlyList<(int Pid, IntPtr Hwnd)> clients, AfkSettings s)
    {
        var now = DateTime.Now;
        IntPtr fg = Native.GetForegroundWindow();
        uint idleMs = Native.UserIdleMs();

        foreach (var (pid, hwnd) in clients)
        {
            if (!_lastInput.ContainsKey(pid)) _lastInput[pid] = now; // fresh client: count from now
            // You're using this window right now: that's real input, no nudge needed.
            if (hwnd == fg && idleMs < 5000) _lastInput[pid] = now;
        }
        foreach (int dead in _lastInput.Keys.Where(k => clients.All(c => c.Pid != k)).ToList())
        {
            _lastInput.Remove(dead);
            _lastNudge.Remove(dead);
        }

        var interval = TimeSpan.FromMinutes(Math.Clamp(s.NudgeEveryMinutes, 3, 18));
        var due = clients.Where(c => c.Hwnd != IntPtr.Zero && now - _lastInput[c.Pid] >= interval).ToList();
        if (due.Count == 0) return 0;

        bool userPaused = idleMs >= s.WaitForIdleSeconds * 1000;
        bool overdue = due.Any(c => now - _lastInput[c.Pid] >= Deadline);
        if (!userPaused && !overdue) return 0;

        NudgeAll(due, s.Action);
        foreach (var c in due)
        {
            _lastInput[c.Pid] = DateTime.Now;
            _lastNudge[c.Pid] = DateTime.Now;
        }
        return due.Count;
    }

    /// <summary>Nudge right now, ignoring timers (the "Nudge now" button).</summary>
    public int NudgeNow(IReadOnlyList<(int Pid, IntPtr Hwnd)> clients, NudgeAction action)
    {
        var list = clients.Where(c => c.Hwnd != IntPtr.Zero).ToList();
        NudgeAll(list, action);
        foreach (var c in list) { _lastInput[c.Pid] = DateTime.Now; _lastNudge[c.Pid] = DateTime.Now; }
        return list.Count;
    }

    private static void NudgeAll(List<(int Pid, IntPtr Hwnd)> clients, NudgeAction action)
    {
        IntPtr previous = Native.GetForegroundWindow();
        Native.GetCursorPos(out var cursor);
        try
        {
            foreach (var (_, hwnd) in clients)
            {
                if (!Native.IsWindow(hwnd)) continue;
                bool wasMinimized = Native.IsIconic(hwnd);
                if (wasMinimized) Native.ShowWindow(hwnd, Native.SW_RESTORE);

                Native.ForceForeground(hwnd);
                Thread.Sleep(wasMinimized ? 120 : 45); // let Roblox notice it has focus
                Send(hwnd, action);
                Thread.Sleep(35);

                if (wasMinimized) Native.ShowWindow(hwnd, Native.SW_SHOWMINNOACTIVE);
            }
        }
        finally
        {
            if (previous != IntPtr.Zero) Native.ForceForeground(previous);
            Native.SetCursorPos(cursor.X, cursor.Y);
        }
    }

    private static void Send(IntPtr hwnd, NudgeAction action)
    {
        switch (action)
        {
            case NudgeAction.RightClick:
                // Right-click without dragging does nothing in Roblox, but counts as input.
                Native.GetWindowRect(hwnd, out var r);
                Native.SetCursorPos((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
                SendMouse(Native.MOUSEEVENTF_RIGHTDOWN);
                Thread.Sleep(30);
                SendMouse(Native.MOUSEEVENTF_RIGHTUP);
                break;
            case NudgeAction.StepForward:
                TapKey(0x57 /*W*/, 60);
                break;
            default:
                TapKey(0x20 /*Space*/, 40);
                break;
        }
    }

    private static void TapKey(ushort vk, int holdMs)
    {
        ushort scan = (ushort)Native.MapVirtualKey(vk, 0);
        SendKey(vk, scan, Native.KEYEVENTF_SCANCODE);
        Thread.Sleep(holdMs);
        SendKey(vk, scan, Native.KEYEVENTF_SCANCODE | Native.KEYEVENTF_KEYUP);
    }

    private static void SendKey(ushort vk, ushort scan, uint flags)
    {
        var input = new Native.INPUT
        {
            type = Native.INPUT_KEYBOARD,
            U = new Native.InputUnion { ki = new Native.KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } },
        };
        Native.SendInput(1, [input], Marshal.SizeOf<Native.INPUT>());
    }

    /// <summary>A key with a modifier held (e.g. Ctrl+W).</summary>
    internal static void SendChord(ushort modifierVk, ushort keyVk)
    {
        SendKey(modifierVk, 0, 0);
        Thread.Sleep(30);
        SendKey(keyVk, 0, 0);
        Thread.Sleep(30);
        SendKey(keyVk, 0, Native.KEYEVENTF_KEYUP);
        SendKey(modifierVk, 0, Native.KEYEVENTF_KEYUP);
    }

    internal static void SendMouse(uint flags, int dx = 0, int dy = 0)
    {
        var input = new Native.INPUT
        {
            type = Native.INPUT_MOUSE,
            U = new Native.InputUnion { mi = new Native.MOUSEINPUT { dwFlags = flags, dx = dx, dy = dy } },
        };
        Native.SendInput(1, [input], Marshal.SizeOf<Native.INPUT>());
    }
}
