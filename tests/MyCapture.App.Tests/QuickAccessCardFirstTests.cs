using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Capture;
using MyCapture.App.Diagnostics;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.App.Pinning;
using MyCapture.App.Store;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;
using MyCapture.Platform.Shell;
using MyCapture.Tests;
using Xunit;
using Xunit.Abstractions;

namespace MyCapture.App.Tests;

/// <summary>
/// Card first: the quick access card shows on the turn after the automatic copy reports, or once the
/// copy has outlasted its wait, before the capture is saved. Its actions wait for the saved capture,
/// its status for a copy still running, and a failed save or copy is reported on the card instead of
/// a second notification.
/// </summary>
/// <remarks>
/// The shell lets the copy outlast the wait at once (zero) unless a test asks for one, so the card
/// still shows while a held copy runs; <see cref="TheCardWaitsForTheCopySoAPasteRightAfterItPastesThisCapture"/>
/// holds the copy within the wait.
/// </remarks>
public sealed class QuickAccessCardFirstTests(ITestOutputHelper output) : KoreanCaptionTest
{
    // ---- The card on its own -------------------------------------------------------------------

    [Fact]
    public void APendingCardDisablesEveryActionThatNeedsTheSavedCaptureUntilItIsBound() => RunCard(router =>
    {
        int edits = 0, pins = 0, saves = 0, copies = 0, library = 0, texts = 0;
        QuickAccessWindow card = Pending(router, copied: true);
        try
        {
            card.Show();
            Assert.True(card.IsPending);
            Assert.All(card.CaptureActionControlsForTest, button => Assert.False(button.IsEnabled));
            Assert.False(card.LibraryMenuItemForTest.IsEnabled);
            Assert.Equal((UiText.Get("QuickAccess.Saving"), FeedbackKind.Progress, true, false), card.StatusForTest);

            // Neither their keys nor a click do anything yet: Edit and Library do not close the card.
            foreach (string action in QuickAccessWindow.MenuActionOrder) card.ShortcutActions[action]();
            card.LibraryMenuItemForTest.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Pump();
            Assert.True(card.IsVisible);
            Assert.Contains("busy=False", card.TimeoutStateForTest, StringComparison.Ordinal);
            Assert.Equal(UiText.Get("QuickAccess.Saving"), card.StatusForTest.Text);

            card.BindCapture(new QuickAccessCardActions(
                () => { copies++; return Task.FromResult(true); }, () => edits++,
                () => { pins++; return Task.CompletedTask; }, () => { saves++; return Task.FromResult(true); },
                () => library++, () => Task.FromResult("unused.png"),
                () => { texts++; return Task.FromResult(new TextCaptureOutcome(TextCaptureStatus.Copied, null, 3)); },
                Delete: () => Task.FromResult(CaptureDeletionResult.InUse)));
            Assert.False(card.IsPending);
            Assert.All(card.CaptureActionControlsForTest, button => Assert.True(button.IsEnabled));
            Assert.True(card.LibraryMenuItemForTest.IsEnabled);
            foreach (string action in new[] { "Copy", "Pin", "Save", "CopyText" }) card.ShortcutActions[action]();
            Pump();
            Assert.Equal((1, 1, 1, 1), (copies, pins, saves, texts));
            card.ShortcutActions["Edit"]();
            Assert.Equal(1, edits);
            Assert.False(card.IsVisible);
        }
        finally { card.Close(); }
    });

    [Fact]
    public void ACopyStillRunningSaysCopyingWithoutAnnouncingItAndThenAnnouncesOnlyItsResult() => RunCard(router =>
    {
        QuickAccessWindow card = Pending(router, copied: null);
        try
        {
            card.Show();
            Assert.Equal(("복사 중…", FeedbackKind.Progress, true, false), card.StatusForTest);
            Assert.Null(card.LastAnnouncementForTest);
            Assert.Contains("pending=True", card.TimeoutStateForTest, StringComparison.Ordinal);

            card.ReportInitialCopy(true);
            Assert.Equal(("저장 중…", FeedbackKind.Progress, true, false), card.StatusForTest);
            Assert.Equal("복사됨", card.LastAnnouncementForTest);
            // The copy reports once.
            card.ReportInitialCopy(false);
            Assert.Equal(("저장 중…", FeedbackKind.Progress, true, false), card.StatusForTest);
        }
        finally { card.Close(); }
    });

    [Fact]
    public void ACopyFailureHoldsTheCardAndIsRetriedOnceTheCaptureIsSaved() => RunCard(router =>
    {
        int copies = 0, closed = 0;
        QuickAccessWindow card = Pending(router, copied: null);
        card.Closed += (_, _) => closed++;
        try
        {
            card.Show();
            card.ReportInitialCopy(false);
            Assert.Equal((QuickAccessWindow.FailureText("Copy"), FeedbackKind.ActionRequired, true, false), card.StatusForTest);
            Assert.Equal(QuickAccessWindow.FailureText("Copy"), card.LastAnnouncementForTest);
            Assert.False(CopyButton(card).IsEnabled);
            card.Advance(TimeSpan.FromHours(1), interacting: false);
            Assert.Equal(0, closed);

            card.BindCapture(Actions(copy: () => { copies++; return Task.FromResult(true); }));
            Assert.True(CopyButton(card).IsEnabled);
            card.ShortcutActions["Copy"]();
            Pump();
            Assert.Equal(1, copies);
            Assert.Equal((UiText.Get("QuickAccess.Copied"), FeedbackKind.Confirmation, true, false), card.StatusForTest);
            Assert.Contains("held=False", card.TimeoutStateForTest, StringComparison.Ordinal);
        }
        finally { if (closed == 0) card.Close(); }
    });

    [Fact]
    public void AFailedCopyKnownWhenTheCardShowsIsItsFirstLine() => RunCard(router =>
    {
        QuickAccessWindow card = Pending(router, copied: false);
        try
        {
            card.Show();
            Assert.Equal((QuickAccessWindow.FailureText("Copy"), FeedbackKind.ActionRequired, true, false), card.StatusForTest);
            Assert.Contains("held=True", card.TimeoutStateForTest, StringComparison.Ordinal);
            Assert.Contains("pending=True", card.TimeoutStateForTest, StringComparison.Ordinal);
        }
        finally { card.Close(); }
    });

    [Fact]
    public void ASaveFailureHoldsTheCardWithItsReasonAndItsActionsStayUnavailable() => RunCard(router =>
    {
        const string title = "캡처를 저장할 수 없습니다";
        const string detail = "라이브러리에 저장하지 못했습니다. 디스크 공간이 부족합니다.";
        int closed = 0;
        string tip = UiText.Get("Onboard_FirstCaptureTip");
        QuickAccessWindow card = QuickAccessWindow.ForPendingCapture(Image(), copiedToClipboard: null,
            targetMonitor: Offscreen(), firstCaptureTip: tip, keyboardRouter: router);
        card.Closed += (_, _) => closed++;
        try
        {
            card.Show();
            Assert.Equal(Visibility.Visible, TipText(card, tip).Visibility);
            card.ShowCaptureFailure(title, detail);

            Assert.True(card.HasCaptureFailed);
            Assert.False(card.IsPending);
            Assert.Equal((title, FeedbackKind.ActionRequired, true, false), card.StatusForTest);
            Assert.Equal((detail, true), card.DetailForTest);
            Assert.Equal(title + " " + detail, card.LastAnnouncementForTest);
            // The tip names P, which the card no longer offers.
            Assert.Equal(Visibility.Collapsed, TipText(card, tip).Visibility);
            Assert.All(card.CaptureActionControlsForTest, button => Assert.False(button.IsEnabled));
            card.Advance(TimeSpan.FromHours(1), interacting: false);
            Assert.Equal(0, closed);

            // The copy finishing afterwards is announced without replacing the reason.
            card.ReportInitialCopy(true);
            Assert.Equal((title, FeedbackKind.ActionRequired, true, false), card.StatusForTest);
            Assert.Equal("복사됨", card.LastAnnouncementForTest);
            // A capture that was not saved never gets actions.
            card.BindCapture(Actions());
            Assert.All(card.CaptureActionControlsForTest, button => Assert.False(button.IsEnabled));
            Assert.True(card.HasCaptureFailed);

            card.ShortcutActions["Close"]();
            Assert.Equal(1, closed);
        }
        finally { if (closed == 0) card.Close(); }
    });

    [Theory]
    [InlineData("ko-KR", "Alt+Q:\u00A0키보드\u00A0조작", "카드\u00A0클릭:\u00A0키보드\u00A0조작")]
    [InlineData("en-US", "Alt+Q:\u00A0use\u00A0the\u00A0keys", "Click\u00A0the\u00A0card:\u00A0use\u00A0the\u00A0keys")]
    public void TheFirstUseLineNamesTheCatalogueKeyOnceItIsRegisteredForTheCard(string language, string registered,
        string unregistered) => RunCard(router =>
    {
        using var culture = UiText.UseLanguage(language);
        string tip = UiText.Get("Onboard_FirstCaptureTip");
        Assert.Equal("Alt+Q", ShortcutCatalog.Get(ShortcutScope.QuickAccess, "Activate").Hint);
        Assert.Equal(tip + " · " + registered, QuickAccessWindow.FirstUseLine(tip, true));
        Assert.Equal(tip + " · " + unregistered, QuickAccessWindow.FirstUseLine(tip, false));

        QuickAccessWindow card = QuickAccessWindow.ForPendingCapture(Image(), copiedToClipboard: true,
            targetMonitor: Offscreen(), firstCaptureTip: tip, keyboardRouter: router);
        try
        {
            // Without a window the card cannot hold Alt+Q yet, and the line says to click it first. Its
            // visual tree does not exist yet either, so the line is found in the logical tree.
            TextBlock line = Logical(card).OfType<TextBlock>()
                .First(text => KoreanWordWrap.Strip(text.Text) == QuickAccessWindow.FirstUseLine(tip, false));
            Assert.Equal(UiText.Get("Onboard_QuickCardTipNoHotkey"), card.ToolTip);
            card.Show();
            Assert.True(router.IsRegisteredFor(card));
            Assert.Equal(QuickAccessWindow.FirstUseLine(tip, true), KoreanWordWrap.Strip(line.Text));
            Assert.Equal(KoreanWordWrap.Strip(line.Text), System.Windows.Automation.AutomationProperties.GetName(line));
            Assert.Equal(UiText.Get("Onboard_QuickCardTip"), card.ToolTip);
            Assert.Same(line, TipText(card, tip));
        }
        finally { card.Close(); }

        static IEnumerable<object> Logical(object node)
        {
            yield return node;
            if (node is not DependencyObject parent) yield break;
            foreach (object child in LogicalTreeHelper.GetChildren(parent))
                foreach (object item in Logical(child)) yield return item;
        }
    });

    [Fact]
    public void TheCountdownStartsWhenTheCardShowsButCannotCloseItBeforeTheCaptureIsSaved() => RunCard(router =>
    {
        int closed = 0;
        QuickAccessWindow card = Pending(router, copied: true);
        card.Closed += (_, _) => closed++;
        try
        {
            card.Show();
            card.Advance(TimeSpan.FromSeconds(2), interacting: false);
            Assert.Equal(QuickAccessWindow.Lifetime - TimeSpan.FromSeconds(2), card.RemainingForTest);
            card.Advance(TimeSpan.FromSeconds(30), interacting: false);
            Assert.Equal(0, closed);
            Assert.Equal(TimeSpan.Zero, card.RemainingForTest);

            // Once saved, the actions get at least the hold after a result.
            card.BindCapture(Actions());
            Assert.Equal(FeedbackTiming.HoldAfterResult, card.RemainingForTest);
            card.Advance(FeedbackTiming.HoldAfterResult - TimeSpan.FromMilliseconds(100), interacting: false);
            Assert.Equal(0, closed);
            card.Advance(TimeSpan.FromMilliseconds(200), interacting: false);
            Assert.Equal(1, closed);
        }
        finally { if (closed == 0) card.Close(); }
    });

    [Fact]
    public void ACaptureSavedEarlyKeepsTheRestOfTheCountdown() => RunCard(router =>
    {
        QuickAccessWindow card = Pending(router, copied: true);
        try
        {
            card.Show();
            card.Advance(TimeSpan.FromMilliseconds(500), interacting: false);
            card.BindCapture(Actions());
            Assert.Equal(QuickAccessWindow.Lifetime - TimeSpan.FromMilliseconds(500), card.RemainingForTest);
        }
        finally { card.Close(); }
    });

    [Fact]
    public void ACopyStillRunningAfterTheSaveAlsoKeepsTheCard() => RunCard(router =>
    {
        int closed = 0;
        QuickAccessWindow card = Pending(router, copied: null);
        card.Closed += (_, _) => closed++;
        try
        {
            card.Show();
            card.BindCapture(Actions());
            card.Advance(TimeSpan.FromSeconds(30), interacting: false);
            Assert.Equal(0, closed);
            card.ReportInitialCopy(true);
            Assert.Equal(FeedbackTiming.HoldAfterResult, card.RemainingForTest);
            card.Advance(FeedbackTiming.HoldAfterResult, interacting: false);
            Assert.Equal(1, closed);
        }
        finally { if (closed == 0) card.Close(); }
    });

    // ---- The App's capture flow ------------------------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheCardShowsRightAfterTheSelectorAndBindsTheCaptureOnceSaved(bool native) => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        shell.RecordCaptureFailures();
        try
        {
        var copy = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.CopyResult = copy.Task;
        Task handler = shell.SelectThroughSelector(native);
        shell.RunSendTurn();

        // On screen before anything is saved or copied, with the captured image and the tip.
        QuickAccessWindow card = Assert.IsType<QuickAccessWindow>(shell.Card);
        Assert.True(card.IsOpen);
        Assert.True(card.IsPending);
        Assert.Null(shell.CurrentRecord);
        Assert.Null(shell.LatestReceipt);
        Assert.Same(shell.Selection.SelectedBitmap, card.PreviewForTest.Source);
        Assert.Equal(("복사 중…", FeedbackKind.Progress, true, false), card.StatusForTest);
        Assert.All(card.CaptureActionControlsForTest, button => Assert.False(button.IsEnabled));
        Assert.False(card.LibraryMenuItemForTest.IsEnabled);
        Assert.Equal(Visibility.Visible, TipText(card, UiText.Get("Onboard_FirstCaptureTip")).Visibility);
        Assert.False(shell.Settings.General.FirstCaptureTipShown);
        Assert.Equal(0, shell.Settings.StoreRating.SuccessfulCaptureCount);

        // Saved: the record, the latest receipt and the actions are bound; the copy still runs.
        shell.PumpUntil(() => !card.IsPending);
        CaptureRecord saved = Assert.IsType<CaptureRecord>(shell.CurrentRecord);
        Assert.Equal(saved.Id, shell.LatestReceipt);
        Assert.All(card.CaptureActionControlsForTest, button => Assert.True(button.IsEnabled));
        Assert.True(card.LibraryMenuItemForTest.IsEnabled);
        Assert.Equal("복사 중…", card.StatusForTest.Text);
        Assert.True(shell.Settings.General.FirstCaptureTipShown);
        Assert.Equal(0, shell.Settings.StoreRating.SuccessfulCaptureCount);
        // The capture session ends with the save; only the copy's report is still to come.
        shell.Wait(handler);
        Assert.False(shell.CaptureDelivery.IsCompleted);

        copy.SetResult(true);
        shell.Wait(shell.CaptureDelivery);
        Assert.Equal(("복사됨", FeedbackKind.Confirmation, true, false), card.StatusForTest);
        Assert.Equal("복사됨", card.LastAnnouncementForTest);
        Assert.Equal(1, shell.Settings.StoreRating.SuccessfulCaptureCount);
        Assert.False(shell.Settings.StoreRating.LastCaptureFailed);
        Assert.Equal(1, shell.CopyCalls);
        Assert.Single(shell.Queue.Records);
        Assert.Empty(shell.Notices);
        // No second card follows once saved and copied.
        shell.RunIdleTurns();
        Assert.Same(card, shell.Card);
        output.WriteLine($"Body assertions completed before fixture cleanup: {nameof(TheCardShowsRightAfterTheSelectorAndBindsTheCaptureOnceSaved)} native={native}");
        }
        catch (Exception error)
        {
            output.WriteLine($"Body failure before fixture cleanup: {nameof(TheCardShowsRightAfterTheSelectorAndBindsTheCaptureOnceSaved)} native={native}\n{error}");
            output.WriteLine(shell.CaptureFailureDetails());
            throw;
        }
    });

    [Fact]
    public void TheCardWaitsForTheCopySoAPasteRightAfterItPastesThisCapture() => StaTestHost.Run(() =>
    {
        using var shell = new Shell(copyWait: TimeSpan.FromMinutes(1));
        var copy = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.CopyResult = copy.Task;
        Task handler = shell.Select();
        shell.RunSendTurn();

        // While the clipboard still holds what was there before, no card says the capture is copied,
        // even once the capture is saved.
        Assert.Null(shell.Card);
        shell.PumpUntil(() => shell.CurrentRecord is not null);
        shell.RunIdleTurns();
        Assert.Null(shell.Card);
        Assert.Equal(1, shell.CopyCalls);

        copy.SetResult(true);
        shell.Wait(handler);
        shell.RunIdleTurns();
        QuickAccessWindow card = Assert.IsType<QuickAccessWindow>(shell.Card);
        Assert.True(card.IsOpen);
        Assert.False(card.IsPending);
        Assert.Equal((UiText.Get("QuickAccess.Copied"), FeedbackKind.Confirmation, true, false), card.StatusForTest);
        Assert.Equal(shell.CurrentRecord!.Id, shell.LatestReceipt);
        Assert.Empty(shell.Notices);
        shell.RunIdleTurns();
        Assert.Same(card, shell.Card);
    });

    [Fact]
    public void TheCardsWaitForTheCopyEndsBeforeTheLiftedCaptureFadesAway() =>
        Assert.True(App.QuickAccessFirstCopyWait < CaptureFlight.LandingTimeout);

    [Fact]
    public void ACopyFinishedBeforeTheCardShowsStartsItAtCopied() => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        Task handler = shell.Select();
        shell.RunSendTurn();
        QuickAccessWindow card = Assert.IsType<QuickAccessWindow>(shell.Card);
        Assert.Equal((UiText.Get("QuickAccess.Saving"), FeedbackKind.Progress, true, false), card.StatusForTest);
        shell.Wait(handler);
        Assert.False(card.IsPending);
        Assert.Equal(UiText.Get("QuickAccess.Copied"), card.StatusForTest.Text);
    });

    [Fact]
    public void TheCardHoldsTheSavedCaptureInTheLibraryUntilItCloses() => StaTestHost.Run(() =>
    {
        using var shell = new Shell(new QueueSettings { MaxItems = 1 });
        // This test controls the close boundary. Slow disk I/O can outlast the card's countdown.
        shell.CardFirstShown = shown => shown.IsKept = true;
        shell.Wait(shell.Select());
        CaptureRecord saved = Assert.IsType<CaptureRecord>(shell.CurrentRecord);
        QuickAccessWindow card = Assert.IsType<QuickAccessWindow>(shell.Card);
        Assert.False(card.IsPending);
        Assert.True(card.IsKept);
        var evicted = new List<Guid>();
        shell.Queue.Evicted += (_, e) => evicted.Add(e.Record.Id);
        // As the capture session's end does.
        shell.ReleaseEditSession();

        shell.Wait(shell.Persistence.PersistOriginalAsync(shell.Frame.Bitmap, 1, "next capture", string.Empty));
        Assert.True(card.IsOpen);
        Assert.DoesNotContain(saved.Id, evicted);
        card.IsKept = false;
        card.Close();
        Assert.False(card.IsOpen);
        shell.Wait(shell.Persistence.PersistOriginalAsync(shell.Frame.Bitmap, 1, "later capture", string.Empty));
        Assert.Contains(saved.Id, evicted);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ClosingTheCardReleasesItsCaptureStateWhileSavingCopyingAndAfterCompletion(bool savedBeforeClose, bool copiedBeforeClose) => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        var copy = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.CopyResult = copy.Task;
        Task handler = shell.Select();
        shell.RunSendTurn();
        QuickAccessWindow card = Assert.IsType<QuickAccessWindow>(shell.Card);
        object first = shell.CardFirstState!;
        Assert.NotNull(first);
        Assert.Null(shell.Flight);
        if (savedBeforeClose) shell.PumpUntil(() => !card.IsPending);
        else Assert.True(card.IsPending);
        if (copiedBeforeClose)
        {
            copy.SetResult(true);
            shell.Wait(handler);
        }

        card.CloseNow();

        Assert.Null(shell.Card);
        Assert.Null(shell.CardFirstState);
        Assert.Null(first.GetType().GetProperty("Card", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(first));
        // Any unfinished save and copy finish without restoring the dismissed card or its root.
        if (!copiedBeforeClose) copy.SetResult(true);
        shell.Wait(handler);
        shell.RunIdleTurns();
        Assert.Null(shell.Card);
        Assert.Null(shell.CardFirstState);
        Assert.Single(shell.Queue.Records);
        Assert.Equal(1, shell.Settings.StoreRating.SuccessfulCaptureCount);
        Assert.Empty(shell.Notices);
    });

    [Fact]
    public void ClosingThePreviousCardPreservesItsReplacementCaptureState() => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        shell.Wait(shell.Select());
        QuickAccessWindow previous = Assert.IsType<QuickAccessWindow>(shell.Card);
        object first = shell.CardFirstState!;
        Assert.NotNull(first);

        Task handler = shell.Select();
        shell.RunSendTurn();

        QuickAccessWindow replacement = Assert.IsType<QuickAccessWindow>(shell.Card);
        Assert.NotSame(previous, replacement);
        Assert.False(previous.IsOpen);
        Assert.NotNull(shell.CardFirstState);
        Assert.NotSame(first, shell.CardFirstState);
        Assert.Null(first.GetType().GetProperty("Card", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(first));
        shell.Wait(handler);
        Assert.Same(replacement, shell.Card);
        Assert.False(replacement.IsPending);
        Assert.Equal(Assert.IsType<CaptureRecord>(shell.CurrentRecord).Id, shell.LatestReceipt);
    });

    [Fact]
    public void ASaveFailureTurnsTheCardIntoTheFailureWithoutASecondNotification() => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        var failure = new IOException("synthetic library save failure");
        shell.Persistence.BeforeRecordMetadataCommit = _ => throw failure;
        Task handler = shell.Select();
        shell.RunSendTurn();
        QuickAccessWindow card = Assert.IsType<QuickAccessWindow>(shell.Card);
        Assert.True(card.IsPending);
        shell.Wait(handler);

        Assert.True(card.IsOpen);
        Assert.True(card.HasCaptureFailed);
        Assert.Equal((UiText.Get("Text_4033027EAEDB"), FeedbackKind.ActionRequired, true, false), card.StatusForTest);
        // The recovery editor opens with the capture, so the card points to its Save.
        Assert.Equal((App.LibrarySaveFailureMessage(opensRecoveryEditor: true, failure), true), card.DetailForTest);
        Assert.All(card.CaptureActionControlsForTest, button => Assert.False(button.IsEnabled));
        Assert.Empty(shell.Notices);
        // The capture is kept for the recovery editor, as before; nothing counts as a success.
        Assert.Null(shell.CurrentRecord);
        Assert.NotNull(shell.PendingRecord);
        Assert.Null(shell.LatestReceipt);
        Assert.False(shell.Settings.General.FirstCaptureTipShown);
        Assert.Equal(0, shell.Settings.StoreRating.SuccessfulCaptureCount);
        Assert.True(shell.Settings.StoreRating.LastCaptureFailed);
        shell.RunIdleTurns();
        Assert.Same(card, shell.Card);
    });

    [Fact]
    public void ASaveFailureBeforeTheCardsTurnShowsTheNotificationAndNoCard() => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        // The library is unavailable: the save fails before the handler first yields.
        shell.SetPersistence(null);
        Task handler = shell.Select();
        shell.RunSendTurn();
        shell.Wait(handler);
        shell.RunIdleTurns();

        Assert.Null(shell.Card);
        (string title, string message) = Assert.Single(shell.Notices);
        Assert.Equal(UiText.Get("Text_4033027EAEDB"), title);
        Assert.StartsWith(UiText.Format("Capture.LibrarySaveFailed", string.Empty).Trim(), message, StringComparison.Ordinal);
    });

    [Fact]
    public void ASaveFailureAfterTheUserClosedTheCardIsStillReported() => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        shell.Persistence.BeforeRecordMetadataCommit = _ => throw new IOException("synthetic library save failure");
        Task handler = shell.Select();
        shell.RunSendTurn();
        Assert.IsType<QuickAccessWindow>(shell.Card).ShortcutActions["Close"]();
        shell.Wait(handler);

        Assert.Null(shell.Card);
        Assert.Equal(UiText.Get("Text_4033027EAEDB"), Assert.Single(shell.Notices).Title);
    });

    [Fact]
    public void ACopyFailureIsTheCardsOwnFailureToRetryWithoutTheTrayNotice() => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        var copy = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        shell.CopyResult = copy.Task;
        Task handler = shell.Select();
        shell.RunSendTurn();
        QuickAccessWindow card = Assert.IsType<QuickAccessWindow>(shell.Card);
        shell.PumpUntil(() => !card.IsPending);
        copy.SetResult(false);
        shell.Wait(handler);

        Assert.Equal((QuickAccessWindow.FailureText("Copy"), FeedbackKind.ActionRequired, true, false), card.StatusForTest);
        // C retries it on the saved capture.
        Assert.True(CopyButton(card).IsEnabled);
        Assert.Empty(shell.Notices);
        Assert.Equal(0, shell.Settings.StoreRating.SuccessfulCaptureCount);
        Assert.True(shell.Settings.StoreRating.LastCaptureFailed);
    });

    [Fact]
    public void ACopyFailureKnownWhenTheCardShowsIsOnTheCardOnly() => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        shell.CopyResult = Task.FromResult(false);
        Task handler = shell.Select();
        shell.RunSendTurn();
        QuickAccessWindow card = Assert.IsType<QuickAccessWindow>(shell.Card);
        Assert.Equal(QuickAccessWindow.FailureText("Copy"), card.StatusForTest.Text);
        shell.Wait(handler);

        Assert.False(card.IsPending);
        Assert.Equal((QuickAccessWindow.FailureText("Copy"), FeedbackKind.ActionRequired, true, false), card.StatusForTest);
        Assert.Empty(shell.Notices);
    });

    [Fact]
    public void ACopyFailureTheCardCannotRetryKeepsTodaysNotification() => StaTestHost.Run(() =>
    {
        // Saved, but the card was closed before the copy failed.
        using (var shell = new Shell())
        {
            var copy = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            shell.CopyResult = copy.Task;
            Task handler = shell.Select();
            shell.RunSendTurn();
            QuickAccessWindow card = Assert.IsType<QuickAccessWindow>(shell.Card);
            shell.PumpUntil(() => !card.IsPending);
            card.ShortcutActions["Close"]();
            copy.SetResult(false);
            shell.Wait(handler);
            Assert.Equal((UiText.Get("Text_422F61DDCB7C"), UiText.Get("Capture.CopyFailedLibrary")), Assert.Single(shell.Notices));
        }

        // Neither saved nor copied: the card shows the save failure, the notification the copy's retry in the editor.
        using (var shell = new Shell())
        {
            shell.CopyResult = Task.FromResult(false);
            shell.Persistence.BeforeRecordMetadataCommit = _ => throw new IOException("synthetic library save failure");
            Task handler = shell.Select();
            shell.RunSendTurn();
            QuickAccessWindow card = Assert.IsType<QuickAccessWindow>(shell.Card);
            shell.Wait(handler);
            Assert.True(card.HasCaptureFailed);
            Assert.Equal(UiText.Get("Text_4033027EAEDB"), card.StatusForTest.Text);
            Assert.Equal((UiText.Get("Text_422F61DDCB7C"), UiText.Get("Text_4048C8E18C61")), Assert.Single(shell.Notices));
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedRegionRequestsKeepThePendingCardThenOpenOneSelector(bool native) => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        using CaptureOverlayCoordinator coordinator = shell.UseCoordinator(native);
        QuickAccessWindow? atCommand = null;
        bool refusedWithItsCard = false, flightReleased = false;
        shell.Persistence.BeforeRecordMetadataCommit = _ =>
        {
            // Mid-save, the card already in front: the region capture command arrives.
            atCommand = shell.Card;
            CaptureFlight? flight = shell.Flight;
            shell.RequestRegionCapture();
            flightReleased = shell.Flight is null && (flight is null || flight.IsDone);
            shell.RequestRegionCapture();
            refusedWithItsCard = atCommand is { IsOpen: true, IsPending: true } && ReferenceEquals(shell.Card, atCommand)
                && !coordinator.IsSelecting;
        };
        Task handler = shell.SelectThroughSelector(native);
        Assert.True(coordinator.LastPreparationForTest.IsCompletedSuccessfully);
        shell.Wait(handler);

        Assert.True(refusedWithItsCard);
        Assert.True(flightReleased);
        Assert.NotNull(atCommand);
        shell.PumpUntil(() => coordinator.IsSelecting);
        shell.Wait(coordinator.LastPreparationForTest);
        Assert.Single(shell.Queue.Records);
        Assert.False(atCommand.IsVisible);
        Assert.Null(shell.Card);
        Assert.Null(shell.LatestReceipt);
        coordinator.Cancel();
        shell.RunIdleTurns();
        Assert.False(coordinator.IsActive);
        output.WriteLine($"Body assertions completed before fixture cleanup: {nameof(RepeatedRegionRequestsKeepThePendingCardThenOpenOneSelector)} native={native}");
    });

    [Fact]
    public void ACardClosedForANewCaptureBeforeTheSaveFinishesNeverComesBack() => StaTestHost.Run(() =>
    {
        using var shell = new Shell(new QueueSettings { MaxItems = 1 });
        QuickAccessWindow? first = null;
        bool closedAtOnce = false;
        shell.Persistence.BeforeRecordMetadataCommit = _ =>
        {
            if (first is not null) return;
            first = shell.Card;
            // Nothing refuses it here (no capture session holds the command), so the card goes at once.
            shell.Dismiss();
            closedAtOnce = first is { IsVisible: false } && shell.Card is null;
        };
        shell.Wait(shell.Select());

        Assert.True(closedAtOnce);
        CaptureRecord saved = Assert.IsType<CaptureRecord>(shell.CurrentRecord);
        Assert.Single(shell.Queue.Records);
        Assert.Null(shell.Card);
        Assert.Null(shell.LatestReceipt);
        shell.RunIdleTurns();
        Assert.Null(shell.Card);
        Assert.Empty(shell.Notices);
        // Saved and copied: it still counts.
        Assert.Equal(1, shell.Settings.StoreRating.SuccessfulCaptureCount);

        // No receipt holds it: once the session ends, the next capture's card replaces it in the library.
        shell.ReleaseEditSession();
        var evicted = new List<Guid>();
        shell.Queue.Evicted += (_, e) => evicted.Add(e.Record.Id);
        shell.Wait(shell.Select());
        QuickAccessWindow second = Assert.IsType<QuickAccessWindow>(shell.Card);
        Assert.NotSame(first, second);
        Assert.False(second.IsPending);
        Assert.Equal(Assert.IsType<CaptureRecord>(shell.CurrentRecord).Id, shell.LatestReceipt);
        Assert.Contains(saved.Id, evicted);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APracticeCaptureIsSavedAndCopiedButNotCountedTowardTheStoreRating(bool native) => StaTestHost.Run(() =>
    {
        using var shell = new Shell(mode: AfterCaptureAction.ClipboardOnly);
        shell.RecordCaptureFailures();
        try
        {
        shell.Wait(shell.SelectThroughSelector(native, shell.PracticeSelection().PracticeTarget));
        shell.RunIdleTurns();
        Assert.IsType<CaptureRecord>(shell.CurrentRecord);
        Assert.Equal(1, shell.CopyCalls);
        Assert.Equal(0, shell.Settings.StoreRating.SuccessfulCaptureCount);
        Assert.False(shell.Settings.StoreRating.LastCaptureFailed);

        // A capture outside the practice window counts as before.
        shell.ReleaseEditSession();
        shell.Wait(shell.SelectThroughSelector(native));
        shell.RunIdleTurns();
        Assert.Equal(2, shell.CopyCalls);
        Assert.Equal(1, shell.Settings.StoreRating.SuccessfulCaptureCount);
        output.WriteLine($"Body assertions completed before fixture cleanup: {nameof(APracticeCaptureIsSavedAndCopiedButNotCountedTowardTheStoreRating)} native={native}");
        }
        catch (Exception error)
        {
            output.WriteLine($"Body failure before fixture cleanup: {nameof(APracticeCaptureIsSavedAndCopiedButNotCountedTowardTheStoreRating)} native={native}\n{error}");
            output.WriteLine(shell.CaptureFailureDetails());
            throw;
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APracticeCaptureThatFailsStillHoldsBackTheStoreRating(bool native) => StaTestHost.Run(() =>
    {
        using var shell = new Shell(mode: AfterCaptureAction.ClipboardOnly);
        shell.Persistence.BeforeRecordMetadataCommit = _ => throw new IOException("synthetic library save failure");
        shell.Wait(shell.SelectThroughSelector(native, shell.PracticeSelection().PracticeTarget));
        shell.RunIdleTurns();
        Assert.Null(shell.CurrentRecord);
        Assert.Equal(0, shell.Settings.StoreRating.SuccessfulCaptureCount);
        Assert.True(shell.Settings.StoreRating.LastCaptureFailed);
        output.WriteLine($"Body assertions completed before fixture cleanup: {nameof(APracticeCaptureThatFailsStillHoldsBackTheStoreRating)} native={native}");
    });

    [Theory]
    [InlineData(AfterCaptureAction.Editor)]
    [InlineData(AfterCaptureAction.ClipboardOnly)]
    public void OtherAfterCaptureModesShowNoCard(AfterCaptureAction mode) => StaTestHost.Run(() =>
    {
        using var shell = new Shell(mode: mode);
        Task handler = shell.Select();
        shell.RunSendTurn();
        Assert.Null(shell.Card);
        shell.Wait(handler);
        shell.RunIdleTurns();
        Assert.Null(shell.Card);
        Assert.Equal(1, shell.CopyCalls);
        Assert.Equal(1, shell.Settings.StoreRating.SuccessfulCaptureCount);
    });

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void TextCaptureAndTheTestSwitchShowTheCardOnlyOnceSavedAndCopied(bool textCapture, bool afterSave) => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        shell.ShowsCardAfterSave = afterSave;
        Task handler = shell.Select(textCapture);
        shell.RunSendTurn();
        Assert.Null(shell.Card);
        shell.Wait(handler);
        Assert.Null(shell.Card);
        shell.RunIdleTurns();

        QuickAccessWindow card = Assert.IsType<QuickAccessWindow>(shell.Card);
        Assert.False(card.IsPending);
        Assert.All(card.CaptureActionControlsForTest, button => Assert.True(button.IsEnabled));
        Assert.Equal(UiText.Get("QuickAccess.Copied"), card.StatusForTest.Text);
        Assert.Equal(Assert.IsType<CaptureRecord>(shell.CurrentRecord).Id, shell.LatestReceipt);
        Assert.True(shell.Settings.General.FirstCaptureTipShown);
    });

    [Fact]
    public void TheLiftedCaptureFliesIntoTheCardShownFirst() => StaTestHost.Run(() =>
    {
        Action<string>? previousMark = ReceiptTimeline.Mark;
        var marks = new List<string>();
        ReceiptTimeline.Mark = mark => { marks.Add(mark); previousMark?.Invoke(mark); };
        try
        {
            using var shell = new Shell(motion: true);
            Task handler = shell.Select();
            shell.RunSendTurn();

            QuickAccessWindow card = Assert.IsType<QuickAccessWindow>(shell.Card);
            CaptureFlight flight = Assert.IsType<CaptureFlight>(shell.Flight);
            Assert.Same(shell.Selection.SelectedBitmap, flight.Image);
            Assert.True(card.IsPending);
            Assert.True(card.IsLanding);
            shell.Wait(handler);
            Assert.True(shell.PumpUntil(() => flight.IsDone, throwOnTimeout: false), "The flight did not land.");
            Assert.False(card.IsLanding);
            Assert.Equal(1, card.PreviewForTest.Opacity);
            // It flew into the card in the corner rather than stepping aside for its usual entrance.
            Assert.Contains("flight-start", marks);
            Assert.DoesNotContain("flight-skipped", marks);
        }
        finally { ReceiptTimeline.Mark = previousMark; }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavedLocationReceiptFollowsACardClosedBeforeOrAfterDurableSave(bool savedBeforeClose) => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        using var presenter = new ThemedShellPresenter(() => false) { NotificationMonitor = Offscreen, MonitorOfWindow = _ => Offscreen() };
        shell.UseReceiptPresenter(presenter);
        Task handler = shell.Select();
        shell.RunSendTurn();
        QuickAccessWindow card = Assert.IsType<QuickAccessWindow>(shell.Card);
        if (savedBeforeClose) shell.PumpUntil(() => !card.IsPending);
        else Assert.True(card.IsPending);
        card.Close();
        if (!savedBeforeClose) Assert.False(presenter.HasNotification);
        shell.Wait(handler);
        shell.RunIdleTurns();
        Assert.True(presenter.HasNotification);
        Assert.Equal(1, shell.Settings.General.SavedLocationTipCount);
    });

    [Fact]
    public void SavedLocationReceiptNeverFollowsAFailedPendingSave() => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        using var presenter = new ThemedShellPresenter(() => false) { NotificationMonitor = Offscreen, MonitorOfWindow = _ => Offscreen() };
        shell.UseReceiptPresenter(presenter);
        shell.Persistence.BeforeRecordMetadataCommit = _ => throw new IOException("Synthetic save failure");
        Task handler = shell.Select();
        shell.RunSendTurn();
        Assert.IsType<QuickAccessWindow>(shell.Card).Close();
        shell.Wait(handler);
        shell.RunIdleTurns();
        // With its card closed, the failure has its own notice, and no saved-location receipt covers it.
        Assert.Contains(UiText.Get("Text_4033027EAEDB"), SelectorPinDeliveryTests.Texts(presenter.NotificationWindowForTest!));
        Assert.Equal(0, shell.Settings.General.SavedLocationTipCount);
    });

    [Fact]
    public void SavedLocationReceiptFollowsTheCardShownAfterSaveToo() => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        using var presenter = new ThemedShellPresenter(() => false) { NotificationMonitor = Offscreen, MonitorOfWindow = _ => Offscreen() };
        shell.UseReceiptPresenter(presenter);
        shell.ShowsCardAfterSave = true;
        shell.Wait(shell.Select());
        shell.RunIdleTurns();
        Assert.IsType<QuickAccessWindow>(shell.Card).Close();
        Assert.True(presenter.HasNotification);
        Assert.Equal(1, shell.Settings.General.SavedLocationTipCount);
    });

    // ---- Helpers ---------------------------------------------------------------------------------

    private static Button CopyButton(QuickAccessWindow card) => card.ActionButtonsForTest[QuickAccessWindow.ActionOrder.ToList().IndexOf("Copy")];

    // The first-use line ends with the keyboard hint, which names Alt+Q only while it is registered for the card.
    private static TextBlock TipText(QuickAccessWindow card, string tip) =>
        QuickAccessDetachedFixture.Descendants(card).OfType<TextBlock>().First(text => KoreanWordWrap.Strip(text.Text) is { } shown
            && (shown == QuickAccessWindow.FirstUseLine(tip, true) || shown == QuickAccessWindow.FirstUseLine(tip, false)));

    private static QuickAccessWindow Pending(ReceiptKeyboardRouter router, bool? copied) =>
        QuickAccessWindow.ForPendingCapture(Image(), copied, targetMonitor: Offscreen(), keyboardRouter: router);

    private static QuickAccessCardActions Actions(Func<Task<bool>>? copy = null) => new(
        copy ?? (() => Task.FromResult(true)), () => { }, () => Task.CompletedTask, () => Task.FromResult(true),
        () => { }, () => Task.FromResult("unused.png"), null);

    private static void Pump()
    {
        var frame = new DispatcherFrame();
        _ = Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    // Off the visible desktop, at the primary display's scale.
    private static MonitorInfo Offscreen()
    {
        var bounds = new RectD(-32000, -32000, 1600, 1000);
        return new MonitorInfo("TEST-CARD-FIRST", bounds, bounds, MonitorEnumerator.GetPrimary().Dpi, false);
    }

    private static BitmapSource Image()
    {
        byte[] pixels = Enumerable.Repeat((byte)200, 64 * 48 * 4).ToArray();
        var image = BitmapSource.Create(64, 48, 96, 96, PixelFormats.Bgra32, null, pixels, 64 * 4);
        image.Freeze();
        return image;
    }

    private static void RunCard(Action<ReceiptKeyboardRouter> body) => StaTestHost.Run(() =>
    {
        bool? previous = FluidMotion.AnimationsEnabledOverrideForTest;
        using var router = new ReceiptKeyboardRouter(_ => new NoHotkeys());
        try
        {
            FluidMotion.AnimationsEnabledOverrideForTest = false;
            body(router);
        }
        finally { FluidMotion.AnimationsEnabledOverrideForTest = previous; }
    });

    private sealed class NoHotkeys : IHotkeyRegistrar
    {
        public bool TryRegister(int id, Hotkey hotkey, out int errorCode, out string errorMessage)
        {
            errorCode = 0;
            errorMessage = string.Empty;
            return true;
        }

        public void Unregister(int id)
        {
        }
    }

    private sealed class NoRequester : IStoreRatingRequester
    {
        public Task<string> RequestRateAndReviewAsync(Window? owner) => Task.FromResult("not requested in tests");
    }

    /// <summary>
    /// The App's own capture handler without its shell (as <c>CaptureLibraryFirstTests</c> builds it) over a
    /// temporary library, with the services, card keyboard router and Store rating a card needs. The capture
    /// lies on a test display at -32000; nothing is activated, no hotkey is registered, and the automatic copy
    /// never touches the clipboard.
    /// </summary>
    internal sealed class Shell : IDisposable
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
        private readonly App _app = (App)RuntimeHelpers.GetUninitializedObject(typeof(App));
        private readonly SynchronizationContext? _previous = SynchronizationContext.Current;
        private readonly string _root = OwnedTestDirectory.Create("mycapture-card-first-");
        private readonly ServiceProvider _services = new ServiceCollection().AddLogging().BuildServiceProvider();
        private readonly ReceiptKeyboardRouter _router = new(_ => new NoHotkeys());
        private readonly bool? _previousMotion = FluidMotion.AnimationsEnabledOverrideForTest;
        private readonly Func<bool> _previousRemote = CaptureFlight.ReadRemoteSession;
        private readonly Func<bool> _previousLayered = CaptureFlight.ReadLayeredSupport;
        private readonly Func<IReadOnlyList<MonitorInfo>> _previousMonitors = CaptureFlight.ReadMonitors;
        private readonly Func<Window, bool> _previousExclusion = CaptureFlightDecoration.ApplyCaptureExclusion;
        private CaptureOverlayCoordinator? _coordinator;
        private readonly Action<string>? _previousTimeline = MyCapture.App.Diagnostics.ReceiptTimeline.Mark;

        internal Shell(QueueSettings? queue = null, AfterCaptureAction mode = AfterCaptureAction.QuickAccess, bool motion = false,
            TimeSpan? copyWait = null, Action<Action>? ratingDeferWrite = null, TimeProvider? ratingClock = null,
            Action<AppSettings>? ratingSave = null, Microsoft.Extensions.Logging.ILogger? ratingLog = null)
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            typeof(System.Windows.Threading.DispatcherObject).GetField("_dispatcher", Flags)!.SetValue(_app, Dispatcher.CurrentDispatcher);
            _app.QuickAccessFirstCopyWaitForTest = copyWait ?? TimeSpan.Zero;
            FluidMotion.AnimationsEnabledOverrideForTest = motion;
            MonitorInfo monitor = Offscreen();
            _app.CardMonitorForTest = monitor;
            CaptureFlight.ReadRemoteSession = () => false;
            CaptureFlight.ReadLayeredSupport = () => true;
            CaptureFlight.ReadMonitors = () => [monitor];
            CaptureFlightDecoration.ApplyCaptureExclusion = _ => true;

            Paths = AppPaths.CreateForRoot(_root);
            Settings.General.AfterCapture = mode;
            Settings.General.PlayCaptureSound = false;
            if (queue is not null) Settings.Queue = queue;
            Queue = new CaptureQueue(Paths, Settings.Queue, NullLogger<CaptureQueue>.Instance);
            Persistence = new CapturePersistenceService(Queue, Paths, () => Settings.Queue, NullLogger<CapturePersistenceService>.Instance);
            var commit = new CaptureCommitService(Persistence, () => Settings, () => Paths, NullLogger<CaptureCommitService>.Instance,
                (_, _) => { CopyCalls++; return CopyResult ?? Task.FromResult(true); });
            StoreRating = new StoreRatingCoordinator(() => Settings, settings =>
                {
                    ratingSave?.Invoke(settings);
                    SavedRatings.Add(settings.StoreRating.RequestAttemptedUtc);
                    SavedRatingShowings.Add((settings.StoreRating.InvitationShownCount, settings.StoreRating.InvitationShownUtc));
                },
                ratingDeferWrite ?? (write => write()), () => true, new CountingRequester(RatingOwners), ratingLog ?? NullLogger.Instance,
                isPackaged: true, clock: ratingClock,
                isUserActive: () => true, showInvitation: () => { WindowInvitations++; return true; },
                isInvitationVisible: Predicate("IsStoreInvitationVisible"), isCardBusy: Predicate("IsStoreRatingDeferredOnCard"));
            Set("_engagementNotices", EngagementNotices);
            Set("_queue", Queue);
            Set("_settings", Settings);
            Set("_persistence", Persistence);
            Set("_commit", commit);
            Set("_capturePaths", Paths);
            Set("_services", _services);
            Set("_receiptKeyboard", _router);
            Set("_storeRating", StoreRating);
            Set("_capturePersistenceTask", Task.CompletedTask);
            Set("_sourceBackfillTask", Task.CompletedTask);
            MyCapture.App.Diagnostics.ReceiptTimeline.Mark = stage =>
            {
                _previousTimeline?.Invoke(stage);
                if (stage == "card-show" && Card is { } card)
                    card.IsVisibleChanged += (_, _) => { if (card.IsVisible) CardFirstVisible?.Invoke(card); };
                if (stage == "card-shown" && Card is { } shown) CardFirstShown?.Invoke(shown);
            };
            _app.CaptureNoticeForTest = (title, message) => Notices.Add((title, message));

            // A desktop-sized frame on the test display; the selection lies well inside it.
            byte[] pixels = new byte[320 * 200 * 4];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = (byte)(i * 7 % 251);
            BitmapSource bitmap = BitmapSource.Create(320, 200, 96, 96, PixelFormats.Bgra32, null, pixels, 320 * 4);
            bitmap.Freeze();
            Frame = new FrozenFrame(bitmap, new RectD(-31800, -31800, 320, 200), monitor, 0);
            Selection = new CaptureSelectionCompletedEventArgs(Frame, Region, ScreenCaptureEngine.Crop(Frame, Region),
                "CaptureService.cs - my-capture - Visual Studio Code", recordForRepeat: false);
        }

        internal AppPaths Paths { get; }
        internal CaptureQueue Queue { get; }
        internal CapturePersistenceService Persistence { get; }
        internal AppSettings Settings { get; } = new();
        internal FrozenFrame Frame { get; }
        internal RectD Region { get; } = new(100, 60, 64, 48);
        internal CaptureSelectionCompletedEventArgs Selection { get; private set; }
        internal Task<bool>? CopyResult { get; set; }
        internal int CopyCalls { get; private set; }
        internal StoreRatingCoordinator StoreRating { get; }
        internal List<Window?> RatingOwners { get; } = [];
        internal List<DateTimeOffset?> SavedRatings { get; } = [];
        internal List<(int Count, DateTimeOffset? ShownUtc)> SavedRatingShowings { get; } = [];
        internal Dictionary<Window, IEngagementNotice> EngagementNotices { get; } = [];
        internal int WindowInvitations { get; private set; }
        internal Action<QuickAccessWindow>? CardFirstVisible { get; set; }
        internal Action<QuickAccessWindow>? CardFirstShown { get; set; }
        internal bool IsRatingInvitationVisible => Predicate("IsStoreInvitationVisible")();
        internal void SetBusy(string field, bool busy) => Set(field, busy);

        private Func<bool> Predicate(string method) =>
            (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), _app, typeof(App).GetMethod(method, Flags)!);

        private sealed class CountingRequester(List<Window?> owners) : IStoreRatingRequester
        {
            public Task<string> RequestRateAndReviewAsync(Window? owner)
            {
                owners.Add(owner);
                return Task.FromResult("test review completed");
            }
        }
        internal List<(string Title, string Message)> Notices { get; } = [];
        private readonly List<Exception> _captureFailures = [];
        internal void RecordCaptureFailures() => Set("_log", new CaptureFailureLogger(_captureFailures));
        internal string CaptureFailureDetails() =>
            $"Capture state: queue={Queue.Count}; cardFailed={Card?.HasCaptureFailed}; cardStatus={Card?.StatusForTest.Text}\n"
            + string.Join("\n", Notices.Select(notice => $"Notice: {notice.Title}: {notice.Message}"))
            + "\n" + string.Join("\n", _captureFailures.Select(error => error.ToString()));
        private sealed class CaptureFailureLogger(List<Exception> errors) : ILogger<App>
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> formatter)
            {
                if (error is not null) errors.Add(error);
            }
        }
        internal QuickAccessWindow? Card => (QuickAccessWindow?)Get("_quickAccess");
        internal object? CardFirstState => Get("_quickAccessFirst");
        internal CaptureFlight? Flight => (CaptureFlight?)Get("_captureFlight");
        internal CaptureRecord? CurrentRecord => _app.EditorWrite?.Saved;
        internal CaptureRecord? PendingRecord => _app.EditorWrite?.Pending;
        internal Guid? LatestReceipt => (Guid?)Get("_latestReceipt");
        internal Task SourceBackfill => (Task)Get("_sourceBackfillTask")!;
        /// <summary>Everything the captures so far still report, their copies included.</summary>
        internal Task CaptureDelivery => (Task)Get("_capturePersistenceTask")!;

        internal bool ShowsCardAfterSave
        {
            get => _app.ShowsCardAfterSaveForTest;
            set => _app.ShowsCardAfterSaveForTest = value;
        }

        internal Task Select(bool textCapture = false) => (Task)typeof(App).GetMethod("OnCaptureSelectionCompletedAsync", Flags)!
            .Invoke(_app, [textCapture
                ? new CaptureSelectionCompletedEventArgs(Frame, Region, Selection.SelectedBitmap, Selection.SourceTitle, recordForRepeat: false) { TextCapture = true }
                : Selection])!;

        internal Task Select(CaptureSelectionCompletedEventArgs selection) =>
            (Task)typeof(App).GetMethod("OnCaptureSelectionCompletedAsync", Flags)!.Invoke(_app, [selection])!;

        internal Task SelectSeparate() => SelectSeparate(Selection);

        /// <summary>The editor-preserving path: a capture taken while another editor stays open.</summary>
        internal Task SelectSeparate(CaptureSelectionCompletedEventArgs selection) =>
            (Task)typeof(App).GetMethod("SaveEditorScreenCaptureAsync", Flags)!.Invoke(_app, [selection])!;

        /// <summary>The same capture, taken for a step of the practice window.</summary>
        internal CaptureSelectionCompletedEventArgs PracticeSelection() =>
            new(Frame, Region, Selection.SelectedBitmap, Selection.SourceTitle, recordForRepeat: false)
            {
                PracticeTarget = new PracticeCaptureTarget(Guid.NewGuid(), Guid.NewGuid()),
            };

        /// <summary>The App's DismissQuickAccessForCapture, as each capture command runs it first.</summary>
        internal void Dismiss() => typeof(App).GetMethod("DismissQuickAccessForCapture", Flags)!.Invoke(_app, null);

        /// <summary>What exit runs before it waits for pending settings saves (OnExit and the exit preparation).</summary>
        internal void QueueSettingsSavesForExit() =>
            typeof(App).GetMethod("QueuePendingSettingsSavesForExit", Flags)!.Invoke(_app, null);

        /// <summary>The region capture command (the hotkey's handler).</summary>
        internal void RequestRegionCapture() => typeof(App).GetMethod("HandleCaptureRequested", Flags)!.Invoke(_app, null);

        internal void SetPersistence(CapturePersistenceService? persistence) => Set("_persistence", persistence);

        /// <summary>The app whose handlers this shell runs.</summary>
        internal App App => _app;

        /// <summary>The pins a capture taken with F3 opens in.</summary>
        internal void UsePins(PinManager pins) => Set("_pins", pins);

        internal void UseReceiptPresenter(ThemedShellPresenter presenter) => Set("_shellPresenter", presenter);

        /// <summary>The library's own deletion, moving captures through <paramref name="trash"/> instead of the Recycle Bin.</summary>
        internal RecoverableLibraryService UseRecovery(IRecoverableTrash trash)
        {
            var recovery = new RecoverableLibraryService(Queue, Paths, trash, NullLogger.Instance);
            recovery.ConnectAutomaticMaintenance();
            Set("_libraryRecovery", recovery);
            return recovery;
        }

        /// <summary>Copies through the clipboard service, whose writes the test process records, instead of <see cref="CopyResult"/>.</summary>
        internal void UseClipboard() => Set("_commit", new CaptureCommitService(Persistence, () => Settings, () => Paths,
            NullLogger<CaptureCommitService>.Instance));

        /// <summary>The capture handler as the capture session runs it: the session waits for the save only.</summary>
        internal Task Deliver(CaptureSelectionCompletedEventArgs selection, bool preserveEditor = false) =>
            (Task)typeof(App).GetMethod("DeliverCaptureAsync", Flags)!.Invoke(_app, [selection,
                (Func<CaptureSelectionCompletedEventArgs, Task>)(preserveEditor ? SelectSeparate : Select)])!;

        /// <summary>
        /// The real coordinator around the handler, as App.InitializeShell wires it; the recovery editor never opens here.
        /// </summary>
        internal CaptureOverlayCoordinator UseCoordinator(bool? native = null)
        {
            // Keep cards and editors on their fixture display; only the shown selector needs a real paint surface.
            var selectorFrame = new FrozenFrame(Frame.Bitmap, new RectD(0, 0, Frame.PixelWidth, Frame.PixelHeight), null, 0);
            _coordinator = new CaptureOverlayCoordinator(new ScreenCaptureEngine(NullLogger<ScreenCaptureEngine>.Instance),
                new WindowCandidateService(NullLogger<WindowCandidateService>.Instance), NullLogger<CaptureOverlayCoordinator>.Instance,
                _ => selectorFrame, () => selectorFrame.ScreenBounds, _ => [])
            {
                SelectionPersistRequested = selection =>
                {
                    Selection = selection;
                    return Deliver(selection);
                },
                OpenEditorAfterCapture = () => false,
                ReadWindowSources = null,
                ReadPageUrls = _ => Task.FromResult<IReadOnlyDictionary<IntPtr, BrowserDocumentSnapshot>>(new Dictionary<IntPtr, BrowserDocumentSnapshot>()),
            };
            if (native is { } renderer) _coordinator.UseNativeDibSelector = renderer;
            _coordinator.OverlayClosed += (_, _) => ReleaseEditSession();
            Set("_overlay", _coordinator);
            return _coordinator;
        }

        internal Task SelectThroughSelector(bool native, PracticeCaptureTarget? practiceTarget = null)
        {
            CaptureOverlayCoordinator coordinator = _coordinator ?? UseCoordinator(native);
            Assert.Equal(native, coordinator.UseNativeDibSelector);
            coordinator.Start(false, false, false, practiceTarget: practiceTarget);
            Wait(coordinator.LastPreparationForTest);
            new CoordinatorSelector(coordinator, native).CompleteSelection(Region);
            return coordinator.LastTransitionForTest;
        }

        /// <summary>Runs what is already posted at Send priority (the lift, then the card), nothing below it.</summary>
        internal void RunSendTurn()
        {
            var frame = new DispatcherFrame();
            _ = Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => frame.Continue = false));
            Dispatcher.PushFrame(frame);
        }

        /// <summary>Runs everything posted down to ContextIdle (the card scheduled after the save and copy).</summary>
        internal void RunIdleTurns()
        {
            for (int turn = 0; turn < 3; turn++)
            {
                var frame = new DispatcherFrame();
                _ = Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
            }
        }

        internal bool PumpUntil(Func<bool> done, bool throwOnTimeout = true)
        {
            var timeout = Stopwatch.StartNew();
            while (!done() && timeout.Elapsed < TimeSpan.FromSeconds(15))
            {
                var frame = new DispatcherFrame();
                _ = Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);
                if (!done()) Thread.Sleep(1);
            }

            if (throwOnTimeout) Assert.True(done(), "The capture did not settle.");
            return done();
        }

        internal void Wait(Task task)
        {
            PumpUntil(() => task.IsCompleted);
            task.GetAwaiter().GetResult();
        }

        internal T Wait<T>(Task<T> task)
        {
            Wait((Task)task);
            return task.GetAwaiter().GetResult();
        }

        internal void ReleaseEditSession()
        {
            _app.EditorWrite?.Lease?.Dispose();
            if (_app.EditorWrite is { } write) write.Lease = null;
        }

        public void Dispose()
        {
            Card?.CloseNow();
            Flight?.Finish();
            _coordinator?.Dispose();
            ReleaseEditSession();
            _router.Dispose();
            _services.Dispose();
            FluidMotion.AnimationsEnabledOverrideForTest = _previousMotion;
            CaptureFlight.ReadRemoteSession = _previousRemote;
            CaptureFlight.ReadLayeredSupport = _previousLayered;
            CaptureFlight.ReadMonitors = _previousMonitors;
            CaptureFlightDecoration.ApplyCaptureExclusion = _previousExclusion;
            MyCapture.App.Diagnostics.ReceiptTimeline.Mark = _previousTimeline;
            SynchronizationContext.SetSynchronizationContext(_previous);
            OwnedTestDirectory.Delete(_root);
        }

        internal object? Get(string name) => typeof(App).GetField(name, Flags)!.GetValue(_app);

        internal void Set(string name, object? value) => typeof(App).GetField(name, Flags)!.SetValue(_app, value);
    }
}
