using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Pluriox;

/// <summary>Performance tab: PC specs, recommended maximum, optimization profiles and advanced options.</summary>
public partial class MainWindow
{
    private OptimizerSettings Opt => _settings.Optimizer;

    private void InitPerformanceControls()
    {
        PriorityBox.ItemsSource = new[] { "Normal", "Below normal", "Low" };
        SpecCpu.Text = $"{_specs.CpuName} · {_specs.LogicalCores} threads";
        SpecGpu.Text = _specs.GpuVramMb >= 512 ? $"{_specs.GpuName} · {_specs.GpuVramMb / 1024:0.#} GB" : _specs.GpuName;
        SyncProfileUi();
        UpdateSpecsLive();
    }

    private static string ProfileName(OptimizeProfile p) => p switch
    {
        OptimizeProfile.Balanced => "Balanced",
        OptimizeProfile.MaxSavings => "Max savings",
        OptimizeProfile.Custom => "Custom",
        _ => "Off",
    };

    /// <summary>Puts the current optimizer settings into the controls without triggering change handlers.</summary>
    private void SyncProfileUi()
    {
        _syncingUi = true;
        try
        {
            (Opt.Profile switch
            {
                OptimizeProfile.Balanced => ProfBalanced,
                OptimizeProfile.MaxSavings => ProfMax,
                OptimizeProfile.Custom => ProfCustom,
                _ => ProfOff,
            }).IsChecked = true;

            FpsSlider.Value = Opt.FpsCap;
            LowGfxBox.IsChecked = Opt.LowGraphics;
            PriorityBox.SelectedIndex = (int)Opt.Priority;
            EcoBox.IsChecked = Opt.EfficiencyMode;
            TrimBox.IsChecked = Opt.TrimMemory;
            TrimSlider.Value = Opt.TrimEveryMinutes;
            MuteBox.IsChecked = Opt.MuteAlts;
            CoresBox.IsChecked = Opt.LimitCores;
            UnknownBox.IsChecked = Opt.IncludeUnknown;
            OptimizeMainBox.IsChecked = Opt.OptimizeMain;
            UpdateAdvancedLabels();

            var rec = OptimizerSettings.Recommend(_specs, _settings.Afk.Enabled);
            string mainNote = Opt.OptimizeMain ? "Applies to all accounts, your ★ main included." : "Applies to alt accounts only; your ★ main account runs at full quality.";
            ProfileHint.Text = $"{mainNote} Recommended for your PC: {ProfileName(rec)}.";
        }
        finally { _syncingUi = false; }
    }

    private void UpdateAdvancedLabels()
    {
        FpsText.Text = Opt.FpsCap == 0 ? "Unchanged" : $"{Opt.FpsCap} FPS";
        TrimText.Text = $"{Opt.TrimEveryMinutes} min";
        TrimSlider.IsEnabled = Opt.TrimMemory;
    }

    private void Profile_Checked(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _loading || sender is not RadioButton rb) return;
        var p = Enum.Parse<OptimizeProfile>((string)rb.Tag);
        if (p == OptimizeProfile.Custom) Opt.Profile = OptimizeProfile.Custom;
        else Opt.ApplyPreset(p);
        Save();
        SyncProfileUi();
        RunOptimizer();
        UpdateCapacity();
        if (p == OptimizeProfile.Custom && AdvancedToggle.IsChecked != true) AdvancedToggle.IsChecked = true;
    }

    private void Advanced_Changed(object sender, RoutedEventArgs e)
    {
        if (_syncingUi || _loading) return;
        Opt.FpsCap = (int)FpsSlider.Value;
        Opt.LowGraphics = LowGfxBox.IsChecked == true;
        Opt.Priority = (PriorityLevel)Math.Max(0, PriorityBox.SelectedIndex);
        Opt.EfficiencyMode = EcoBox.IsChecked == true;
        Opt.TrimMemory = TrimBox.IsChecked == true;
        Opt.TrimEveryMinutes = (int)TrimSlider.Value;
        Opt.MuteAlts = MuteBox.IsChecked == true;
        Opt.LimitCores = CoresBox.IsChecked == true;
        Opt.IncludeUnknown = UnknownBox.IsChecked == true;
        Opt.OptimizeMain = OptimizeMainBox.IsChecked == true;

        if (Opt.Profile != OptimizeProfile.Custom)
        {
            Opt.Profile = OptimizeProfile.Custom;
            _syncingUi = true;
            ProfCustom.IsChecked = true;
            _syncingUi = false;
        }
        UpdateAdvancedLabels();
        Save();
        RunOptimizer();
        UpdateCapacity();
    }

    // Sliders raise a different event type; route them to the same handler.
    private void Advanced_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) => Advanced_Changed(sender, (RoutedEventArgs)e);
    private void Advanced_Changed(object sender, SelectionChangedEventArgs e) => Advanced_Changed(sender, (RoutedEventArgs)e);

    private void Advanced_Toggled(object sender, RoutedEventArgs e)
    {
        bool open = AdvancedToggle.IsChecked == true;
        if (open)
        {
            AdvancedPanel.Visibility = Visibility.Visible;
            Anim.SlideIn(AdvancedPanel, 0, -8);
        }
        else Anim.Fade(AdvancedPanel, 0, 150, () => { if (AdvancedToggle.IsChecked != true) AdvancedPanel.Visibility = Visibility.Collapsed; });
    }

    /// <summary>One click: pick the best preset for this PC and apply it to every alt right now.</summary>
    private void Optimize_Click(object sender, RoutedEventArgs e)
    {
        var rec = OptimizerSettings.Recommend(_specs, _settings.Afk.Enabled);
        Opt.ApplyPreset(rec);
        Save();
        SyncProfileUi();
        RunOptimizer();
        UpdateCapacity();

        int alts = ActiveRows().Count(r => r.Optimized);
        string what = rec == OptimizeProfile.MaxSavings
            ? "efficiency mode, lower priority, memory trimming and mute"
            : "lower priority and mute";
        string msg = alts > 0
            ? $"{ProfileName(rec)} applied to {alts} alt client{(alts == 1 ? "" : "s")}: {what}. The {Opt.FpsCap} FPS cap and low graphics apply to alts you start from now on."
            : $"{ProfileName(rec)} is on. Alts you start now get {Opt.FpsCap} FPS, low graphics, {what}.";
        Toast(msg, ToastKind.Success);
        if (_accounts.Count > 1 && !_accounts.Any(a => a.IsMain))
            Toast("Tip: mark your main account with ★ (Accounts tab) so it stays at full quality.", ToastKind.Warning);
    }

    /// <summary>Applies or reverts per-process optimizations for every client.</summary>
    private void RunOptimizer()
    {
        if (App.Demo) return;
        var rows = ActiveRows();
        _optimizer.Sync(rows.Select(r => (r.Pid, ShouldOptimize(r))), Opt);
        foreach (var r in rows) r.Optimized = _optimizer.IsOptimized(r.Pid);
    }

    private bool ShouldOptimize(ClientRow r) => (!r.IsMain || Opt.OptimizeMain) && (r.FromPluriox || Opt.IncludeUnknown);

    /// <summary>
    /// Writes the right graphics/FPS into Roblox's settings file just before a client starts:
    /// alts get the optimized profile, the main account gets your own values back.
    /// </summary>
    private void PrepareGraphicsFor(AccountSlot slot)
    {
        var current = RobloxSettingsFile.Read();
        if (current == null) return;
        var mine = RememberMyGraphics(current);

        bool altTweaks = Opt.Enabled && (Opt.FpsCap > 0 || Opt.LowGraphics);
        var target = altTweaks && (!slot.IsMain || Opt.OptimizeMain) ? Opt.AltGraphics(mine) : mine;
        if (target == current) return;
        string? error = RobloxSettingsFile.Write(target);
        if (error != null) Toast(error, ToastKind.Warning);
    }

    private GraphicsProfile RememberMyGraphics(GraphicsProfile current)
    {
        var mine = Opt.MyGraphics(current);
        if (Opt.MainGraphics != mine) { Opt.MainGraphics = mine; Save(); }
        return mine;
    }

    /// <summary>
    /// Once no launch is waiting and the newest client has had time to read the file, your own values go
    /// back, so Roblox started without Pluriox runs at your normal FPS and quality.
    /// </summary>
    private void RestoreMyGraphics()
    {
        if (_pending.Count > 0 || ActiveRows().Any(r => DateTime.Now - r.StartTime < TimeSpan.FromSeconds(20))) return;
        if (RobloxSettingsFile.Read() is not { } current) return;
        var mine = RememberMyGraphics(current);
        if (mine != current) RobloxSettingsFile.Write(mine); // busy file: tried again in 2 s
    }

    // ================= Capacity & specs =================

    private void UpdateCapacity()
    {
        var rows = ActiveRows();
        double robloxNow = rows.Sum(r => r.MemoryMb);
        var alts = rows.Where(r => !r.IsMain && r.MemoryMb > 0).ToList();
        double altAvg = alts.Count >= 2 ? alts.Average(r => r.MemoryMb) : 0;
        var profile = _settings.Afk.Enabled ? OptimizeProfile.MaxSavings : Opt.Profile;
        _capacity = Capacity.Compute(_specs, profile == OptimizeProfile.Custom ? OptimizeProfile.Balanced : profile, robloxNow, altAvg);

        RecTotal.Text = _capacity.Total.ToString();
        RecDetail.Text = _capacity.Total <= 1
            ? $"Your PC is short on free {_capacity.LimitedBy}. Close other apps or turn on Max savings to run more."
            : $"1 main + {_capacity.Alts} alt{(_capacity.Alts == 1 ? "" : "s")} with {ProfileName(profile)} · limited by {_capacity.LimitedBy}. " +
              (profile == OptimizeProfile.Off ? "Turn on optimization to fit more." : "Updates live as your PC's load changes.");
        RecRam.Text = _capacity.RamMax.ToString();
        RecCpu.Text = _capacity.CpuMax.ToString();
        RecGpu.Text = _capacity.GpuMax >= 99 ? "—" : _capacity.GpuMax.ToString();
        StatClientsMax.Text = $" / {_capacity.Total}";
    }

    private void UpdateSpecsLive()
    {
        var (total, free) = PcSpecs.Memory();
        double used = total - free;
        SpecRam.Text = $"{used / 1024:0.0} of {total / 1024:0.0} GB in use";
        RamBar.Value = total > 0 ? used / total * 100 : 0;
        StatMemoryHint.Text = $"RAM used by Roblox · {free / 1024:0.0} GB free";
    }
}
