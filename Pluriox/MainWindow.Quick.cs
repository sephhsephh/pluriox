using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace Pluriox;

/// <summary>One account in the Quick Launch checklist.</summary>
public sealed class QuickItem(AccountSlot account) : Observable
{
    public AccountSlot Account { get; } = account;
    private bool _selected = true;
    public bool Selected { get => _selected; set => Set(ref _selected, value); }
}

/// <summary>
/// Quick Launch: open a host account, wait for it to be in a game, read its user id from the Roblox
/// log, then open each selected account with a "follow the host" link so they land in the same server.
/// They must be friends with the host for the follow to be allowed.
/// </summary>
public partial class MainWindow
{
    private readonly ObservableCollection<QuickItem> _quickItems = [];
    private CancellationTokenSource? _quickCts;

    private void QuickLaunch_Click(object sender, RoutedEventArgs e)
    {
        if (_accounts.Count < 2)
        {
            Toast("Add at least two accounts first — a host and one to join it.", ToastKind.Info);
            TabAccounts.IsChecked = true;
            return;
        }
        if (BuildUrl(GameBox.Text) == null)
        {
            Toast("Enter the game link or place ID first.", ToastKind.Warning);
            GameBox.Focus();
            return;
        }

        QuickHostBox.ItemsSource = _accounts.Select(a => a.Label).ToList();
        string host = _settings.QuickLaunchHost.Length > 0 ? _settings.QuickLaunchHost
                    : _accounts.FirstOrDefault(a => a.IsMain)?.Label ?? _accounts[0].Label;
        QuickHostBox.SelectedItem = _accounts.Any(a => a.Label == host) ? host : _accounts[0].Label;

        QuickWarn.Visibility = _settings.QuickLaunchFriendsConfirmed ? Visibility.Collapsed : Visibility.Visible;
        QuickDontWarn.IsChecked = false;
        RebuildQuickList();
        OpenOverlay(QuickLayer, QuickDim, QuickCard);
    }

    private void RebuildQuickList()
    {
        string? host = QuickHostBox.SelectedItem as string;
        _quickItems.Clear();
        foreach (var a in _accounts.Where(a => a.Label != host))
            _quickItems.Add(new QuickItem(a) { Selected = !a.IsRunning });
        QuickList.ItemsSource = _quickItems;
        UpdateQuickCount();
    }

    private void QuickHost_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (QuickHostBox.SelectedItem is string host)
        {
            _settings.QuickLaunchHost = host;
            if (!_loading) Save();
        }
        if (QuickList != null) RebuildQuickList();
    }

    private void QuickItem_Click(object sender, RoutedEventArgs e) => UpdateQuickCount();

    private void QuickSelectAll_Click(object sender, RoutedEventArgs e)
    {
        bool all = QuickSelectAll.IsChecked == true;
        foreach (var i in _quickItems) i.Selected = all;
        UpdateQuickCount();
    }

    private void UpdateQuickCount()
    {
        int n = _quickItems.Count(i => i.Selected);
        QuickCount.Text = n == 0 ? "No accounts selected" : $"{n} account{(n == 1 ? "" : "s")} will join the host";
        QuickSelectAll.IsChecked = _quickItems.Count > 0 && _quickItems.All(i => i.Selected);
    }

    private void QuickClose_Click(object sender, RoutedEventArgs e)
    {
        if (_quickCts != null) { _quickCts.Cancel(); return; }
        CloseOverlay(QuickLayer, QuickDim, QuickCard);
    }

    private async void QuickStart_Click(object sender, RoutedEventArgs e)
    {
        if (_quickCts != null) { _quickCts.Cancel(); return; } // second click = stop

        if (QuickHostBox.SelectedItem is not string hostLabel || _accounts.FirstOrDefault(a => a.Label == hostLabel) is not { } host)
        {
            Toast("Pick a host account.", ToastKind.Warning);
            return;
        }
        var joiners = _quickItems.Where(i => i.Selected).Select(i => i.Account).ToList();
        if (joiners.Count == 0) { Toast("Select at least one account to join the host.", ToastKind.Warning); return; }

        if (QuickDontWarn.IsChecked == true && !_settings.QuickLaunchFriendsConfirmed)
        {
            _settings.QuickLaunchFriendsConfirmed = true;
            Save();
        }

        _quickCts = new CancellationTokenSource();
        var token = _quickCts.Token;
        QuickStartIdle.Visibility = Visibility.Collapsed;
        QuickStartBusy.Visibility = Visibility.Visible;
        try
        {
            await RunQuickLaunch(host, joiners, token);
        }
        catch (OperationCanceledException) { Toast("Quick Launch stopped.", ToastKind.Info); }
        catch (Exception ex) { Toast($"Quick Launch problem: {ex.Message}", ToastKind.Error); }
        finally
        {
            QuickStartIdle.Visibility = Visibility.Visible;
            QuickStartBusy.Visibility = Visibility.Collapsed;
            _quickCts = null;
        }
    }

    private async Task RunQuickLaunch(AccountSlot host, List<AccountSlot> joiners, CancellationToken token)
    {
        // Start clean: launches from an earlier run that never got a client would otherwise claim this
        // run's windows (wrong names), and an account stuck on "launching" couldn't be launched again.
        foreach (var a in joiners.Append(host).Where(a => !a.IsRunning))
        {
            _pending.RemoveAll(p => p.Slot == a);
            a.IsLaunching = false;
        }

        // 1) Host first, unless it's already in a game.
        JoinInfo? hostJoin = null;
        if (!host.IsRunning)
        {
            var launchAt = DateTime.Now;
            QuickStartText.Text = $"Launching host {host.Label}…";
            if (!Launch(host, quiet: true)) return;

            QuickStartText.Text = $"Waiting for {host.Label} to join the game…";
            var deadline = DateTime.Now + TimeSpan.FromSeconds(75);
            while (DateTime.Now < deadline && !token.IsCancellationRequested)
            {
                await Task.Delay(1500, token);
                hostJoin = RobloxLogs.NewestJoinSince(launchAt);
                if (hostJoin is { UserId: > 0 }) break;
            }
        }
        else
        {
            hostJoin = RobloxLogs.NewestJoinSince(DateTime.Now.AddMinutes(-30));
        }

        if (token.IsCancellationRequested) return;

        if (hostJoin is not { UserId: > 0 })
        {
            Toast("Couldn't confirm the host joined the game (maybe it's still logging in). Try again once the host is in-game.", ToastKind.Warning);
            return;
        }

        // 2) The others follow the host into the same server. Give the host a moment to settle first.
        await Task.Delay(TimeSpan.FromSeconds(3), token);
        string followUrl = Browsers.FollowUserUrl(hostJoin.UserId);
        int done = 0;
        bool warnedOverCap = false;
        foreach (var slot in joiners)
        {
            if (token.IsCancellationRequested) break;
            if (slot.IsRunning) continue;
            // Recommended max is advisory: warn once, then keep joining the rest if you chose them.
            if (!warnedOverCap && ActiveRows().Count + _pending.Count >= _capacity.Total)
            {
                warnedOverCap = true;
                Toast($"Past the recommended {_capacity.Total} for your PC — joining the rest anyway. Watch for lag.", ToastKind.Warning);
            }

            QuickStartText.Text = $"Opening {slot.Label} ({done + 1}/{joiners.Count}) on {host.Label}'s profile…";
            try
            {
                PrepareGraphicsFor(slot);
                OpenInBrowser(slot, followUrl);
                done++;
            }
            catch (Exception ex) { Toast($"Couldn't open {slot.Label}: {ex.Message}", ToastKind.Error); }

            if (done < joiners.Count) await Task.Delay(TimeSpan.FromSeconds(_settings.LaunchDelaySeconds), token);
        }

        Toast(done == 0 ? "No accounts opened." : $"{host.Label} is hosting. Opened {host.Label}'s profile in {done} account{(done == 1 ? "" : "s")}" +
              (_settings.AutoPressPlay ? "; Pluriox presses Join on each." : " — press the blue Join button on each to drop into the same server."), ToastKind.Success);
        CloseOverlay(QuickLayer, QuickDim, QuickCard);

        // 3) Make sure everyone actually got in (in the background, so the Quick Launch panel is free).
        if (done > 0 && !token.IsCancellationRequested) _ = EnsureJoinedAsync(joiners, followUrl);
    }

    private CancellationTokenSource _ensureCts = new();

    /// <summary>
    /// Keeps launching any account whose client hasn't appeared, until all of them are running: the first
    /// retry after 100 s, then waiting longer each round (up to 10 minutes). Reset stops it.
    /// </summary>
    private async Task EnsureJoinedAsync(List<AccountSlot> joiners, string followUrl)
    {
        var token = _ensureCts.Token;
        try
        {
            for (int round = 0; ; round++)
            {
                var waitUntil = DateTime.Now + TimeSpan.FromSeconds(100) + TimeSpan.FromMinutes(Math.Min(10, round == 0 ? 0 : Math.Pow(2, round - 1)));
                while (DateTime.Now < waitUntil && joiners.Any(j => !j.IsRunning))
                    await Task.Delay(3000, token);
                var missing = joiners.Where(j => !j.IsRunning && !j.IsLaunching).ToList();
                if (joiners.All(j => j.IsRunning)) return;
                if (missing.Count == 0) continue; // still on their way
                Toast($"{string.Join(", ", missing.Select(m => m.Label))} didn't open. Trying again (round {round + 1})…", ToastKind.Warning);
                foreach (var slot in missing)
                {
                    token.ThrowIfCancellationRequested();
                    if (slot.IsRunning) continue;
                    _pending.RemoveAll(p => p.Slot == slot);
                    slot.IsLaunching = false;
                    try { PrepareGraphicsFor(slot); OpenInBrowser(slot, followUrl); }
                    catch (Exception ex) { Toast($"Couldn't open {slot.Label}: {ex.Message}", ToastKind.Error); }
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(_settings.LaunchDelaySeconds, 10)), token);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    // ================= Overlay animation =================

    private void OpenOverlay(Grid layer, UIElement dim, FrameworkElement card)
    {
        layer.Visibility = Visibility.Visible;
        dim.Opacity = 0;
        Anim.Fade(dim, 1, 200);
        var scale = (System.Windows.Media.ScaleTransform)card.RenderTransform;
        var pop = new DoubleAnimation(0.9, 1, TimeSpan.FromMilliseconds(320)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.5 } };
        scale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, pop);
        scale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, pop);
        card.Opacity = 0;
        Anim.Fade(card, 1, 200);
    }

    private void CloseOverlay(Grid layer, UIElement dim, FrameworkElement card)
    {
        Anim.Fade(dim, 0, 160);
        Anim.Fade(card, 0, 160, () => { if (_quickCts == null) layer.Visibility = Visibility.Collapsed; });
    }
}
