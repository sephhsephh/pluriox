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

    /// <summary>Opens the given URL in a specific browser profile (creates the profile if it doesn't exist).</summary>
    public static void Open(string exePath, string profileDirectory, string url)
    {
        var psi = new ProcessStartInfo(exePath) { UseShellExecute = false };
        psi.ArgumentList.Add($"--profile-directory={profileDirectory}");
        psi.ArgumentList.Add(url);
        Process.Start(psi)?.Dispose();
    }
}
