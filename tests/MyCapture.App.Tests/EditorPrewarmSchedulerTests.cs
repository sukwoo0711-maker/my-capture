using System.Windows.Threading;
using MyCapture.App.Editing;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class EditorPrewarmSchedulerTests
{
    [Fact]
    public void InputCanInterruptEachStageOfHiddenEditorConstruction() => StaTestHost.Run(() =>
    {
        Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        // Host created, command bar, workspace, status bar, then input handlers.
        // Interruptions must always close the partially initialized host safely.
        for (int interruptAt = 1; interruptAt <= 5; interruptAt++)
        {
            bool busy = false;
            int turns = 0;
            Task<bool> task = AnnotationEditorPrewarm.RunAtIdleAsync(() =>
            {
                if (++turns == interruptAt)
                    dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => busy = true));
                return busy;
            });
            dispatcher.Invoke(static () => { }, DispatcherPriority.SystemIdle);
            Assert.True(task.IsCompletedSuccessfully, task.Exception?.ToString());
            Assert.False(task.GetAwaiter().GetResult());
            Assert.Equal(interruptAt + 1, turns);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrewarmYieldsBetweenLayoutPassesAndStopsForNewInput(bool interrupt) => StaTestHost.Run(() =>
    {
        Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        bool busy = false;
        int steps = 0;
        Task<bool> task = AnnotationEditorPrewarm.RunAtIdleAsync(() =>
        {
            if (++steps == 1 && interrupt)
                dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => busy = true));
            return busy;
        });
        Assert.False(task.IsCompleted);
        Assert.Equal(0, steps);
        dispatcher.Invoke(static () => { }, DispatcherPriority.SystemIdle);
        Assert.True(task.IsCompletedSuccessfully, task.Exception?.ToString());
        Assert.Equal(!interrupt, task.GetAwaiter().GetResult());
        if (interrupt) Assert.Equal(2, steps);
        else Assert.True(steps >= 12);
    });

    [Fact]
    public void InterruptedByCaptureRetriesOnceAfterItFinishes()
    {
        var host = new FakeHost();
        host.Scheduler.Request();
        host.IdleTurn();
        host.OverlayActive = true;
        host.Scheduler.Interrupted();
        Assert.Empty(host.Idle);
        Assert.Equal(1, host.Retries);
        host.OverlayActive = false;
        host.Scheduler.Request();
        host.Scheduler.Request();
        host.IdleTurn();
        host.Scheduler.Request();
        Assert.Empty(host.Idle);
        Assert.Equal(2, host.Runs);
    }

    [Fact]
    public void InterruptedByGalleryWaitsForHideWithoutPolling()
    {
        var host = new FakeHost();
        host.Scheduler.Request();
        host.IdleTurn();
        host.Scheduler.SetGalleryVisible(true);
        host.Scheduler.Interrupted();
        host.Scheduler.Request();
        Assert.Empty(host.Idle);
        Assert.Equal(0, host.Retries);
        host.Scheduler.SetGalleryVisible(false);
        host.Scheduler.Request();
        host.IdleTurn();
        Assert.Equal(2, host.Runs);
    }

    [Fact]
    public void InterruptedByRealEditorNeverRestarts()
    {
        var host = new FakeHost();
        host.Scheduler.Request();
        host.IdleTurn();
        host.Scheduler.EditorOpened();
        host.Scheduler.Interrupted();
        host.Scheduler.Request();
        Assert.Empty(host.Idle);
        Assert.Equal(0, host.Retries);
        Assert.Equal(1, host.Runs);
    }

    [Fact]
    public void ActiveOverlayDefersUntilTheNextIdleAfterItCloses()
    {
        var host = new FakeHost { OverlayActive = true };
        host.Scheduler.Request();
        host.IdleTurn();
        Assert.Equal(0, host.Runs);
        Assert.Equal(1, host.Retries);
        Assert.Empty(host.Idle);

        host.OverlayActive = false;
        host.Scheduler.Request(); // OverlayClosed schedules, never runs inline.
        Assert.Equal(0, host.Runs);
        host.IdleTurn();
        Assert.Equal(1, host.Runs);
        host.Scheduler.Request();
        Assert.Empty(host.Idle);
    }

    [Fact]
    public void AnEditorOpenedDuringTheCapturePermanentlyCancelsPrewarm()
    {
        var host = new FakeHost { OverlayActive = true };
        host.Scheduler.Request();
        host.IdleTurn();
        host.Scheduler.EditorOpened();
        host.OverlayActive = false; // Includes the editor later closing.
        host.Scheduler.Request();
        Assert.Empty(host.Idle);
        Assert.Equal(0, host.Runs);
    }

    [Fact]
    public void QueuedWorkIsCancelledWhenAnEditorOpensBeforeItsIdleTurn()
    {
        var host = new FakeHost();
        host.Scheduler.Request();
        host.Scheduler.EditorOpened();
        host.IdleTurn();
        Assert.Equal(0, host.Runs);
        Assert.Equal(0, host.Retries);
    }

    [Fact]
    public void RecordingStartingAfterQueueingIsRecheckedAtExecution()
    {
        var host = new FakeHost();
        host.Scheduler.Request();
        host.Recording = true;
        host.IdleTurn();
        Assert.Equal(0, host.Runs);
        Assert.Equal(1, host.Retries);
        host.Recording = false;
        host.Scheduler.Request(); // SessionEnded.
        host.IdleTurn();
        Assert.Equal(1, host.Runs);
    }

    [Fact]
    public void DelayedRetryCoversCaptureCompletionWithoutAFlowEndEvent()
    {
        var host = new FakeHost { OtherCaptureBusy = true };
        host.Scheduler.Request();
        host.IdleTurn();
        Assert.Empty(host.Idle); // No immediate busy loop.
        host.Scheduler.Request(); // The delayed idle timer.
        host.IdleTurn();
        Assert.Equal(0, host.Runs);
        Assert.Equal(2, host.Retries);
        host.OtherCaptureBusy = false;
        host.Scheduler.Request();
        host.IdleTurn();
        Assert.Equal(1, host.Runs);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ProbeSwitchOrShutdownStopsAlreadyQueuedWork(bool disabled, bool shutdown)
    {
        var host = new FakeHost();
        host.Scheduler.Request();
        host.Disabled = disabled;
        host.Shutdown = shutdown;
        host.IdleTurn();
        Assert.Equal(0, host.Runs);
        Assert.Equal(0, host.Retries);
        host.Scheduler.Request();
        Assert.Empty(host.Idle);
    }

    [Fact]
    public void DuplicateAndReentrantRequestsStillRunOnlyOnce()
    {
        var host = new FakeHost();
        host.OnRun = host.Scheduler.Request;
        host.Scheduler.Request();
        host.Scheduler.Request();
        Assert.Single(host.Idle);
        host.IdleTurn();
        Assert.Equal(1, host.Runs);
        Assert.Empty(host.Idle);
    }

    [Fact]
    public void FailedPrewarmIsNotRepeated()
    {
        var host = new FakeHost { OnRun = () => throw new InvalidOperationException("prewarm failed") };
        host.Scheduler.Request();
        Assert.Throws<InvalidOperationException>(host.IdleTurn);
        host.Scheduler.Request();
        Assert.Empty(host.Idle);
        Assert.Equal(1, host.Runs);
    }

    [Fact]
    public void VisibleGalleryPausesAlreadyQueuedWorkWithoutPeriodicRetry()
    {
        var host = new FakeHost();
        host.Scheduler.Request();
        host.Scheduler.SetGalleryVisible(true);
        host.IdleTurn();
        for (int i = 0; i < 10; i++) host.Scheduler.Request();
        Assert.Equal(0, host.Runs);
        Assert.Equal(0, host.Retries);
        Assert.Empty(host.Idle);
        host.Scheduler.SetGalleryVisible(false);
        host.Scheduler.Request();
        Assert.Single(host.Idle);
        host.IdleTurn();
        Assert.Equal(1, host.Runs);
    }

    [Fact]
    public void ReopenedGalleryPausesDeferredIdleAgainUntilHidden()
    {
        var host = new FakeHost();
        host.Scheduler.SetGalleryVisible(true);
        host.Scheduler.Request();
        Assert.Empty(host.Idle);
        host.Scheduler.SetGalleryVisible(false);
        host.Scheduler.Request();
        host.Scheduler.SetGalleryVisible(true);
        host.IdleTurn();
        Assert.Equal(0, host.Runs);
        Assert.Equal(0, host.Retries);
        host.Scheduler.SetGalleryVisible(false);
        host.Scheduler.Request();
        host.IdleTurn();
        Assert.Equal(1, host.Runs);
    }

    [Fact]
    public void ImageEditorOpenedDuringGalleryPausePermanentlyCancelsPrewarm()
    {
        var host = new FakeHost();
        host.Scheduler.SetGalleryVisible(true);
        host.Scheduler.Request();
        host.Scheduler.EditorOpened();
        host.Scheduler.SetGalleryVisible(false);
        host.Scheduler.Request();
        Assert.Empty(host.Idle);
        Assert.Equal(0, host.Runs);
        Assert.Equal(0, host.Retries);
    }

    [Fact]
    public void CaptureStillBusyAfterGalleryHidesKeepsExistingDelayedRetry()
    {
        var host = new FakeHost { OtherCaptureBusy = true };
        host.Scheduler.SetGalleryVisible(true);
        host.Scheduler.Request();
        Assert.Empty(host.Idle);
        host.Scheduler.SetGalleryVisible(false);
        host.Scheduler.Request();
        host.IdleTurn();
        Assert.Equal(0, host.Runs);
        Assert.Equal(1, host.Retries);
        host.OtherCaptureBusy = false;
        host.Scheduler.Request();
        host.IdleTurn();
        Assert.Equal(1, host.Runs);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ProbeSwitchOrShutdownIsStillCheckedAfterGalleryHides(bool disabled, bool shutdown)
    {
        var host = new FakeHost();
        host.Scheduler.SetGalleryVisible(true);
        host.Disabled = disabled;
        host.Shutdown = shutdown;
        host.Scheduler.Request();
        host.Scheduler.SetGalleryVisible(false);
        host.Scheduler.Request();
        host.IdleTurn();
        Assert.Equal(0, host.Runs);
        Assert.Equal(0, host.Retries);
        Assert.Empty(host.Idle);
    }

    private sealed class FakeHost
    {
        internal readonly Queue<Action> Idle = new();
        internal bool OverlayActive, Recording, OtherCaptureBusy, Disabled, Shutdown;
        internal int Runs, Retries;
        internal Action? OnRun;
        internal readonly EditorPrewarmScheduler Scheduler;

        internal FakeHost() => Scheduler = new EditorPrewarmScheduler(Idle.Enqueue,
            () => OverlayActive || Recording || OtherCaptureBusy,
            () => Disabled || Shutdown,
            () => Retries++,
            () => { Runs++; OnRun?.Invoke(); });

        internal void IdleTurn() => Idle.Dequeue()();
    }
}
