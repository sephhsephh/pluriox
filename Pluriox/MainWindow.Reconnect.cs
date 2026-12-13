using System.Media;
using System.Windows.Interop;

namespace Pluriox;

/// <summary>
/// Auto-reconnect: watches each client's log for "lost connection" (error 277), then clicks Roblox's own
/// Reconnect button for you, gently and only a few times. If Roblox shows its "press and hold" human
/// check, Pluriox stops and alerts you. It never touches that check: it's for a person to do.
/// </summary>
public partial class MainWindow
{
    private readonly ConnectionWatcher _net = new();
    private bool _reconnectBusy;
    private int _netTick;

    /// <summary>Wait before each try. Roblox often rejoins by itself within a few seconds, so the first wait is 20 s.</summary>
    private static readonly TimeSpan[] ReconnectWaits = [TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(180)];
    private const int MaxReconnectTries = 3;

    private bool ShouldReconnect(ClientRow r) =>
        Afk.AutoReconnect && (r.FromPluriox || Opt.IncludeUnknown) && (!r.IsMain || Afk.IncludeMain)
        && _net.Get(r.Pid) is not { WrongAccount: true };

    /// <summary>True while a client is disconnected or waiting on you, so the AFK nudger leaves it alone.</summary>
    private bool NeedsAttention(ClientRow r) =>
        _net.Get(r.Pid) is { State: NetState.Disconnected or NetState.Captcha or NetState.GaveUp } or { WrongAccount: true };

    /// <summary>Runs every second (with the AFK timer). Reads the logs every other second.</summary>
    private void NetTick()
    {
        if (App.Demo) return;
        var rows = ActiveRows();
        if (++_netTick % 2 == 0)
        {
            foreach (var e in _net.Poll(rows.Select(r => (r.Pid, r.StartTime)).ToList()))
                if (rows.FirstOrDefault(r => r.Pid == e.Pid) is { } row) OnNetEvent(row, e);
            VerifyIdentities(rows);
            CheckMassDrop(rows);
            _ = CheckFollowFailedAsync(rows);
            foreach (var r in rows) if (_net.Get(r.Pid) is { State: NetState.InGame, WrongAccount: false } n) OnJoinedGame(r, n);
            if (!_reconnectBusy && !RecoveryBusy) _ = ReconnectDueAsync(rows);
            BringCaptchaForwardIfAway(rows);
        }
        UpdateNetTexts(rows);
    }

    private void OnNetEvent(ClientRow row, NetEvent e)
    {
        var net = _net.Get(row.Pid)!;
        switch (e.State)
        {
            case NetState.Disconnected:
                net.Attempts = 0;
                net.NextAttempt = DateTime.Now + ReconnectWaits[0];
                if (net.KickedElsewhere)
                    Toast($"{row.Account} was kicked: another window joined as the same account (276). Press Relaunch on its row; don't press Reconnect.", ToastKind.Warning);
                else if (!net.Reconnectable)
                    Toast($"{row.Account} was disconnected: {Shorten(e.Reason)}", ToastKind.Warning);
                else if (ShouldReconnect(row))
                    Toast($"{row.Account} lost connection (277). Reconnecting in {ReconnectWaits[0].TotalSeconds:0} s if Roblox doesn't first.", ToastKind.Info);
                else
                    Toast($"{row.Account} lost connection (277).", ToastKind.Warning);
                break;
            case NetState.Captcha:
                AlertCaptcha(row, net);
                break;
            case NetState.InGame when !net.WrongAccount:
                if (net.JoinCount > 1) Toast($"{row.Account} is back in the game.", ToastKind.Success);
                OnJoinedGame(row, net);
                break;
            case NetState.WrongAccount:
            {
                string msg = $"The {row.Account} window rejoined as a different account (Roblox's in-window check signed it in as the last account used on this PC). Press Relaunch on its row to put {row.Account} back.";
                Toast(msg, ToastKind.Warning);
                if (row.Hwnd != IntPtr.Zero) Native.Flash(row.Hwnd);
                _tray?.Alert("Pluriox: wrong account in a window", msg);
                break;
            }
        }
    }

    private void AlertCaptcha(ClientRow row, ClientNet net)
    {
        if (net.CaptchaAlerted) return;
        net.CaptchaAlerted = true;
        if (TryAutoRelaunch(row)) return;
        string msg = $"{row.Account} hit Roblox's \"press and hold\" check. Don't solve it in that window: it signs the window in as the wrong account. Press Relaunch on its row instead and press Play in the browser.";
        Toast(msg, ToastKind.Warning);
        SystemSounds.Exclamation.Play();
        if (row.Hwnd != IntPtr.Zero) Native.Flash(row.Hwnd);
        Native.Flash(new WindowInteropHelper(this).Handle);
        _tray?.Alert("Pluriox: a client needs you", msg);
    }

    /// <summary>
    /// If you've been away from the PC for 30 s, put the window with the check in front of you, so it's
    /// the first thing you see when you're back. While you're active it only flashes, so it never pops
    /// over the game you're playing.
    /// </summary>
    private void BringCaptchaForwardIfAway(List<ClientRow> rows)
    {
        if (Native.UserIdleMs() < 30_000) return;
        foreach (var r in rows)
        {
            var net = _net.Get(r.Pid);
            if (net is not { State: NetState.Captcha, CaptchaBroughtForward: false } || r.Hwnd == IntPtr.Zero) continue;
            net.CaptchaBroughtForward = true;
            if (Native.IsIconic(r.Hwnd)) Native.ShowWindow(r.Hwnd, Native.SW_RESTORE);
            Native.ForceForeground(r.Hwnd);
            return; // one at a time
        }
    }

    private async Task ReconnectDueAsync(List<ClientRow> rows)
    {
        var now = DateTime.Now;
        var due = rows
            .Where(r => r.Hwnd != IntPtr.Zero && ShouldReconnect(r))
            .Select(r => (Row: r, Net: _net.Get(r.Pid)))
            .FirstOrDefault(x => x.Net is { State: NetState.Disconnected or NetState.Joining, Reconnectable: true, Attempts: >= 0 }
                                 && x.Net.NextAttempt != default && now >= x.Net.NextAttempt);
        if (due.Net is not { } net) return;
        var row = due.Row;

        if (net.Attempts >= MaxReconnectTries)
        {
            net.State = NetState.GaveUp;
            net.NextAttempt = default;
            // Don't stop there: close it and launch it again (keeps going until it's back in).
            if (Afk.AutoRelaunchOnCheck && row.FromPluriox && _accounts.FirstOrDefault(a => a.Label == row.Account) is { } relaunchSlot)
            {
                _ = AutoRelaunchAsync(row, relaunchSlot, $"didn't reconnect after {MaxReconnectTries} tries");
                return;
            }
            string msg = $"Couldn't reconnect {row.Account} after {MaxReconnectTries} tries. Check its window.";
            Toast(msg, ToastKind.Warning);
            Native.Flash(row.Hwnd);
            _tray?.Alert("Pluriox", msg);
            return;
        }

        // Don't grab focus while you're typing or moving the mouse, unless it has waited 90 s for a pause.
        if (Native.UserIdleMs() < 2000 && now - net.NextAttempt < TimeSpan.FromSeconds(90)) return;

        _reconnectBusy = true;
        bool wasMinimized = Native.IsIconic(row.Hwnd);
        try
        {
            if (wasMinimized)
            {
                Native.ShowWindow(row.Hwnd, Native.SW_SHOWNOACTIVATE); // visible but not focused, so it can be read
                await Task.Delay(800);
            }

            List<ScreenLine>? lines = await ReadWindowAsync(row.Hwnd);
            if (lines != null && ScreenText.LooksLikeCaptcha(lines))
            {
                net.State = NetState.Captcha;
                net.Since = DateTime.Now;
                AlertCaptcha(row, net);
                return;
            }

            var button = lines == null ? null : ScreenText.FindReconnectButton(lines);
            if (button == null)
            {
                // Still loading after an earlier click: check again shortly, without using up a try.
                if (net.State == NetState.Joining) { net.NextAttempt = DateTime.Now.AddSeconds(30); return; }
                net.Attempts++;
                net.NextAttempt = DateTime.Now + ReconnectWaits[Math.Min(net.Attempts, ReconnectWaits.Length - 1)];
                if (lines == null || !ScreenText.Available)
                    Toast($"{row.Account}: couldn't read its window to find Reconnect. Restore it on screen, or press Reconnect yourself.", ToastKind.Warning);
                return;
            }

            ClickAt(row.Hwnd, button.Center);
            net.Attempts++;
            net.State = NetState.Joining;
            net.Since = DateTime.Now;
            net.NextAttempt = DateTime.Now + ReconnectWaits[Math.Min(net.Attempts, ReconnectWaits.Length - 1)];
            Toast($"Pressed Reconnect for {row.Account} (try {net.Attempts} of {MaxReconnectTries}).", ToastKind.Info);
        }
        catch (Exception ex)
        {
            net.Attempts++;
            net.NextAttempt = DateTime.Now + ReconnectWaits[^1];
            Toast($"Auto-reconnect hit a problem with {row.Account}: {ex.Message}", ToastKind.Warning);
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

    private static async Task<List<ScreenLine>?> ReadWindowAsync(IntPtr hwnd)
    {
        using var bmp = ScreenText.CaptureClient(hwnd, out var origin);
        if (bmp == null) return null;
        return await ScreenText.ReadAsync(bmp, origin);
    }

    /// <summary>One left-click at a screen point in that window, then focus and cursor go back.</summary>
    private static void ClickAt(IntPtr hwnd, System.Drawing.Point p)
    {
        IntPtr previous = Native.GetForegroundWindow();
        Native.GetCursorPos(out var cursor);
        try
        {
            Native.ForceForeground(hwnd);
            Thread.Sleep(90);
            Native.SetCursorPos(p.X, p.Y);
            Thread.Sleep(40);
            AntiIdle.SendMouse(Native.MOUSEEVENTF_MOVE, 1, 0); // a real move so Roblox registers the hover
            AntiIdle.SendMouse(Native.MOUSEEVENTF_MOVE, -1, 0);
            Thread.Sleep(60);
            AntiIdle.SendMouse(Native.MOUSEEVENTF_LEFTDOWN);
            Thread.Sleep(55);
            AntiIdle.SendMouse(Native.MOUSEEVENTF_LEFTUP);
            Thread.Sleep(80);
        }
        finally
        {
            if (previous != IntPtr.Zero && previous != hwnd) Native.ForceForeground(previous);
            Native.SetCursorPos(cursor.X, cursor.Y);
        }
    }

    private void UpdateNetTexts(List<ClientRow> rows)
    {
        var now = DateTime.Now;
        foreach (var r in rows)
        {
            var net = _net.Get(r.Pid);
            (string text, bool urgent) = net?.State switch
            {
                _ when net is { WrongAccount: true } => ("Wrong account · press Relaunch", true),
                NetState.Disconnected when net.KickedElsewhere => ("Kicked (276) · press Relaunch", true),
                NetState.Disconnected when !net.Reconnectable => ("Disconnected", true),
                NetState.Disconnected when ShouldReconnect(r) && net.NextAttempt > now =>
                    ($"Disconnected · reconnecting in {net.NextAttempt - now:m\\:ss}", false),
                NetState.Disconnected when ShouldReconnect(r) => ("Disconnected · reconnecting…", false),
                NetState.Disconnected => ("Disconnected", false),
                NetState.Joining when net.Attempts > 0 => ("Reconnecting…", false),
                NetState.Captcha when _relaunching.Contains(r.Pid) => ("Security check · relaunching…", false),
                _ when _relaunching.Contains(r.Pid) && net is { JoinCount: 0 } => ("Main left · rejoining when it's back", false),
                NetState.Captcha => ("Security check · press Relaunch", true),
                NetState.GaveUp when _relaunching.Contains(r.Pid) => ("Couldn't reconnect · relaunching…", false),
                NetState.GaveUp => ("Couldn't reconnect · press Relaunch", true),
                _ when _gameStatus.TryGetValue(r.Pid, out var g) => (g, false),
                _ => ("", false),
            };
            r.NetText = text;
            r.NetUrgent = urgent;
            r.CanRelaunch = urgent && r.FromPluriox;
        }
    }

    /// <summary>
    /// Closes a broken window and opens that account's own browser profile on the game page. Pressing Play
    /// there gives a client signed in as the right account. If Roblox asks for the check in the browser,
    /// solving it there is fine: the browser is signed in as that account.
    /// </summary>
    private async void Relaunch_Click(object sender, System.Windows.RoutedEventArgs e)
    {
        if (((System.Windows.FrameworkElement)sender).Tag is not int pid) return;
        var row = _clients.FirstOrDefault(c => c.Pid == pid);
        var slot = row == null ? null : _accounts.FirstOrDefault(a => a.Label == row.Account);
        if (row == null || slot == null) { Toast("Couldn't tell which account that window belongs to.", ToastKind.Error); return; }

        row.CanRelaunch = false;
        RobloxClients.Close(pid);
        await Task.Delay(1500);
        Refresh();
        if (Launch(slot, quiet: true))
            Toast($"Closed the broken {slot.Label} window and opened {slot.Label} in {slot.BrowserName}. Press Play there. If a \"press and hold\" check appears in the browser, it's safe to do it there.", ToastKind.Info);
    }

    private static string Shorten(string s) => s.Length <= 90 ? s : s[..87] + "…";
}
