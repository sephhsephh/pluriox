using System.IO;
using System.Text.Json;

namespace Pluriox;

/// <summary>One Roblox account = a label plus the browser profile where you're logged in. No passwords or cookies.</summary>
public sealed class AccountSlot
{
    public string Label { get; set; } = "";
    public string BrowserName { get; set; } = "";
    public string BrowserExe { get; set; } = "";
    public string ProfileDirectory { get; set; } = "";

    public string Where => $"{BrowserName} · {ProfileDirectory}";
}

/// <summary>Saved in %APPDATA%\Pluriox\settings.json.</summary>
public sealed class Settings
{
    public List<AccountSlot> Accounts { get; set; } = [];
    public string GameLink { get; set; } = "";
    public bool TeleportFix { get; set; } = true;

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Pluriox", "settings.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            // Corrupt or unreadable: keep a copy and start fresh rather than crash.
            try { File.Copy(FilePath, FilePath + ".bad", overwrite: true); } catch (IOException) { }
        }
        return new Settings();
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        string tmp = FilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, FilePath, overwrite: true);
    }
}
