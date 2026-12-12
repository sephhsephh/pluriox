using System.IO;

namespace Pluriox;

/// <summary>
/// "Press Play for me": after Pluriox opens the game page (or, for Quick Launch, the host's profile),
/// it finds the blue Play / Join button in that browser window and presses it once.
/// It's the same button you'd press; nothing about your sign-in is read or touched.
/// </summary>
public partial class MainWindow
{
    private async Task AutoPressAsync(PendingLaunch p, bool join)
    {
        if (App.Demo) return;
        string what = join ? "Join" : "Play";
        var start = DateTime.Now;
        DateTime? seenAt = null;
        bool ambiguousWarned = false;

        while (DateTime.Now - start < TimeSpan.FromSeconds(45))
        {
            await Task.Delay(1000);
            if (!_pending.Contains(p)) return; // the client is already up (or the launch was dropped)

            IntPtr hwnd = FindLaunchWindow(p, join, out bool ambiguous);
            if (ambiguous && !ambiguousWarned && DateTime.Now - start > TimeSpan.FromSeconds(6))
            {
                // Several Roblox pages are open in this browser: clicking the wrong one would launch the
                // wrong account, so leave this one to you.
                ambiguousWarned = true;
                Toast($"Several Roblox pages are open in {p.Slot.BrowserName}, so Pluriox won't guess which is {p.Slot.Label}'s. Press {what} yourself.", ToastKind.Warning);
                return;
            }
            if (hwnd == IntPtr.Zero || Native.IsIconic(hwnd)) continue;
            p.PageWindow = hwnd;

            System.Drawing.Point? button;
            bool alreadyLoading;
            try { (button, alreadyLoading) = await FindButtonAsync(hwnd, join); }
            catch (Exception) { (button, alreadyLoading) = (null, false); }
            if (alreadyLoading) return; // Play was already pressed (by you): never press a second time
            if (button == null) { seenAt = null; continue; }

            // Seen twice, a second apart: the page has finished loading, so the button responds.
            if (seenAt == null) { seenAt = DateTime.Now; continue; }
            // Wait for a pause in your typing (briefly), so the click doesn't land mid-keystroke.
            if ((Native.UserIdleMs() < 700 || _reconnectBusy) && DateTime.Now - seenAt < TimeSpan.FromSeconds(8)) continue;

            ClickAt(hwnd, button.Value);
            return; // exactly one press: a second one could start a duplicate client (error 276)
        }
        if (_pending.Contains(p))
            Toast($"Couldn't find the {what} button for {p.Slot.Label}. Press it yourself in {p.Slot.BrowserName}.", ToastKind.Warning);
    }

    /// <summary>
    /// The browser window showing this launch's page: the new window it opened, or (when the profile was
    /// already open and the page went into a tab) the one browser window whose page is a Roblox page.
    /// </summary>
    private static IntPtr FindLaunchWindow(PendingLaunch p, bool join, out bool ambiguous)
    {
        ambiguous = false;
        CaptureBrowserWindow(p);
        if (p.BrowserWindow != IntPtr.Zero && Native.IsWindow(p.BrowserWindow)) return p.BrowserWindow;
        if (DateTime.Now - p.At < TimeSpan.FromSeconds(3)) return IntPtr.Zero; // a new window may still appear

        // Only real roblox.com pages: "Game | Play on Roblox", or "Username - Roblox" (profile) for Join.
        var robloxPages = Browsers.TopLevelWindows(p.BrowserExe).Where(h => IsLaunchPage(WindowTitle(h), join)).ToList();
        if (robloxPages.Count == 1) return robloxPages[0];
        IntPtr fg = Native.GetForegroundWindow();
        if (robloxPages.Contains(fg)) return fg; // the browser brought the tab's window to the front
        ambiguous = robloxPages.Count > 1;
        return IntPtr.Zero;
    }

    /// <summary>
    /// Once the client is up: closes the tab showing the Roblox page Pluriox opened (Ctrl+W, only if that
    /// tab is still the one showing), then the browser window too if Pluriox opened a new one. If the
    /// account's browser was already open (your main's, usually), only the tab goes; the rest stays.
    /// </summary>
    private async Task CloseLaunchTabAsync(PendingLaunch p)
    {
        try
        {
            await Task.Delay(2500); // let the page finish handing over to the client
            IntPtr w = p.PageWindow != IntPtr.Zero && Native.IsWindow(p.PageWindow) ? p.PageWindow : p.BrowserWindow;
            if (w == IntPtr.Zero)
            {
                var pages = Browsers.TopLevelWindows(p.BrowserExe).Where(h => IsLaunchPage(WindowTitle(h), p.Join)).ToList();
                if (pages.Count == 1) w = pages[0]; // more than one: don't guess which tab is ours
            }
            if (w != IntPtr.Zero && Native.IsWindow(w) && IsLaunchPage(WindowTitle(w), p.Join))
            {
                for (int i = 0; i < 30 && Native.UserIdleMs() < 700; i++) await Task.Delay(300); // not mid-keystroke
                IntPtr previous = Native.GetForegroundWindow();
                Native.ForceForeground(w);
                await Task.Delay(150);
                if (Native.GetForegroundWindow() == w && IsLaunchPage(WindowTitle(w), p.Join))
                    AntiIdle.SendChord(0x11 /* Ctrl */, 0x57 /* W */);
                await Task.Delay(150);
                if (previous != IntPtr.Zero && previous != w && Native.IsWindow(previous)) Native.ForceForeground(previous);
            }
            // A window Pluriox opened just for this launch: close it if closing the tab didn't already.
            if (p.BrowserWindow != IntPtr.Zero)
            {
                await Task.Delay(1200);
                if (Native.IsWindow(p.BrowserWindow)) Browsers.CloseWindow(p.BrowserWindow);
            }
        }
        catch (Exception) { /* best effort: the browser stays open */ }
    }

    private static bool IsLaunchPage(string title, bool join) => join
        ? title.Contains(" - Roblox", StringComparison.OrdinalIgnoreCase) // profile pages: "Username - Roblox"
          && !title.Contains("Roblox Den", StringComparison.OrdinalIgnoreCase)
        : title.Contains("Play on Roblox", StringComparison.OrdinalIgnoreCase);

    private static string WindowTitle(IntPtr h)
    {
        var sb = new System.Text.StringBuilder(512);
        Native.GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    /// <summary>
    /// Screen point of the Play (game page) or Join (profile page) button, or null. Also reports when the
    /// page already shows "Roblox is now loading", meaning Play was pressed already.
    /// </summary>
    private static async Task<(System.Drawing.Point? Button, bool AlreadyLoading)> FindButtonAsync(IntPtr hwnd, bool join)
    {
        using var bmp = ScreenText.CaptureClient(hwnd, out var origin);
        if (bmp == null) return (null, false);
        var c = BrowserPlay.FindPlayButton(bmp);
        if (c == null && !join) return (null, false);

        var lines = await ScreenText.ReadAsync(bmp, origin);
        string all = string.Join(" ", lines.Select(l => l.Text));
        if (all.Contains("now loading", StringComparison.OrdinalIgnoreCase) || all.Contains("Get ready", StringComparison.OrdinalIgnoreCase))
            return (null, true);
        if (join)
        {
            var label = lines.FirstOrDefault(l => new string(l.Text.Where(char.IsLetter).ToArray()).Equals("join", StringComparison.OrdinalIgnoreCase));
            if (label != null) return (label.Center, false);
        }
        return (c == null ? null : new System.Drawing.Point(origin.X + c.Value.X, origin.Y + c.Value.Y), false);
    }

    // ================= My layout =================

    private sealed class LayoutTrack
    {
        public DateTime FirstSeen = DateTime.Now;
        public bool Placed;
        public SavedSpot? Last;
    }
    private readonly Dictionary<int, LayoutTrack> _layoutTrack = [];
    private Dictionary<string, SavedSpot> Spots => _settings.Layout.Spots;

    /// <summary>
    /// Runs with each refresh while "My layout" is selected. Learns where you put each account's window
    /// (once it has stayed put for a moment), and puts newly opened windows back in their spot.
    /// </summary>
    private void MyLayoutTick()
    {
        if (App.Demo || _settings.Layout.Kind != Arrangement.MyLayout) return;
        var rows = ActiveRows().Where(r => r.FromPluriox && r.Hwnd != IntPtr.Zero).ToList();
        foreach (int gone in _layoutTrack.Keys.Where(k => rows.All(r => r.Pid != k)).ToList()) _layoutTrack.Remove(gone);

        bool learned = false;
        foreach (var r in rows)
        {
            if (!_layoutTrack.TryGetValue(r.Pid, out var t)) _layoutTrack[r.Pid] = t = new LayoutTrack();
            if (DateTime.Now - t.FirstSeen < TimeSpan.FromSeconds(8)) continue; // still opening and resizing itself
            if (!t.Placed)
            {
                t.Placed = true;
                if (_settings.Layout.AutoArrange && Spots.TryGetValue(r.Account, out var spot)) WindowLayout.Place(r.Hwnd, spot);
                continue;
            }
            var now = WindowLayout.Where(r.Hwnd);
            if (now != null && t.Last != null && WindowLayout.Same(now, t.Last, 2)
                && (!Spots.TryGetValue(r.Account, out var saved) || !WindowLayout.Same(now, saved)))
            {
                Spots[r.Account] = now;
                learned = true;
            }
            t.Last = now;
        }
        if (learned) Save();
    }

    /// <summary>Remembers where every account's window is right now. Returns how many.</summary>
    private int LearnLayout(bool force)
    {
        int n = 0;
        foreach (var r in ActiveRows().Where(r => r.FromPluriox && r.Hwnd != IntPtr.Zero))
        {
            var now = WindowLayout.Where(r.Hwnd);
            if (now == null) continue;
            if (force || !Spots.ContainsKey(r.Account)) { Spots[r.Account] = now; n++; }
            if (_layoutTrack.TryGetValue(r.Pid, out var t)) { t.Placed = true; t.Last = now; }
        }
        return n;
    }

    /// <summary>Puts every account's window back where you last had it.</summary>
    private void ApplyMyLayout(bool quiet)
    {
        int moved = 0, known = 0;
        foreach (var r in ActiveRows().Where(r => r.FromPluriox && r.Hwnd != IntPtr.Zero))
        {
            if (!Spots.TryGetValue(r.Account, out var spot)) continue;
            known++;
            if (WindowLayout.Place(r.Hwnd, spot)) moved++;
        }
        if (quiet) return;
        Toast(known == 0
            ? "My layout hasn't learned any spots yet: place your windows and Pluriox remembers them."
            : moved == 0 ? "Every window is already in its spot." : $"Put {moved} window{(moved == 1 ? "" : "s")} back in {(moved == 1 ? "its spot" : "their spots")}.",
            known == 0 ? ToastKind.Info : ToastKind.Success);
    }
}
