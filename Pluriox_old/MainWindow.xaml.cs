using System.Collections.ObjectModel;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace Pluriox;

public partial class MainWindow : Window
{
    private readonly MultiInstanceLock _lock = new();
    private readonly Settings _settings = Settings.Load();
    private readonly ObservableCollection<AccountSlot> _accounts;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private bool _loading = true;

    public MainWindow()
    {
        InitializeComponent();

        _accounts = new ObservableCollection<AccountSlot>(_settings.Accounts);
        AccountsList.ItemsSource = _accounts;
        GameBox.Text = _settings.GameLink;
        TeleportFixBox.IsChecked = _settings.TeleportFix;

        var browsers = Browsers.Detect();
        BrowserBox.ItemsSource = browsers;
        if (browsers.Count > 0) BrowserBox.SelectedIndex = 0;

        _loading = false;

        // Grab the lock right away if no Roblox client is running yet.
        TryEnableMultiInstance();
        Refresh();

        _timer.Tick += (_, _) => Refresh();
        _timer.Start();
        Closed += (_, _) => { _timer.Stop(); _lock.Dispose(); };
    }

    // ---------- Multi-instance ----------

    private void TryEnableMultiInstance()
    {
        if (_lock.IsActive) return;
        if (RobloxClients.Count() > 0) return; // Roblox already owns the lock; user must close it first.
        if (_lock.TryAcquire() && _settings.TeleportFix) ApplyTeleportFix();
    }

    private void ApplyTeleportFix()
    {
        string? error = _lock.EnableTeleportFix();
        TeleportFixMsg.Text = error ?? "";
        TeleportFixMsg.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void FixButton_Click(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(
            "Close every running Roblox client so Pluriox can turn on multi-instance?\n\nAnything unsaved in those games will be lost.",
            "Pluriox", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes) return;

        RobloxClients.CloseAll();
        // Give Windows a moment to release Roblox's lock.
        for (int i = 0; i < 20 && RobloxClients.Count() > 0; i++) Thread.Sleep(150);
        Thread.Sleep(300);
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

    // ---------- Refresh ----------

    private void Refresh()
    {
        TryEnableMultiInstance();

        var clients = RobloxClients.List();
        ClientsList.ItemsSource = clients;
        NoClients.Visibility = clients.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClientsHeader.Text = clients.Count == 0 ? "Running clients" : $"Running clients ({clients.Count})";
        NoAccounts.Visibility = _accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_lock.IsActive)
        {
            SetStatus("Multi-instance ON", "Good", Visibility.Collapsed,
                "You can open as many Roblox clients as your PC can handle. Keep Pluriox open while you play: closing it turns multi-instance off for new clients.");
        }
        else if (clients.Count > 0)
        {
            SetStatus("Multi-instance OFF", "Warn", Visibility.Visible,
                "Roblox was already running before Pluriox, so only one client can open. Close Roblox (or press the button) and Pluriox will turn multi-instance on.");
        }
        else
        {
            SetStatus("Multi-instance OFF", "Warn", Visibility.Collapsed,
                "Another program (for example Bloxstrap's or another multi-Roblox tool) is holding Roblox's lock. Close it, then restart Pluriox.");
        }
    }

    private void SetStatus(string text, string brushKey, Visibility fixButton, string detail)
    {
        StatusText.Text = text;
        StatusPill.Background = (Brush)FindResource(brushKey);
        FixButton.Visibility = fixButton;
        StatusDetail.Text = detail;
    }

    // ---------- Accounts ----------

    private void BrowserBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var items = new List<object> { Browsers.NewProfileMarker };
        if (BrowserBox.SelectedItem is BrowserInfo b) items.AddRange(Browsers.GetProfiles(b));
        ProfileBox.ItemsSource = items;
        ProfileBox.SelectedIndex = 0;
    }

    private void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        string label = NewLabel.Text.Trim();
        if (label.Length == 0) { Warn("Type a name for the account first (e.g. Main, Alt 1)."); return; }
        if (BrowserBox.SelectedItem is not BrowserInfo browser) { Warn("No Chrome, Edge or Brave browser was found."); return; }
        if (_accounts.Any(a => a.Label.Equals(label, StringComparison.OrdinalIgnoreCase))) { Warn("You already have an account with that name."); return; }

        string profileDir = ProfileBox.SelectedItem is BrowserProfile p
            ? p.Directory
            : "Pluriox " + Regex.Replace(label, @"[^A-Za-z0-9 _-]", "").Trim();
        if (profileDir == "Pluriox ") profileDir = "Pluriox " + (_accounts.Count + 1);

        if (_accounts.Any(a => a.BrowserExe == browser.ExePath && a.ProfileDirectory == profileDir))
        {
            Warn("Another account already uses that browser profile. Each account needs its own profile.");
            return;
        }

        _accounts.Add(new AccountSlot
        {
            Label = label,
            BrowserName = browser.Name,
            BrowserExe = browser.ExePath,
            ProfileDirectory = profileDir,
        });
        NewLabel.Clear();
        Save();
        Refresh();
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not AccountSlot slot) return;
        if (MessageBox.Show($"Remove \"{slot.Label}\" from Pluriox?\n\nThe browser profile and your login there are not deleted.",
                "Pluriox", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        _accounts.Remove(slot);
        Save();
        Refresh();
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not AccountSlot slot) return;

        string? url = BuildUrl(GameBox.Text);
        if (url == null) { Warn("That doesn't look like a Roblox game link or place ID."); return; }

        if (!_lock.IsActive && RobloxClients.Count() > 0)
        {
            Warn("Multi-instance is OFF, so this would replace your open Roblox client. Turn it on first (button at the top).");
            return;
        }

        try { Browsers.Open(slot.BrowserExe, slot.ProfileDirectory, url); }
        catch (Exception ex) { Warn($"Couldn't open {slot.BrowserName}: {ex.Message}"); }
    }

    /// <summary>Turns a place ID or roblox.com link into a URL. Returns null if it isn't a Roblox URL.</summary>
    private static string? BuildUrl(string input)
    {
        input = input.Trim();
        if (input.Length == 0) return "https://www.roblox.com/home";
        if (Regex.IsMatch(input, @"^\d+$")) return $"https://www.roblox.com/games/start?placeId={input}";

        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri)) return null;
        bool robloxHost = uri.Host.Equals("roblox.com", StringComparison.OrdinalIgnoreCase)
                          || uri.Host.EndsWith(".roblox.com", StringComparison.OrdinalIgnoreCase);
        if (uri.Scheme != Uri.UriSchemeHttps || !robloxHost) return null;

        // roblox.com/games/123/Name → join directly.
        var m = Regex.Match(uri.AbsolutePath, @"^/games/(\d+)");
        return m.Success ? $"https://www.roblox.com/games/start?placeId={m.Groups[1].Value}" : uri.ToString();
    }

    private void GameBox_LostFocus(object sender, RoutedEventArgs e)
    {
        _settings.GameLink = GameBox.Text.Trim();
        Save();
    }

    // ---------- Clients ----------

    private void CloseClient_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is int pid) RobloxClients.Close(pid);
        Refresh();
    }

    private void CloseAll_Click(object sender, RoutedEventArgs e)
    {
        if (RobloxClients.Count() == 0) return;
        if (MessageBox.Show("Close every running Roblox client?", "Pluriox", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        RobloxClients.CloseAll();
        Refresh();
    }

    private void Tile_Click(object sender, RoutedEventArgs e)
    {
        if (RobloxClients.Tile() == 0) Warn("No Roblox windows to arrange yet.");
    }

    // ---------- Helpers ----------

    private void Save()
    {
        _settings.Accounts = _accounts.ToList();
        try { _settings.Save(); }
        catch (Exception ex) { Warn($"Couldn't save settings: {ex.Message}"); }
    }

    private static void Warn(string message) =>
        MessageBox.Show(message, "Pluriox", MessageBoxButton.OK, MessageBoxImage.Information);
}
