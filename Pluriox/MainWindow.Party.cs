using System.Windows;
using System.Windows.Controls;

namespace Pluriox;

/// <summary>
/// Party, the persistent reconnector: a leader plus the accounts that should always be playing with it.
/// Every 10 seconds Pluriox checks each one:
/// - in a game: fine.
/// - not running: launch it (the leader on the game page; members follow the leader once it's in a game).
/// - running but not in a game: waiting in line for a full server is fine (left alone); otherwise it gets
///   4 minutes to get in before it counts as a failed launch and is closed.
/// - 3 failed launches in a row for one account: the whole party is relaunched.
/// Disconnects and security checks are still handled by the one-at-a-time recovery queue.
/// </summary>
public partial class MainWindow
{
    private sealed class PartyMemberState
    {
        public int Fails;
        /// <summary>When Pluriox launched it (or first saw it not in a game); null while it's in a game.</summary>
        public DateTime? Since;
        public string Status = "";
    }

    private readonly Dictionary<string, PartyMemberState> _party = [];
    private bool _partyBusy;
    private int _partyTick;
    private static readonly TimeSpan PartyJoinTimeout = TimeSpan.FromMinutes(4);
    private const int PartyMaxFails = 3;

    private PartySettings Party => _settings.Party;

    private List<AccountSlot> PartyAccounts()
    {
        var leader = _accounts.FirstOrDefault(a => a.Label == Party.Leader);
        if (leader == null) return [];
        return [leader, .. _accounts.Where(a => a != leader && Party.Members.Contains(a.Label))];
    }

    private PartyMemberState StateOf(AccountSlot a) =>
        _party.TryGetValue(a.Label, out var s) ? s : _party[a.Label] = new PartyMemberState();

    /// <summary>Runs every second with the AFK timer; does its check every 10 seconds.</summary>
    private void PartyTick()
    {
        if (App.Demo || !Party.Enabled || ++_partyTick % 10 != 0 || _partyBusy) return;
        _ = PartyCheckAsync();
    }

    private async Task PartyCheckAsync()
    {
        _partyBusy = true;
        try
        {
            var party = PartyAccounts();
            if (party.Count == 0) { PartyStatusText.Text = "Pick a leader to start."; return; }
            var leader = party[0];
            // Something bigger is in charge right now: a restart, Launch all or Quick Launch.
            if (RecoveryBusy || _launchCts != null || _quickCts != null) { ShowPartyStatus(party, "Paused while a restart or launch is running."); return; }

            bool launchedOne = false;
            foreach (var acc in party)
            {
                var st = StateOf(acc);
                var row = RowOf(acc);

                if (IsInGame(acc)) { st.Fails = 0; st.Since = null; st.Status = "in the game"; continue; }
                if (acc.IsLaunching) { st.Status = "launching…"; continue; }

                if (row != null)
                {
                    var net = _net.Get(row.Pid);
                    // Disconnects and security checks: the one-at-a-time recovery queue deals with those.
                    if (_recoveringPid == row.Pid || _relaunching.Contains(row.Pid) || (net != null && NeedsRecovery(row, net)))
                    { st.Status = _recoveryStatus.GetValueOrDefault(row.Pid, "recovering…"); continue; }

                    // A full server: Roblox puts it in line. That's fine, let it wait.
                    if (row.Hwnd != IntPtr.Zero && !Native.IsIconic(row.Hwnd)
                        && await ReadWindowAsync(row.Hwnd) is { } lines && ScreenText.LooksLikeQueue(lines))
                    { st.Since = DateTime.Now; st.Status = "waiting in line (server full)"; continue; }

                    st.Since ??= DateTime.Now;
                    bool broken = net is { State: NetState.Disconnected or NetState.Captcha or NetState.GaveUp };
                    if (!broken && DateTime.Now - st.Since < PartyJoinTimeout)
                    { st.Status = $"getting in… ({(DateTime.Now - st.Since.Value):m\\:ss})"; continue; }

                    // Stuck (or dropped and not being recovered): close it; it's launched again below / next check.
                    st.Fails++;
                    st.Since = null;
                    st.Status = $"didn't get in (fail {st.Fails} of {PartyMaxFails}), closing it";
                    RobloxClients.Close(row.Pid);
                    Toast($"Party: {acc.Label} didn't get into the game. Closed it to launch again (fail {st.Fails} of {PartyMaxFails}).", ToastKind.Warning);
                    continue;
                }

                // Not running.
                if (st.Since != null)
                {
                    // Pluriox launched it, but no client ever appeared: that's a failed launch too.
                    st.Fails++;
                    st.Since = null;
                }
                if (st.Fails >= PartyMaxFails) break;
                if (acc != leader && !IsInGame(leader)) { st.Status = $"waiting for {leader.Label} to be in a game"; continue; }
                if (launchedOne) { st.Status = "next to launch"; continue; } // one launch per check, so they don't collide

                st.Since = DateTime.Now;
                st.Status = "launching…";
                if (acc == leader) Launch(acc, quiet: true);
                else RelaunchIntoGroup(acc);
                Toast($"Party: {acc.Label} wasn't playing. Launching it{(acc == leader ? "" : $" to join {leader.Label}")}.", ToastKind.Info);
                launchedOne = true;
            }

            // One account keeps failing: relaunch the whole party.
            if (party.FirstOrDefault(a => StateOf(a).Fails >= PartyMaxFails) is { } failing)
            {
                foreach (var a in party) { StateOf(a).Fails = 0; StateOf(a).Since = null; }
                _ = RestartGroupAsync(party, $"Party: {failing.Label} failed to get in {PartyMaxFails} times", partyOnly: true);
            }
            ShowPartyStatus(party, null);
        }
        catch (Exception ex) { PartyStatusText.Text = $"Party check problem: {ex.Message}"; }
        finally { _partyBusy = false; }
    }

    private void ShowPartyStatus(List<AccountSlot> party, string? note)
    {
        var lines = party.Select((a, i) => $"{(i == 0 ? "★ " : "• ")}{a.Label}: {(StateOf(a).Status is { Length: > 0 } s ? s : "checking…")}");
        PartyStatusText.Text = (note != null ? note + "\n" : "") + string.Join("\n", lines);
    }

    // ================= Party card (AFK tab) =================

    private void InitPartyControls()
    {
        PartyBox.IsChecked = Party.Enabled;
        BuildPartyControls();
    }

    private void BuildPartyControls()
    {
        var labels = _accounts.Select(a => a.Label).ToList();
        PartyLeaderBox.ItemsSource = labels;
        if (!labels.Contains(Party.Leader)) Party.Leader = _accounts.FirstOrDefault(a => a.IsMain)?.Label ?? labels.FirstOrDefault() ?? "";
        PartyLeaderBox.SelectedItem = Party.Leader;

        PartyMembersPanel.Children.Clear();
        foreach (var a in _accounts.Where(a => a.Label != Party.Leader))
        {
            var box = new CheckBox
            {
                Content = a.Label,
                IsChecked = Party.Members.Contains(a.Label),
                Tag = a.Label,
                Margin = new Thickness(0, 0, 18, 8),
                Foreground = (System.Windows.Media.Brush)FindResource("Text"),
            };
            box.Checked += PartyMember_Changed;
            box.Unchecked += PartyMember_Changed;
            PartyMembersPanel.Children.Add(box);
        }
        PartyStatusText.Text = Party.Enabled ? "Checking every 10 seconds…" : "Off.";
    }

    private void Party_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        Party.Enabled = PartyBox.IsChecked == true;
        _party.Clear();
        Save();
        if (Party.Enabled && Party.Members.Count == 0)
            Toast("Party on. Tick the accounts that should play with the leader.", ToastKind.Info);
        else if (Party.Enabled)
            Toast($"Party on: Pluriox keeps {Party.Leader} and {Party.Members.Count} account{(Party.Members.Count == 1 ? "" : "s")} playing together.", ToastKind.Success);
        PartyStatusText.Text = Party.Enabled ? "Checking every 10 seconds…" : "Off.";
    }

    private void PartyLeader_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || PartyLeaderBox.SelectedItem is not string leader || leader == Party.Leader) return;
        Party.Leader = leader;
        Party.Members.Remove(leader);
        _party.Clear();
        Save();
        BuildPartyControls();
    }

    private void PartyMember_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not CheckBox { Tag: string label } box) return;
        Party.Members.Remove(label);
        if (box.IsChecked == true) Party.Members.Add(label);
        Save();
    }
}
