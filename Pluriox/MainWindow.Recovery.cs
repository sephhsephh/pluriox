using System.Net.Sockets;

namespace Pluriox;

/// <summary>
/// Recovering from drops without anyone at the keyboard:
/// - A client that hits Roblox's security check is closed and launched again the normal way (browser,
///   Play). A fresh launch usually goes straight in, and the check is never touched.
/// - If every client drops at the same moment (your internet blipped), Pluriox waits for the internet,
///   closes them all, and Quick Launches everyone back into your main account's server.
/// </summary>
public partial class MainWindow
{
    /// <summary>Set from the moment "everyone dropped together" is seen until the restart has finished.</summary>
    private DateTime? _massDropAt;
    private bool _massRestarting;
    private readonly List<DateTime> _massRestarts = [];
    private readonly Dictionary<string, List<DateTime>> _autoRelaunches = [];
    private readonly HashSet<int> _relaunching = [];
    /// <summary>Relaunches go one at a time, a few seconds apart, so the browser windows don't trip over each other.</summary>
    private readonly SemaphoreSlim _relaunchQueue = new(1, 1);

    /// <summary>Wait this long after everyone drops: Roblox often rejoins on its own within seconds.</summary>
    private static readonly TimeSpan MassDropGrace = TimeSpan.FromSeconds(12);

    private bool RecoveryBusy => _massDropAt != null || _massRestarting;

    // ================= One client: security check → close and relaunch =================

    /// <summary>Called when a client shows the security check. Returns false if it was left to you instead.</summary>
    private bool TryAutoRelaunch(ClientRow row)
    {
        if (!Afk.AutoRelaunchOnCheck || !row.FromPluriox || RecoveryBusy || _relaunching.Contains(row.Pid)) return false;
        var slot = _accounts.FirstOrDefault(a => a.Label == row.Account);
        if (slot == null) return false;

        // At most 3 automatic relaunches per account per 30 minutes, so a stubborn check can't loop forever.
        var recent = _autoRelaunches.TryGetValue(slot.Label, out var list) ? list : _autoRelaunches[slot.Label] = [];
        recent.RemoveAll(t => DateTime.Now - t > TimeSpan.FromMinutes(30));
        if (recent.Count >= 3) return false;
        recent.Add(DateTime.Now);

        _ = AutoRelaunchAsync(row, slot);
        return true;
    }

    private async Task AutoRelaunchAsync(ClientRow row, AccountSlot slot)
    {
        _relaunching.Add(row.Pid);
        bool queued = false;
        try
        {
            // If everyone dropped together, the full restart below handles it instead. Give that a chance to show.
            await Task.Delay(MassDropGrace + TimeSpan.FromSeconds(4));
            if (RecoveryBusy) return;
            await _relaunchQueue.WaitAsync();
            queued = true;
            if (RecoveryBusy || !RobloxClients.IsRunning(row.Pid)) return;

            Toast($"{slot.Label} hit Roblox's security check. Closing it and launching it again…", ToastKind.Info);
            RobloxClients.Close(row.Pid);
            await Task.Delay(2500);
            Refresh();
            if (!await WaitForInternetAsync(TimeSpan.FromMinutes(5)))
            {
                Toast($"No internet, so {slot.Label} wasn't relaunched. Launch it when you're back online.", ToastKind.Warning);
                return;
            }
            RelaunchIntoGroup(slot);
            // Let this one get through the browser before the next starts.
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(12, _settings.LaunchDelaySeconds + 4)));
        }
        catch (Exception ex) { Toast($"Couldn't relaunch {slot.Label}: {ex.Message}", ToastKind.Error); }
        finally
        {
            _relaunching.Remove(row.Pid);
            if (queued) _relaunchQueue.Release();
        }
    }

    /// <summary>
    /// Launches an account again. If your main is in a game, it follows the main into the same server
    /// (like Quick Launch); otherwise it opens the game page.
    /// </summary>
    private void RelaunchIntoGroup(AccountSlot slot)
    {
        var mainRow = ActiveRows().FirstOrDefault(r => r.IsMain && r.Account != slot.Label);
        long mainUser = mainRow == null ? 0 : _net.Get(mainRow.Pid) is { State: NetState.InGame, CurrentUserId: > 0 } n ? n.CurrentUserId : 0;
        if (mainUser > 0)
        {
            PrepareGraphicsFor(slot);
            OpenInBrowser(slot, Browsers.FollowUserUrl(mainUser));
            Toast($"Opened {slot.Label} on {mainRow!.Account}'s profile to join the same server.", ToastKind.Info);
        }
        else Launch(slot, quiet: false);
    }

    // ================= Everyone dropped at once → restart all =================

    /// <summary>Runs with each log poll. Spots "every client dropped together" and starts the restart.</summary>
    private void CheckMassDrop(List<ClientRow> rows)
    {
        if (!Afk.MassRestart || _massRestarting) return;
        // Every running client (yours or not) has to be down: if your main is still playing, it isn't "everyone".
        var mine = rows.Where(r => r.FromPluriox).ToList();
        var nets = rows.Select(r => _net.Get(r.Pid)).ToList();
        bool allDown = mine.Count >= 2 && nets.All(n => n is { State: NetState.Disconnected or NetState.Captcha or NetState.GaveUp }
                                                             or { State: NetState.Joining, Attempts: > 0 });
        if (!allDown || nets.Max(n => n!.DisconnectedAt) - nets.Min(n => n!.DisconnectedAt) > TimeSpan.FromSeconds(30))
        {
            _massDropAt = null; // somebody is still (or back) in the game
            return;
        }
        _massDropAt ??= DateTime.Now;
        if (DateTime.Now - _massDropAt >= MassDropGrace) _ = MassRestartAsync(mine);
    }

    private async Task MassRestartAsync(List<ClientRow> rows)
    {
        _massRestarting = true;
        try
        {
            _massRestarts.RemoveAll(t => DateTime.Now - t > TimeSpan.FromHours(1));
            if (_massRestarts.Count >= 3)
            {
                const string tooMany = "Every client dropped again. Pluriox already restarted them 3 times this hour, so it's leaving this one to you. Your connection may be unstable.";
                Toast(tooMany, ToastKind.Warning);
                _tray?.Alert("Pluriox", tooMany);
                return;
            }
            _massRestarts.Add(DateTime.Now);

            var accounts = rows.Select(r => _accounts.FirstOrDefault(a => a.Label == r.Account)).OfType<AccountSlot>().Distinct().ToList();
            if (accounts.Count == 0) return;
            var host = accounts.FirstOrDefault(a => a.IsMain)
                       ?? accounts.FirstOrDefault(a => a.Label == _settings.QuickLaunchHost)
                       ?? accounts[0];
            var joiners = accounts.Where(a => a != host).ToList();

            string msg = $"All {rows.Count} clients dropped at once. Restarting them all into {host.Label}'s server once the internet is back.";
            Toast(msg, ToastKind.Warning);
            _tray?.Alert("Pluriox: restarting all clients", msg);

            if (!await WaitForInternetAsync(TimeSpan.FromMinutes(10)))
            {
                Toast("The internet didn't come back within 10 minutes, so the clients weren't restarted.", ToastKind.Warning);
                return;
            }

            // Same as the "Close every client" button, without the confirmation.
            RobloxClients.CloseAll();
            for (int i = 0; i < 20 && RobloxClients.Count() > 0; i++) await Task.Delay(500);
            Refresh();
            await Task.Delay(1500);

            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(15));
            if (joiners.Count == 0) Launch(host, quiet: true);
            else await RunQuickLaunch(host, joiners, cts.Token);
        }
        catch (OperationCanceledException) { Toast("The automatic restart took too long and stopped.", ToastKind.Warning); }
        catch (Exception ex) { Toast($"Automatic restart problem: {ex.Message}", ToastKind.Error); }
        finally
        {
            _massRestarting = false;
            _massDropAt = null;
        }
    }

    /// <summary>Waits until Roblox's website can be reached. False if it timed out.</summary>
    private static async Task<bool> WaitForInternetAsync(TimeSpan timeout)
    {
        var end = DateTime.Now + timeout;
        while (DateTime.Now < end)
        {
            try
            {
                using var tcp = new TcpClient();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                await tcp.ConnectAsync("www.roblox.com", 443, cts.Token);
                return true;
            }
            catch (Exception) { await Task.Delay(5000); }
        }
        return false;
    }
}
