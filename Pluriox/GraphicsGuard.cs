using System.Diagnostics;

namespace Pluriox;

/// <summary>
/// Keeps the alts' low FPS/graphics out of Roblox's settings file, which every Roblox launch shares.
/// The alt values are only in it while a Pluriox launch is starting up; afterwards your own go back.
/// Running alts still hold the low values in memory and save them again (e.g. when they close), so the
/// file is re-checked while Pluriox runs, and by a small helper process until the alts left open have closed.
/// </summary>
public static class GraphicsGuard
{
    private const string RunningName = @"Local\Pluriox_Running";
    private const string HelperArg = "--restore-graphics";
    private static EventWaitHandle? _running;

    /// <summary>Tells a helper left by an earlier Pluriox that this one takes over.</summary>
    public static void MarkRunning() => _running = new EventWaitHandle(false, EventResetMode.ManualReset, RunningName);

    /// <summary>Puts your own values back if the file holds any alt ones. Returns an error, or null.</summary>
    public static string? Restore(OptimizerSettings opt)
    {
        var current = RobloxSettingsFile.Read();
        if (current == null) return null;
        var mine = opt.MyGraphics(current);
        return mine == current ? null : RobloxSettingsFile.Write(mine);
    }

    /// <summary>On exit: restore now, and leave a helper behind if clients are still open.</summary>
    public static void HandOver(OptimizerSettings opt)
    {
        Restore(opt);
        _running?.Dispose();
        _running = null;
        var pids = RobloxClients.Snapshot().Select(c => c.Pid).ToList();
        if (pids.Count == 0 || Environment.ProcessPath is not { } exe) return;
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add(HelperArg);
        psi.ArgumentList.Add(string.Join(',', pids));
        try { Process.Start(psi)?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { /* restored once above; the next Pluriox start checks again */ }
    }

    public static bool IsHelper(string[] args) => args.Length == 2 && args[0] == HelperArg;

    /// <summary>The helper: no window, only touches the settings file, ends with the last of those clients.</summary>
    public static void RunHelper(string pidList)
    {
        var pids = pidList.Split(',').Select(s => int.TryParse(s, out int p) ? p : 0).Where(p => p > 0).ToList();
        var opt = Settings.Load().Optimizer;
        // A few extra rounds after the last one closed, in case its final save lands late.
        for (int after = 0; after < 4;)
        {
            if (PlurioxIsRunning()) return;
            Restore(opt);
            if (!pids.Any(RobloxClients.IsRunning)) after++;
            Thread.Sleep(2000);
        }
    }

    private static bool PlurioxIsRunning()
    {
        if (!EventWaitHandle.TryOpenExisting(RunningName, out var h)) return false;
        h.Dispose();
        return true;
    }
}
