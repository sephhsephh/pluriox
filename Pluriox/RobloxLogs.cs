using System.IO;
using System.Text.RegularExpressions;

namespace Pluriox;

/// <summary>What one client reported joining, read from its Roblox log file.</summary>
public sealed record JoinInfo(long UserId, string JobId, long PlaceId, DateTime When);

/// <summary>
/// Reads Roblox's own log files (%LOCALAPPDATA%\Roblox\logs\*_last.log) to learn which account joined
/// and which server. This is read-only; Pluriox never writes to these files. Used by Quick Launch to
/// find the host's user id, so the other accounts can follow the host into the same server.
///
/// The logs don't record the owning process id, so Quick Launch launches the host on its own and takes
/// the newest join that appears after that moment as the host's.
/// </summary>
public static class RobloxLogs
{
    private static string LogDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox", "logs");

    private static readonly Regex JoiningGame = new(@"! Joining game '([0-9a-fA-F-]+)' place (\d+)", RegexOptions.Compiled);
    private static readonly Regex UserId = new(@"userid:(\d+)", RegexOptions.Compiled);

    /// <summary>The most recent join that happened at or after <paramref name="after"/>, or null.</summary>
    public static JoinInfo? NewestJoinSince(DateTime after)
    {
        if (!Directory.Exists(LogDir)) return null;
        JoinInfo? best = null;
        foreach (var file in new DirectoryInfo(LogDir).GetFiles("*_last.log")
                     .Where(f => !f.Name.Contains("CrashHandler") && f.LastWriteTime >= after.AddSeconds(-2))
                     .OrderByDescending(f => f.LastWriteTime))
        {
            var join = ReadJoin(file.FullName);
            if (join != null && join.When >= after.AddSeconds(-2) && (best == null || join.When > best.When))
                best = join;
        }
        return best;
    }

    private static JoinInfo? ReadJoin(string path)
    {
        try
        {
            // Open with full sharing so we never interfere with Roblox writing the file.
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            string text = sr.ReadToEnd();

            var g = JoiningGame.Match(text);
            if (!g.Success) return null;
            long userId = long.TryParse(UserId.Match(text).Groups[1].Value, out long u) ? u : 0;
            long placeId = long.TryParse(g.Groups[2].Value, out long p) ? p : 0;
            return new JoinInfo(userId, g.Groups[1].Value, placeId, File.GetLastWriteTime(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
