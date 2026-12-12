using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Pluriox;

/// <summary>A Chromium browser installed on this PC (Chrome, Edge, Brave).</summary>
public sealed record BrowserInfo(string Name, string ExePath, string UserDataDir)
{
    public override string ToString() => Name;
}

/// <summary>A browser profile. Each Roblox account lives in its own profile, so logins stay separate.</summary>
public sealed record BrowserProfile(string Directory, string DisplayName)
{
    public override string ToString() => DisplayName == Directory ? Directory : $"{DisplayName} ({Directory})";
}

public static class Browsers
{
    public const string NewProfileMarker = "(new profile)";

    public static List<BrowserInfo> Detect()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        var candidates = new (string name, string[] exes, string data)[]
        {
            ("Chrome", [
                Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe"),
                Path.Combine(local, @"Google\Chrome\Application\chrome.exe")],
                Path.Combine(local, @"Google\Chrome\User Data")),
            ("Edge", [
                Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe"),
                Path.Combine(pf, @"Microsoft\Edge\Application\msedge.exe")],
                Path.Combine(local, @"Microsoft\Edge\User Data")),
            ("Brave", [
                Path.Combine(pf, @"BraveSoftware\Brave-Browser\Application\brave.exe"),
                Path.Combine(local, @"BraveSoftware\Brave-Browser\Application\brave.exe")],
                Path.Combine(local, @"BraveSoftware\Brave-Browser\User Data")),
        };

        var found = new List<BrowserInfo>();
        foreach (var (name, exes, data) in candidates)
        {
            string? exe = exes.FirstOrDefault(File.Exists);
            if (exe != null) found.Add(new BrowserInfo(name, exe, data));
        }
        return found;
    }

    /// <summary>Lists profiles by reading only the profile names from the browser's "Local State" file.</summary>
    public static List<BrowserProfile> GetProfiles(BrowserInfo browser)
    {
        var result = new List<BrowserProfile>();
        try
        {
            string path = Path.Combine(browser.UserDataDir, "Local State");
            if (!File.Exists(path)) return result;

            // The browser may have the file open; open with sharing so we never block it.
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var doc = JsonDocument.Parse(fs);
            if (doc.RootElement.TryGetProperty("profile", out var profile) &&
                profile.TryGetProperty("info_cache", out var cache))
            {
                foreach (var p in cache.EnumerateObject())
                {
                    string display = p.Value.TryGetProperty("name", out var n) ? n.GetString() ?? p.Name : p.Name;
                    result.Add(new BrowserProfile(p.Name, display));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Unreadable profile list: the user can still create a new profile.
        }
        return result.OrderBy(p => p.Directory == "Default" ? "" : p.Directory).ToList();
    }

    /// <summary>True if this browser is running (its profile files are then in use).</summary>
    public static bool IsRunning(string exePath)
    {
        var procs = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exePath));
        foreach (var p in procs) p.Dispose();
        return procs.Length > 0;
    }

    /// <summary>
    /// Deletes a browser profile that Pluriox created: moves its folder to the Recycle Bin and removes
    /// it from the browser's profile list. Only "Pluriox …" profiles are allowed. Returns an error or null.
    /// </summary>
    public static string? DeletePlurioxProfile(string exePath, string profileDirectory)
    {
        if (!profileDirectory.StartsWith("Pluriox", StringComparison.Ordinal) || profileDirectory.Contains('\\') || profileDirectory.Contains('/') || profileDirectory.Contains(".."))
            return "Only browser profiles created by Pluriox can be deleted here.";

        var browser = Detect().FirstOrDefault(b => b.ExePath.Equals(exePath, StringComparison.OrdinalIgnoreCase));
        if (browser == null) return "That browser is no longer installed.";
        if (IsRunning(exePath)) return $"Close {browser.Name} completely first, then try again.";

        string dir = Path.Combine(browser.UserDataDir, profileDirectory);
        if (Directory.Exists(dir))
        {
            var op = new Native.SHFILEOPSTRUCT
            {
                wFunc = Native.FO_DELETE,
                pFrom = dir + "\0\0",
                fFlags = (ushort)(Native.FOF_ALLOWUNDO | Native.FOF_NOCONFIRMATION | Native.FOF_SILENT | Native.FOF_NOERRORUI),
            };
            if (Native.SHFileOperation(ref op) != 0 || Directory.Exists(dir))
                return "Windows couldn't move the profile folder to the Recycle Bin.";
        }

        // Remove it from the browser's profile list so it doesn't show up as a ghost profile.
        try
        {
            string statePath = Path.Combine(browser.UserDataDir, "Local State");
            if (File.Exists(statePath))
            {
                var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(statePath));
                if (root?["profile"]?["info_cache"] is System.Text.Json.Nodes.JsonObject cache && cache.Remove(profileDirectory))
                {
                    File.Copy(statePath, statePath + ".pluriox-backup", overwrite: true);
                    string tmp = statePath + ".pluriox.tmp";
                    File.WriteAllText(tmp, root.ToJsonString());
                    File.Move(tmp, statePath, overwrite: true);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // Folder is gone already; the browser will tidy its list itself.
        }
        return null;
    }

    /// <summary>Visible, titled top-level windows belonging to this browser. Used to spot the window we just opened.</summary>
    public static HashSet<IntPtr> TopLevelWindows(string exePath)
    {
        var pids = new HashSet<uint>();
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exePath)))
        {
            using (p) { try { pids.Add((uint)p.Id); } catch (InvalidOperationException) { } }
        }
        var found = new HashSet<IntPtr>();
        Native.EnumWindows((h, _) =>
        {
            if (Native.IsWindowVisible(h) && Native.GetWindowTextLength(h) > 0)
            {
                Native.GetWindowThreadProcessId(h, out uint pid);
                if (pids.Contains(pid)) found.Add(h);
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>Gently closes one window (WM_CLOSE, as if the user clicked its X). Other windows are left alone.</summary>
    public static void CloseWindow(IntPtr hWnd)
    {
        if (hWnd != IntPtr.Zero && Native.IsWindow(hWnd)) Native.PostMessage(hWnd, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>
    /// The host's profile page, where a friend sees a "Join" button while the host is in a game.
    /// (Same reason as the game page: only the website's own button mints a ticket the client signs in with.)
    /// </summary>
    public static string FollowUserUrl(long userId) => $"https://www.roblox.com/users/{userId}/profile";

    /// <summary>Opens the given URL in a specific browser profile (creates the profile if it doesn't exist).</summary>
    public static void Open(string exePath, string profileDirectory, string url)
    {
        var psi = new ProcessStartInfo(exePath) { UseShellExecute = false };
        psi.ArgumentList.Add($"--profile-directory={profileDirectory}");
        psi.ArgumentList.Add(url);
        Process.Start(psi)?.Dispose();
    }
}
