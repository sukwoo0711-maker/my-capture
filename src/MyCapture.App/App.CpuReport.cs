using System.ComponentModel;
using System.IO;
using MyCapture.App.Diagnostics;
using MyCapture.App.Settings;
using MyCapture.Platform.Shell;

namespace MyCapture.App;

public partial class App
{
    private CancellationTokenSource? _cpuReportCancellation;
    private string? _cpuReportFolder;

    private async Task SetCpuReportRunningAsync(bool start)
    {
        if (_shutdownRequested || _preparingExit) return;
        if (!start)
        {
            _cpuReportCancellation?.Cancel();
            return;
        }
        if (_cpuReportCancellation is not null) return;

        using var cancellation = new CancellationTokenSource();
        _cpuReportCancellation = cancellation;
        string title = UiText.Get("Cpu_Title");
        try
        {
            ShowCommandNotice(title, UiText.Format("Cpu_Started", CpuReportSampler.Seconds));
            string path = await CpuReportSampler.SaveAsync(Dispatcher, () => ReadActivity(CpuReportSampler.Observed),
                _hotkeys?.IsPaused == true, _pins?.Count ?? 0, cancellation.Token);
            _cpuReportFolder = Path.GetDirectoryName(path);
            if (_shutdownRequested || Dispatcher.HasShutdownStarted) return;
            _shellPresenter?.ShowActionNotification(UiText.Get("Cpu_Saved"), Path.GetFileName(path),
                UiText.Get("QuickAccess.OpenFolder"), OpenCpuReports);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!_shutdownRequested && !Dispatcher.HasShutdownStarted)
                ShowCommandNotice(title, UiText.Get("Cpu_Cancelled"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
            or ArgumentException or Win32Exception or System.Security.SecurityException or NotSupportedException
            or DllNotFoundException or EntryPointNotFoundException)
        {
            if (!_shutdownRequested && !Dispatcher.HasShutdownStarted)
                ShowCommandNotice(title, UiText.Get("Cpu_Failed"), TrayBalloonKind.Warning);
        }
        finally { _cpuReportCancellation = null; }
    }

    private void OpenCpuReports()
    {
        if (_cpuReportFolder is not { } folder) return;
        try { ExplorerLauncher.OpenFolder(DiagnosticOutputPaths.ExistingDirectory(folder)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception
            or InvalidOperationException or ArgumentException or System.Security.SecurityException or NotSupportedException)
        {
            ShowCommandNotice(UiText.Get("Cpu_Title"), UiText.Get("Storage_OpenFolderFailed"), TrayBalloonKind.Warning);
        }
    }
}
