using System.Diagnostics;
using System.Windows.Media;

namespace Pluriox;

/// <summary>Raw facts about one running Roblox player process.</summary>
public sealed record ClientInfo(int Pid, DateTime StartTime, double MemoryMb, TimeSpan CpuTime, IntPtr Hwnd);

/// <summary>A running Roblox client, as shown in the list. Updated in place so rows don't flicker.</summary>
public sealed class ClientRow : Observable
{
    public int Pid { get; init; }
    public DateTime StartTime { get; init; }
    private string _account = "Roblox client";
    /// <summary>The account this window belongs to. Corrected later if the Roblox user id inside says otherwise.</summary>
    public string Account { get => _account; set { if (Set(ref _account, value)) Raise(nameof(Initial)); } }
    private bool _fromPluriox;
    public bool FromPluriox { get => _fromPluriox; set { if (Set(ref _fromPluriox, value)) Raise(nameof(RoleText)); } }
    private bool _isMain;
    public bool IsMain { get => _isMain; set { if (Set(ref _isMain, value)) Raise(nameof(RoleText)); } }
    public string RoleText => IsMain ? "MAIN" : FromPluriox ? "ALT" : "OTHER";
    public string Initial => Account.Length > 0 ? Account[..1].ToUpperInvariant() : "R";
    private Brush? _avatar;
    public Brush? AvatarBrush { get => _avatar; set => Set(ref _avatar, value); }
    /// <summary>Its account came from a launch that could only have been this one (one launch waiting, recent).</summary>
    public bool ClaimTrusted { get; set; }
    /// <summary>The Roblox user id in this client's log has been checked against the accounts.</summary>
    public bool IdChecked { get; set; }

    public IntPtr Hwnd { get; set; }

    private double _memoryMb;
    public double MemoryMb { get => _memoryMb; set { if (Set(ref _memoryMb, value)) Raise(nameof(MemoryText)); } }
    public string MemoryText => $"{_memoryMb:N0} MB";

    private double _cpu;
    public double CpuPercent { get => _cpu; set { if (Set(ref _cpu, value)) Raise(nameof(CpuText)); } }
    public string CpuText => $"{_cpu:0}% CPU";

    private string _uptime = "";
    public string Uptime { get => _uptime; set => Set(ref _uptime, value); }

    private bool _optimized;
    public bool Optimized { get => _optimized; set => Set(ref _optimized, value); }

    private string _afkText = "";
    /// <summary>e.g. "Next nudge 12:30". Empty when AFK mode is off for this client.</summary>
    public string AfkText { get => _afkText; set { if (Set(ref _afkText, value)) Raise(nameof(HasAfk)); } }
    public bool HasAfk => _afkText.Length > 0;

    private string _netText = "";
    /// <summary>Connection problem shown on the row, e.g. "Disconnected · reconnecting in 0:12". Empty when fine.</summary>
    public string NetText { get => _netText; set { if (Set(ref _netText, value)) Raise(nameof(HasNet)); } }
    public bool HasNet => _netText.Length > 0;
    private bool _netUrgent;
    /// <summary>Red instead of amber: needs you (captcha) or Pluriox gave up.</summary>
    public bool NetUrgent { get => _netUrgent; set => Set(ref _netUrgent, value); }
    private bool _canRelaunch;
    /// <summary>Shows the Relaunch button (window broken: wrong account, kicked, or security check).</summary>
    public bool CanRelaunch { get => _canRelaunch; set => Set(ref _canRelaunch, value); }

    private TimeSpan _lastCpu;
    private DateTime _lastSample;

    public void Tick(ClientInfo info)
    {
        MemoryMb = info.MemoryMb;
        if (info.Hwnd != IntPtr.Zero) Hwnd = info.Hwnd;

        var now = DateTime.Now;
        if (_lastSample != default)
        {
            double wall = (now - _lastSample).TotalMilliseconds * Environment.ProcessorCount;
            if (wall > 0) CpuPercent = Math.Clamp((info.CpuTime - _lastCpu).TotalMilliseconds / wall * 100, 0, 100);
        }
        _lastCpu = info.CpuTime;
        _lastSample = now;

        var up = now - StartTime;
        Uptime = up.TotalHours >= 1 ? $"{(int)up.TotalHours}h {up.Minutes}m" : up.TotalMinutes >= 1 ? $"{up.Minutes}m" : "just now";
    }
}

/// <summary>Finds and closes Roblox player processes.</summary>
public static class RobloxClients
{
    private const string ProcessName = "RobloxPlayerBeta";

    public static int Count()
    {
        var procs = Process.GetProcessesByName(ProcessName);
        foreach (var p in procs) p.Dispose();
        return procs.Length;
    }

    public static List<ClientInfo> Snapshot()
    {
        var list = new List<ClientInfo>();
        foreach (var p in Process.GetProcessesByName(ProcessName))
        {
            using (p)
            {
                try
                {
                    TimeSpan cpu = TimeSpan.Zero;
                    try { cpu = p.TotalProcessorTime; } catch (Exception) { /* access denied: no CPU figure */ }
                    list.Add(new ClientInfo(p.Id, p.StartTime, p.WorkingSet64 / 1048576.0, cpu, p.MainWindowHandle));
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // Process exited while we were reading it.
                }
            }
        }
        return list.OrderBy(c => c.StartTime).ToList();
    }

    public static bool IsRunning(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && p.ProcessName.Equals(ProcessName, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    public static void Close(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.ProcessName.Equals(ProcessName, StringComparison.OrdinalIgnoreCase)) p.Kill();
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
}
