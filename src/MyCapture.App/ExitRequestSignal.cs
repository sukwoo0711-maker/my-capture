using System.Windows.Threading;

namespace MyCapture.App;

/// <summary>
/// Setup asks the resident app to close itself before it replaces or removes the files, so a recording and
/// open edits go through the normal exit. The event stays set while that exit is under way and is reset when
/// it was refused, which tells setup to stop there instead of ending the process.
/// </summary>
internal sealed class ExitRequestSignal : IDisposable
{
    /// <summary>MyCapture.Setup has the same name in AppExitRequest; it runs on .NET Framework and shares no assembly.</summary>
    internal const string Name = @"Local\MyCapture.Exit.{6F2A1C34-9B7E-4D51-8A0C-3E5D7B912F48}";

    private readonly EventWaitHandle _requested;
    private RegisteredWaitHandle? _wait;
    private bool _disposed;

    internal ExitRequestSignal(string name = Name)
    {
        _requested = new EventWaitHandle(false, EventResetMode.ManualReset, name);
        // Setup may still hold the event it set for the previous resident.
        _requested.Reset();
    }

    /// <summary>False once setup has given up: it withdraws its request when it closes.</summary>
    internal bool IsWaiting => _requested.WaitOne(0);

    /// <summary>A request made before this call is kept and answered now.</summary>
    /// <param name="exit">The app's own exit; false when the person cancelled it or work in progress forbids it.</param>
    internal void Listen(Dispatcher dispatcher, Func<Task<bool>> exit)
    {
        _wait?.Unregister(null);
        _wait = ThreadPool.RegisterWaitForSingleObject(_requested, (_, _) =>
        {
            if (!dispatcher.HasShutdownStarted) _ = dispatcher.BeginInvoke(new Action(() => Answer(dispatcher, exit)));
        }, null, Timeout.Infinite, executeOnlyOnce: true);
    }

    // Not a task: an exit that fails is reported like any other error, and setup is told to stop.
    private async void Answer(Dispatcher dispatcher, Func<Task<bool>> exit)
    {
        bool exiting = false;
        try { exiting = await exit(); }
        finally
        {
            if (!exiting && !_disposed)
            {
                _requested.Reset();
                Listen(dispatcher, exit);
            }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _wait?.Unregister(null);
        _requested.Dispose();
    }
}
