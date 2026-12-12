using System.Drawing;

namespace Pluriox;

/// <summary>What an action can do in one client: look at its window, click in it, wait.</summary>
public sealed class GameContext
{
    public required IntPtr Hwnd { get; init; }
    public required string Account { get; init; }
    public required Func<Task<GameSnapshot?>> Snap { get; init; }
    /// <summary>Clicks a screen point in this client (waits for you to pause typing, then puts focus back).</summary>
    public required Func<Point, Task> Click { get; init; }
    /// <summary>Shows progress on the client's row, e.g. "Auto Summon · opening summon".</summary>
    public required Action<string> Status { get; init; }
    public required CancellationToken Token { get; init; }
    /// <summary>Notes an action keeps between watch checks for this client.</summary>
    public HashSet<string> Memory { get; } = [];

    public Task Wait(double seconds) => Task.Delay(TimeSpan.FromSeconds(seconds), Token);
}

/// <summary>Something Pluriox can do in a game after a client joins. Returns null when done, or what went wrong.</summary>
/// <summary>
/// Something Pluriox can do in a game. <c>Run</c> happens once when a client joins (returns null when done,
/// or what went wrong). <c>Watch</c> is then checked every 20 seconds for as long as the client is in the
/// game, with a fresh look at its window; it returns true if it clicked something.
/// </summary>
public sealed record GameAction(string Id, string Name, string Description,
    Func<GameContext, Task<string?>>? Run, Func<GameContext, GameSnapshot, Task<bool>>? Watch = null);

/// <summary>A Roblox game Pluriox knows how to automate. Matched by the place id the client joins.</summary>
public sealed record SupportedGame(string Id, string Name, long PlaceId, IReadOnlyList<GameAction> Actions)
{
    public override string ToString() => Name;
}

/// <summary>
/// The games and actions Pluriox supports. To add a game: add a SupportedGame with its place id and
/// actions. To add an action: write a method that takes a GameContext and add it to the game's list.
/// </summary>
public static class GameCatalog
{
    public static readonly IReadOnlyList<SupportedGame> Games =
    [
        new("anime-pixel-legends", "Anime Pixel Legends", 127888232241302,
        [
            new("auto-summon", "Auto Summon",
                "Opens SUMMON (bottom right), turns \"Auto Summon\" on (grey → green), then presses x50 (5,000 gems) so the game keeps summoning by itself. Skipped if auto summon is already running. Afterwards it keeps an eye out: a client left sitting on the Summon Fighters window (x50 missed) gets Auto Summon / x50 pressed again.",
                AnimePixelLegends.AutoSummon, AnimePixelLegends.WatchSummon),
            new("close-popups", "Close pop-ups",
                "Keeps watching each client while it's in the game and presses the green \"Got it\" or \"Collect\" button whenever one of those popups shows up (Infinite Mode, rewards). Checks every 20 seconds.",
                null, AnimePixelLegends.WatchPopups),
        ]),
    ];

    public static SupportedGame? Find(string id) => Games.FirstOrDefault(g => g.Id == id);
}

/// <summary>Anime Pixel Legends: what its screens look like and how to drive them.</summary>
public static class AnimePixelLegends
{
    // Button colors, sampled from the game.
    private static bool X50Orange(int r, int g, int b) => r >= 185 && g is >= 70 and <= 122 && b <= 85;
    private static bool AutoOnGreen(int r, int g, int b) => g >= 135 && g - r >= 50 && g - b >= 40;
    private static bool AutoOffGrey(int r, int g, int b) => r is >= 65 and <= 108 && g is >= 55 and <= 98 && b is >= 85 and <= 132 && b - r >= 12;
    private static bool StopRed(int r, int g, int b) => r >= 185 && g <= 90 && b <= 100;
    private static bool SummonYellow(int r, int g, int b) => Math.Abs(r - 215) <= 28 && Math.Abs(g - 177) <= 28 && b <= 100;

    public enum Screen { Loading, InGame, SummonPanel, AutoRunning, Popup }

    /// <summary>What one look at the window shows, and where to click.</summary>
    public sealed record SummonView(Screen Screen, Point? SummonButton = null, Point? AutoButton = null, bool AutoOn = false, Point? X50 = null,
        Point? PopupButton = null, string PopupName = "")
    {
        public override string ToString() =>
            $"{Screen} summon={SummonButton?.ToString() ?? "-"} auto={(AutoButton?.ToString() ?? "-")} autoOn={AutoOn} x50={X50?.ToString() ?? "-"}" +
            (PopupButton is { } p ? $" popup={PopupName}@{p}" : "");
    }

    /// <summary>
    /// A popup's big green button ("GOT IT" on the Infinite Mode explainer, "COLLECT" on rewards). These
    /// sit on top of everything, so they're closed before anything else. The game's font is drawn white
    /// on the button, which Windows can't read, so the button is found by its shape: a large green
    /// button with white lettering in the middle of the screen. The game's own green buttons (AUTO,
    /// Auto Summon) are much smaller and sit at the top or bottom edge.
    /// </summary>
    public static (Point At, string Name)? FindPopupButton(GameSnapshot s)
    {
        var middle = new Rectangle(s.Origin.X + (int)(s.Width * 0.2), s.Origin.Y + (int)(s.Height * 0.35),
                                   (int)(s.Width * 0.7), (int)(s.Height * 0.52));
        foreach (var r in s.Blobs(AutoOnGreen, middle, minWidth: (int)(s.Width * 0.11), minHeight: (int)(s.Height * 0.055), minFill: 0.5))
        {
            double aspect = r.Width / (double)r.Height;
            if (aspect is < 1.8 or > 5.5) continue;
            if (s.Fraction(r, (red, g, b) => red > 190 && g > 190 && b > 190) < 0.012) continue; // no lettering: not a button
            string name = s.Lines.Any(l => s.FindTextIn(l, "collect") && r.Contains(l.Center)) ? "COLLECT"
                        : s.FindText("infinite mode") != null ? "GOT IT" : "the popup's green button";
            return (GameSnapshot.Center(r), name);
        }
        return null;
    }

    internal static string DebugPopup(GameSnapshot s)
    {
        var middle = new Rectangle(s.Origin.X + (int)(s.Width * 0.2), s.Origin.Y + (int)(s.Height * 0.35), (int)(s.Width * 0.7), (int)(s.Height * 0.52));
        return string.Concat(s.Blobs(AutoOnGreen, middle, minWidth: 20, minHeight: 6, minFill: 0)
            .Select(r => $"\n    blob {r} fillwhite={s.Fraction(r, (red, g, b) => red > 215 && g > 215 && b > 215):0.000}"));
    }

    public static SummonView Inspect(GameSnapshot s)
    {
        if (FindPopupButton(s) is { } popup) return new SummonView(Screen.Popup, PopupButton: popup.At, PopupName: popup.Name);

        // Auto summon already going: a red "STOP AUTO SUMMON" button at the top.
        if (s.FindText("stop", (x, y) => y < 0.3 && x is > 0.2 and < 0.8, exactWords: true) != null)
            return new SummonView(Screen.AutoRunning);
        var top = new Rectangle(s.Origin.X + (int)(s.Width * 0.25), s.Origin.Y, (int)(s.Width * 0.5), (int)(s.Height * 0.25));
        if (s.Blobs(StopRed, top, minWidth: (int)(s.Width * 0.15), minHeight: (int)(s.Height * 0.025), minAspect: 3, minFill: 0.3)
             .Any(r => s.Relative(GameSnapshot.Center(r)).X is > 0.35 and < 0.65))
            return new SummonView(Screen.AutoRunning);

        // Summon window: title "SUMMON (FIGHTERS)" at the top, and the orange x50 button in the lower part.
        bool title = s.FindText("summon", (x, y) => y < 0.25 && x is > 0.2 and < 0.8) != null;
        var lower = new Rectangle(s.Origin.X, s.Origin.Y + (int)(s.Height * 0.55), s.Width, (int)(s.Height * 0.45));
        var x50 = s.Blobs(X50Orange, lower, minWidth: (int)(s.Width * 0.07), minHeight: (int)(s.Height * 0.02), minAspect: 2.5, minFill: 0.55)
                   .FirstOrDefault();
        if (title && x50 != Rectangle.Empty)
        {
            // The Auto Summon button sits just below x10/x50.
            var below = new Rectangle(x50.X - (int)(x50.Width * 1.6), x50.Bottom, x50.Width * 4, x50.Height * 3);
            var green = s.Blobs(AutoOnGreen, below, minWidth: (int)(x50.Width * 0.8), minHeight: x50.Height / 2, minAspect: 2.5, minFill: 0.5).FirstOrDefault();
            Point? auto;
            if (green != Rectangle.Empty) auto = GameSnapshot.Center(green);
            else
            {
                var label = s.FindText("auto summon off", (x, y) => y > 0.75);
                var grey = s.Blobs(AutoOffGrey, below, minWidth: (int)(x50.Width * 0.8), minHeight: x50.Height / 2, minAspect: 2.5, minFill: 0.45).FirstOrDefault();
                auto = label?.Center ?? (grey != Rectangle.Empty ? GameSnapshot.Center(grey) : null);
            }
            return new SummonView(Screen.SummonPanel, AutoButton: auto, AutoOn: green != Rectangle.Empty, X50: GameSnapshot.Center(x50));
        }

        // Normal game screen: the SUMMON button in the bottom-right corner.
        var summon = s.FindText("summon", (x, y) => x > 0.75 && y > 0.8, exactWords: true);
        if (summon != null) return new SummonView(Screen.InGame, SummonButton: summon.Center);
        // Text unreadable (small window): the yellow SUMMON tile in the bottom-right corner.
        var corner = new Rectangle(s.Origin.X + (int)(s.Width * 0.8), s.Origin.Y + (int)(s.Height * 0.8), (int)(s.Width * 0.2), (int)(s.Height * 0.2));
        var tile = s.Blobs(SummonYellow, corner, minWidth: (int)(s.Width * 0.06), minHeight: (int)(s.Height * 0.06), minFill: 0.45)
                    .FirstOrDefault(r => r.Width / (double)r.Height is > 0.7 and < 2.8);
        return tile != Rectangle.Empty ? new SummonView(Screen.InGame, SummonButton: GameSnapshot.Center(tile)) : new SummonView(Screen.Loading);
    }

    /// <summary>Close pop-ups: presses Got it / Collect when one is showing.</summary>
    public static async Task<bool> WatchPopups(GameContext g, GameSnapshot snap)
    {
        if (FindPopupButton(snap) is not { } popup) return false;
        g.Status($"pressing {popup.Name}");
        await g.Click(popup.At);
        return true;
    }

    /// <summary>
    /// A client sitting on the Summon Fighters window without auto summon running (the x50 press was
    /// missed): press Auto Summon if it's still grey, or x50 if it's green. Only after it has been seen
    /// stuck twice in a row (20 s apart), so a window you've just opened yourself isn't touched.
    /// </summary>
    public static async Task<bool> WatchSummon(GameContext g, GameSnapshot snap)
    {
        var view = Inspect(snap);
        if (view.Screen != Screen.SummonPanel) { g.Memory.Remove("stuck"); return false; }
        if (!g.Memory.Remove("stuck")) { g.Memory.Add("stuck"); return false; } // first sighting: check again next time
        if (!view.AutoOn && view.AutoButton is { } autoAt)
        {
            g.Status("summon window stuck: turning Auto Summon on");
            await g.Click(autoAt);
            await g.Wait(1.5);
            using var again = await g.Snap();
            if (again == null || Inspect(again) is not { Screen: Screen.SummonPanel, AutoOn: true, X50: { } x50 }) return true;
            g.Status("summon window stuck: pressing x50");
            await g.Click(x50);
            return true;
        }
        if (view.AutoOn && view.X50 is { } x)
        {
            g.Status("summon window stuck: pressing x50");
            await g.Click(x);
            return true;
        }
        return false;
    }

    public static async Task<string?> AutoSummon(GameContext g)
    {
        int summonClicks = 0, autoClicks = 0, x50Clicks = 0, popupClicks = 0;
        var deadline = DateTime.Now + TimeSpan.FromMinutes(2); // the game can take a while to load in
        while (DateTime.Now < deadline)
        {
            g.Token.ThrowIfCancellationRequested();
            using var snap = await g.Snap();
            if (snap == null) { await g.Wait(3); continue; }
            var view = Inspect(snap);

            switch (view.Screen)
            {
                case Screen.Popup:
                    // A popup is covering the game (and the SUMMON button): close it first.
                    if (++popupClicks > 6) return $"A popup with {view.PopupName} wouldn't close.";
                    g.Status($"pressing {view.PopupName}");
                    await g.Click(view.PopupButton!.Value);
                    await g.Wait(1.5);
                    break;

                case Screen.AutoRunning:
                    return null;

                case Screen.SummonPanel when !view.AutoOn:
                    if (view.AutoButton is not { } autoAt) return "Couldn't find the Auto Summon button.";
                    if (++autoClicks > 3) return "Auto Summon didn't turn on (stayed grey).";
                    g.Status("turning Auto Summon on");
                    await g.Click(autoAt);
                    await g.Wait(1.5);
                    break;

                case Screen.SummonPanel:
                    // Auto is green: x50 starts the automatic summoning. Pressed at most twice, never blindly.
                    if (++x50Clicks > 2) return "Pressed x50 but auto summon didn't start (not enough gems?).";
                    g.Status("pressing x50");
                    await g.Click(view.X50!.Value);
                    await g.Wait(3);
                    break;

                case Screen.InGame:
                    if (++summonClicks > 4) return "The summon window didn't open.";
                    g.Status("opening summon");
                    await g.Click(view.SummonButton!.Value);
                    await g.Wait(2);
                    break;

                default:
                    g.Status("waiting for the game to load");
                    await g.Wait(3);
                    break;
            }
        }
        return "Timed out waiting for the game screen.";
    }
}
