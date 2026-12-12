namespace Pluriox;

/// <summary>Sample data for "--demo" (used to preview the UI). Never saved.</summary>
public static class DemoData
{
    public static Settings Settings() => new()
    {
        GameLink = "https://www.roblox.com/games/1234567890/Alamat-Defense",
        TeleportFix = true,
        Optimizer = new OptimizerSettings { Profile = OptimizeProfile.MaxSavings, FpsCap = 15, EfficiencyMode = true, TrimMemory = true },
        Afk = new AfkSettings { Enabled = true },
        Accounts =
        [
            new AccountSlot { Label = "Main", BrowserName = "Chrome", ProfileDirectory = "Pluriox Main", IsMain = true },
            new AccountSlot { Label = "Alt 1", BrowserName = "Chrome", ProfileDirectory = "Pluriox Alt 1" },
            new AccountSlot { Label = "Alt 2", BrowserName = "Edge", ProfileDirectory = "Pluriox Alt 2" },
        ],
    };

    public static IEnumerable<ClientRow> Clients(IList<AccountSlot> accounts)
    {
        var a = new ClientRow { Pid = 14820, StartTime = DateTime.Now.AddMinutes(-42), Account = accounts[0].Label, FromPluriox = true, IsMain = true, AvatarBrush = accounts[0].AvatarBrush };
        a.Tick(new ClientInfo(14820, a.StartTime, 1460, TimeSpan.Zero, IntPtr.Zero));
        a.CpuPercent = 14;
        var b = new ClientRow { Pid = 15532, StartTime = DateTime.Now.AddMinutes(-7), Account = accounts[1].Label, FromPluriox = true, AvatarBrush = accounts[1].AvatarBrush };
        b.Tick(new ClientInfo(15532, b.StartTime, 640, TimeSpan.Zero, IntPtr.Zero));
        b.CpuPercent = 3;
        b.Optimized = true;
        b.AfkText = "AFK · next nudge 8:12";
        return [a, b];
    }
}
