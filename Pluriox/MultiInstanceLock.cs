using System.IO;

namespace Pluriox;

/// <summary>
/// Lets several Roblox clients run at once.
///
/// Roblox only allows one client by checking a named mutex, "ROBLOX_singletonMutex".
/// If Pluriox creates and holds that mutex *before* any Roblox client starts, every
/// client can start. Nothing is injected into Roblox and no Roblox files are changed.
///
/// Optional "teleport fix" (error 773): when several clients share
/// %LOCALAPPDATA%\Roblox\LocalStorage\RobloxCookies.dat they overwrite each other's
/// session, which breaks teleports. Pluriox opens that file with no sharing so clients
/// can't touch it. Pluriox never reads its contents; it only holds the file open.
/// </summary>
public sealed class MultiInstanceLock : IDisposable
{
    private const string RobloxMutexName = "ROBLOX_singletonMutex";

    private static readonly string CookieFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Roblox", "LocalStorage", "RobloxCookies.dat");

    private Mutex? _mutex;
    private FileStream? _cookieLock;

    public bool IsActive => _mutex != null;
    public bool IsTeleportFixActive => _cookieLock != null;

    /// <summary>Takes the Roblox lock. Returns false if a Roblox client (or another tool) already holds it.</summary>
    public bool TryAcquire()
    {
        if (_mutex != null) return true;

        var mutex = new Mutex(initiallyOwned: true, RobloxMutexName, out bool createdNew);
        if (!createdNew)
        {
            // Someone else created it first: a running Roblox client or another multi-instance tool.
            mutex.Dispose();
            return false;
        }
        _mutex = mutex;
        return true;
    }

    /// <summary>Holds RobloxCookies.dat open exclusively. Returns an error message, or null on success.</summary>
    public string? EnableTeleportFix()
    {
        if (_cookieLock != null) return null;
        if (!File.Exists(CookieFile))
            return "Roblox's login file doesn't exist yet. Start Roblox once, then turn this on again.";
        try
        {
            _cookieLock = new FileStream(CookieFile, FileMode.Open, FileAccess.Read, FileShare.None);
            return null;
        }
        catch (IOException)
        {
            return "Roblox's login file is in use. Close all Roblox clients, then turn this on again.";
        }
        catch (UnauthorizedAccessException)
        {
            return "Windows denied access to Roblox's login file.";
        }
    }

    public void DisableTeleportFix()
    {
        _cookieLock?.Dispose();
        _cookieLock = null;
    }

    public void Dispose()
    {
        DisableTeleportFix();
        if (_mutex != null)
        {
            try { _mutex.ReleaseMutex(); } catch (ApplicationException) { /* not owned by this thread */ }
            _mutex.Dispose();
            _mutex = null;
        }
    }
}
