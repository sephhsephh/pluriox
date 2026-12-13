using System.Windows;
using System.Windows.Controls;

namespace Pluriox;

/// <summary>AFK tab: AFK mode and the anti-idle nudger.</summary>
public partial class MainWindow
{
    private AfkSettings Afk => _settings.Afk;

    private void InitAfkControls()
    {
        NudgeActionBox.ItemsSource = new[] { "Jump (Space)", "Right-click (no movement)", "Tiny step forward (W)" };
        _syncingUi = true;
        AfkBox.IsChecked = Afk.Enabled;
        NudgeEverySlider.Value = Afk.NudgeEveryMinutes;
        WaitIdleSlider.Value = Afk.WaitForIdleSeconds;
        NudgeActionBox.SelectedIndex = (int)Afk.Action;
        AfkMainBox.IsChecked = Afk.IncludeMain;
        AutoReconnectBox.IsChecked = Afk.AutoReconnect;
        PreventSleepBox.IsChecked = _settings.PreventSleep;
        ApplySleepSetting();
        AutoRelaunchBox.IsChecked = Afk.AutoRelaunchOnCheck;
        MassRestartBox.IsChecked = Afk.MassRestart;
        RestartAllOnCheckBox.IsChecked = Afk.RestartAllOnCheck;
        _syncingUi = false;
        UpdateAfkLabels();
    }

    private void UpdateAfkLabels()
    {
        NudgeEveryText.Text = $"{Afk.NudgeEveryMinutes} min";
        WaitIdleText.Text = $"{Afk.WaitForIdleSeconds} s";
        StatAfk.Text = Afk.Enabled ? "On" : "Off";
        StatAfk.Foreground = (System.Windows.Media.Brush)FindResource(Afk.Enabled ? "Good" : "Text");
        if (!Afk.Enabled) StatAfkHint.Text = "AFK mode";
    }

    private void Afk_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _loading) return;
        bool on = AfkBox.IsChecked == true;
        Afk.Enabled = on;

        if (on)
        {
            // AFK alts should use as little of the PC as possible.
            if (Opt.Profile != OptimizeProfile.MaxSavings)
            {
                Afk.ProfileBeforeAfk = Opt.Profile;
                Opt.ApplyPreset(OptimizeProfile.MaxSavings);
            }
            Toast("AFK mode on: alts are kept in the game and switched to Max savings.", ToastKind.Success);
            if (!_accounts.Any(a => a.IsMain) && _accounts.Count > 1)
                Toast("Tip: mark your main account with ★ so AFK mode leaves it alone.", ToastKind.Warning);
        }
        else
        {
            if (Afk.ProfileBeforeAfk is { } previous && Opt.Profile == OptimizeProfile.MaxSavings)
            {
                if (previous == OptimizeProfile.Custom) Opt.Profile = OptimizeProfile.Custom;
                else Opt.ApplyPreset(previous);
            }
            Afk.ProfileBeforeAfk = null;
            foreach (var r in _clients) r.AfkText = "";
            Toast("AFK mode off.", ToastKind.Info);
        }
        Save();
        SyncProfileUi();
        RunOptimizer();
        UpdateCapacity();
        UpdateAfkLabels();
    }

    private void AfkOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _loading) return;
        Afk.NudgeEveryMinutes = (int)NudgeEverySlider.Value;
        Afk.WaitForIdleSeconds = (int)WaitIdleSlider.Value;
        Afk.Action = (NudgeAction)Math.Max(0, NudgeActionBox.SelectedIndex);
        Afk.IncludeMain = AfkMainBox.IsChecked == true;

        bool reconnect = AutoReconnectBox.IsChecked == true;
        if (reconnect && !Afk.AutoReconnect)
        {
            Toast(ScreenText.Available
                ? "Auto-reconnect on: dropped clients get Reconnect pressed for them (up to 3 tries). If Roblox asks for its \"press and hold\" check, that client is relaunched (or you're alerted, if relaunching is off)."
                : "Auto-reconnect on, but Windows text recognition isn't installed, so Pluriox can't find the Reconnect button. It will still alert you when a client drops or needs the check.",
                ScreenText.Available ? ToastKind.Success : ToastKind.Warning);
        }
        Afk.AutoReconnect = reconnect;
        Afk.AutoRelaunchOnCheck = AutoRelaunchBox.IsChecked == true;
        Afk.MassRestart = MassRestartBox.IsChecked == true;
        Afk.RestartAllOnCheck = RestartAllOnCheckBox.IsChecked == true;
        UpdateAfkLabels();
        Save();
    }

    private void PreventSleep_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _loading) return;
        _settings.PreventSleep = PreventSleepBox.IsChecked == true;
        ApplySleepSetting();
        Save();
        Toast(_settings.PreventSleep ? "Your PC won't go to sleep while Pluriox is open." : "Your PC can go to sleep again as usual.", ToastKind.Info);
    }

    /// <summary>Tells Windows to stay awake (or not) for as long as Pluriox runs. Windows undoes it when Pluriox closes.</summary>
    private void ApplySleepSetting()
    {
        if (App.Demo) return;
        Native.SetThreadExecutionState(_settings.PreventSleep ? Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED : Native.ES_CONTINUOUS);
    }

    private void AfkOption_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) => AfkOption_Changed(sender, (RoutedEventArgs)e);
    private void AfkOption_Changed(object sender, SelectionChangedEventArgs e) => AfkOption_Changed(sender, (RoutedEventArgs)e);

    private List<ClientRow> AfkRows() =>
        ActiveRows().Where(r => (r.FromPluriox || Opt.IncludeUnknown) && (!r.IsMain || Afk.IncludeMain) && !NeedsAttention(r)).ToList();

    /// <summary>Runs every second: keeps AFK clients alive and updates the countdowns.</summary>
    private void AfkTick()
    {
        if (!Afk.Enabled || _reconnectBusy) return;
        var rows = AfkRows();
        var targets = rows.Select(r => (r.Pid, r.Hwnd)).ToList();
        _antiIdle.Tick(targets, Afk);

        DateTime? soonest = null;
        foreach (var r in _clients)
        {
            if (!rows.Contains(r)) { r.AfkText = ""; continue; }
            var next = _antiIdle.NextNudge(r.Pid, Afk);
            var left = next - DateTime.Now;
            r.AfkText = left <= TimeSpan.Zero ? "AFK · waiting for you to pause" : $"AFK · next nudge {left:m\\:ss}";
            if (soonest == null || next < soonest) soonest = next;
        }
        StatAfkHint.Text = soonest is { } s && rows.Count > 0
            ? $"{rows.Count} kept alive · next in {Math.Max(0, (s - DateTime.Now).TotalMinutes):0} min"
            : "No AFK clients yet";
    }

    private void NudgeNow_Click(object sender, RoutedEventArgs e)
    {
        var rows = AfkRows();
        if (rows.Count == 0) { Toast("No alt clients to nudge.", ToastKind.Info); return; }
        int n = _antiIdle.NudgeNow(rows.Select(r => (r.Pid, r.Hwnd)).ToList(), Afk.Action);
        Toast($"Nudged {n} client{(n == 1 ? "" : "s")}.", ToastKind.Success);
    }
}
