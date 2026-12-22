using System.Runtime.InteropServices;

namespace MyCapture.Platform.Shell;

/// <summary>
/// Windows closes a running packaged app to replace its package, and starts it again only when the app asked
/// for that beforehand. Without the request the tray icon, the shortcuts and the pins stay gone after an update.
/// </summary>
public static partial class PackageUpdateRestart
{
    private const uint NotAfterCrash = 1;
    private const uint NotAfterHang = 2;
    private const uint NotAfterReboot = 8;

    internal static Func<string, uint, int> RegisterRestart { get; set; } = RegisterApplicationRestart;

    /// <summary>
    /// Asks once for this process. A crash, a hang and a Windows restart start nothing: sign-in is the
    /// person's own setting. Windows ignores the request for a process that ran less than a minute.
    /// </summary>
    /// <param name="arguments">The command line of the new process, without its executable.</param>
    /// <returns><see langword="false"/> when Windows refused; the app then stays closed after an update.</returns>
    public static bool Request(string arguments) =>
        RegisterRestart(arguments, NotAfterCrash | NotAfterHang | NotAfterReboot) >= 0;

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegisterApplicationRestart(string commandLine, uint flags);
}
