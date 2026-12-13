using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;

namespace Pluriox;

/// <summary>
/// Which account a window really is. A launch is matched to the next client that starts, which can go
/// wrong (a launch that got stuck, two launches at once). So once a client's log shows its Roblox user
/// id, Pluriox checks it against the accounts and corrects the name if it doesn't match.
///
/// How Pluriox learns an account's user id:
/// - the account's name is that Roblox user's username or display name (looked up on Roblox's public
///   users API: only the user id is sent), or
/// - it was the only launch waiting when its client started, so the match can't be wrong.
/// </summary>
public partial class MainWindow
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    private readonly HashSet<long> _idLookups = [];

    /// <summary>Runs with each log poll.</summary>
    private void VerifyIdentities(List<ClientRow> rows)
    {
        foreach (var row in rows)
        {
            if (row.IdChecked || _net.Get(row.Pid) is not { HomeUserId: > 0 } net) continue;
            long id = net.HomeUserId; // the account the client started as (a later in-window sign-in doesn't count)

            var owner = _accounts.FirstOrDefault(a => a.RobloxUserId == id);
            if (owner != null)
            {
                row.IdChecked = true;
                if (owner.Label != row.Account) Relabel(row, owner);
                continue;
            }

            var claimed = row.FromPluriox ? _accounts.FirstOrDefault(a => a.Label == row.Account) : null;
            if (claimed is { RobloxUserId: 0 } && row.ClaimTrusted && !_accounts.Any(a => a.RobloxUserId == id))
            {
                claimed.RobloxUserId = id; // learned: this profile is this Roblox user
                row.IdChecked = true;
                Save();
                continue;
            }

            // Not sure yet: ask Roblox which username this id is, and see if an account is named after it.
            if (_idLookups.Add(id)) _ = LookUpUserAsync(id);
            else if (claimed is { RobloxUserId: > 0 } && claimed.RobloxUserId != id)
            {
                // Labelled as an account that is known to be someone else, and no account matches: unknown.
                row.IdChecked = true;
                Relabel(row, null);
            }
        }
    }

    /// <summary>Finds the account named after this Roblox user (username or display name) and remembers its id.</summary>
    private async Task LookUpUserAsync(long id)
    {
        try
        {
            using var doc = JsonDocument.Parse(await Http.GetStringAsync($"https://users.roblox.com/v1/users/{id}"));
            string name = doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            string display = doc.RootElement.TryGetProperty("displayName", out var d) ? d.GetString() ?? "" : "";
            var match = _accounts.Where(a => a.RobloxUserId == 0)
                                 .FirstOrDefault(a => SameName(a.Label, name) || SameName(a.Label, display));
            if (match != null && !_accounts.Any(a => a.RobloxUserId == id))
            {
                match.RobloxUserId = id;
                Save();
                foreach (var r in ActiveRows()) r.IdChecked = false; // re-check every window with what we now know
            }
        }
        catch (Exception)
        {
            await Task.Delay(TimeSpan.FromMinutes(1)); // offline or rate-limited: try again in a minute
            _idLookups.Remove(id);
        }
    }

    private static bool SameName(string label, string name) =>
        name.Length > 0 && Simplify(label) == Simplify(name);

    private static string Simplify(string s) => new string(s.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();

    /// <summary>Puts the right account's name on a window (null: not one of your accounts).</summary>
    private void Relabel(ClientRow row, AccountSlot? slot)
    {
        string was = row.Account;
        row.Account = slot?.Label ?? "Roblox client";
        row.FromPluriox = slot != null;
        row.AvatarBrush = slot?.AvatarBrush ?? (Brush)FindResource("AccentGradient");
        row.IsMain = slot?.IsMain == true;
        _settings.ClientLinks.RemoveAll(l => l.Pid == row.Pid);
        if (slot != null)
        {
            _settings.ClientLinks.Add(new ClientLink(row.Pid, row.StartTime.Ticks, slot.Label));
            // It did launch: a launch still waiting for it would otherwise claim the next client by mistake.
            _pending.RemoveAll(p => p.Slot == slot);
            slot.IsLaunching = false;
        }
        Save();
        foreach (var a in _accounts)
            a.IsRunning = _clients.Any(c => c.FromPluriox && c.Account == a.Label && !_removing.Contains(c.Pid));
        if (row.Hwnd != IntPtr.Zero && _settings.Layout.LabelWindows)
            WindowLayout.Label(row.Hwnd, slot != null ? $"Roblox · {slot.Label}" : "Roblox");
        Toast(slot != null
            ? $"Fixed a mix-up: the window labelled {was} is really {slot.Label}."
            : $"The window labelled {was} is signed in to an account that isn't in Pluriox.", ToastKind.Info);
    }

    // ================= Reset =================

    /// <summary>Forgets launches still waiting for a client (they could otherwise claim the wrong window).</summary>
    private void ClearLaunchQueue()
    {
        _pending.Clear();
        foreach (var a in _accounts) a.IsLaunching = false;
    }

    /// <summary>
    /// "Reset launches": stops Launch all / Quick Launch, forgets every waiting launch and every saved
    /// window ↔ account link, and checks every open window's account again from its Roblox user id.
    /// Running clients are left alone.
    /// </summary>
    private void ResetLaunches_Click(object sender, RoutedEventArgs e)
    {
        _launchCts?.Cancel();
        _quickCts?.Cancel();
        _ensureCts.Cancel();
        _ensureCts = new CancellationTokenSource();
        _recoveryCts.Cancel(); // also stops automatic restarts / relaunches that are waiting to retry
        _recoveryCts = new CancellationTokenSource();
        ClearLaunchQueue();
        _settings.ClientLinks.Clear();
        foreach (var r in ActiveRows())
        {
            r.IdChecked = false;
            if (r.FromPluriox) _settings.ClientLinks.Add(new ClientLink(r.Pid, r.StartTime.Ticks, r.Account));
        }
        _idLookups.Clear();
        Save();
        VerifyIdentities(ActiveRows());
        Toast("Reset: no launches are waiting any more, and every open window's account is being checked again. Launch again whenever you're ready.", ToastKind.Success);
    }
}
