using System.Windows;

namespace Pluriox;

public partial class App : Application
{
    private Mutex? _appMutex;

    // Dev-only switches used to render preview screenshots of the UI.
    /// <summary>"--snapshot file.png" renders the window to an image and exits.</summary>
    public static string? SnapshotPath { get; private set; }
    /// <summary>"--demo" shows sample accounts and clients and saves nothing.</summary>
    public static bool Demo { get; private set; }
    /// <summary>"--dialog" opens the confirm dialog before the snapshot.</summary>
    public static bool SnapshotDialog { get; private set; }
    /// <summary>"--tab N" opens tab N (0 Home, 1 Accounts, 2 Performance, 3 AFK).</summary>
    public static int SnapshotTab { get; private set; }
    /// <summary>"--advanced" expands the advanced options.</summary>
    public static bool SnapshotAdvanced { get; private set; }
    /// <summary>"--quick" opens the Quick Launch overlay.</summary>
    public static bool SnapshotQuick { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        // Left behind by a closing Pluriox while clients were still open (see GraphicsGuard).
        if (GraphicsGuard.IsHelper(e.Args))
        {
            try { GraphicsGuard.RunHelper(e.Args[1]); } catch (Exception) { /* background helper: nothing to show */ }
            Environment.Exit(0);
        }

        for (int i = 0; i < e.Args.Length; i++)
        {
            switch (e.Args[i])
            {
                case "--snapshot" when i + 1 < e.Args.Length: SnapshotPath = e.Args[++i]; break;
                case "--tab" when i + 1 < e.Args.Length: SnapshotTab = int.TryParse(e.Args[++i], out int t) ? t : 0; break;
                case "--demo": Demo = true; break;
                case "--dialog": SnapshotDialog = true; break;
                case "--advanced": SnapshotAdvanced = true; break;
                case "--quick": SnapshotQuick = true; break;
                case "--net-test" when i + 1 < e.Args.Length:
                    // Dev-only: report what auto-reconnect can see, then exit (no window, clicks nothing).
                    try { Task.Run(() => NetDiagnostics.Run(e.Args[i + 1])).GetAwaiter().GetResult(); }
                    finally { Shutdown(); }
                    return;
            }
        }

        // Only one real copy of Pluriox at a time.
        if (!Demo)
        {
            _appMutex = new Mutex(true, @"Local\Pluriox_App", out bool createdNew);
            if (!createdNew)
            {
                MessageBox.Show("Pluriox is already running.", "Pluriox", MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown();
                return;
            }
            GraphicsGuard.MarkRunning();
        }
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _appMutex?.Dispose();
        base.OnExit(e);
    }
}
