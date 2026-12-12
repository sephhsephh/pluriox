using System.Windows;
using System.Windows.Controls;

namespace Pluriox;

/// <summary>
/// Games tab: pick the supported game you're playing and what to do when a client joins it.
/// Actions run in every client that joins that game, one click at a time, only while you pause.
/// </summary>
public partial class MainWindow
{
    /// <summary>Per client: the join (JoinCount) actions were last started for, so each join runs them once.</summary>
    private readonly Dictionary<int, int> _gameHandledJoin = [];
    /// <summary>Per client: what the actions are doing right now (shown on its row).</summary>
    private readonly Dictionary<int, string> _gameStatus = [];
    private readonly SemaphoreSlim _gameClickLock = new(1, 1);
    private CancellationTokenSource _gameCts = new();

    private SupportedGame? CurrentGame => GameCatalog.Find(_settings.GameId);

    private List<GameAction> ChosenActions =>
        CurrentGame?.Actions.Where(a => _settings.GameActions.Contains(a.Id)).ToList() ?? [];

    // ================= Running =================

    /// <summary>Called on every log poll for clients in a game. Starts the actions once per new join.</summary>
    private void OnJoinedGame(ClientRow row, ClientNet net)
    {
        if (row.Hwnd == IntPtr.Zero) return;
        if (!_gameHandledJoin.TryGetValue(row.Pid, out int handled))
        {
            // Joins from before Pluriox was watching don't count, unless the client has only just started.
            handled = DateTime.Now - row.StartTime < TimeSpan.FromMinutes(3) ? 0 : net.JoinsBeforeWatching;
            _gameHandledJoin[row.Pid] = handled;
        }
        if (net.JoinCount <= handled) return;
        _gameHandledJoin[row.Pid] = net.JoinCount;

        var game = CurrentGame;
        var actions = ChosenActions;
        if (game == null || actions.Count == 0 || net.PlaceId != game.PlaceId) return;
        _ = RunGameActionsAsync(row, game, actions);
    }

    private async Task RunGameActionsAsync(ClientRow row, SupportedGame game, List<GameAction> actions)
    {
        int pid = row.Pid;
        if (_gameStatus.ContainsKey(pid)) return; // already running in this client
        IntPtr hwnd = row.Hwnd;
        var token = _gameCts.Token;
        _gameStatus[pid] = $"{game.Name} · waiting for the window to settle";
        System.Drawing.Point? seenAt = null; // where the window was when it was last looked at
        GameContext For(GameAction action) => new()
        {
            Hwnd = hwnd,
            Account = row.Account,
            Token = token,
            Status = s => _gameStatus[pid] = $"{action.Name} · {s}",
            Snap = async () => { var snap = await SnapClientAsync(pid, hwnd); seenAt = snap?.Origin; return snap; },
            Click = p => GameClickAsync(hwnd, p, seenAt, token),
        };
        try
        {
            // Only start once the window is in its place (arranged / My layout), so clicks land where they're aimed.
            await WaitUntilSettledAsync(row, token);
            await Task.Delay(TimeSpan.FromSeconds(3), token);

            var contexts = actions.ToDictionary(a => a, For);
            foreach (var action in actions.Where(a => a.Run != null))
            {
                _gameStatus[pid] = $"{action.Name} · starting";
                string? problem = await action.Run!(contexts[action]);
                if (problem == null) Toast($"{row.Account}: {action.Name} done.", ToastKind.Success);
                else Toast($"{row.Account}: {action.Name} stopped. {problem}", ToastKind.Warning);
            }

            // Then keep an eye on the client for as long as it's in the game.
            var watchers = actions.Where(a => a.Watch != null).ToList();
            while (watchers.Count > 0)
            {
                _gameStatus[pid] = $"{game.Name} · watching";
                bool clicked = false;
                using (var snap = await contexts[watchers[0]].Snap())
                {
                    if (snap != null)
                        foreach (var w in watchers)
                            if (await w.Watch!(contexts[w], snap)) { clicked = true; break; } // the screen changed: look again
                }
                await Task.Delay(TimeSpan.FromSeconds(clicked ? 2 : 20), token);
            }
        }
        catch (OperationCanceledException) { /* stopped, or the client closed/dropped */ }
        catch (Exception ex) { Toast($"{row.Account}: {game.Name} action problem: {ex.Message}", ToastKind.Error); }
        finally { _gameStatus.Remove(pid); }
    }

    /// <summary>
    /// Waits (up to a minute) until the window has been put in its spot and stopped moving: with My layout
    /// and auto-arrange on, until Pluriox has placed it; in any case until it has kept still for 4 seconds.
    /// </summary>
    private async Task WaitUntilSettledAsync(ClientRow row, CancellationToken token)
    {
        var end = DateTime.Now + TimeSpan.FromMinutes(1);
        SavedSpot? last = null;
        int still = 0;
        while (DateTime.Now < end)
        {
            bool placed = _settings.Layout.Kind != Arrangement.MyLayout || !_settings.Layout.AutoArrange
                          || !Spots.ContainsKey(row.Account)
                          || (_layoutTrack.TryGetValue(row.Pid, out var t) && t.Placed);
            var now = WindowLayout.Where(row.Hwnd);
            still = now != null && last != null && WindowLayout.Same(now, last, 2) ? still + 1 : 0;
            last = now;
            if (placed && still >= 4) return;
            await Task.Delay(1000, token);
        }
    }

    /// <summary>A look at the client's window. Stops the action if the client closed or dropped.</summary>
    private async Task<GameSnapshot?> SnapClientAsync(int pid, IntPtr hwnd)
    {
        if (!RobloxClients.IsRunning(pid) || !Native.IsWindow(hwnd)) throw new OperationCanceledException();
        if (_net.Get(pid) is { State: not (NetState.InGame or NetState.Unknown) } || _net.Get(pid) is { WrongAccount: true })
            throw new OperationCanceledException();
        if (Native.IsIconic(hwnd))
        {
            Native.ShowWindow(hwnd, Native.SW_SHOWNOACTIVATE); // must be visible to be seen and clicked
            await Task.Delay(900);
        }
        return await GameSnapshot.TakeAsync(hwnd);
    }

    /// <summary>
    /// One click in a client: waits for you to pause (up to 3 minutes), one client at a time, then puts
    /// focus and the cursor back. Skipped if the window has moved since it was looked at (it was being
    /// arranged), because the point would be off; the action simply looks again.
    /// </summary>
    private async Task GameClickAsync(IntPtr hwnd, System.Drawing.Point p, System.Drawing.Point? seenAt, CancellationToken token)
    {
        await _gameClickLock.WaitAsync(token);
        try
        {
            var waitUntil = DateTime.Now + TimeSpan.FromMinutes(3);
            while ((Native.UserIdleMs() < 1500 || _reconnectBusy) && DateTime.Now < waitUntil)
                await Task.Delay(300, token);
            var origin = new Native.POINT();
            Native.ClientToScreen(hwnd, ref origin);
            if (seenAt is { } was && (Math.Abs(was.X - origin.X) > 3 || Math.Abs(was.Y - origin.Y) > 3)) return;
            ClickAt(hwnd, p);
        }
        finally { _gameClickLock.Release(); }
    }

    // ================= Games tab =================

    private const string NoGame = "Not playing a supported game";

    private void InitGameControls()
    {
        if (App.Demo && _settings.GameId.Length == 0) { _settings.GameId = GameCatalog.Games[0].Id; _settings.GameActions.Add(GameCatalog.Games[0].Actions[0].Id); }
        GamePickBox.ItemsSource = new[] { NoGame }.Concat(GameCatalog.Games.Select(g => g.Name)).ToList();
        GamePickBox.SelectedItem = CurrentGame?.Name ?? NoGame;
        BuildGameActions();
    }

    private void GamePick_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || GamePickBox.SelectedItem is not string name) return;
        var game = GameCatalog.Games.FirstOrDefault(g => g.Name == name);
        if (game?.Id != _settings.GameId)
        {
            _settings.GameId = game?.Id ?? "";
            _settings.GameActions.Clear();
            Save();
        }
        BuildGameActions();
    }

    private void BuildGameActions()
    {
        GameActionsPanel.Children.Clear();
        var game = CurrentGame;
        GameActionsCard.Visibility = game == null ? Visibility.Collapsed : Visibility.Visible;
        GameNoneHint.Visibility = game == null ? Visibility.Visible : Visibility.Collapsed;
        if (game == null) return;

        GameActionsTitle.Text = $"When a client joins {game.Name}";
        for (int i = 0; i < game.Actions.Count; i++)
        {
            var action = game.Actions[i];
            var box = new CheckBox
            {
                Style = (Style)FindResource("Toggle"),
                IsChecked = _settings.GameActions.Contains(action.Id),
                Tag = action.Id,
            };
            DockPanel.SetDock(box, Dock.Right);
            box.Checked += GameAction_Changed;
            box.Unchecked += GameAction_Changed;

            var text = new StackPanel();
            text.Children.Add(new TextBlock { Text = action.Name, Style = (Style)FindResource("SettingTitle") });
            text.Children.Add(new TextBlock { Text = action.Description, Style = (Style)FindResource("Hint"), TextWrapping = TextWrapping.Wrap });

            var row = new DockPanel { Style = (Style)FindResource("SettingRow") };
            if (i == game.Actions.Count - 1) row.Margin = new Thickness(0);
            row.Children.Add(box);
            row.Children.Add(text);
            GameActionsPanel.Children.Add(row);
        }
    }

    private void GameAction_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: string id } box) return;
        _settings.GameActions.Remove(id);
        if (box.IsChecked == true) _settings.GameActions.Add(id);
        Save();
    }

    private void GameRunNow_Click(object sender, RoutedEventArgs e)
    {
        var game = CurrentGame;
        var actions = ChosenActions;
        if (game == null) { Toast("Pick the game you're playing first.", ToastKind.Info); return; }
        if (actions.Count == 0) { Toast("Turn on at least one action first.", ToastKind.Info); return; }
        var rows = ActiveRows().Where(r => r.Hwnd != IntPtr.Zero && _net.Get(r.Pid) is { State: NetState.InGame, WrongAccount: false } n
                                           && n.PlaceId == game.PlaceId).ToList();
        if (rows.Count == 0) { Toast($"No client is in {game.Name} right now.", ToastKind.Info); return; }
        foreach (var r in rows) _ = RunGameActionsAsync(r, game, actions);
        Toast($"Running in {rows.Count} client{(rows.Count == 1 ? "" : "s")}. Pluriox clicks only when you pause, one client at a time.", ToastKind.Info);
    }

    private void GameStop_Click(object sender, RoutedEventArgs e)
    {
        int n = _gameStatus.Count;
        _gameCts.Cancel();
        _gameCts = new CancellationTokenSource();
        Toast(n == 0 ? "Nothing was running." : $"Stopped the actions in {n} client{(n == 1 ? "" : "s")}.", ToastKind.Info);
    }
}
