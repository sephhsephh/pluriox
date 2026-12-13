namespace Pluriox;

/// <summary>
/// Disconnected clients are recovered ONE AT A TIME, oldest drop first. When several clients reconnect
/// together, they all hit Roblox's join check at once, and the check in every window comes up as the last
/// account used on this PC: a mess. So, per client:
///   1. Press Reconnect (up to 3 tries). Back in the game: done, next client.
///   2. If it hits the security check (or won't reconnect): close it and relaunch it through its browser.
///      Back in the game: done, next client.
///   3. If the relaunched client hits the security check again: restart every client (close all, Quick
///      Launch into the main's server).
/// The other dropped clients wait their turn and are left untouched until then.
/// </summary>
public partial class MainWindow
{
    /// <summary>The client being recovered right now (only one at a time).</summary>
    private int? _recoveringPid;
    private readonly Dictionary<int, string> _recoveryStatus = [];

    /// <summary>Does this client need recovering, and may Pluriox do it?</summary>
    private bool NeedsRecovery(ClientRow r, ClientNet n)
    {
        if (n.LeftToUser || _relaunching.Contains(r.Pid) || r.Hwnd == IntPtr.Zero) return false;
        bool mine = r.FromPluriox && _accounts.Any(a => a.Label == r.Account);
        return n.State switch
        {
            NetState.Captcha or NetState.GaveUp => mine && Afk.AutoRelaunchOnCheck && !Afk.RestartAllOnCheck,
            NetState.Disconnected => n.Reconnectable && !n.KickedElsewhere && ShouldReconnect(r),
            _ => false,
        };
    }

    /// <summary>Runs with each log poll: starts recovering the next client if none is being recovered.</summary>
    private void RecoveryTick(List<ClientRow> rows)
    {
        if (_recoveringPid != null || _reconnectBusy || RecoveryBusy) return;
        var next = rows
            .Select(r => (Row: r, Net: _net.Get(r.Pid)))
            .Where(x => x.Net != null && NeedsRecovery(x.Row, x.Net))
            // Give Roblox a moment to rejoin by itself, and an "everyone dropped" restart time to kick in first.
            .Where(x => x.Net!.State != NetState.Disconnected || DateTime.Now - x.Net.DisconnectedAt > MassDropGrace + TimeSpan.FromSeconds(8))
            .OrderBy(x => x.Net!.DisconnectedAt == default ? x.Net.Since : x.Net.DisconnectedAt)
            .FirstOrDefault();
        if (next.Row != null) _ = RecoverOneAsync(next.Row);
    }

    private enum Outcome { InGame, Check, StillDown, Gone }

    private async Task RecoverOneAsync(ClientRow row)
    {
        int pid = row.Pid;
        _recoveringPid = pid;
        var slot = row.FromPluriox ? _accounts.FirstOrDefault(a => a.Label == row.Account) : null;
        var stop = _recoveryCts.Token;
        void Status(string s) => _recoveryStatus[pid] = s;
        try
        {
            var net = _net.Get(pid)!;
            bool needRelaunch = net.State is NetState.Captcha or NetState.GaveUp;

            // 1) Reconnect, up to 3 presses.
            for (int attempt = 1; !needRelaunch && attempt <= MaxReconnectTries; attempt++)
            {
                if (RecoveryBusy || !RobloxClients.IsRunning(pid)) return;
                Status($"Reconnecting (try {attempt} of {MaxReconnectTries})…");
                var pressed = await PressReconnectAsync(row, net, stop);
                if (pressed == Outcome.Check) { needRelaunch = true; break; }
                if (pressed == Outcome.InGame) { Toast($"{row.Account} is back in the game.", ToastKind.Success); return; }
                if (pressed == Outcome.Gone) return;

                var result = await WaitForOutcomeAsync(pid, net.JoinCount, TimeSpan.FromSeconds(50), stop);
                if (result == Outcome.InGame) { Toast($"{row.Account} reconnected.", ToastKind.Success); return; }
                if (result == Outcome.Gone) return;
                if (result == Outcome.Check) { needRelaunch = true; break; }
                await Task.Delay(5000, stop);
            }

            // 2) Relaunch it through its browser.
            if (slot == null || !Afk.AutoRelaunchOnCheck)
            {
                LeaveToUser(row, net);
                return;
            }
            if (RecoveryBusy) return;
            string why = net.State == NetState.Captcha ? "hit Roblox's security check" : $"didn't reconnect after {MaxReconnectTries} tries";
            Toast($"{slot.Label} {why}. Closing it and launching it again (one client at a time)…", ToastKind.Info);
            Status("Relaunching…");
            _relaunching.Add(pid);
            RobloxClients.Close(pid);
            await Task.Delay(2500, stop);
            Refresh();
            await WaitForInternetAsync(Forever);
            RelaunchIntoGroup(slot);

            // Wait for the new client to get in (or hit the check again).
            var again = await WaitForRelaunchAsync(slot, pid, TimeSpan.FromMinutes(4), stop);
            if (again == Outcome.InGame) { Toast($"{slot.Label} is back in the game after relaunching.", ToastKind.Success); return; }

            // 3) Still failing: restart everything.
            if (RecoveryBusy) return;
            string reason = again == Outcome.Check
                ? $"{slot.Label} hit the security check again after relaunching"
                : $"{slot.Label} didn't get back in after relaunching";
            _ = MassRestartAsync(ActiveRows(), reason);
        }
        catch (OperationCanceledException) { /* Reset pressed */ }
        catch (Exception ex) { Toast($"Recovering {row.Account} hit a problem: {ex.Message}", ToastKind.Warning); }
        finally
        {
            _relaunching.Remove(pid);
            _recoveryStatus.Remove(pid);
            _recoveringPid = null;
        }
    }

    /// <summary>Finds Roblox's Reconnect button in the window and presses it once.</summary>
    private async Task<Outcome> PressReconnectAsync(ClientRow row, ClientNet net, CancellationToken stop)
    {
        // Don't grab focus mid-keystroke: wait for a pause (up to 90 s).
        var until = DateTime.Now + TimeSpan.FromSeconds(90);
        while (Native.UserIdleMs() < 2000 && DateTime.Now < until) await Task.Delay(500, stop);
        if (!RobloxClients.IsRunning(row.Pid)) return Outcome.Gone;
        if (net.State == NetState.InGame) return Outcome.InGame;
        if (net.State == NetState.Captcha) return Outcome.Check;

        _reconnectBusy = true;
        bool wasMinimized = Native.IsIconic(row.Hwnd);
        try
        {
            if (wasMinimized)
            {
                Native.ShowWindow(row.Hwnd, Native.SW_SHOWNOACTIVATE); // visible but not focused, so it can be read
                await Task.Delay(800, stop);
            }
            var lines = await ReadWindowAsync(row.Hwnd);
            if (lines != null && ScreenText.LooksLikeCaptcha(lines)) { MarkCheck(net); return Outcome.Check; }
            var button = lines == null ? null : ScreenText.FindReconnectButton(lines);
            if (button == null) return Outcome.StillDown; // not showing yet (or still loading): counts as a try
            ClickAt(row.Hwnd, button.Center);
            net.Attempts++;
            net.State = NetState.Joining;
            net.Since = DateTime.Now;
            return Outcome.StillDown;
        }
        finally
        {
            if (wasMinimized && Native.IsWindow(row.Hwnd))
            {
                await Task.Delay(1500);
                Native.ShowWindow(row.Hwnd, Native.SW_SHOWMINNOACTIVE);
            }
            _reconnectBusy = false;
        }
    }

    /// <summary>Watches one client until it's back in a game, shows the check, or the time runs out.</summary>
    private async Task<Outcome> WaitForOutcomeAsync(int pid, int joinsBefore, TimeSpan timeout, CancellationToken stop)
    {
        var end = DateTime.Now + timeout;
        int tick = 0;
        while (DateTime.Now < end)
        {
            await Task.Delay(1000, stop);
            if (!RobloxClients.IsRunning(pid)) return Outcome.Gone;
            var n = _net.Get(pid);
            if (n == null) continue;
            if (n.State == NetState.InGame && n.JoinCount > joinsBefore) return Outcome.InGame;
            if (n.State == NetState.Captcha) return Outcome.Check;
            if (n.State == NetState.Disconnected && n.KickedElsewhere) return Outcome.StillDown;
            // The log usually says so, but also look at the window every few seconds.
            if (++tick % 5 == 0 && ActiveRows().FirstOrDefault(r => r.Pid == pid) is { Hwnd: var h } && h != IntPtr.Zero && !Native.IsIconic(h)
                && await ReadWindowAsync(h) is { } lines && ScreenText.LooksLikeCaptcha(lines))
            {
                MarkCheck(n);
                return Outcome.Check;
            }
        }
        return Outcome.StillDown;
    }

    /// <summary>After a relaunch: waits for that account's new client to be in a game (or hit the check).</summary>
    private async Task<Outcome> WaitForRelaunchAsync(AccountSlot slot, int oldPid, TimeSpan timeout, CancellationToken stop)
    {
        var end = DateTime.Now + timeout;
        while (DateTime.Now < end)
        {
            await Task.Delay(2000, stop);
            if (RecoveryBusy) return Outcome.Gone;
            var fresh = ActiveRows().FirstOrDefault(r => r.Account == slot.Label && r.Pid != oldPid);
            if (fresh == null || _net.Get(fresh.Pid) is not { } n) continue;
            if (_relaunching.Contains(fresh.Pid)) { end = DateTime.Now + timeout; continue; } // following a main that left: rejoins later
            if (n.State == NetState.Captcha) return Outcome.Check;
            if (n.State == NetState.InGame && n.JoinCount > 0) return Outcome.InGame;
        }
        return Outcome.StillDown;
    }

    private static void MarkCheck(ClientNet n)
    {
        n.State = NetState.Captcha;
        n.Since = DateTime.Now;
    }

    /// <summary>Pluriox isn't allowed to relaunch this one (setting off, or not one of your accounts): alert once and leave it.</summary>
    private void LeaveToUser(ClientRow row, ClientNet net)
    {
        net.LeftToUser = true;
        if (net.State == NetState.Captcha) { net.CaptchaAlerted = false; AlertCaptcha(row, net); return; }
        net.State = NetState.GaveUp;
        string msg = $"Couldn't reconnect {row.Account} after {MaxReconnectTries} tries. Check its window.";
        Toast(msg, ToastKind.Warning);
        Native.Flash(row.Hwnd);
        _tray?.Alert("Pluriox", msg);
    }
}
