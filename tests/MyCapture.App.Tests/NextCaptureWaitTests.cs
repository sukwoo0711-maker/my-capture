using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Capture;
using MyCapture.App.Themes;
using MyCapture.Core.Capture;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;
using Xunit;
using Shell = MyCapture.App.Tests.QuickAccessCardFirstTests.Shell;

namespace MyCapture.App.Tests;

/// <summary>
/// A capture command waits only for the capture before it to be saved: a clipboard another app holds does
/// not keep it back, and no command given during the save is lost.
/// </summary>
public sealed class NextCaptureWaitTests : KoreanCaptionTest
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(AfterCaptureAction.QuickAccess, true)]
    [InlineData(AfterCaptureAction.QuickAccess, false)]
    [InlineData(AfterCaptureAction.ClipboardOnly, true)]
    public void TheNextRegionOpensOnceTheLastIsSavedWhileItsCopyStillRuns(AfterCaptureAction mode, bool copySucceeds) => StaTestHost.Run(() =>
    {
        using var shell = new Shell(mode: mode);
        using CaptureOverlayCoordinator coordinator = shell.UseCoordinator(native: false);
        var copy = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.CopyResult = copy.Task;
        using var save = new HeldSave(shell);
        Task first = shell.SelectThroughSelector(native: false);
        try
        {
            Assert.True(coordinator.IsPersistingSelection);
            shell.RequestRegionCapture();
            shell.RunIdleTurns();
            Assert.False(coordinator.IsSelecting);

            save.Release();
            shell.PumpUntil(() => coordinator.IsSelecting, throwOnTimeout: false);
            Assert.True(coordinator.IsSelecting);
            Assert.False(copy.Task.IsCompleted);
            Assert.Single(shell.Queue.Records);
            Assert.True(first.IsCompletedSuccessfully);

            // The clipboard is free again: the earlier capture's result never covers the selector now open.
            copy.SetResult(copySucceeds);
            shell.Wait(shell.CaptureDelivery);
            shell.RunIdleTurns();
            Assert.True(coordinator.IsSelecting);
            Assert.Null(shell.Card);
            Assert.Empty(shell.Notices);
            Assert.Equal(1, shell.CopyCalls);
            Assert.Equal(copySucceeds ? 1 : 0, shell.Settings.StoreRating.SuccessfulCaptureCount);
            Assert.Equal(!copySucceeds, shell.Settings.StoreRating.LastCaptureFailed);
        }
        finally
        {
            copy.TrySetResult(true);
            coordinator.Cancel();
            shell.RunIdleTurns();
        }
    });

    [Theory]
    [InlineData(AfterCaptureAction.ClipboardOnly, true)]
    [InlineData(AfterCaptureAction.ClipboardOnly, false)]
    [InlineData(AfterCaptureAction.QuickAccess, true)]
    [InlineData(AfterCaptureAction.QuickAccess, false)]
    public void ACopyThatOutlivesTheSessionStillReports(AfterCaptureAction mode, bool copySucceeds) => StaTestHost.Run(() =>
    {
        using var shell = new Shell(mode: mode, copyWait: TimeSpan.FromMinutes(1));
        using CaptureOverlayCoordinator coordinator = shell.UseCoordinator(native: false);
        // An earlier success: this capture's own success makes the invitation due.
        shell.StoreRating.RecordCapture(true);
        var copy = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.CopyResult = copy.Task;
        shell.Wait(shell.SelectThroughSelector(native: false));

        // Saved: the session has ended and the library lease with it, while another app still holds the clipboard.
        Assert.False(coordinator.IsActive);
        CaptureRecord saved = Assert.Single(shell.Queue.Records);
        Assert.False(shell.CaptureDelivery.IsCompleted);
        Assert.Null(shell.Card);
        // The receipt that waits for the copy still keeps the capture in the library.
        Assert.True(IsHeld(shell, saved.Id));

        copy.SetResult(copySucceeds);
        shell.Wait(shell.CaptureDelivery);
        shell.RunIdleTurns();
        Assert.Equal(copySucceeds ? 2 : 1, shell.Settings.StoreRating.SuccessfulCaptureCount);
        if (mode == AfterCaptureAction.QuickAccess)
        {
            QuickAccessWindow card = Assert.IsType<QuickAccessWindow>(shell.Card);
            Assert.Equal(copySucceeds ? UiText.Get("QuickAccess.Copied") : QuickAccessWindow.FailureText("Copy"), card.StatusForTest.Text);
            // The card says it, with its retry; no notice says it again.
            Assert.Empty(shell.Notices);
            card.CloseNow();
        }
        else
        {
            Assert.Null(shell.Card);
            // No card ends this flow, so the invitation settles from here.
            Assert.Equal(copySucceeds, shell.StoreRating.IsSettleTimerRunning);
            if (copySucceeds) Assert.Empty(shell.Notices);
            else Assert.Equal(UiText.Get("Capture.CopyFailedLibrary"), Assert.Single(shell.Notices).Message);
        }
        Assert.False(IsHeld(shell, saved.Id));
    });

    private static bool IsHeld(Shell shell, Guid id) => ((Dictionary<Guid, int>)typeof(CaptureQueue)
        .GetField("_evictionLeaseCounts", Flags)!.GetValue(shell.Queue)!).ContainsKey(id);

    [Fact]
    public void TheEditorOpensOnceTheCaptureIsSavedWhileItsCopyStillRuns() => StaTestHost.Run(() =>
    {
        using var shell = new Shell(mode: AfterCaptureAction.Editor);
        using CaptureOverlayCoordinator coordinator = shell.UseCoordinator(native: false);
        CaptureRecord? askedFor = null;
        coordinator.OpenEditorAfterCapture = () => { askedFor = shell.CurrentRecord; return false; };
        var copy = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.CopyResult = copy.Task;
        shell.Wait(shell.SelectThroughSelector(native: false));

        Assert.False(copy.Task.IsCompleted);
        Assert.Same(Assert.Single(shell.Queue.Records), Assert.IsType<CaptureRecord>(askedFor));
        copy.SetResult(true);
        shell.Wait(shell.CaptureDelivery);
        shell.RunIdleTurns();
    });

    [Fact]
    public void ACaptureOverAnEditorHoldsItsSessionForTheSaveOnly() => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        var copy = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.CopyResult = copy.Task;
        shell.Wait(shell.Deliver(shell.Selection, preserveEditor: true));
        CaptureRecord saved = Assert.Single(shell.Queue.Records);
        Assert.False(shell.CaptureDelivery.IsCompleted);
        copy.SetResult(true);
        shell.Wait(shell.CaptureDelivery);
        shell.RunIdleTurns();
        QuickAccessWindow card = Assert.IsType<QuickAccessWindow>(shell.Card);
        Assert.Equal(UiText.Get("QuickAccess.Copied"), card.StatusForTest.Text);
        Assert.Equal(saved.Id, shell.LatestReceipt);
        Assert.Equal(1, shell.Settings.StoreRating.SuccessfulCaptureCount);
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFailureIsShownWhileTheCaptureSessionIsStillOpen(bool saveFails) => StaTestHost.Run(() =>
    {
        using ThemedShellPresenter presenter = PresenterDuringASession();
        using var shell = new Shell(mode: AfterCaptureAction.ClipboardOnly);
        shell.UseReceiptPresenter(presenter);
        shell.CopyResult = Task.FromResult(saveFails);
        if (saveFails) shell.Persistence.BeforeRecordMetadataCommit = _ => throw new IOException("synthetic library save failure");
        shell.Wait(shell.Select());
        shell.RunIdleTurns();
        // Nor does the saved receipt that follows a failed copy take its place.
        Assert.True(presenter.NotificationForTest.Open);
        Assert.Contains(UiText.Get(saveFails ? "Text_4033027EAEDB" : "Text_422F61DDCB7C"),
            SelectorPinDeliveryTests.Texts(presenter.NotificationWindowForTest!));
    });

    [Fact]
    public void ACardThatTakesOverAFailedSaveReplacesItsNotice() => StaTestHost.Run(() =>
    {
        using ThemedShellPresenter presenter = PresenterDuringASession();
        using var shell = new Shell(copyWait: TimeSpan.FromMinutes(1));
        shell.UseReceiptPresenter(presenter);
        shell.Persistence.BeforeRecordMetadataCommit = _ => throw new IOException("synthetic library save failure");
        var copy = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.CopyResult = copy.Task;
        Task delivery = shell.SelectSeparate();
        // The card waits for the copy, so the notice answers first.
        shell.PumpUntil(() => presenter.NotificationForTest.Open);
        Assert.Null(shell.Card);

        copy.SetResult(true);
        shell.Wait(delivery);
        shell.RunIdleTurns();
        Assert.True(Assert.IsType<QuickAccessWindow>(shell.Card).HasCaptureFailed);
        Assert.False(presenter.NotificationForTest.Open);
    });

    // Other notifications wait while a capture session is open: App passes the coordinator's IsActive.
    private static ThemedShellPresenter PresenterDuringASession()
    {
        var bounds = new RectD(-12000, -12000, 1600, 1000);
        var screen = new MonitorInfo("TEST", bounds, bounds, 96, false);
        return new(() => true) { NotificationMonitor = () => screen, MonitorOfWindow = _ => screen };
    }

    /// <summary>Holds the first disk step of the save, which runs on its own thread, until released.</summary>
    private sealed class HeldSave : IDisposable
    {
        private readonly ManualResetEventSlim _gate = new();

        internal HeldSave(Shell shell) => shell.Persistence.OriginalStageCompleted = (_, stage, _) =>
        {
            if (stage == "directory") _gate.Wait(TimeSpan.FromSeconds(20));
        };

        internal void Release() => _gate.Set();
        public void Dispose() => _gate.Set();
    }
}
