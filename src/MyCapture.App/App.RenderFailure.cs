using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using Microsoft.Extensions.Logging;
using MyCapture.Core.Capture;
using MyCapture.Core.Localization;
using MyCapture.Core.Platform;
using MyCapture.Core.Settings;
using Windows.ApplicationModel;

namespace MyCapture.App;

public partial class App
{
    /// <summary>UCEERR_RENDERTHREADFAILURE: what window operations return once WPF's render thread has failed.</summary>
    private const int RenderThreadFailed = unchecked((int)0x88980406);

    private bool _windowsStayBlank;
    private bool _startAgainAfterExit;

    /// <summary>Asks in Windows' own message box, which draws without WPF.</summary>
    internal Func<string, bool> AskToStartAgain { get; set; } = message =>
        MessageBox.Show(message, "MyCapture", MessageBoxButton.OKCancel, MessageBoxImage.Error) == MessageBoxResult.OK;

    internal Action<ProcessStartInfo> StartProcess { get; set; } = start => Process.Start(start)?.Dispose();

    /// <summary>
    /// A failing graphics driver can end WPF's render thread. Windows still open after that but stay blank until
    /// the process ends, so an error dialog would hold the app where nobody can read or answer it.
    /// </summary>
    /// <returns><see langword="true"/> when this error, or an earlier one, means no dialog can be shown.</returns>
    private bool HasLostRendering(Exception error)
    {
        if (_windowsStayBlank) return true;
        if (error.HResult != RenderThreadFailed
            && error.StackTrace?.Contains("MediaContext.NotifyPartitionIsZombie", StringComparison.Ordinal) != true) return false;
        _windowsStayBlank = true;
        // The window operation that failed is still on the stack.
        Dispatcher.BeginInvoke(new Action(ExitWithoutWindows));
        return true;
    }

    /// <summary>
    /// Keeps the work the way a Windows sign-out does and offers to start again. Where the driver stays broken the
    /// next process ends up here too, so the person can always leave it closed instead.
    /// </summary>
    private async void ExitWithoutWindows()
    {
        if (_shutdownRequested) return;
        try
        {
            PreserveDraftsForSessionEnding();
            _pinSession?.SaveNow();
        }
        catch (Exception error)
        {
            _log?.LogError(error, "Could not keep the open work before the exit");
        }

        bool again = AskToStartAgain(UiText.Get("Dialog.RenderingLost"));
        try
        {
            // A recording runs on while the message is open; the person may have stopped it with its shortcut.
            if (_recorder is not null) await _recorder.PrepareForAppExitAsync();
            if (PrepareCapturePersistenceForExitAsync is { } saves)
                await Task.WhenAny(saves(), Task.Delay(TimeSpan.FromSeconds(10)));
        }
        catch (Exception error)
        {
            _log?.LogError(error, "Could not finish the running work before the exit");
        }

        if (_shutdownRequested) return;
        SavePinSessionForExit();
        _startAgainAfterExit = again;
        _shutdownRequested = true;
        Shutdown(0);
    }

    /// <summary>Last step of the exit: the new process must not meet this one's single-instance mutex.</summary>
    private void StartAgain()
    {
        try
        {
            if (RestartCommand() is { } command) StartProcess(command);
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or COMException)
        {
            // The log is closed already. The app stays closed until the person starts it.
        }
    }

    /// <summary>
    /// The executable, straight to the tray. The Store build starts through the shell: only that is sure to run
    /// with the package identity, which decides where the library is.
    /// </summary>
    private static ProcessStartInfo? RestartCommand() => AppPackage.IsPackaged
        ? SourceAppLaunch.CreateApp(null, AppInfo.Current.AppUserModelId,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
        : new ProcessStartInfo(ResolveExecutablePath(), StartupRegistrationService.BackgroundSwitch) { UseShellExecute = false };
}
