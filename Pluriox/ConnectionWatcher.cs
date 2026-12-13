using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Pluriox;

public enum NetState { Unknown, InGame, Joining, Disconnected, Captcha, GaveUp,
    /// <summary>Only used in events: the client rejoined signed in as a different account.</summary>
    WrongAccount }

/// <summary>What the watcher knows about one client.</summary>
public sealed class ClientNet
{
    public string? LogPath;
    public long Offset;
    public string Pending = "";
    public NetState State = NetState.Unknown;
    public DateTime Since = DateTime.Now;
    public string Reason = "";
    /// <summary>True when the disconnect is one that Roblox offers a Reconnect button for.</summary>
    public bool Reconnectable;
    public int Attempts;
    public DateTime NextAttempt;
    public bool CaptchaAlerted;
    public bool CaptchaBroughtForward;
    /// <summary>The account this window was launched as (from its first join), and the one it joined as last.</summary>
    public long HomeUserId, CurrentUserId;
    /// <summary>
    /// The window rejoined as a different account. Happens when Roblox's in-window security check signs
    /// the client in again: it uses whichever account last signed in on this PC, not this window's.
    /// </summary>
    public bool WrongAccount;
    /// <summary>Kicked because the same account joined from another window/device (error 276).</summary>
    public bool KickedElsewhere;
    /// <summary>Pluriox tried what it's allowed to and handed this one to you (cleared once it's back in a game).</summary>
    public bool LeftToUser;
    /// <summary>When it last lost connection (to tell "everyone dropped at once" from one client dropping).</summary>
    public DateTime DisconnectedAt;
    /// <summary>The place it's joining / in, and how many times it has got into a server so far.</summary>
    public long PlaceId;
    public int JoinCount;
    /// <summary>JoinCount when Pluriox started watching: joins up to here happened before Pluriox saw them.</summary>
    public int JoinsBeforeWatching;
}

/// <summary>A change worth telling the user about.</summary>
public sealed record NetEvent(int Pid, NetState State, string Reason);

/// <summary>
/// Follows each Roblox client's own log file (read-only) to learn when it disconnects, rejoins, or is
/// shown Roblox's "press and hold" human check. Works for minimized and covered windows too.
///
/// Roblox doesn't put the process id in its logs, but each client's log is created a few seconds after
/// the client starts and the time is in the file name, so the start time pins each client to its log.
/// </summary>
public sealed class ConnectionWatcher
{
    private static string LogDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "logs");

    private static readonly Regex NameTime = new(@"_(\d{8}T\d{6}Z)_Player_[0-9A-F]+_last\.log$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private const string DisconnectedMark = "Client has been disconnected with reason:";
    private static readonly Regex JoinPlace = new(@"! Joining game '[^']*' place (\d+)", RegexOptions.Compiled);
    private static readonly Regex JoinUserId = new(@"game_join_loadtime:.*?userid:(\d+)", RegexOptions.Compiled);

    private readonly Dictionary<int, ClientNet> _clients = [];

    public ClientNet? Get(int pid) => _clients.TryGetValue(pid, out var c) ? c : null;

    /// <summary>Reads what each client has logged since last time. Call every couple of seconds.</summary>
    public List<NetEvent> Poll(IReadOnlyList<(int Pid, DateTime StartTime)> clients)
    {
        var events = new List<NetEvent>();
        foreach (int gone in _clients.Keys.Where(k => clients.All(c => c.Pid != k)).ToList()) _clients.Remove(gone);

        List<(string Path, DateTime Time)>? logs = null;
        foreach (var (pid, start) in clients)
        {
            if (!_clients.TryGetValue(pid, out var net)) _clients[pid] = net = new ClientNet();
            if (net.LogPath == null)
            {
                logs ??= ListLogs();
                net.LogPath = MatchLog(logs, start.ToUniversalTime());
                if (net.LogPath == null) continue;
                net.HomeUserId = FirstUserId(net.LogPath);
                // Start near the end: only the latest state matters, and these files get large.
                long len = SafeLength(net.LogPath);
                net.Offset = Math.Max(0, len - 2_000_000);
                net.Pending = "";
                bool skipPartial = net.Offset > 0;
                ReadNew(net, skipPartial);
                // The first read only establishes where the client is; don't alert about old history.
                if (net.State == NetState.Unknown) net.State = NetState.InGame;
                net.JoinsBeforeWatching = net.JoinCount;
                if (net.State is NetState.Disconnected or NetState.Captcha) events.Add(new NetEvent(pid, net.State, net.Reason));
                if (net.WrongAccount) events.Add(new NetEvent(pid, NetState.WrongAccount, ""));
                continue;
            }

            var old = net.State;
            bool wasWrong = net.WrongAccount;
            ReadNew(net, false);
            if (net.State != old) events.Add(new NetEvent(pid, net.State, net.Reason));
            if (net.WrongAccount && !wasWrong) events.Add(new NetEvent(pid, NetState.WrongAccount, ""));
        }
        return events;
    }

    private void ReadNew(ClientNet net, bool skipPartialFirstLine)
    {
        string text;
        try
        {
            using var fs = new FileStream(net.LogPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < net.Offset) net.Offset = 0; // file was replaced
            if (fs.Length == net.Offset) return;
            fs.Seek(net.Offset, SeekOrigin.Begin);
            var buf = new byte[Math.Min(fs.Length - net.Offset, 8_000_000)];
            int n = fs.Read(buf, 0, buf.Length);
            net.Offset += n;
            text = Encoding.UTF8.GetString(buf, 0, n);
        }
        catch (IOException) { return; }
        catch (UnauthorizedAccessException) { return; }

        text = net.Pending + text;
        int lastNl = text.LastIndexOf('\n');
        if (lastNl < 0) { net.Pending = text; return; }
        net.Pending = text[(lastNl + 1)..];
        var body = text.AsSpan(0, lastNl);

        bool first = skipPartialFirstLine;
        foreach (var range in body.Split('\n'))
        {
            if (first) { first = false; continue; }
            Apply(net, body[range]);
        }
    }

    private static void Apply(ClientNet net, ReadOnlySpan<char> line)
    {
        if (line.Contains(DisconnectedMark, StringComparison.Ordinal))
        {
            int i = line.IndexOf(DisconnectedMark, StringComparison.Ordinal) + DisconnectedMark.Length;
            string reason = line[i..].Trim().ToString();
            Set(net, NetState.Disconnected, reason);
            net.DisconnectedAt = LineTime(line) ?? DateTime.Now;
            // Kicks, bans, shutdowns and "logged in elsewhere" only offer Leave. Anything else is worth a
            // look: a click only happens if the window really shows a Reconnect button.
            // Never for 276 ("joined a game from another device"): pressing Reconnect there kicks the other
            // window instead, and the two keep kicking each other.
            string[] elsewhere = ["another device", "different device", "same account"];
            string[] noReconnect = ["kick", "ban", "shut down", "shutdown", "teleport", .. elsewhere];
            net.KickedElsewhere = elsewhere.Any(w => reason.Contains(w, StringComparison.OrdinalIgnoreCase));
            net.Reconnectable = !net.WrongAccount && !noReconnect.Any(w => reason.Contains(w, StringComparison.OrdinalIgnoreCase));
        }
        else if (line.Contains("\"challengeDisplayed\"", StringComparison.Ordinal))
        {
            Set(net, NetState.Captcha, "Roblox is asking for its \"press and hold\" check");
        }
        else if (line.Contains("\"challengeCompleted\"", StringComparison.Ordinal))
        {
            if (net.State == NetState.Captcha) Set(net, NetState.Joining, "Check completed");
        }
        else if (line.Contains("game_join_loadtime:", StringComparison.Ordinal) && JoinUserId.Match(line.ToString()) is { Success: true } m
                 && long.TryParse(m.Groups[1].Value, out long uid))
        {
            net.CurrentUserId = uid;
            if (net.HomeUserId == 0) net.HomeUserId = uid;
            net.WrongAccount = uid != net.HomeUserId;
        }
        else if (line.Contains("! Joining game", StringComparison.Ordinal))
        {
            if (JoinPlace.Match(line.ToString()) is { Success: true } jp && long.TryParse(jp.Groups[1].Value, out long place)) net.PlaceId = place;
            if (net.State != NetState.Captcha) Set(net, NetState.Joining, "");
        }
        else if (line.Contains("[DFLog::NetworkClient] Connection accepted from", StringComparison.Ordinal))
        {
            Set(net, NetState.InGame, "");
            net.JoinCount++;
            net.Attempts = 0;
            net.NextAttempt = default;
            net.Reconnectable = false;
            net.CaptchaAlerted = false;
            net.CaptchaBroughtForward = false;
            net.LeftToUser = false;
            net.KickedElsewhere = false;
        }
    }

    /// <summary>The account of the client's first join, read from the start of its log.</summary>
    private static long FirstUserId(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buf = new byte[Math.Min(fs.Length, 6_000_000)];
            int n = fs.Read(buf, 0, buf.Length);
            var m = JoinUserId.Match(Encoding.UTF8.GetString(buf, 0, n));
            return m.Success && long.TryParse(m.Groups[1].Value, out long id) ? id : 0;
        }
        catch (IOException) { return 0; }
    }

    /// <summary>The time at the start of a log line ("2026-12-11T22:17:33.176Z,..."), in local time.</summary>
    private static DateTime? LineTime(ReadOnlySpan<char> line)
    {
        int comma = line.IndexOf(',');
        if (comma < 20) return null;
        return DateTime.TryParse(line[..comma], CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t.ToLocalTime() : null;
    }

    private static void Set(ClientNet net, NetState state, string reason)
    {
        if (net.State == state && net.Reason == reason) return;
        net.State = state;
        net.Reason = reason;
        net.Since = DateTime.Now;
    }

    private static List<(string, DateTime)> ListLogs()
    {
        var list = new List<(string, DateTime)>();
        try
        {
            foreach (var f in Directory.EnumerateFiles(LogDir, "*_Player_*_last.log"))
            {
                var m = NameTime.Match(f);
                if (!m.Success) continue; // also skips *_CrashHandler_last.log
                if (DateTime.TryParseExact(m.Groups[1].Value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t))
                    list.Add((f, t));
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return list;
    }

    /// <summary>The log created closest after the client started (Roblox creates it 2-8 s in).</summary>
    private string? MatchLog(List<(string Path, DateTime Time)> logs, DateTime startUtc)
    {
        var taken = _clients.Values.Select(c => c.LogPath).Where(p => p != null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return logs
            .Where(l => !taken.Contains(l.Path))
            .Select(l => (l.Path, Delta: (l.Time - startUtc).TotalSeconds))
            .Where(l => l.Delta >= -3 && l.Delta <= 40)
            .OrderBy(l => Math.Abs(l.Delta))
            .Select(l => l.Path)
            .FirstOrDefault();
    }

    private static long SafeLength(string path)
    {
        try { return new FileInfo(path).Length; } catch (IOException) { return 0; }
    }
}
