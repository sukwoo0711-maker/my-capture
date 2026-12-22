using System.IO;
using System.Windows;
using MyCapture.App.Capture;
using MyCapture.App.Editing;
using MyCapture.App.Pinning;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Settings;
using MyCapture.Tests;
using Xunit;
using Shell = MyCapture.App.Tests.QuickAccessCardFirstTests.Shell;

namespace MyCapture.App.Tests;

/// <summary>
/// What a capture says of the clipboard once its copy ends: a failure names a retry that exists, and
/// something the user copied since stays on the clipboard without being called a failure.
/// </summary>
public sealed class CaptureCopyOutcomeTests : KoreanCaptionTest
{
    // Only the editor mode opens an editor with a saved capture, and not for a pin taken with F3.
    [Theory]
    [InlineData(AfterCaptureAction.Editor, false, "Text_9E0860CEAEC2")]
    [InlineData(AfterCaptureAction.Editor, true, "Capture.CopyFailedLibrary")]
    [InlineData(AfterCaptureAction.QuickAccess, true, "Capture.CopyFailedLibrary")]
    [InlineData(AfterCaptureAction.ClipboardOnly, false, "Capture.CopyFailedLibrary")]
    [InlineData(AfterCaptureAction.ClipboardOnly, true, "Capture.CopyFailedLibrary")]
    public void AFailedCopyOfASavedCaptureNamesTheRetryThatExists(AfterCaptureAction mode, bool pin, string expected) => Run(mode, (shell, _, _) =>
    {
        shell.CopyResult = Task.FromResult(false);
        shell.Wait(shell.Select(SelectorPinDeliveryTests.Selection(shell, pin: pin)));
        shell.RunIdleTurns();

        Assert.NotNull(shell.CurrentRecord);
        Assert.Equal((UiText.Get("Text_422F61DDCB7C"), UiText.Get(expected)), Assert.Single(shell.Notices));
        Assert.Null(shell.Card);
        Assert.True(shell.Settings.StoreRating.LastCaptureFailed);
    });

    [Theory]
    [InlineData(AfterCaptureAction.Editor, false)]
    [InlineData(AfterCaptureAction.Editor, true)]
    [InlineData(AfterCaptureAction.QuickAccess, true)]
    [InlineData(AfterCaptureAction.ClipboardOnly, false)]
    [InlineData(AfterCaptureAction.ClipboardOnly, true)]
    public void AFailedSaveAndCopyPointToTheRecoveryEditorInEveryMode(AfterCaptureAction mode, bool pin) => Run(mode, (shell, _, _) =>
    {
        shell.CopyResult = Task.FromResult(false);
        shell.Persistence.BeforeRecordMetadataCommit = _ => throw new IOException("synthetic library save failure");
        shell.Wait(shell.Select(SelectorPinDeliveryTests.Selection(shell, pin: pin)));

        Assert.NotNull(shell.App.EditorWrite?.RecoveryOriginal);
        Assert.Equal((UiText.Get("Text_422F61DDCB7C"), UiText.Get("Text_4048C8E18C61")),
            Assert.Single(shell.Notices, notice => notice.Title == UiText.Get("Text_422F61DDCB7C")));
    });

    [Theory]
    [InlineData(AfterCaptureAction.Editor, false)]
    [InlineData(AfterCaptureAction.Editor, true)]
    [InlineData(AfterCaptureAction.QuickAccess, false)]
    [InlineData(AfterCaptureAction.QuickAccess, true)]
    [InlineData(AfterCaptureAction.ClipboardOnly, false)]
    [InlineData(AfterCaptureAction.ClipboardOnly, true)]
    public void SomethingCopiedSinceStaysOnTheClipboardAndIsNotCalledAFailure(AfterCaptureAction mode, bool pin) => Run(mode, (shell, pins, presenter) =>
    {
        shell.UseClipboard();
        shell.Settings.General.FirstCaptureTipShown = true;
        // An earlier copy still has the clipboard's turn while the user copies something else.
        var earlier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> turn = ClipboardImageService.RunCopySerializedAsync(() => earlier.Task);
        Task delivery = shell.Select(SelectorPinDeliveryTests.Selection(shell, pin: pin));
        ClipboardWriter.SetText("copied since");
        earlier.SetResult(true);
        shell.Wait(turn);
        shell.Wait(delivery);
        shell.RunIdleTurns();

        Assert.Equal("copied since", RecordingClipboard.LastWrite!.Formats[DataFormats.UnicodeText]);
        Assert.NotNull(shell.CurrentRecord);
        Assert.Empty(shell.Notices);
        Assert.False(shell.Settings.StoreRating.LastCaptureFailed);
        Assert.Equal(pin ? 1 : 0, pins.Count);
        bool showsCard = mode == AfterCaptureAction.QuickAccess && !pin;
        Assert.Equal(showsCard, shell.Card is not null);
        if (showsCard)
        {
            QuickAccessWindow card = shell.Card!;
            Assert.Equal(("새로 복사한 내용을 유지했습니다", FeedbackKind.Result, true, false), card.StatusForTest);
            // There is nothing to retry, so the card closes by itself like any other.
            card.Advance(QuickAccessWindow.Lifetime, interacting: false);
            Assert.False(card.IsOpen);
        }
        bool showsToast = mode == AfterCaptureAction.ClipboardOnly && !pin;
        Assert.Equal(showsToast, presenter.NotificationForTest.Open);
        if (showsToast)
            Assert.Contains(SelectorPinDeliveryTests.Texts(presenter.NotificationWindowForTest!),
                text => text.StartsWith("라이브러리에 저장됨 · 새로 복사한 내용 유지", StringComparison.Ordinal));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheKeptLineOutlastsTheSaveAndShowsOnACardMadeAfterIt(bool cardAfterSave) => Run(AfterCaptureAction.QuickAccess, (shell, _, _) =>
    {
        shell.UseClipboard();
        shell.ShowsCardAfterSave = cardAfterSave;
        using var save = new ManualResetEventSlim();
        shell.Persistence.OriginalStageCompleted = (_, stage, _) =>
        {
            if (stage == "directory") save.Wait(TimeSpan.FromSeconds(20));
        };
        var earlier = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<bool> turn = ClipboardImageService.RunCopySerializedAsync(() => earlier.Task);
        Task delivery = shell.Select(SelectorPinDeliveryTests.Selection(shell, pin: false));
        ClipboardWriter.SetText("copied since");
        earlier.SetResult(true);
        shell.Wait(turn);
        if (!cardAfterSave)
        {
            // Not saved yet: what was kept is announced, and the line goes on to the save.
            shell.PumpUntil(() => shell.Card?.LastAnnouncementForTest == UiText.Get("QuickAccess.CopyKept"));
            Assert.True(shell.Card!.IsPending);
            Assert.Equal((UiText.Get("QuickAccess.Saving"), FeedbackKind.Progress, true, false), shell.Card.StatusForTest);
        }
        save.Set();
        shell.Wait(delivery);
        shell.RunIdleTurns();
        QuickAccessWindow card = Assert.IsType<QuickAccessWindow>(shell.Card);
        Assert.False(card.IsPending);
        Assert.Equal((UiText.Get("QuickAccess.CopyKept"), FeedbackKind.Result, true, false), card.StatusForTest);
        Assert.All(card.ActionButtonsForTest, button => Assert.True(button.IsEnabled));
    });

    private static void Run(AfterCaptureAction mode, Action<Shell, PinManager, ThemedShellPresenter> body) =>
        SelectorPinDeliveryTests.Run(lightweight: true, (shell, pins) =>
        {
            using ThemedShellPresenter presenter = SelectorPinDeliveryTests.Presenter();
            shell.UseReceiptPresenter(presenter);
            shell.Settings.General.AfterCapture = mode;
            body(shell, pins, presenter);
        });
}
