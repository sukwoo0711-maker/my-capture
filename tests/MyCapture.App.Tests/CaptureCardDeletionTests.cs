using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using MyCapture.App.Capture;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Queue;
using MyCapture.Core.Storage;
using MyCapture.Platform.Shell;
using Xunit;
using Shell = MyCapture.App.Tests.QuickAccessCardFirstTests.Shell;

namespace MyCapture.App.Tests;

/// <summary>Delete in the card's menu: the capture moves to the Recycle Bin at once and Undo brings its card back.</summary>
public sealed class CaptureCardDeletionTests : KoreanCaptionTest
{
    private const string InUse = "사용 중인 캡처는 삭제할 수 없습니다 · Del로 다시 시도";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheNotificationBringsTheCaptureAndItsCardBack(bool cardAfterSave) => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture(cardAfterSave);
        Shell shell = fixture.Shell;
        CaptureRecord record = Assert.Single(shell.Queue.Records);
        byte[] saved = File.ReadAllBytes(shell.Queue.GetFilePath(record, CaptureFileNames.Rendered));
        QuickAccessWindow card = shell.Card!;
        MenuItem delete = card.CardMenu.Items.OfType<MenuItem>().Last();
        Assert.Equal(("삭제", "Del", true), (delete.Header, delete.InputGestureText, delete.IsEnabled));
        Assert.IsType<Separator>(card.CardMenu.Items[^2]);

        delete.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        shell.PumpUntil(() => fixture.Presenter.HasNotification);
        // No question first: the card went with its capture, and one notification answers in its corner.
        Assert.Null(shell.Card);
        Assert.False(card.IsOpen);
        Assert.Empty(shell.Queue.Records);
        Assert.Equal(1, fixture.Trash.Recycled);
        Assert.Null(shell.App.FindLastCapture());
        Assert.Equal(0, shell.Settings.General.SavedLocationTipCount);
        Window notice = fixture.Presenter.NotificationWindowForTest!;
        Assert.Contains("휴지통으로 옮김", SelectorPinDeliveryTests.Texts(notice));

        Press(notice, "되돌리기");
        shell.PumpUntil(() => shell.Card is not null);
        CaptureRecord restored = Assert.Single(shell.Queue.Records);
        Assert.Equal(record.Id, restored.Id);
        Assert.Equal(saved, File.ReadAllBytes(shell.Queue.GetFilePath(restored, CaptureFileNames.Rendered)));
        Assert.Equal("저장됨", shell.Card!.StatusForTest.Text);
        Assert.Same(restored, shell.App.FindLastCapture());
        Assert.False(fixture.Presenter.HasNotification);
        // Undone once: Ctrl+Z in the library goes on to the change before it instead of failing on this one.
        Assert.Null(shell.Wait(shell.Queue.LibraryUndo.UndoAsync()));
        Assert.False(shell.Queue.LibraryUndo.CanUndo);

        // The card shown again deletes the restored capture as well.
        Assert.True(shell.Card.HandleShortcut(Key.Delete, ModifierKeys.None));
        shell.PumpUntil(() => fixture.Presenter.HasNotification);
        Assert.Empty(shell.Queue.Records);
    });

    [Fact]
    public void TheLibraryUndoesADeletionMadeFromTheCard() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        Shell shell = fixture.Shell;
        Guid id = Assert.Single(shell.Queue.Records).Id;
        shell.Card!.HandleShortcut(Key.Delete, ModifierKeys.None);
        shell.PumpUntil(() => fixture.Presenter.HasNotification);

        Assert.Equal(LibraryUndoKind.Delete, shell.Wait(shell.Queue.LibraryUndo.UndoAsync()));
        Assert.Equal(id, Assert.Single(shell.Queue.Records).Id);
        // The notification still open then only shows the card: there is nothing left to restore.
        Press(fixture.Presenter.NotificationWindowForTest!, "되돌리기");
        shell.PumpUntil(() => shell.Card is not null);
        Assert.Equal(1, fixture.Trash.Restored);
        Assert.False(fixture.Presenter.HasNotification);
    });

    [Fact]
    public void ACaptureWindowsCannotRecycleStaysWithItsCardAndTheReason() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        Shell shell = fixture.Shell;
        fixture.Trash.Failure = new RecycleBinUnavailableException();
        CaptureRecord record = Assert.Single(shell.Queue.Records);
        QuickAccessWindow card = shell.Card!;
        // The capture can only be deleted for good here, so the card asks first. Closing the question is a No.
        int asked = 0;
        var answer = new DispatcherTimer(TimeSpan.FromMilliseconds(20), DispatcherPriority.Input, (_, _) =>
        {
            foreach (ThemedDialog question in card.OwnedWindows.OfType<ThemedDialog>().ToArray()) { asked++; question.Close(); }
        }, Dispatcher.CurrentDispatcher);
        card.HandleShortcut(Key.Delete, ModifierKeys.None);
        shell.PumpUntil(() => card.StatusForTest.Kind != FeedbackKind.Progress);
        answer.Stop();

        Assert.Equal(1, asked);
        Assert.Same(record, Assert.Single(shell.Queue.Records));
        Assert.True(card.IsOpen);
        Assert.Equal((LibraryPermanentDeletion.KeptStatus(1), FeedbackKind.ActionRequired), (card.StatusForTest.Text, card.StatusForTest.Kind));
        Assert.All(card.CaptureActionControlsForTest, control => Assert.True(control.IsEnabled));
        Assert.False(fixture.Presenter.HasNotification);
        Assert.False(shell.Queue.LibraryUndo.CanUndo);
        // The card holds its capture again, and only until it closes.
        Assert.True(IsHeld(shell, record.Id));
        card.Close();
        Assert.False(IsHeld(shell, record.Id));
    });

    [Fact]
    public void ACaptureOpenInTheEditorIsKeptUntilItCloses() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        Shell shell = fixture.Shell;
        CaptureRecord record = Assert.Single(shell.Queue.Records);
        QuickAccessWindow card = shell.Card!;
        using (shell.Persistence.AcquireEditLease(record.Id))
        {
            card.HandleShortcut(Key.Delete, ModifierKeys.None);
            shell.PumpUntil(() => card.StatusForTest.Kind != FeedbackKind.Progress);
            Assert.Equal((InUse, FeedbackKind.ActionRequired), (card.StatusForTest.Text.Replace('\u00A0', ' '), card.StatusForTest.Kind));
            Assert.Same(record, Assert.Single(shell.Queue.Records));
            Assert.Equal(0, fixture.Trash.Recycled);
        }

        Assert.True(card.HandleShortcut(Key.Delete, ModifierKeys.None));
        shell.PumpUntil(() => fixture.Presenter.HasNotification);
        Assert.Empty(shell.Queue.Records);
        Assert.Null(shell.Card);
    });

    [Fact]
    public void NothingElseStartsOnACaptureThatIsLeaving() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        Shell shell = fixture.Shell;
        QuickAccessWindow card = shell.Card!;
        int copies = shell.CopyCalls;
        using (fixture.Trash.Hold())
        {
            card.HandleShortcut(Key.Delete, ModifierKeys.None);
            Assert.Equal(("삭제 중…", FeedbackKind.Progress), (card.StatusForTest.Text, card.StatusForTest.Kind));
            Assert.All(card.CaptureActionControlsForTest, control => Assert.False(control.IsEnabled));
            foreach (Key key in new[] { Key.C, Key.E, Key.P, Key.S, Key.Delete }) card.HandleShortcut(key, ModifierKeys.None);
            card.ShortcutActions["Library"]();
            Assert.True(card.DragPreviewAsync().IsCompletedSuccessfully);
            shell.RunIdleTurns();
            Assert.True(card.IsOpen);
            Assert.Equal("삭제 중…", card.StatusForTest.Text);
            // Esc still closes the card; the deletion goes on without it.
            card.HandleShortcut(Key.Escape, ModifierKeys.None);
            Assert.False(card.IsOpen);
        }

        shell.PumpUntil(() => fixture.Presenter.HasNotification);
        Assert.Empty(shell.Queue.Records);
        Assert.Equal(1, fixture.Trash.Recycled);
        Assert.Equal(copies, shell.CopyCalls);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACaptureKeptAfterItsCardClosedIsStillReported(bool recycleBinRefuses) => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        Shell shell = fixture.Shell;
        fixture.Trash.Failure = recycleBinRefuses ? new RecycleBinUnavailableException() : new IOException("Another program holds the file.");
        using (fixture.Trash.Hold())
        {
            shell.Card!.HandleShortcut(Key.Delete, ModifierKeys.None);
            shell.Card!.HandleShortcut(Key.Escape, ModifierKeys.None);
        }

        shell.PumpUntil(() => fixture.Presenter.HasNotification);
        Assert.Single(shell.Queue.Records);
        Assert.Contains(recycleBinRefuses ? LibraryPermanentDeletion.KeptStatus(1) : "캡처를 삭제하지 못했습니다. 라이브러리에서 다시 시도하십시오.",
            SelectorPinDeliveryTests.Texts(fixture.Presenter.NotificationWindowForTest!));
        Assert.Equal(0, shell.Settings.General.SavedLocationTipCount);
    });

    [Fact]
    public void ANewerCaptureKeepsTheCornerFromAnEarlierDeletion() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        Shell shell = fixture.Shell;
        using (fixture.Trash.Hold())
        {
            shell.Card!.HandleShortcut(Key.Delete, ModifierKeys.None);
            // The next capture command takes the card's corner first.
            shell.Dismiss();
        }

        shell.PumpUntil(() => shell.Queue.LibraryUndo.CanUndo);
        shell.RunIdleTurns();
        Assert.Empty(shell.Queue.Records);
        Assert.False(fixture.Presenter.HasNotification);
        // The library still takes it back.
        Assert.Equal(LibraryUndoKind.Delete, shell.Wait(shell.Queue.LibraryUndo.UndoAsync()));
        Assert.Single(shell.Queue.Records);
    });

    [Fact]
    public void DeletingWaitsForWhatTheCardIsStillDoing() => StaTestHost.Run(() =>
    {
        using var shell = new Shell();
        var copy = new TaskCompletionSource<bool>();
        int deleted = 0;
        var card = QuickAccessWindow.ForSavedCapture(shell.Selection.SelectedBitmap, new QuickAccessCardActions(() => copy.Task,
            () => { }, () => Task.CompletedTask, () => Task.FromResult(true), () => { }, () => Task.FromResult("unused.png"), null,
            Delete: () => { deleted++; return Task.FromResult(CaptureDeletionResult.Deleted); }), copiedToClipboard: true, shell.Frame.Monitor);
        try
        {
            card.Show();
            MenuItem delete = card.CardMenu.Items.OfType<MenuItem>().Last();
            card.HandleShortcut(Key.C, ModifierKeys.None);
            Assert.False(delete.IsEnabled);
            card.HandleShortcut(Key.Delete, ModifierKeys.None);
            Assert.Equal(0, deleted);

            copy.SetResult(true);
            shell.PumpUntil(() => delete.IsEnabled);
            card.HandleShortcut(Key.Delete, ModifierKeys.None);
            shell.PumpUntil(() => !card.IsOpen);
            Assert.Equal(1, deleted);
        }
        finally { card.CloseNow(); }
    });

    private static void Press(Window notice, string label) => Buttons(notice).Single(button => Equals(button.Content, label))
        .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static IEnumerable<Button> Buttons(DependencyObject root)
    {
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is Button button) yield return button;
            if (child is DependencyObject parent)
                foreach (Button nested in Buttons(parent)) yield return nested;
        }
    }

    private static bool IsHeld(Shell shell, Guid id) => ((Dictionary<Guid, int>)typeof(CaptureQueue)
        .GetField("_evictionLeaseCounts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(shell.Queue)!).ContainsKey(id);

    /// <summary>One capture with its card open, over a library that recycles into a folder of its own.</summary>
    private sealed class Fixture : IDisposable
    {
        internal Fixture(bool cardAfterSave = false)
        {
            Shell = new Shell { ShowsCardAfterSave = cardAfterSave };
            Trash = new FolderTrash(Path.Combine(Shell.Paths.DataRoot, "test-trash"));
            Shell.UseRecovery(Trash);
            Presenter = LastCaptureCardTests.Presenter(Shell);
            Shell.UseReceiptPresenter(Presenter);
            Shell.Wait(Shell.Select());
            Shell.RunIdleTurns();
            // The capture session ends once its capture is saved (OverlayClosed).
            Shell.ReleaseEditSession();
            Assert.False(Presenter.HasNotification);
            Assert.True(Shell.Card!.IsOpen);
        }

        internal Shell Shell { get; }
        internal FolderTrash Trash { get; }
        internal ThemedShellPresenter Presenter { get; }

        public void Dispose()
        {
            Presenter.Dispose();
            Shell.Dispose();
        }
    }

    /// <summary>Moves directories into a folder of the test and back; never the Windows Recycle Bin.</summary>
    private sealed class FolderTrash(string root) : IRecoverableTrash
    {
        private readonly WindowsRecycleBin _identity = new();
        private readonly Dictionary<string, RecycledPathReceipt> _receipts = new(StringComparer.OrdinalIgnoreCase);
        private readonly ManualResetEventSlim _open = new(initialState: true);
        private int _recycled, _restored;

        /// <summary>Thrown by every move while set; the capture then stays.</summary>
        internal Exception? Failure { get; set; }
        internal int Recycled => Volatile.Read(ref _recycled);
        internal int Restored => Volatile.Read(ref _restored);

        /// <summary>Keeps moves waiting until the returned scope ends.</summary>
        internal IDisposable Hold()
        {
            _open.Reset();
            return new Release(_open);
        }

        private sealed class Release(ManualResetEventSlim open) : IDisposable
        {
            public void Dispose() => open.Set();
        }

        public string GetIdentity(string path) => _identity.GetIdentity(path);

        public RecycledPathReceipt RecycleDirectory(string path)
        {
            _open.Wait(TimeSpan.FromSeconds(20));
            if (Failure is { } failure) throw failure;
            Directory.CreateDirectory(root);
            string target = Path.Combine(root, Guid.NewGuid().ToString("N"));
            string identity = GetIdentity(path);
            Directory.Move(path, target);
            var receipt = new RecycledPathReceipt(path, target, identity, "fixture-shell-id", true);
            lock (_receipts) _receipts[path] = receipt;
            Interlocked.Increment(ref _recycled);
            return receipt;
        }

        public void RestoreDirectory(RecycledPathReceipt receipt)
        {
            Directory.Move(receipt.RecycledPath, receipt.OriginalPath);
            Interlocked.Increment(ref _restored);
        }

        public RecycledPathReceipt? FindRecycledDirectory(string originalPath, string identity)
        {
            lock (_receipts)
                return _receipts.TryGetValue(originalPath, out RecycledPathReceipt? receipt) && receipt.Identity == identity
                    && Directory.Exists(receipt.RecycledPath) ? receipt : null;
        }
    }
}
