using System.Windows;

namespace Pluriox;

public partial class App : Application
{
    private Mutex? _appMutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Only one copy of Pluriox at a time.
        _appMutex = new Mutex(true, @"Local\Pluriox_App", out bool createdNew);
        if (!createdNew)
        {
            MessageBox.Show("Pluriox is already running.", "Pluriox", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _appMutex?.Dispose();
        base.OnExit(e);
    }
}
