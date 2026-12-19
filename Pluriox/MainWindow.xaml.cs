using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Pluriox;

/// <summary>
/// Main window: core state, the 2-second refresh loop, status and tabs.
/// Other parts live in MainWindow.Accounts.cs, .Performance.cs, .Afk.cs and .Ui.cs.
/// </summary>
public partial class MainWindow : Window
{
    private readonly MultiInstanceLock _lock = new();
    private readonly Settings _settings;
    private readonly PcSpecs _specs = PcSpecs.Detect();
    private readonly Optimizer _optimizer = new();
    private readonly AntiIdle _antiIdle = new();
    private readonly ObservableCollection<AccountSlot> _accounts;
    private readonly ObservableCollection<ClientRow> _clients = [];
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _afkTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private TrayIcon? _tray;

    /// <summary>A Play press waiting for its Roblox client to appear, with the browser window it opened.</summary>
    private sealed class PendingLaunch(AccountSlot slot, string browserExe, HashSet<IntPtr> windowsBefore)
    {
        public AccountSlot Slot { get; } = slot;
        public DateTime At { get; } = DateTime.Now;
        public string BrowserExe { get; } = browserExe;
        public HashSet<IntPtr> WindowsBefore { get; } = windowsBefore;
        /// <summary>The browser window Pluriox opened for this launch (found once it appears).</summary>
        public IntPtr BrowserWindow { get; set; }
        /// <summary>The browser window whose tab shows the launch page (found by auto Play, or at close time).</summary>
        public IntPtr PageWindow { get; set; }
        /// <summary>The page is a profile (Join) rather than a game page (Play).</summary>
        public bool Join { get; init; }
    }

    /// <summary>Play presses waiting for their Roblox client to appear, oldest first.</summary>
    private readonly List<PendingLaunch> _pending = [];
    private readonly HashSet<int> _removing = [];
    private Capacity _capacity;
    private bool _loading = true;
    private bool _syncingUi;
    private bool _firstRefresh = true;
    private int _lastClientCount = -1, _lastAccountCount = -1, _refreshCount;

    public MainWindow()
    {
        InitializeComponent();

        _settings = App.Demo ? DemoData.Settings() : Settings.Load();
        MigrateAccounts();
        _accounts = new ObservableCollection<AccountSlot>(_settings.Accounts);
        AccountsList.ItemsSource = _accounts;
        ClientsList.ItemsSource = _clients;
        _capacity = Capacity.Compute(_specs, _settings.Optimizer.Profile, 0, 0);

        InitHomeControls();
        InitAccountControls();
        InitPerformanceControls();
        InitAfkControls();
        InitGameControls();
        InitPartyControls();
        _loading = false;

        if (App.Demo)
        {
            if (App.SnapshotPath != null && !App.SnapshotDialog) Height = 1300;
            foreach (var row in DemoData.Clients(_accounts)) _clients.Add(row);
            _accounts[0].IsRunning = _accounts[1].IsRunning = true;
            _accounts[2].IsLaunching = true;
            UpdateStats();
            UpdateCapacity();
            SetStatus(true);
        }
        else
        {
            TryEnableMultiInstance();
            Refresh();
            _timer.Tick += (_, _) => Refresh();
            _timer.Start();
            _afkTimer.Tick += (_, _) => { AfkTick(); NetTick(); PartyTick(); };
            _afkTimer.Start();
        }

        if (!App.Demo) _tray = new TrayIcon(onShow: RestoreFromTray, onExit: Close);

        Loaded += OnLoaded;
        StateChanged += (_, _) =>
        {
            // A WindowChrome window overhangs the screen by the resize border when maximized.
            if (WindowState == WindowState.Minimized && _settings.MinimizeToTray && _tray != null) { Hide(); _tray.Show(); }
            Root.Margin = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
            MaxGlyph.Text = WindowState == WindowState.Maximized ? "" : "";
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && _dialog != null) CloseDialog(false); };
        Closed += (_, _) =>
        {
            _timer.Stop();
            _afkTimer.Stop();
            _launchCts?.Cancel();
            _tray?.Dispose();
            _lock.Dispose();
            if (!App.Demo)
            {
                // Optimizations only last while Pluriox runs.
                _optimizer.RevertAll();
                GraphicsGuard.HandOver(Opt);
            }
        };
    }

    /// <summary>Fills in fields that older settings files didn't have.</summary>
    private void MigrateAccounts()
    {
        foreach (var a in _settings.Accounts)
            if (a.ProfileDirectory.StartsWith("Pluriox ", StringComparison.Ordinal)) a.CreatedByPluriox = true;
        if (!_settings.Accounts.Any(a => a.IsMain))
        {
            var main = _settings.Accounts.FirstOrDefault(a => a.Label.Contains("main", StringComparison.OrdinalIgnoreCase));
            if (main != null) main.IsMain = true;
        }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Anim.SlideIn(Header, 0, 10);
        Anim.SlideIn(Pages, 120);
        await Dispatcher.InvokeAsync(() => MoveTabIndicator(TabHome, false), DispatcherPriority.Loaded);

        if (App.SnapshotPath != null)
        {
            var tab = App.SnapshotTab switch { 1 => TabAccounts, 2 => TabPerf, 3 => TabAfk, 4 => TabGames, _ => TabHome };
            tab.IsChecked = true;
            if (App.SnapshotAdvanced) AdvancedToggle.IsChecked = true;
            if (App.SnapshotQuick) { QuickLaunch_Click(this, new RoutedEventArgs()); await Task.Delay(500); }
            else if (App.Demo && App.SnapshotTab == 0) Toast("Alt 1 launched", ToastKind.Success);
            await Task.Delay(1900);
            if (App.SnapshotDialog)
            {
                _ = ConfirmAsync("Remove Alt 2?", "It's removed from Pluriox. Your Roblox account itself is not affected.", "Remove", true,
                    "Also delete this account's browser profile (signs it out; the folder goes to the Recycle Bin)");
                await Task.Delay(700);
            }
            SaveSnapshot(Root, App.SnapshotPath);
            Close();
        }
    }

    // ================= Multi-instance =================

    private void TryEnableMultiInstance()
    {
        if (_lock.IsActive) return;
        if (RobloxClients.Count() > 0) return; // Roblox already owns the lock; user must close it first.
        if (_lock.TryAcquire())
        {
            if (!_firstRefresh) Toast("Multi-instance is on. Open as many clients as you like.", ToastKind.Success);
            if (_settings.TeleportFix) ApplyTeleportFix();
        }
    }

    private void ApplyTeleportFix()
    {
        string? error = _lock.EnableTeleportFix();
        TeleportFixText.Text = error ?? "";
        TeleportFixMsg.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void FixButton_Click(object sender, RoutedEventArgs e)
    {
        if (!await ConfirmAsync("Close Roblox?",
                "Every running Roblox client will be closed so Pluriox can turn on multi-instance. Anything unsaved in those games will be lost.",
                "Close Roblox", danger: true)) return;

        FixIdle.Visibility = Visibility.Collapsed;
        FixBusy.Visibility = Visibility.Visible;
        FixButton.IsHitTestVisible = false;

        RobloxClients.CloseAll();
        for (int i = 0; i < 30 && RobloxClients.Count() > 0; i++) await Task.Delay(150);
        await Task.Delay(400); // let Windows release Roblox's lock

        FixIdle.Visibility = Visibility.Visible;
        FixBusy.Visibility = Visibility.Collapsed;
        FixButton.IsHitTestVisible = true;
        TryEnableMultiInstance();
        Refresh();
    }

    private void TeleportFix_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _settings.TeleportFix = TeleportFixBox.IsChecked == true;
        Save();

        if (!_lock.IsActive) return;
        if (_settings.TeleportFix) ApplyTeleportFix();
        else
        {
            _lock.DisableTeleportFix();
            TeleportFixMsg.Visibility = Visibility.Collapsed;
        }
    }

    // ================= Refresh (every 2 s) =================

    private void Refresh()
    {
        TryEnableMultiInstance();

        var infos = RobloxClients.Snapshot();
        var live = infos.Select(i => i.Pid).ToHashSet();
        bool changed = false, linksChanged = false;

        // Note the browser window each pending launch opened, so we can close it once its client is up.
        if (_settings.CloseBrowserAfterLaunch)
            foreach (var p in _pending) CaptureBrowserWindow(p);

        // Clients that closed: animate out, then drop.
        foreach (var row in _clients.Where(r => !live.Contains(r.Pid) && !_removing.Contains(r.Pid)).ToList())
        {
            _removing.Add(row.Pid);
            changed = true;
            linksChanged |= _settings.ClientLinks.RemoveAll(l => l.Pid == row.Pid) > 0;
            Anim.SlideOut(Container(ClientsList, row), () =>
            {
                _clients.Remove(row);
                _removing.Remove(row.Pid);
                UpdateStats();
            });
            Toast($"{row.Account} closed", ToastKind.Info);
        }

        // New or still-running clients.
        foreach (var info in infos)
        {
            var row = _clients.FirstOrDefault(r => r.Pid == info.Pid);
            if (row == null)
            {
                bool trusted = false;
                var slot = FindLinkedAccount(info) ?? (_firstRefresh ? null : ClaimPending(info, out trusted));
                if (slot != null && !_settings.ClientLinks.Any(l => l.Pid == info.Pid))
                {
                    _settings.ClientLinks.Add(new ClientLink(info.Pid, info.StartTime.Ticks, slot.Label));
                    linksChanged = true;
                }
                row = new ClientRow
                {
                    Pid = info.Pid,
                    StartTime = info.StartTime,
                    Account = slot?.Label ?? "Roblox client",
                    FromPluriox = slot != null,
                    AvatarBrush = slot?.AvatarBrush ?? (Brush)FindResource("AccentGradient"),
                    ClaimTrusted = trusted,
                };
                _clients.Add(row);
                changed = true;
                if (slot != null && !_firstRefresh) Toast($"{slot.Label} launched", ToastKind.Success);
            }
            row.Tick(info);
            row.IsMain = row.FromPluriox && _accounts.Any(a => a.IsMain && a.Label == row.Account);
        }

        // Launches where no client appeared in time (the Play button was never pressed, or still logging in).
        foreach (var p in _pending.Where(p => DateTime.Now - p.At > TimeSpan.FromSeconds(120)).ToList())
        {
            _pending.Remove(p);
            p.Slot.IsLaunching = false;
            Toast($"No client showed up for {p.Slot.Label}. On the game page, press the blue Play button (and sign in there if asked).", ToastKind.Warning);
        }

        foreach (var slot in _accounts)
            slot.IsRunning = _clients.Any(c => c.FromPluriox && c.Account == slot.Label && !_removing.Contains(c.Pid));

        var active = ActiveRows();
        if (_settings.Layout.LabelWindows)
            foreach (var r in active.Where(r => r.FromPluriox && r.Hwnd != IntPtr.Zero))
                WindowLayout.Label(r.Hwnd, $"Roblox · {r.Account}");

        RunOptimizer();
        RestoreMyGraphics();

        if (changed && _settings.Layout.AutoArrange && !_firstRefresh) ArrangeWindows(quiet: true);
        MyLayoutTick();
        if (linksChanged) Save();

        if (++_refreshCount % 5 == 1 || changed) UpdateCapacity();
        UpdateStats();
        UpdateSpecsLive();

        if (_lock.IsActive) SetStatus(true);
        else SetStatus(false, robloxRunning: infos.Count > 0);

        _firstRefresh = false;
    }

    private List<ClientRow> ActiveRows() => _clients.Where(c => !_removing.Contains(c.Pid)).ToList();

    /// <summary>Finds the account a client was launched for in an earlier Pluriox session.</summary>
    private AccountSlot? FindLinkedAccount(ClientInfo info)
    {
        var link = _settings.ClientLinks.FirstOrDefault(l => l.Pid == info.Pid && l.StartTicks == info.StartTime.Ticks);
        return link == null ? null : _accounts.FirstOrDefault(a => a.Label == link.Label);
    }

    /// <summary>Matches a newly started client to the oldest account waiting for one.</summary>
    private AccountSlot? ClaimPending(ClientInfo info, out bool trusted)
    {
        trusted = false;
        if (_pending.Count == 0) return null;
        var p = _pending[0];
        if (info.StartTime < p.At.AddSeconds(-3)) return null;
        // Only one launch was waiting, and it was recent: this client can only be that account.
        trusted = _pending.Count == 1 && info.StartTime - p.At < TimeSpan.FromSeconds(90);
        _pending.RemoveAt(0);
        p.Slot.IsLaunching = false;
        // The client is up, so the browser has done its job: close the tab it opened, then its window.
        if (_settings.CloseBrowserAfterLaunch)
        {
            CaptureBrowserWindow(p);
            _ = CloseLaunchTabAsync(p);
        }
        return p.Slot;
    }

    /// <summary>Finds the window the browser opened for this launch (any window that wasn't there before).</summary>
    private static void CaptureBrowserWindow(PendingLaunch p)
    {
        if (p.BrowserWindow != IntPtr.Zero) return;
        var now = Browsers.TopLevelWindows(p.BrowserExe);
        now.ExceptWith(p.WindowsBefore);
        if (now.Count > 0) p.BrowserWindow = now.First();
    }

    private void UpdateStats()
    {
        var active = ActiveRows();
        int count = active.Count;
        double mb = active.Sum(c => c.MemoryMb);
        double cpu = active.Sum(c => c.CpuPercent);

        if (count != _lastClientCount)
        {
            StatClients.Text = count.ToString();
            if (_lastClientCount >= 0) Anim.Pop(StatClients);
            _lastClientCount = count;
        }
        StatClientsMax.Text = $" / {_capacity.Total}";
        StatClients.Foreground = count > _capacity.Total ? (Brush)FindResource("Warn") : (Brush)FindResource("Text");
        StatMemory.Text = mb >= 1024 ? $"{mb / 1024:0.0} GB" : $"{mb:N0} MB";
        StatCpu.Text = $"{cpu:0}%";

        if (_accounts.Count != _lastAccountCount)
        {
            AccountsCount.Text = _accounts.Count == 1 ? "1 account" : $"{_accounts.Count} accounts";
            _lastAccountCount = _accounts.Count;
        }

        NoClients.Visibility = _clients.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        NoAccounts.Visibility = _accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetStatus(bool on, bool robloxRunning = false)
    {
        Color c = on ? Color.FromRgb(0x22, 0xC5, 0x5E) : Color.FromRgb(0xF5, 0x9E, 0x0B);
        StatusDot.Fill = StatusPulse.Fill = new SolidColorBrush(c);
        StatusPill.Background = new SolidColorBrush(Color.FromArgb(0x22, c.R, c.G, c.B));
        StatusPill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, c.R, c.G, c.B));
        StatusText.Foreground = new SolidColorBrush(on ? Color.FromRgb(0x86, 0xEF, 0xAC) : Color.FromRgb(0xFC, 0xD3, 0x4D));
        StatusText.Text = on ? "Multi-instance ON" : "Multi-instance OFF";
        FixButton.Visibility = !on && robloxRunning ? Visibility.Visible : Visibility.Collapsed;
        StatusDetail.Text = on
            ? $"Ready. Your PC can comfortably run about {_capacity.Total} clients right now. Keep Pluriox open while you play."
            : robloxRunning
                ? "Roblox was already running before Pluriox, so only one client can open. Close Roblox and Pluriox turns multi-instance on."
                : "Another program (like Bloxstrap or another multi-Roblox tool) is holding Roblox's lock. Close it, then restart Pluriox.";
    }

    // ================= Tabs =================

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (Pages == null || sender is not RadioButton tab) return;
        int index = int.Parse((string)tab.Tag);
        var pages = new UIElement[] { PageHome, PageAccounts, PagePerf, PageAfk, PageGames };
        for (int i = 0; i < pages.Length; i++)
        {
            if (i == index)
            {
                pages[i].Visibility = Visibility.Visible;
                Anim.SlideIn(pages[i], 0, 14);
            }
            else pages[i].Visibility = Visibility.Collapsed;
        }
        if (index == 2) { UpdateCapacity(); UpdateSpecsLive(); }
        if (index == 3 && !_partyBusy) BuildPartyControls(); // accounts may have changed
        MoveTabIndicator(tab, true);
    }

    private void MoveTabIndicator(RadioButton tab, bool animate)
    {
        if (!tab.IsLoaded) return;
        var p = tab.TranslatePoint(new Point(0, 0), TabsGrid);
        var t = (TranslateTransform)TabIndicator.RenderTransform;
        var dur = TimeSpan.FromMilliseconds(animate ? 320 : 0);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        t.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(p.X, dur) { EasingFunction = ease });
        TabIndicator.BeginAnimation(WidthProperty, new DoubleAnimation(tab.ActualWidth, dur) { EasingFunction = ease });
    }

    // ================= Title bar =================

    private void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    /// <summary>Brings the window back from the system tray.</summary>
    private void RestoreFromTray()
    {
        _tray?.Hide();
        Show();
        WindowState = WindowState.Normal;
        Activate();
        Topmost = true; Topmost = false; // nudge it to the front
    }
    private void Max_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    // ================= Helpers =================

    private static UIElement? Container(ItemsControl list, object item) =>
        list.ItemContainerGenerator.ContainerFromItem(item) as UIElement;

    private void Save()
    {
        if (App.Demo) return;
        _settings.Accounts = _accounts.ToList();
        try { _settings.Save(); }
        catch (Exception ex) { Toast($"Couldn't save settings: {ex.Message}", ToastKind.Error); }
    }
}
