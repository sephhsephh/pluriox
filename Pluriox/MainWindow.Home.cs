using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace Pluriox;

/// <summary>Home tab: game link, launching, running clients and window layout.</summary>
public partial class MainWindow
{
    private CancellationTokenSource? _launchCts;

    private void InitHomeControls()
    {
        GameBox.Text = _settings.GameLink;
        TeleportFixBox.IsChecked = _settings.TeleportFix;

        LayoutBox.ItemsSource = new[] { "Grid", "Main + sidebar", "Side by side", "Stacked", "My layout" };
        LayoutBox.SelectedIndex = (int)_settings.Layout.Kind;
        SaveLayoutBtn.Visibility = _settings.Layout.Kind == Arrangement.MyLayout ? Visibility.Visible : Visibility.Collapsed;
        var monitors = WindowLayout.Monitors();
        MonitorBox.ItemsSource = monitors;
        MonitorBox.SelectedIndex = monitors.Count == 0 ? -1 : Math.Clamp(_settings.Layout.MonitorIndex, 0, monitors.Count - 1);
        MonitorBox.Visibility = monitors.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        AutoArrangeBox.IsChecked = _settings.Layout.AutoArrange;
        LabelWindowsBox.IsChecked = _settings.Layout.LabelWindows;
        CloseBrowserBox.IsChecked = _settings.CloseBrowserAfterLaunch;
        TrayBox.IsChecked = _settings.MinimizeToTray;
        AutoPlayBox.IsChecked = _settings.AutoPressPlay;
    }

    private void CloseBrowser_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.CloseBrowserAfterLaunch = CloseBrowserBox.IsChecked == true;
        Save();
    }

    private void AutoPlay_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.AutoPressPlay = AutoPlayBox.IsChecked == true;
        Save();
    }

    private void MinimizeToTray_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.MinimizeToTray = TrayBox.IsChecked == true;
        Save();
    }

    private void GameBox_LostFocus(object sender, RoutedEventArgs e)
    {
        _settings.GameLink = GameBox.Text.Trim();
        Save();
    }

    /// <summary>
    /// Turns a place ID or roblox.com link into the game's page URL. Returns null if it isn't a Roblox URL.
    ///
    /// We open the game's own page (not the old games/start?placeId auto-launch link): Roblox changed the
    /// Play flow so only the website's Play button mints a launch ticket the client actually signs in with.
    /// The old auto-launch link opens the client signed-out, so the user presses the blue Play button.
    /// </summary>
    private static string? BuildUrl(string input)
    {
        input = input.Trim();
        if (input.Length == 0) return "https://www.roblox.com/home";
        if (Regex.IsMatch(input, @"^\d+$")) return $"https://www.roblox.com/games/{input}";

        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri)) return null;
        bool robloxHost = uri.Host.Equals("roblox.com", StringComparison.OrdinalIgnoreCase)
                          || uri.Host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase);
        if (uri.Scheme != Uri.UriSchemeHttps || !robloxHost) return null;

        // A games/start?placeId link → the game page; otherwise keep the page they gave.
        var byQuery = Regex.Match(uri.Query, @"[?&]placeId=(\d+)", RegexOptions.IgnoreCase);
        if (byQuery.Success) return $"https://www.roblox.com/games/{byQuery.Groups[1].Value}";
        var byPath = Regex.Match(uri.AbsolutePath, @"^/games/(\d+)");
        return byPath.Success ? $"https://www.roblox.com/games/{byPath.Groups[1].Value}" : uri.ToString();
    }

    /// <summary>Opens one account. Returns false if it couldn't start.</summary>
    private bool Launch(AccountSlot slot, bool quiet = false)
    {
        if (slot.IsLaunching) return false;
        string? url = BuildUrl(GameBox.Text);
        if (url == null) { Toast("That doesn't look like a Roblox game link or place ID.", ToastKind.Error); return false; }

        if (!_lock.IsActive && RobloxClients.Count() > 0)
        {
            Toast("Multi-instance is off, so this would replace your open client. Turn it on first (button at the top).", ToastKind.Warning);
            return false;
        }

        PrepareGraphicsFor(slot);
        try
        {
            OpenInBrowser(slot, url);
            if (!quiet) Toast(_settings.AutoPressPlay ? $"Opened {slot.Label} in {slot.BrowserName}. Pluriox will press Play once the page loads." : $"Opened {slot.Label} in {slot.BrowserName}. Press the blue Play button on the game page to join.", ToastKind.Info);
            return true;
        }
        catch (Exception ex)
        {
            Toast($"Couldn't open {slot.BrowserName}: {ex.Message}", ToastKind.Error);
            return false;
        }
    }

    /// <summary>Opens a profile at a URL and starts tracking it, noting the browser's windows first so we can tell which one is new.</summary>
    private void OpenInBrowser(AccountSlot slot, string url)
    {
        var before = _settings.CloseBrowserAfterLaunch || _settings.AutoPressPlay ? Browsers.TopLevelWindows(slot.BrowserExe) : [];
        Browsers.Open(slot.BrowserExe, slot.ProfileDirectory, url);
        slot.IsLaunching = true;
        bool join = url.Contains("/users/", StringComparison.OrdinalIgnoreCase);
        // One waiting launch per account: an older one that never got its client must not claim this one's.
        _pending.RemoveAll(p => p.Slot == slot);
        var pending = new PendingLaunch(slot, slot.BrowserExe, before) { Join = join };
        _pending.Add(pending);
        if (_settings.AutoPressPlay) _ = AutoPressAsync(pending, join);
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is AccountSlot slot) Launch(slot);
    }

    /// <summary>Launches every account that isn't running, main first, one at a time. The recommended max is advisory only.</summary>
    private async void LaunchAll_Click(object sender, RoutedEventArgs e)
    {
        if (_launchCts != null) { _launchCts.Cancel(); return; } // second click = stop

        var queue = _accounts.Where(a => !a.IsRunning && !a.IsLaunching).OrderByDescending(a => a.IsMain).ToList();
        if (_accounts.Count == 0) { Toast("Add your accounts first (Accounts tab).", ToastKind.Info); TabAccounts.IsChecked = true; return; }
        if (queue.Count == 0) { Toast("All your accounts are already running.", ToastKind.Info); return; }

        _launchCts = new CancellationTokenSource();
        var token = _launchCts.Token;
        LaunchAllIdle.Visibility = Visibility.Collapsed;
        LaunchAllBusy.Visibility = Visibility.Visible;
        int launched = 0;
        bool warnedOverCap = false;
        try
        {
            for (int i = 0; i < queue.Count && !token.IsCancellationRequested; i++)
            {
                var slot = queue[i];
                // Recommended max is a heads-up, not a stop: warn once, then keep going if you want more.
                if (!warnedOverCap && ActiveRows().Count + _pending.Count >= _capacity.Total)
                {
                    warnedOverCap = true;
                    Toast($"Past the recommended {_capacity.Total} for your PC — launching the rest anyway. Watch for lag; turn on optimization (Performance tab) to fit more comfortably.", ToastKind.Warning);
                }
                LaunchAllText.Text = $"{slot.Label} ({i + 1}/{queue.Count}) - press Play on its page · click to stop";
                if (!Launch(slot, quiet: true)) break;
                launched++;

                // Wait for this client to appear once you press Play (give up after 2 min), then pause.
                var start = DateTime.Now;
                while (slot.IsLaunching && DateTime.Now - start < TimeSpan.FromSeconds(120) && !token.IsCancellationRequested)
                    await Task.Delay(500);
                if (i < queue.Count - 1) await Task.Delay(TimeSpan.FromSeconds(_settings.LaunchDelaySeconds), token);
            }
        }
        catch (TaskCanceledException) { }
        finally
        {
            LaunchAllIdle.Visibility = Visibility.Visible;
            LaunchAllBusy.Visibility = Visibility.Collapsed;
            if (token.IsCancellationRequested) Toast("Launch all stopped.", ToastKind.Info);
            else if (launched > 0) Toast($"Started {launched} account{(launched == 1 ? "" : "s")}.", ToastKind.Success);
            _launchCts = null;
        }
    }

    // ================= Clients =================

    private ClientRow? RowFor(object sender) =>
        ((FrameworkElement)sender).Tag is int pid ? _clients.FirstOrDefault(c => c.Pid == pid) : null;

    private void FocusClient_Click(object sender, RoutedEventArgs e)
    {
        if (RowFor(sender) is { Hwnd: var h } && h != IntPtr.Zero) WindowLayout.Focus(h);
        else Toast("That client's window isn't ready yet.", ToastKind.Info);
    }

    private void CloseClient_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is int pid) RobloxClients.Close(pid);
        Refresh();
    }

    private async void CloseAll_Click(object sender, RoutedEventArgs e)
    {
        if (RobloxClients.Count() == 0) { Toast("No Roblox clients are running.", ToastKind.Info); return; }
        if (!await ConfirmAsync("Close all Roblox clients?",
                "Every running client will be closed. Anything unsaved in those games will be lost.",
                "Close all", danger: true)) return;
        RobloxClients.CloseAll();
        ClearLaunchQueue();
        Refresh();
    }

    private void MinimizeAlts_Click(object sender, RoutedEventArgs e)
    {
        int n = 0;
        foreach (var r in ActiveRows().Where(r => !r.IsMain && r.Hwnd != IntPtr.Zero)) { WindowLayout.Minimize(r.Hwnd); n++; }
        Toast(n == 0 ? "No alt windows to minimize." : $"Minimized {n} alt window{(n == 1 ? "" : "s")}.", ToastKind.Info);
    }

    // ================= Layout =================

    private void Arrange_Click(object sender, RoutedEventArgs e) => ArrangeWindows(quiet: false);

    private void ArrangeWindows(bool quiet)
    {
        if (_settings.Layout.Kind == Arrangement.MyLayout) { ApplyMyLayout(quiet); return; }
        var windows = ActiveRows().Where(r => r.Hwnd != IntPtr.Zero)
            .OrderByDescending(r => r.IsMain).ThenBy(r => r.StartTime).Select(r => r.Hwnd).ToList();
        int n = WindowLayout.Arrange(windows, _settings.Layout);
        if (quiet) return;
        Toast(n == 0 ? "No Roblox windows to arrange yet." : $"Arranged {n} window{(n == 1 ? "" : "s")}.", n == 0 ? ToastKind.Info : ToastKind.Success);
    }

    private void LayoutBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LayoutBox.SelectedIndex < 0) return;
        _settings.Layout.Kind = (Arrangement)LayoutBox.SelectedIndex;
        SaveLayoutBtn.Visibility = _settings.Layout.Kind == Arrangement.MyLayout ? Visibility.Visible : Visibility.Collapsed;
        if (_settings.Layout.Kind == Arrangement.MyLayout)
        {
            Save();
            Toast(Spots.Count > 0
                ? $"My layout: {Spots.Count} saved spot{(Spots.Count == 1 ? "" : "s")}. Arrange puts each account's window back there; to change it, move the windows and press Save current layout."
                : "My layout: place your Roblox windows where you want them, then press Save current layout.", ToastKind.Info);
            return;
        }
        Save();
        if (ActiveRows().Count > 0) ArrangeWindows(quiet: true);
    }

    /// <summary>Saves where every account's window is right now as "My layout" (replacing the old spots of those accounts).</summary>
    private void SaveLayout_Click(object sender, RoutedEventArgs e)
    {
        int n = LearnLayout(force: true);
        Save();
        Toast(n == 0
            ? "No Pluriox windows are open to save. Open your clients, place them, then press Save again."
            : $"Saved the layout: {n} window{(n == 1 ? "" : "s")}. Each account's window goes back to its spot when it opens (with Auto-arrange on) or when you press Arrange.",
            n == 0 ? ToastKind.Info : ToastKind.Success);
    }

    private void MonitorBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || MonitorBox.SelectedIndex < 0) return;
        _settings.Layout.MonitorIndex = MonitorBox.SelectedIndex;
        Save();
    }

    private void LayoutOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.Layout.AutoArrange = AutoArrangeBox.IsChecked == true;
        _settings.Layout.LabelWindows = LabelWindowsBox.IsChecked == true;
        Save();
        if (_settings.Layout.AutoArrange) ArrangeWindows(quiet: true);
    }
}
