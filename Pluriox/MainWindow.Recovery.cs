using System.Net.Sockets;

namespace Pluriox;

/// <summary>
/// Recovering from drops without anyone at the keyboard:
/// - A client that hits Roblox's security check is closed and launched again the normal way (browser,
///   Play). A fresh launch usually goes straight in, and the check is never touched.
/// - If every client drops at the same moment (your internet blipped), Pluriox waits for the internet,
///   closes them all, and Quick Launches everyone back into your main account's server.
/// </summary>
public partial class MainWindow
{
    /// <summary>Set from the moment "everyone dropped together" is seen until the restart has finished.</summary>
    private DateTime? _massDropAt;
    private bool _massRestarting;
    /// <summary>Back-to-back full restarts, and per-account relaunches: (how many in a row, when the last was).</summary>
    private (int Streak, DateTime Last) _massRestarts;
    private readonly Dictionary<string, (int Streak, DateTime Last)> _autoRelaunches = [];

    /// <summary>
    /// Pluriox never gives up, but it doesn't hammer Roblox either: the first retry is immediate, and each
    /// one straight after another waits longer (1, 2, 4, 8, then 10 minutes at most). Once things have been
    /// fine for 30 minutes, the count starts over.
    /// </summary>
    private static TimeSpan NextRetryPause(ref (int Streak, DateTime Last) r)
    {
        if (DateTime.Now - r.Last > TimeSpan.FromMinutes(30)) r.Streak = 0;
        var pause = r.Streak == 0 ? TimeSpan.Zero : TimeSpan.FromMinutes(Math.Min(10, Math.Pow(2, r.Streak - 1)));
        r.Streak++;
        r.Last = DateTime.Now + pause;
        return pause;
    }

    private static string Describe(TimeSpan t) => t.TotalMinutes >= 1 ? $"{t.TotalMinutes:0} min" : $"{t.TotalSeconds:0} s";
    private readonly HashSet<int> _relaunching = [];
    /// <summary>Relaunches go one at a time, a few seconds apart, so the browser windows don't trip over each other.</summary>
    private readonly SemaphoreSlim _relaunchQueue = new(1, 1);

    /// <summary>Wait this long after everyone drops: Roblox often rejoins on its own within seconds.</summary>
    private static readonly TimeSpan MassDropGrace = TimeSpan.FromSeconds(12);

    private bool RecoveryBusy => _massDropAt != null || _massRestarting;

    // ================= One client: security check → close and relaunch =================

    /// <summary>Called when a client shows the security check. Returns false if it was left to you instead.</summary>
    private bool TryAutoRelaunch(ClientRow row)
    {
        if (Afk.RestartAllOnCheck && row.FromPluriox)
        {
            if (RecoveryBusy) return true; // a full restart is already on its way
            Toast($"{row.Account} hit Roblox's security check. Restarting every client (your setting)…", ToastKind.Warning);
            _ = MassRestartAsync(ActiveRows(), reason: $"{row.Account} hit the security check");
            return true;
        }
        if (!Afk.AutoRelaunchOnCheck || !row.FromPluriox || RecoveryBusy || _relaunching.Contains(row.Pid)) return false;
        var slot = _accounts.FirstOrDefault(a => a.Label == row.Account);
        if (slot == null) return false;

        _ = AutoRelaunchAsync(row, slot, "hit Roblox's security check");
        return true;
    }

    private async Task AutoRelaunchAsync(ClientRow row, AccountSlot slot, string why)
    {
        if (_relaunching.Contains(row.Pid)) return;
        _relaunching.Add(row.Pid);
        bool queued = false;
        try
        {
            // If everyone dropped together, the full restart below handles it instead. Give that a chance to show.
            await Task.Delay(MassDropGrace + TimeSpan.FromSeconds(4));
            if (RecoveryBusy) return;
            await _relaunchQueue.WaitAsync();
            queued = true;
            if (RecoveryBusy || !RobloxClients.IsRunning(row.Pid)) return;

            var streak = _autoRelaunches.GetValueOrDefault(slot.Label);
            var pause = NextRetryPause(ref streak);
            _autoRelaunches[slot.Label] = streak;
            Toast(pause == TimeSpan.Zero
                ? $"{slot.Label} {why}. Closing it and launching it again…"
                : $"{slot.Label} {why} again. Closing it; relaunching in {Describe(pause)} (waiting longer each time in a row).", ToastKind.Info);
            RobloxClients.Close(row.Pid);
            await Task.Delay(2500);
            Refresh();
            if (pause > TimeSpan.Zero) { _relaunchQueue.Release(); queued = false; await Task.Delay(pause, _recoveryCts.Token); await _relaunchQueue.WaitAsync(); queued = true; }
            if (RecoveryBusy || slot.IsRunning) return;
            await WaitForInternetAsync(Forever);
            RelaunchIntoGroup(slot);
            // Let this one get through the browser before the next starts.
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(12, _settings.LaunchDelaySeconds + 4)));
        }
        catch (OperationCanceledException) { /* Reset pressed */ }
        catch (Exception ex) { Toast($"Couldn't relaunch {slot.Label}: {ex.Message}", ToastKind.Error); }
        finally
        {
            _relaunching.Remove(row.Pid);
            if (queued) _relaunchQueue.Release();
        }
    }

    /// <summary>
    /// Launches an account again. If your main is in a game, it follows the main into the same server
    /// (like Quick Launch); otherwise it opens the game page.
    /// </summary>
    private void RelaunchIntoGroup(AccountSlot slot)
    {
        var mainRow = ActiveRows().FirstOrDefault(r => r.IsMain && r.Account != slot.Label);
        long mainUser = mainRow == null ? 0 : _net.Get(mainRow.Pid) is { State: NetState.InGame, CurrentUserId: > 0 } n ? n.CurrentUserId : 0;
        if (mainUser > 0)
        {
            PrepareGraphicsFor(slot);
            OpenInBrowser(slot, Browsers.FollowUserUrl(mainUser));
            Toast($"Opened {slot.Label} on {mainRow!.Account}'s profile to join the same server.", ToastKind.Info);
        }
        else Launch(slot, quiet: false);
    }

    // ================= Everyone dropped at once → restart all =================

    /// <summary>Runs with each log poll. Spots "every client dropped together" and starts the restart.</summary>
    private void CheckMassDrop(List<ClientRow> rows)
    {
        if (!Afk.MassRestart || _massRestarting) return;
        // Every running client (yours or not) has to be down: if your main is still playing, it isn't "everyone".
        var mine = rows.Where(r => r.FromPluriox).ToList();
        var nets = rows.Select(r => _net.Get(r.Pid)).ToList();
        bool allDown = mine.Count >= 2 && nets.All(n => n is { State: NetState.Disconnected or NetState.Captcha or NetState.GaveUp }
                                                             or { State: NetState.Joining, Attempts: > 0 });
        if (!allDown || nets.Max(n => n!.DisconnectedAt) - nets.Min(n => n!.DisconnectedAt) > TimeSpan.FromSeconds(30))
        {
            _massDropAt = null; // somebody is still (or back) in the game
            return;
        }
        _massDropAt ??= DateTime.Now;
        if (DateTime.Now - _massDropAt >= MassDropGrace) _ = MassRestartAsync(mine);
    }

    private async Task MassRestartAsync(List<ClientRow> rows, string? reason = null)
    {
        _massRestarting = true;
        try
        {
            var accounts = rows.Select(r => _accounts.FirstOrDefault(a => a.Label == r.Account)).OfType<AccountSlot>().Distinct().ToList();
            if (accounts.Count == 0) return;
            var host = accounts.FirstOrDefault(a => a.IsMain)
                       ?? accounts.FirstOrDefault(a => a.Label == _settings.QuickLaunchHost)
                       ?? accounts[0];
            var joiners = accounts.Where(a => a != host).ToList();

            string msg = reason == null
                ? $"All {rows.Count} clients dropped at once. Restarting them all into {host.Label}'s server once the internet is back."
                : $"{reason}. Restarting all {rows.Count} clients into {host.Label}'s server.";
            Toast(msg, ToastKind.Warning);
            _tray?.Alert("Pluriox: restarting all clients", msg);

            // Keep going until the main is back in a game; the others then join it (Quick Launch retries them).
            var stop = _recoveryCts.Token;
            for (int attempt = 1; ; attempt++)
            {
                // Stops if you turn the option off or press Reset.
                if (stop.IsCancellationRequested || (reason == null ? !Afk.MassRestart : !Afk.RestartAllOnCheck)) break;
                var pause = NextRetryPause(ref _massRestarts);
                if (pause > TimeSpan.Zero)
                {
                    Toast($"Restarting all clients again in {Describe(pause)} (try {attempt}; waiting longer each time in a row).", ToastKind.Warning);
                    await Task.Delay(pause, stop);
                }
                await WaitForInternetAsync(Forever);

                // Same as the "Close every client" button, without the confirmation.
                RobloxClients.CloseAll();
                ClearLaunchQueue();
                for (int i = 0; i < 20 && RobloxClients.Count() > 0; i++) await Task.Delay(500);
                Refresh();
                await Task.Delay(1500);

                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
                    if (joiners.Count == 0) Launch(host, quiet: true);
                    else await RunQuickLaunch(host, joiners, cts.Token);
                }
                catch (OperationCanceledException) { }

                // Did the main get into a game? Give it up to 2 minutes; if not, go round again.
                var until = DateTime.Now + TimeSpan.FromMinutes(2);
                while (DateTime.Now < until && !MainIsInGame() && !(joiners.Count == 0 && host.IsRunning)) await Task.Delay(3000);
                if (MainIsInGame() || (!host.IsMain && host.IsRunning)) break;
                Toast($"{host.Label} didn't get back into a game. Trying the restart again…", ToastKind.Warning);
            }
        }
        catch (OperationCanceledException) { Toast("Automatic restart stopped.", ToastKind.Info); }
        catch (Exception ex) { Toast($"Automatic restart problem: {ex.Message}", ToastKind.Error); }
        finally
        {
            _massRestarting = false;
            _massDropAt = null;
        }
    }

    // ================= A joiner whose main left: "Followed user has left the experience" =================

    private readonly Dictionary<int, DateTime> _followChecked = [];
    private bool _followScanBusy;

    /// <summary>
    /// Every few seconds, looks at clients that haven't got into a game yet. One showing "Followed user has
    /// left the experience" was following your main while the main dropped: it's closed, and launched again
    /// (following the main) once the main is back in a server.
    /// </summary>
    private async Task CheckFollowFailedAsync(List<ClientRow> rows)
    {
        if (_followScanBusy || !Afk.AutoRelaunchOnCheck || RecoveryBusy || !ScreenText.Available) return;
        _followScanBusy = true;
        try
        {
            foreach (var r in rows)
            {
                if (!r.FromPluriox || r.IsMain || r.Hwnd == IntPtr.Zero || _relaunching.Contains(r.Pid)) continue;
                if (_net.Get(r.Pid) is not { JoinCount: 0 } || DateTime.Now - r.StartTime < TimeSpan.FromSeconds(12)) continue;
                if (_followChecked.TryGetValue(r.Pid, out var last) && DateTime.Now - last < TimeSpan.FromSeconds(6)) continue;
                _followChecked[r.Pid] = DateTime.Now;
                if (Native.IsIconic(r.Hwnd)) continue;
                var lines = await ReadWindowAsync(r.Hwnd);
                if (lines == null || !ScreenText.LooksLikeFollowFailed(lines)) continue;
                if (_accounts.FirstOrDefault(a => a.Label == r.Account) is not { } slot) continue;
                _ = RejoinWhenMainIsBackAsync(r, slot);
            }
        }
        catch (Exception) { /* a window closed mid-read: try again next time */ }
        finally { _followScanBusy = false; }
    }

    private async Task RejoinWhenMainIsBackAsync(ClientRow row, AccountSlot slot)
    {
        _relaunching.Add(row.Pid);
        bool queued = false;
        try
        {
            RobloxClients.Close(row.Pid);
            Toast($"{slot.Label} couldn't follow your main (it left the server). Closed it; it rejoins once the main is back in a game.", ToastKind.Info);
            await Task.Delay(2500);
            Refresh();

            // Wait for the main to be in a game again (reconnected or relaunched), however long that takes.
            while (!MainIsInGame()) await Task.Delay(3000, _recoveryCts.Token);
            if (RecoveryBusy || slot.IsRunning) return; // a full restart took over, or it's already back
            await _relaunchQueue.WaitAsync();
            queued = true;
            await Task.Delay(5000); // let the main settle into its server first
            RelaunchIntoGroup(slot);
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(12, _settings.LaunchDelaySeconds + 4)));
        }
        catch (OperationCanceledException) { /* Reset pressed */ }
        catch (Exception ex) { Toast($"Couldn't relaunch {slot.Label}: {ex.Message}", ToastKind.Error); }
        finally
        {
            _relaunching.Remove(row.Pid);
            if (queued) _relaunchQueue.Release();
        }
    }

    /// <summary>The main account's client is running and in a game (a freshly started one must have actually joined).</summary>
    private bool MainIsInGame() =>
        ActiveRows().FirstOrDefault(r => r.IsMain) is { } m
        && _net.Get(m.Pid) is { State: NetState.InGame, WrongAccount: false, CurrentUserId: > 0 } n
        && (n.JoinCount > 0 || DateTime.Now - m.StartTime > TimeSpan.FromMinutes(3));

    private static readonly TimeSpan Forever = TimeSpan.FromDays(3650);
    /// <summary>Cancelled by the Reset button: stops automatic restarts that are retrying.</summary>
    private CancellationTokenSource _recoveryCts = new();

    /// <summary>Waits until Roblox's website can be reached. False if it timed out.</summary>
    private static async Task<bool> WaitForInternetAsync(TimeSpan timeout)
    {
        var end = DateTime.Now + timeout;
        while (DateTime.Now < end)
        {
            try
            {
                using var tcp = new TcpClient();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                await tcp.ConnectAsync("www.roblox.com", 443, cts.Token);
                return true;
            }
            catch (Exception) { await Task.Delay(5000); }
        }
        return false;
    }
}
