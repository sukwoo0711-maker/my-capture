using System.IO;
using MyCapture.App.Capture;
using MyCapture.App.Editing;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using Xunit;
using Shell = MyCapture.App.Tests.QuickAccessCardFirstTests.Shell;

namespace MyCapture.App.Tests;

/// <summary>The tray menu's last capture card: the card of the last capture, shown again after it closed.</summary>
public sealed class LastCaptureCardTests : KoreanCaptionTest
{
    [Fact]
    public void TheTrayOffersTheLastCaptureAboveTheLibraryAndSaysWhenThereIsNone()
    {
        int shown = 0;
        Action none = () => { };
        var commands = new TrayMenuCommands(none, none, none, none, none, none, none, none, none, none, none, none, none,
            LastCaptureCard: () => shown++);
        IReadOnlyList<ThemedShellPresenter.MenuEntry> menu = TrayMenuLayout.Build(commands, new HotkeySettings(),
            new TrayMenuState(HasLastCapture: true));
        int library = menu.ToList().FindIndex(entry => entry.Label == "라이브러리");
        ThemedShellPresenter.MenuEntry last = menu[library - 1];
        Assert.Equal("마지막 캡처 카드", last.Label);
        Assert.True(last.IsEnabled);
        Assert.Equal(string.Empty, last.ToolTip);
        last.Action!();
        Assert.Equal(1, shown);

        ThemedShellPresenter.MenuEntry empty = TrayMenuLayout.Build(commands, new HotkeySettings(), new TrayMenuState())
            .Single(entry => entry.Label == "마지막 캡처 카드");
        Assert.False(empty.IsEnabled);
        Assert.Equal("마지막 캡처가 없습니다", empty.ToolTip);
    }

    [Theory]
    [InlineData(AfterCaptureAction.QuickAccess)]
    [InlineData(AfterCaptureAction.ClipboardOnly)]
    public void TheCardComesBackSayingOnlyThatTheCaptureIsSaved(AfterCaptureAction mode) => StaTestHost.Run(() =>
    {
        using var shell = new Shell(mode: mode);
        using ThemedShellPresenter presenter = Presenter(shell);
        shell.UseReceiptPresenter(presenter);
        shell.Wait(shell.Select());
        shell.RunIdleTurns();
        CaptureRecord record = Assert.Single(shell.Queue.Records);
        shell.Card?.Close();
        presenter.Dismiss();
        int tips = shell.Settings.General.SavedLocationTipCount, captures = shell.Settings.StoreRating.SuccessfulCaptureCount;

        Assert.Same(record, shell.App.FindLastCapture());
        shell.Wait(shell.App.ShowLastCaptureCardAsync());
        QuickAccessWindow card = Assert.IsType<QuickAccessWindow>(shell.Card);
        Assert.True(card.IsOpen);
        Assert.Equal(("저장됨", FeedbackKind.Confirmation, true, false), card.StatusForTest);
        Assert.All(card.CaptureActionControlsForTest, control => Assert.True(control.IsEnabled));
        // Nothing was captured or copied, so nothing counts again, and closing it tells nothing new.
        card.Close();
        Assert.Equal(1, shell.CopyCalls);
        Assert.Equal(captures, shell.Settings.StoreRating.SuccessfulCaptureCount);
        Assert.Equal(tips, shell.Settings.General.SavedLocationTipCount);
        Assert.False(presenter.HasNotification);
    });

    [Fact]
    public void ADeletedLastCaptureIsNotReplacedByAnOlderOne() => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        Assert.Null(shell.App.FindLastCapture());
        shell.Wait(shell.Select());
        shell.RunIdleTurns();
        CaptureRecord older = Assert.Single(shell.Queue.Records);
        shell.Wait(shell.Select());
        shell.RunIdleTurns();
        CaptureRecord last = Assert.IsType<CaptureRecord>(shell.App.FindLastCapture());
        Assert.NotEqual(older.Id, last.Id);
        shell.Card?.CloseNow();
        shell.ReleaseEditSession();

        shell.Wait(shell.Queue.RemoveManyAsync([last.Id]));
        Assert.Same(older, Assert.Single(shell.Queue.Records));
        Assert.Null(shell.App.FindLastCapture());
        shell.Wait(shell.App.ShowLastCaptureCardAsync());
        Assert.Null(shell.Card);
    });

    [Fact]
    public void UntilACaptureIsTakenTheNewestImageOfTheLibraryIsTheLastOne() => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        CaptureRecord oldest = Saved(shell, DateTimeOffset.Now.AddHours(-3));
        CaptureRecord newest = Saved(shell, DateTimeOffset.Now.AddHours(-1));
        CaptureRecord middle = Saved(shell, DateTimeOffset.Now.AddHours(-2));
        Assert.Equal(3, shell.Queue.Records.Count);
        Assert.Same(newest, shell.App.FindLastCapture());

        // A capture of this session is the last one from then on.
        shell.Wait(shell.Select());
        shell.RunIdleTurns();
        CaptureRecord taken = Assert.Single(shell.Queue.Records, record => record != oldest && record != newest && record != middle);
        Assert.Same(taken, shell.App.FindLastCapture());
    });

    [Fact]
    public void ACaptureThatCannotBeReadIsReportedInsteadOfAnEmptyCard() => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        using ThemedShellPresenter presenter = Presenter(shell);
        shell.UseReceiptPresenter(presenter);
        CaptureRecord record = Saved(shell, DateTimeOffset.Now);
        File.Delete(shell.Queue.GetFilePath(record, CaptureFileNames.Rendered));

        shell.Wait(shell.App.ShowLastCaptureCardAsync());
        shell.RunIdleTurns();
        Assert.Null(shell.Card);
        Assert.Contains("마지막 캡처를 열지 못했습니다. 라이브러리에서 확인하십시오.",
            SelectorPinDeliveryTests.Texts(presenter.NotificationWindowForTest!));
    });

    [Fact]
    public void ACaptureStillBeingSavedKeepsItsOwnCard() => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        Saved(shell, DateTimeOffset.Now.AddHours(-1));
        using CaptureOverlayCoordinator coordinator = shell.UseCoordinator(native: false);
        using var save = new NextCaptureWaitTests.HeldSave(shell);
        Task selected = shell.SelectThroughSelector(native: false);
        shell.PumpUntil(() => shell.Card is not null);
        QuickAccessWindow card = shell.Card!;
        Assert.True(card.IsPending);

        shell.Wait(shell.App.ShowLastCaptureCardAsync());
        Assert.Same(card, shell.Card);
        save.Release();
        shell.Wait(selected);
        shell.Wait(shell.CaptureDelivery);
        Assert.False(card.IsPending);
        Assert.Same(card, shell.Card);
    });

    internal static ThemedShellPresenter Presenter(Shell shell) => new(() => false)
    {
        NotificationMonitor = () => shell.Frame.Monitor!,
        MonitorOfWindow = _ => shell.Frame.Monitor!,
    };

    private static CaptureRecord Saved(Shell shell, DateTimeOffset created)
    {
        CaptureRecord record = CapturePersistenceService.CreatePendingRecord(shell.Selection.SelectedBitmap, 1, "A document", "TEST");
        record.CreatedAt = created;
        return shell.Wait(shell.Persistence.PersistPendingOriginalAsync(record, shell.Selection.SelectedBitmap));
    }
}
