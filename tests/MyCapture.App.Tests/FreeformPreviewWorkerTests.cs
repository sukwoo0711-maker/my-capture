using System.Windows.Threading;
using Xunit;
using Worker = MyCapture.App.Capture.FreeformPreviewWorker<string, string>;

namespace MyCapture.App.Tests;

public sealed class FreeformPreviewWorkerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void BurstKeepsOnlyTheLatestInputAndCompletedFrameOnOneBackgroundSta() => StaTestHost.Run(() =>
    {
        var ui = Dispatcher.CurrentDispatcher;
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var finished = new ManualResetEventSlim();
        var frames = new List<(string Value, Thread Thread)>();
        var shown = new List<string>();
        var errors = new List<Exception>();
        Dispatcher? renderer = null;
        using var worker = new Worker(ui, value =>
        {
            renderer = Dispatcher.CurrentDispatcher;
            frames.Add((value, Thread.CurrentThread));
            if (value == "first")
            {
                started.Set();
                if (!release.Wait(Timeout)) throw new TimeoutException();
            }
            if (value == "last")
                _ = renderer.InvokeAsync(finished.Set, DispatcherPriority.Background);
            return value;
        }, value => { ui.VerifyAccess(); shown.Add(value); }, errors.Add);
        try
        {
            worker.Submit("first");
            Assert.True(started.Wait(Timeout));
            for (int i = 0; i < 1000; i++) worker.Submit("superseded");
            worker.Submit("last");
        }
        finally { release.Set(); }
        // Hold off pumping the UI until both renders have published their results.
        Assert.True(finished.Wait(Timeout));
        Assert.Empty(shown);
        WindowDetectOverlayTests.PumpUntil(() => shown.Count > 0 || errors.Count > 0);
        Assert.Empty(errors);
        Assert.Equal("last", Assert.Single(shown));
        Assert.Equal(["first", "last"], frames.Select(frame => frame.Value));
        Assert.Same(frames[0].Thread, frames[1].Thread);
        Assert.NotSame(Thread.CurrentThread, frames[0].Thread);
        Assert.True(frames[0].Thread.IsBackground);
        Assert.Equal(ApartmentState.STA, frames[0].Thread.GetApartmentState());
        worker.Dispose();
        WindowDetectOverlayTests.PumpUntil(() => !frames[0].Thread.IsAlive);
        Assert.True(renderer!.HasShutdownFinished);
    });

    [Fact]
    public void ReentrantSubmissionDeliversTheNextFrameAfterTheFirstCallback() => StaTestHost.Run(() =>
    {
        var shown = new List<string>();
        var errors = new List<Exception>();
        using var secondReady = new ManualResetEventSlim();
        Worker? worker = null;
        using var lifetime = worker = new Worker(Dispatcher.CurrentDispatcher, value =>
        {
            if (value == "second")
                _ = Dispatcher.CurrentDispatcher.InvokeAsync(secondReady.Set, DispatcherPriority.Background);
            return value;
        }, value =>
        {
            shown.Add(value);
            if (value != "first") return;
            worker!.Submit("second");
            Assert.True(secondReady.Wait(Timeout));
            WindowDetectOverlayTests.PumpUntil(() => true);
            shown.Add("returned");
        }, errors.Add);
        worker.Submit("first");
        WindowDetectOverlayTests.PumpUntil(() => shown.Count == 3 || errors.Count > 0);
        Assert.Empty(errors);
        Assert.Equal(["first", "returned", "second"], shown);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailureStopsBothQueuesAndReportsOnceOnTheOwnerDispatcher(bool duringRender) => StaTestHost.Run(() =>
    {
        var ui = Dispatcher.CurrentDispatcher;
        var failure = new InvalidOperationException("preview");
        var errors = new List<Exception>();
        int calls = 0;
        Thread? renderer = null;
        using var worker = new Worker(ui, value =>
        {
            renderer = Thread.CurrentThread;
            Interlocked.Increment(ref calls);
            return duringRender ? throw failure : value;
        }, _ => throw failure, error => { ui.VerifyAccess(); errors.Add(error); });
        worker.Submit("fail");
        WindowDetectOverlayTests.PumpUntil(() => errors.Count != 0);
        worker.Submit("ignored");
        WindowDetectOverlayTests.PumpUntil(() => renderer is { IsAlive: false });
        Assert.Same(failure, Assert.Single(errors));
        Assert.Equal(1, calls);
    });

    [Fact]
    public void DisposalDoesNotWaitForRenderingAndInvalidatesPendingResultsAndFailures() => StaTestHost.Run(() =>
    {
        using var rendering = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var shown = new List<string>();
        var errors = new List<Exception>();
        Thread? renderer = null;
        int calls = 0;
        Worker? worker = null;
        using var lifetime = worker = new Worker(Dispatcher.CurrentDispatcher, value =>
        {
            Interlocked.Increment(ref calls);
            renderer = Thread.CurrentThread;
            if (value == "first")
            {
                worker!.Submit("blocked");
                return value;
            }
            rendering.Set();
            if (!release.Wait(Timeout)) throw new TimeoutException();
            throw new InvalidOperationException("late failure");
        }, shown.Add, errors.Add);
        try
        {
            worker.Submit("first");
            Assert.True(rendering.Wait(Timeout));
            worker.Submit("pending");
            worker.Dispose();
            Assert.True(renderer!.IsAlive);
            worker.Submit("ignored");
        }
        finally { release.Set(); }
        WindowDetectOverlayTests.PumpUntil(() => !renderer!.IsAlive);
        Assert.Equal(2, calls);
        Assert.Empty(shown);
        Assert.Empty(errors);
    });
}
