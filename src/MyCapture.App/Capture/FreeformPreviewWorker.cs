using System.Windows.Threading;
using MyCapture.App.Threading;

namespace MyCapture.App.Capture;

/// <summary>
/// Renders immutable snapshots on one background STA. Only detached or frozen
/// results cross back. Neither dispatcher waits for the other to finish a frame.
/// </summary>
internal sealed class FreeformPreviewWorker<TInput, TOutput> : IDisposable
    where TInput : class where TOutput : class
{
    private readonly Dispatcher _dispatcher;
    private readonly Func<TInput, TOutput> _render;
    private readonly Action<TOutput> _present;
    private readonly Action<Exception> _failed;
    private Dispatcher? _worker;
    internal Task Completion { get; }
    private TInput? _input;
    private TOutput? _output;
    private int _renderQueued, _presentQueued;
    private const int Running = 0, Failed = 1, Disposed = 2;
    private int _state;
    private bool Active => Volatile.Read(ref _state) == Running;

    internal FreeformPreviewWorker(Dispatcher dispatcher, Func<TInput, TOutput> render,
        Action<TOutput> present, Action<Exception> failed)
    {
        _dispatcher = dispatcher;
        _render = render;
        _present = present;
        _failed = failed;
        dispatcher.ShutdownStarted += OnShutdown;
        if (dispatcher.HasShutdownStarted) Dispose();
        Completion = Active ? StartAsync() : Task.CompletedTask;
    }

    private async Task StartAsync()
    {
        try
        {
            // The STA owns the message pump and its wait handles. StaThreadTask
            // also tears down a lazily created MediaContext on an exceptional exit.
            await StaThreadTask.RunAsync(() =>
            {
                // Pair with Dispose's exchange before Stop reads the dispatcher.
                // Either shutdown sees the pump, or this thread sees cancellation
                // before entering Run. Publication also pairs with Submit's input.
                Interlocked.Exchange(ref _worker, Dispatcher.CurrentDispatcher);
                if (Active)
                {
                    QueueRender();
                    Dispatcher.Run();
                }
                return true;
            }, "MyCapture freeform preview").ConfigureAwait(false);
        }
        catch (Exception error) { Fail(error); }
        finally { Volatile.Write(ref _worker, null); }
    }

    internal void Submit(TInput input)
    {
        if (!Active) return;
        Interlocked.Exchange(ref _input, input);
        if (Active) QueueRender();
        else Interlocked.Exchange(ref _input, null);
    }

    private void QueueRender()
    {
        if (Volatile.Read(ref _worker) is { } worker && Volatile.Read(ref _input) is not null &&
            Interlocked.CompareExchange(ref _renderQueued, 1, 0) == 0)
            _ = worker.InvokeAsync(Render, DispatcherPriority.Input);
    }

    private void Render()
    {
        try
        {
            if (!Active || Interlocked.Exchange(ref _input, null) is not { } input) return;
            Interlocked.Exchange(ref _output, _render(input));
            // A pending input must not starve the most recent completed preview.
            if (Active) QueuePresent();
            else Interlocked.Exchange(ref _output, null);
        }
        catch (Exception error) { Fail(error); }
        finally
        {
            Interlocked.Exchange(ref _renderQueued, 0);
            if (Active) QueueRender();
        }
    }

    private void QueuePresent()
    {
        if (Volatile.Read(ref _output) is not null && Interlocked.CompareExchange(ref _presentQueued, 1, 0) == 0)
            _ = _dispatcher.InvokeAsync(Present, DispatcherPriority.Input);
    }

    private void Present()
    {
        try
        {
            if (Active && Interlocked.Exchange(ref _output, null) is { } output) _present(output);
        }
        catch (Exception error) { Fail(error); }
        finally
        {
            // Keep the flag set during callbacks, including nested dispatcher frames.
            Interlocked.Exchange(ref _presentQueued, 0);
            if (Active) QueuePresent();
        }
    }

    private void Fail(Exception error)
    {
        if (Interlocked.CompareExchange(ref _state, Failed, Running) != Running) return;
        Stop();
        _ = _dispatcher.InvokeAsync(() =>
        {
            if (Volatile.Read(ref _state) == Failed) _failed(error);
        }, DispatcherPriority.Input);
    }

    private void OnShutdown(object? sender, EventArgs args) => Dispose();

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _state, Disposed) == Running) Stop();
    }

    private void Stop()
    {
        _dispatcher.ShutdownStarted -= OnShutdown;
        Interlocked.Exchange(ref _input, null);
        Interlocked.Exchange(ref _output, null);
        if (Volatile.Read(ref _worker) is { HasShutdownStarted: false } worker)
            worker.BeginInvokeShutdown(DispatcherPriority.Send);
    }
}
