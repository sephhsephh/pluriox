using System.IO;
using System.Xml.Linq;

namespace Pluriox;

/// <summary>The graphics values Pluriox reads and writes in Roblox's own settings file.</summary>
public sealed record GraphicsProfile(int FramerateCap, int SavedQualityLevel, int GraphicsQualityLevel);

/// <summary>
/// Roblox's in-game settings live in %LOCALAPPDATA%\Roblox\GlobalBasicSettings_13.xml. It's the
/// same file Roblox writes when you change "Maximum Frame Rate" or "Graphics Quality" in-game.
/// Every client reads it when it starts, so Pluriox writes the alt profile just before launching an
/// alt and puts your own values back once the client has started (see GraphicsGuard).
///
/// (The old FFlag FPS unlock in ClientAppSettings.json is ignored by Roblox since its 2025 flag
/// allowlist, so this file is the supported way.)
/// </summary>
public static class RobloxSettingsFile
{
    private static string RobloxDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox");

    public static string? FilePath =>
        Directory.Exists(RobloxDir)
            ? Directory.GetFiles(RobloxDir, "GlobalBasicSettings_*.xml")
                .Where(f => !f.Contains("Studio", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault()
            : null;

    public static GraphicsProfile? Read()
    {
        try
        {
            string? path = FilePath;
            if (path == null) return null;
            var doc = XDocument.Load(path);
            return new GraphicsProfile(
                GetInt(doc, "FramerateCap") ?? -1,
                GetInt(doc, "SavedQualityLevel") ?? 0,
                GetInt(doc, "GraphicsQualityLevel") ?? 0);
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Writes the profile. Returns an error message, or null on success.</summary>
    public static string? Write(GraphicsProfile p)
    {
        try
        {
            string? path = FilePath;
            if (path == null) return "Roblox's settings file wasn't found. Start Roblox once first.";
            var doc = XDocument.Load(path);
            SetValue(doc, "FramerateCap", p.FramerateCap);
            SetValue(doc, "SavedQualityLevel", p.SavedQualityLevel);
            SetValue(doc, "GraphicsQualityLevel", p.GraphicsQualityLevel);
            string tmp = path + ".pluriox.tmp";
            doc.Save(tmp);
            File.Move(tmp, path, overwrite: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException or UnauthorizedAccessException)
        {
            return $"Couldn't update Roblox's graphics settings: {ex.Message}";
        }
    }

    private static XElement? Find(XDocument doc, string name) =>
        doc.Descendants().FirstOrDefault(e => (string?)e.Attribute("name") == name && !e.HasElements);

    private static int? GetInt(XDocument doc, string name) =>
        int.TryParse(Find(doc, name)?.Value, out int v) ? v : null;

    private static void SetValue(XDocument doc, string name, int value)
    {
        var el = Find(doc, name);
        if (el != null) el.Value = value.ToString();
    }
}
