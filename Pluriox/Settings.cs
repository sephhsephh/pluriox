using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace Pluriox;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }

    protected void Raise(string? name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>One Roblox account = a label plus the browser profile where you're logged in. No passwords or cookies.</summary>
public sealed class AccountSlot : Observable
{
    public string Label { get; set; } = "";
    public string BrowserName { get; set; } = "";
    public string BrowserExe { get; set; } = "";
    public string ProfileDirectory { get; set; } = "";
    /// <summary>
    /// The Roblox user id signed in to this browser profile, learned from the clients it launches. Used to
    /// check which account a window really is, so labels can't get mixed up.
    /// </summary>
    public long RobloxUserId { get; set; }
    /// <summary>True when Pluriox made this browser profile, so it may offer to delete it.</summary>
    public bool CreatedByPluriox { get; set; }

    private bool _isMain;
    /// <summary>Your main account: never optimized or nudged, and gets your own graphics settings.</summary>
    public bool IsMain { get => _isMain; set { if (Set(ref _isMain, value)) Raise(nameof(RoleText)); } }
    [JsonIgnore] public string RoleText => IsMain ? "Main account" : "Alt account";

    [JsonIgnore] public string Where => $"{BrowserName} · {ProfileDirectory}";
    [JsonIgnore] public string Initial => Label.Length > 0 ? Label[..1].ToUpperInvariant() : "?";

    /// <summary>A gradient picked from the label, so each account keeps the same colour.</summary>
    [JsonIgnore]
    public Brush AvatarBrush
    {
        get
        {
            int h = 0;
            foreach (char ch in Label) h = unchecked(h * 31 + ch);
            var (a, b) = Palettes[Math.Abs(h % Palettes.Length)];
            var brush = new LinearGradientBrush(a, b, 45);
            brush.Freeze();
            return brush;
        }
    }

    private static readonly (Color, Color)[] Palettes =
    [
        (Color.FromRgb(0x8B, 0x5C, 0xF6), Color.FromRgb(0x3B, 0x82, 0xF6)),
        (Color.FromRgb(0x06, 0xB6, 0xD4), Color.FromRgb(0x3B, 0x82, 0xF6)),
        (Color.FromRgb(0xEC, 0x48, 0x99), Color.FromRgb(0x8B, 0x5C, 0xF6)),
        (Color.FromRgb(0xF5, 0x9E, 0x0B), Color.FromRgb(0xEF, 0x44, 0x44)),
        (Color.FromRgb(0x22, 0xC5, 0x5E), Color.FromRgb(0x06, 0xB6, 0xD4)),
        (Color.FromRgb(0x63, 0x66, 0xF1), Color.FromRgb(0xEC, 0x48, 0x99)),
    ];

    private bool _isLaunching;
    [JsonIgnore] public bool IsLaunching { get => _isLaunching; set => Set(ref _isLaunching, value); }

    private bool _isRunning;
    [JsonIgnore] public bool IsRunning { get => _isRunning; set => Set(ref _isRunning, value); }
}

/// <summary>Remembers that a process (PID + start time, so a reused PID never matches) was launched for an account.</summary>
public sealed record ClientLink(int Pid, long StartTicks, string Label);

/// <summary>A party: the leader plays, the members follow it into its server, and Pluriox keeps it that way.</summary>
public sealed class PartySettings
{
    public bool Enabled { get; set; }
    /// <summary>The account everyone follows (its label).</summary>
    public string Leader { get; set; } = "";
    /// <summary>The accounts that follow the leader (labels; the leader isn't in this list).</summary>
    public List<string> Members { get; set; } = [];
}

/// <summary>Saved in %APPDATA%\Pluriox\settings.json.</summary>
public sealed class Settings
{
    public List<AccountSlot> Accounts { get; set; } = [];
    public string GameLink { get; set; } = "";
    public bool TeleportFix { get; set; } = true;
    public OptimizerSettings Optimizer { get; set; } = new();
    public AfkSettings Afk { get; set; } = new();
    public LayoutSettings Layout { get; set; } = new();
    /// <summary>Seconds between accounts when using "Launch all".</summary>
    public int LaunchDelaySeconds { get; set; } = 8;
    /// <summary>The user ticked "they are all friends, don't show again" in Quick Launch.</summary>
    public bool QuickLaunchFriendsConfirmed { get; set; }
    /// <summary>Which account hosts in Quick Launch (others follow it). Empty = the main account.</summary>
    public string QuickLaunchHost { get; set; } = "";
    /// <summary>Close the browser window automatically once that account's Roblox client has opened.</summary>
    public bool CloseBrowserAfterLaunch { get; set; } = true;
    /// <summary>Minimizing the window hides Pluriox to the system tray instead of the taskbar.</summary>
    public bool MinimizeToTray { get; set; }
    /// <summary>Press the blue Play (or Join) button on the page Pluriox opened, so launching is one click.</summary>
    public bool AutoPressPlay { get; set; } = true;
    /// <summary>Keep Windows from going to sleep while Pluriox is open (the screen may still turn off).</summary>
    public bool PreventSleep { get; set; }
    /// <summary>Accounts that should always be playing together (the persistent reconnector).</summary>
    public PartySettings Party { get; set; } = new();
    /// <summary>The supported game you're playing (GameCatalog id), and the actions to run when a client joins it.</summary>
    public string GameId { get; set; } = "";
    public List<string> GameActions { get; set; } = [];
    /// <summary>Which running client belongs to which account, so it survives a Pluriox restart.</summary>
    public List<ClientLink> ClientLinks { get; set; } = [];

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
