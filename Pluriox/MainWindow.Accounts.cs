using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Pluriox;

/// <summary>Accounts tab: adding, removing, main account and launch pacing.</summary>
public partial class MainWindow
{
    private void InitAccountControls()
    {
        var browsers = Browsers.Detect();
        BrowserBox.ItemsSource = browsers;
        if (browsers.Count > 0) BrowserBox.SelectedIndex = 0;
        LaunchDelaySlider.Value = _settings.LaunchDelaySeconds;
        LaunchDelayText.Text = $"{_settings.LaunchDelaySeconds} s";
    }

    private void BrowserBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var items = new List<object> { Browsers.NewProfileMarker };
        if (BrowserBox.SelectedItem is BrowserInfo b) items.AddRange(Browsers.GetProfiles(b));
        ProfileBox.ItemsSource = items;
        ProfileBox.SelectedIndex = 0;
    }

    private void NewLabel_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) AddAccount_Click(sender, e);
    }

    private void AddAccount_Click(object sender, RoutedEventArgs e)
    {
        string label = NewLabel.Text.Trim();
        if (label.Length == 0) { Toast("Type a name for the account first (e.g. Main, Alt 1).", ToastKind.Warning); NewLabel.Focus(); return; }
        if (BrowserBox.SelectedItem is not BrowserInfo browser) { Toast("No Chrome, Edge or Brave browser was found.", ToastKind.Error); return; }
        if (_accounts.Any(a => a.Label.Equals(label, StringComparison.OrdinalIgnoreCase))) { Toast("You already have an account with that name.", ToastKind.Warning); return; }

        bool newProfile = ProfileBox.SelectedItem is not BrowserProfile;
        string profileDir = ProfileBox.SelectedItem is BrowserProfile p
            ? p.Directory
            : ("Pluriox " + Regex.Replace(label, @"[^A-Za-z0-9 _-]", "").Trim()).Trim();
        if (profileDir == "Pluriox") profileDir = "Pluriox " + (_accounts.Count + 1);

        if (_accounts.Any(a => a.BrowserExe == browser.ExePath && a.ProfileDirectory == profileDir))
        {
            Toast("Another account already uses that browser profile. Each account needs its own.", ToastKind.Warning);
            return;
        }

        bool makeMain = !_accounts.Any(a => a.IsMain) &&
                        (_accounts.Count == 0 || label.Contains("main", StringComparison.OrdinalIgnoreCase));
        _accounts.Add(new AccountSlot
        {
            Label = label,
            BrowserName = browser.Name,
            BrowserExe = browser.ExePath,
            ProfileDirectory = profileDir,
            CreatedByPluriox = newProfile,
            IsMain = makeMain,
        });
        NewLabel.Clear();
        Save();
        UpdateStats();
        UpdateCapacity();
        Toast(makeMain ? $"Added {label} as your main account. Press Play to log in the first time."
                       : $"Added {label}. Press Play to log in the first time.", ToastKind.Success);
    }

    /// <summary>Only one main account: starring one un-stars the others.</summary>
    private void Star_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not AccountSlot slot) return;
        if (slot.IsMain)
            foreach (var other in _accounts.Where(a => a != slot)) other.IsMain = false;
        Save();
        foreach (var row in _clients) row.IsMain = row.FromPluriox && _accounts.Any(a => a.IsMain && a.Label == row.Account);
        RunOptimizer();
        Toast(slot.IsMain ? $"{slot.Label} is now your main account. It won't be optimized or nudged."
                          : $"{slot.Label} is now an alt.", ToastKind.Info);
    }

    private async void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is not AccountSlot slot) return;
        bool canDelete = slot.CreatedByPluriox && slot.ProfileDirectory.StartsWith("Pluriox", StringComparison.Ordinal);
        if (!await ConfirmAsync($"Remove {slot.Label}?",
                "It's removed from Pluriox. Your Roblox account itself is not affected.",
                "Remove", danger: true,
                checkText: canDelete ? $"Also delete the browser profile Pluriox made for it (signs it out; the folder goes to the Recycle Bin)" : null))
            return;

        if (canDelete && DialogCheck.IsChecked == true)
        {
            string? error = Browsers.DeletePlurioxProfile(slot.BrowserExe, slot.ProfileDirectory);
            if (error != null) { Toast(error, ToastKind.Error); return; }
        }

        Anim.SlideOut(Container(AccountsList, slot), () =>
        {
            _accounts.Remove(slot);
            _pending.RemoveAll(p => p.Slot == slot);
            Save();
            UpdateStats();
            UpdateCapacity();
        });
        Toast(canDelete && DialogCheck.IsChecked == true ? $"Removed {slot.Label} and deleted its browser profile." : $"Removed {slot.Label}.", ToastKind.Success);
    }

    private void LaunchDelay_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || LaunchDelayText == null) return;
        _settings.LaunchDelaySeconds = (int)LaunchDelaySlider.Value;
        LaunchDelayText.Text = $"{_settings.LaunchDelaySeconds} s";
        Save();
    }
}
