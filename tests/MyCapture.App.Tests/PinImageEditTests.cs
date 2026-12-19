using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.App.Pinning;
using MyCapture.Core.Annotations;
using MyCapture.Core.Capture;
using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;
using MyCapture.Platform.Imaging;
using Xunit;
using static MyCapture.App.Tests.EditorKeysTests;
using static MyCapture.App.Tests.PinHistoryTestSupport;

namespace MyCapture.App.Tests;

/// <summary>Real editors, native sources and library transactions, without desktop input or a system clipboard.</summary>
public sealed class PinImageEditTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShortcutAndMenuReachTheSameImageOnlyCommand(bool native) => Run(native, f =>
    {
        PinWindow pin = f.Pins.PinImage(f.Picture);
        Assert.Equal(native, pin.IsNativeHosted);
        var requests = new List<PinWindow>();
        f.Pins.EditRequested += requests.Add;
        if (pin.NativeHostForTest is { } host)
        {
            host.ReadModifiers = () => ModifierKeys.Control;
            Assert.True(host.Window.KeyHandler!(KeyInterop.VirtualKeyFromKey(Key.E)));
        }
        else Assert.True(pin.HandleKey(Key.E, ModifierKeys.Control));
        var menu = Assert.Single(pin.ContextMenu!.Items.OfType<MenuItem>(), item => item.InputGestureText == "Ctrl+E");
        menu.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.False(pin.HandleKey(Key.E, ModifierKeys.Control | ModifierKeys.Shift));
        Assert.False(pin.HandleKey(Key.E, ModifierKeys.None));
        PinWindow text = f.Pins.PinRenderedText(f.Picture, "original", false);
        Assert.False(text.HandleKey(Key.E, ModifierKeys.Control));
        Assert.DoesNotContain(text.ContextMenu!.Items.OfType<MenuItem>(), item => item.InputGestureText == "Ctrl+E");
        Assert.Equal(new[] { pin, pin }, requests);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavingUpdatesOnlyTheRequestingPinAndReopensEditableLayersAndGeometry(bool native) => Run(native, f =>
    {
        var record = f.Persist();
        var link = PinCaptureLink.From(record);
        PinWindow pin = f.Pins.PinImage(f.Picture, link: link);
        PinWindow sibling = f.Pins.PinImage(f.Picture, link: link);
        PinPicture old = pin.PinnedContent.Picture;
        var handle = pin.Handle;
        pin.State.SetOpacity(.55);
        pin.State.SetZoom(1.5);
        pin.ClipboardCache.GetOrEncode(f.Picture, "", ImageCodec.EncodePng);
        var initialView = pin.TranslationSourceView;
        var before = File.ReadAllBytes(f.Queue.GetFilePath(record, CaptureFileNames.Original));
        using (var edit = f.Open(pin))
        {
            Assert.Same(record, edit.Record);
            Assert.True(f.Commit.IsRecordBusy(record.Id));
            var window = f.Bind(pin, edit);
            f.Pins.BindEditor(window, sibling);
            Assert.Null(f.Pins.EditorFor(sibling));
            var controller = Controller(window.Editor);
            controller.CropDocument(new RectD(10, 5, 60, 40));
            controller.RotateDocument(1);
            controller.Tool = EditorTool.Arrow;
            controller.PointerDown(new PointD(5, 5));
            controller.PointerUp(new PointD(30, 45));
            var expected = Await(window.Editor.RenderCurrentImageAsync());
            Assert.Equal(40, expected.PixelWidth);
            Assert.Equal(60, expected.PixelHeight);
            Save(window);
            Assert.True(window.WasCommitted);
            Assert.Null(f.Pins.EditorFor(pin));
            EqualPixels(expected, pin.PinnedContent.Image);
            Assert.Equal(PinCaptureLink.From(record), pin.PinnedContent.CaptureLink);
            Assert.Equal(link, sibling.PinnedContent.CaptureLink);
            EqualPixels(f.Picture, sibling.PinnedContent.Image);
            Assert.False(f.Pins.ApplyEdit(pin, old, f.Picture, link));
            Assert.Equal(0, pin.ClipboardCache.ByteCount);
            Assert.Equal(initialView.Zoom, pin.State.Zoom);
            Assert.Equal(.55, pin.State.Opacity);
            Assert.Equal(initialView.Width * 40 / f.Picture.PixelWidth, pin.State.ImageWidthDip, 6);
            Assert.Equal(initialView.Height * 60 / f.Picture.PixelHeight, pin.State.ImageHeightDip, 6);
            Assert.True(pin.Topmost);
            Assert.Equal(handle, pin.Handle);
            Assert.Equal(native, pin.IsNativeHosted);
            if (pin.NativeWindowForTest is { } host)
            {
                Await(host.WaitForSettledAsync());
                Assert.Equal(40, host.Source!.Width);
                Assert.Equal(60, host.Source.Height);
                Assert.Equal(host.RequestedGeneration, host.SettledGeneration);
            }
            else Assert.Same(pin.PinnedContent.Image, pin.ImageSourceForTest);
        }
        Assert.False(f.Commit.IsRecordBusy(record.Id));
        Assert.Equal(before, File.ReadAllBytes(f.Queue.GetFilePath(record, CaptureFileNames.Original)));
        using var reopened = f.Open(pin);
        Assert.Single(reopened.Context!.Document.Items);
        Assert.Same(record, reopened.Record);
        var again = f.Bind(pin, reopened);
        Assert.Equal(1, Controller(again.Editor).RotationTurns);
        EqualPixels(pin.PinnedContent.Image, Await(again.Editor.RenderCurrentImageAsync()));
        again.Close();
        using var stale = f.Open(sibling);
        Assert.Null(stale.Record);
        Assert.Equal(1, f.Queue.Count);
    });

    [Fact]
    public void ImageTextSelectionKeepsItsOwnKeysAndDoesNotStartAnEdit() => Run(false, f =>
    {
        var pin = f.Pins.PinImage(f.Picture);
        pin.SelectionFocus = new NoFocus();
        pin.ApplyTranslation(PinContent.FromText(Solid(120, 80, 0x70), "translated", false), false);
        int count = 0;
        f.Pins.EditRequested += _ => count++;
        Assert.True(pin.HandleKey(Key.F2, ModifierKeys.None));
        Assert.True(pin.IsTextSelectionMode);
        Assert.False(pin.HandleKey(Key.E, ModifierKeys.Control));
        pin.ContextMenu!.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        var edit = Assert.Single(pin.ContextMenu.Items.OfType<MenuItem>(), item => item.InputGestureText == "Ctrl+E");
        Assert.False(edit.IsEnabled);
        Assert.Equal(0, count);
        Assert.True(pin.HandleKey(Key.Escape, ModifierKeys.None));
        Assert.True(pin.HandleKey(Key.E, ModifierKeys.Control));
        Assert.Equal(1, count);
    });

    [Fact]
    public void ADiscardedQuickAccessDraftCannotBindToAnotherEditorAtTheSameRevision() => Run(false, f =>
    {
        var record = f.Persist();
        var original = f.Pins.PinImage(f.Picture, link: PinCaptureLink.From(record));
        PinWindow draft;
        PinCaptureLink link;
        using (var edit = f.Open(original))
        {
            var window = f.Bind(original, edit);
            Controller(window.Editor).RotateDocument(1);
            link = PinCaptureLink.From(record, window.Editor);
            Assert.True(link.CanResume(window.Editor));
            draft = f.Pins.PinImage(Await(window.Editor.RenderCurrentImageAsync()), link: link);
            window.Close();
        }
        using var other = f.Open(original);
        var reopened = f.Bind(original, other);
        Assert.False(link.CanResume(reopened.Editor));
        using var detached = f.Open(draft);
        Assert.Null(detached.Record);
        Assert.Equal(f.Picture.PixelHeight, draft.PinnedContent.PixelWidth);
        reopened.Close();
    });

    [Fact]
    public void MissingOriginalOpensThePinsPixelsAndNeverOverwritesTheOldEntry() => Run(false, f =>
    {
        var record = CapturePersistenceService.CreatePendingRecord(f.Picture, 1, "missing", "");
        f.Queue.Add(record);
        PinWindow pin = f.Pins.PinImage(f.Picture, link: PinCaptureLink.From(record));
        using var edit = f.Open(pin);
        Assert.Null(edit.Record);
        Assert.False(f.Commit.IsRecordBusy(record.Id));
        var window = f.Bind(pin, edit);
        EqualPixels(f.Picture, Await(window.Editor.RenderCurrentImageAsync()));
        Save(window);
        Assert.True(window.WasCommitted);
        Assert.NotEqual(record.Id, edit.Record!.Id);
        Assert.Equal(2, f.Queue.Count);
        Assert.False(File.Exists(f.Queue.GetFilePath(record, CaptureFileNames.Original)));
    });

    [Fact]
    public void SameSizeNativeEditChangesTheDisplayBufferWithoutMovingTheWindow() => Run(true, f =>
    {
        var pin = f.Pins.PinImage(f.Picture);
        var native = pin.NativeWindowForTest!;
        Await(native.WaitForSettledAsync());
        var before = native.Bounds;
        var updated = Solid(120, 80, 0xAA);
        Assert.True(f.Pins.ApplyEdit(pin, pin.PinnedContent.Picture, updated, new PinCaptureLink(Guid.NewGuid(), 1)));
        Await(native.WaitForSettledAsync());
        Assert.Equal(before, native.Bounds);
        Assert.Equal(0xAA, native.CopyDisplayPixels()[4 * ((native.PixelHeight / 2) * native.PixelWidth + native.PixelWidth / 2)]);
        EqualPixels(updated, pin.PinnedContent.Image);
    });

    [Fact]
    public void ClipboardOrOldPinPublishesOnSaveOnlyAndRetriesUseOneEntry() => Run(false, f =>
    {
        var pin = f.Pins.PinImage(f.Picture, CaptureProvenance.Create("https://example.com/one"));
        var original = pin.PinnedContent;
        using (var cancelled = f.Open(pin))
        {
            f.Bind(pin, cancelled).Close();
            Assert.Null(f.Pins.EditorFor(pin));
            Assert.Equal(0, f.Queue.Count);
        }
        using var edit = f.Open(pin);
        f.Commit.SaveAsPrompt = _ => null;
        Assert.False(Await(edit.CommitAsync(f.Result(EditorCommitAction.SaveAs))));
        Assert.True(Await(edit.CommitAsync(f.Result(EditorCommitAction.CopyToClipboard))));
        Assert.Equal(0, f.Queue.Count);
        var window = f.Bind(pin, edit);
        Controller(window.Editor).RotateDocument(1);
        f.Persistence.BeforeStagedFileCommit = (_, _) => throw new IOException("synthetic save failure");
        Save(window);
        Assert.False(window.WasCommitted);
        Assert.Same(original, pin.PinnedContent);
        f.Persistence.BeforeStagedFileCommit = null;
        f.CopySucceeds = false;
        Save(window);
        Assert.False(window.WasCommitted);
        // The library save succeeded. A separate clipboard failure leaves the editor
        // open for Retry Copy but must not strand the pin on the old revision.
        Assert.NotSame(original, pin.PinnedContent);
        Assert.Equal(f.Picture.PixelHeight, pin.PinnedContent.PixelWidth);
        Assert.Equal(PinCaptureLink.From(edit.Record!), pin.PinnedContent.CaptureLink);
        f.CopySucceeds = true;
        Save(window);
        Assert.True(window.WasCommitted);
        Assert.Equal(1, f.Queue.Count);
        Assert.Equal(f.Picture.PixelHeight, pin.PinnedContent.PixelWidth);
        Assert.Equal(PinCaptureLink.From(edit.Record!), pin.PinnedContent.CaptureLink);
        Assert.Equal(original.Provenance.Url, edit.Record!.SourcePageUrl);
        Assert.Equal(original.Provenance, pin.PinnedContent.Provenance);
        EqualPixels(f.Picture, ImageCodec.TryLoad(f.Queue.GetFilePath(edit.Record, CaptureFileNames.Original))!);
    });

    [Fact]
    public void VersionChangeWhileOpenForksTheDraftAndClosingThePinDoesNotReopenIt() => Run(false, f =>
    {
        var record = f.Persist();
        var pin = f.Pins.PinImage(f.Picture, link: PinCaptureLink.From(record));
        using var edit = f.Open(pin);
        var window = f.Bind(pin, edit);
        Controller(window.Editor).RotateDocument(1);
        using (var concurrent = f.Commit.BeginEditSession(record))
            Assert.True(Await(f.Commit.CommitAsync(record, f.Result(EditorCommitAction.Done), concurrent)));
        long revision = record.ContentRevision;
        pin.Close();
        Assert.Null(f.Pins.EditorFor(pin));
        Save(window);
        Assert.True(window.WasCommitted);
        Assert.Equal(2, f.Queue.Count);
        Assert.NotEqual(record.Id, edit.Record!.Id);
        Assert.Equal(revision, record.ContentRevision);
        Assert.Empty(f.Pins.SnapshotOpenPinWindows());
    });

    [Fact]
    public void TranslationDoesNotBecomeTheBaseAndRestartRestoresTheNewPixelsAndLink() => Run(false, f =>
    {
        var store = new PinSessionStore(f.Paths.PinSessionRoot, NullLogger.Instance);
        using (var service = f.Session(store))
        {
            Await(service.RestoreAsync());
            PinWindow pin = f.Pins.PinImage(f.Picture, link: new PinCaptureLink(Guid.NewGuid(), 0));
            pin.ApplyTranslation(PinContent.FromText(Solid(30, 20, 0xFA), "translated", false), false);
            Assert.True(pin.IsShowingTranslation);
            using var edit = f.Open(pin);
            Assert.Null(edit.Record);
            var window = f.Bind(pin, edit);
            EqualPixels(f.Picture, Await(window.Editor.RenderCurrentImageAsync()));
            Controller(window.Editor).RotateDocument(1);
            Save(window);
            Assert.False(pin.IsShowingTranslation);
            Assert.Equal(PinTranslationState.Available, pin.TranslationState);
            Assert.Null(pin.VisibleText);
            Assert.True(service.SaveNow().ManifestCommitted);
            var stored = Assert.Single(store.LoadDetailed().Pins).Pin;
            Assert.NotEqual(stored.Id, stored.CaptureId);
            Assert.Equal(edit.Record!.Id, stored.CaptureId);
            Assert.Equal(edit.Record.ContentRevision, stored.CaptureRevision);
        }
        f.Pins.CloseAllForExit();
        using var restore = f.Session(store);
        Await(restore.RestoreAsync());
        var restored = Assert.Single(f.Pins.SnapshotOpenPinWindows());
        Assert.Equal(f.Picture.PixelHeight, restored.PinnedContent.PixelWidth);
        var link = PinCaptureLink.From(Assert.Single(f.Queue.Records));
        Assert.Equal(link, restored.PinnedContent.CaptureLink);
        restored.Close();
        var reopened = Restore(f.Pins)!;
        Assert.Equal(link, reopened.PinnedContent.CaptureLink);
        using var linked = f.Open(reopened);
        Assert.Equal(link.Id, linked.Record!.Id);
    });

    [Fact]
    public void RequestingABoundEditorAgainKeepsTheSelectedToolItemHistoryAndZoom() => Run(false, f =>
    {
        var pin = f.Pins.PinImage(f.Picture);
        using var edit = f.Open(pin);
        var window = f.Bind(pin, edit);
        try
        {
            var controller = Controller(window.Editor);
            controller.Tool = EditorTool.Arrow;
            controller.PointerDown(new PointD(10, 10));
            controller.PointerUp(new PointD(80, 50));
            var arrow = Assert.Single(controller.Document.Items);
            controller.SetSelected(arrow);
            controller.DipPerPixel = 2.5;
            int history = controller.Undo.UndoCount;
            Assert.True(history > 0);
            AnnotationEditorWindow? broughtForward = null;
            f.Pins.EditRequested += requested => broughtForward = f.Pins.EditorFor(requested);
            Assert.True(pin.HandleKey(Key.E, ModifierKeys.Control));
            Assert.Same(window, broughtForward);
            var current = Controller(broughtForward!.Editor);
            Assert.Same(controller, current);
            Assert.Equal(EditorTool.Arrow, current.Tool);
            Assert.Same(arrow, current.Selected);
            Assert.Equal(history, current.Undo.UndoCount);
            Assert.Equal(2.5, current.DipPerPixel);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ConnectingAnAlreadyCroppedEditorUsesThePixelsAtTheTimeOfPinning(bool draft) => Run(false, f =>
    {
        var record = f.Persist();
        var pin = f.Pins.PinImage(f.Picture, link: PinCaptureLink.From(record));
        using var edit = f.Open(pin);
        var window = edit.CreateEditor(null, () => 1);
        window.CommitRequested = edit.CommitAsync;
        var controller = Controller(window.Editor);
        controller.CropDocument(new RectD(12, 8, 96, 64));
        if (draft)
        {
            var link = PinCaptureLink.From(record, window.Editor);
            Assert.NotNull(link.Draft);
            pin = f.Pins.PinImage(Await(window.Editor.RenderCurrentImageAsync()), link: link);
        }
        pin.PlaceInGroup(100, 200);
        var before = pin.GroupBounds;
        controller.CropDocument(new RectD(8, 4, 80, 56));
        f.Pins.BindEditor(window, pin);
        Save(window);
        Assert.True(window.WasCommitted);
        Assert.Equal(80, pin.PinnedContent.PixelWidth);
        Assert.Equal(Math.Round(100 + (draft ? 8d / 96 : 20d / 120) * before.Width), pin.Left);
        Assert.Equal(Math.Round(200 + (draft ? 4d / 64 : 12d / 80) * before.Height), pin.Top);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TenRealSavesAtTwoHundredFiftyPercentPreserveSourcePixelsAndNeverDrift(bool native) => Run(native, f =>
    {
        var work = new RectD(-14000, -14000, 6000, 6000);
        f.Pins.ReadPlacementMonitorForTest = () => new MonitorInfo("EDIT-OFFSCREEN", work, work, 96, false);
        f.Pins.BeforeShowForTest = p =>
        {
            p.ShowActivated = false;
            p.ReadWorkArea = _ => work;
        };
        f.Pins.ShowPinForTest = null;
        int unapplied = 0;
        f.Pins.SavedEditUnapplied += (_, _) => unapplied++;
        var pin = f.Pins.PinImage(f.Picture);
        if (pin.NativeWindowForTest is { } host)
        {
            host.LiveClipForTest = work;
            host.CompleteTransitions();
        }
        pin.ResizeInGroup(2.5);
        pin.PlaceInGroup(-12000, -12000);
        var initial = pin.GroupBounds;
        var handle = pin.Handle;
        var last = initial;
        for (int i = 0; i < 10; i++)
        {
            using var edit = f.Open(pin);
            if (i > 0) Assert.NotNull(edit.Context);
            var window = f.Bind(pin, edit);
            var controller = Controller(window.Editor);
            if (i == 0) controller.CropDocument(new RectD(12, 8, 96, 64));
            else if (i == 1) controller.CropDocument(new RectD(8, 4, 80, 56));
            else
            {
                controller.Tool = EditorTool.Arrow;
                controller.PointerDown(new PointD(6, 6 + i));
                controller.PointerUp(new PointD(65, 32 + i));
            }
            Save(window);
            Assert.True(window.WasCommitted);
            if (pin.NativeWindowForTest is { } light) Await(light.WaitForSettledAsync());
            else pin.UpdateLayout();
            Assert.Equal(handle, pin.Handle);
            Assert.Equal(native, pin.IsNativeHosted);
            Assert.Equal(2.5, pin.State.Zoom);
            Assert.Equal(PinCaptureLink.From(edit.Record!), pin.PinnedContent.CaptureLink);
            var bounds = pin.GroupBounds;
            double cropX = i == 0 ? 12 : 20, cropY = i == 0 ? 8 : 12;
            Assert.InRange(Math.Abs(bounds.Left - initial.Left - cropX * initial.Width / 120), 0, 1);
            Assert.InRange(Math.Abs(bounds.Top - initial.Top - cropY * initial.Height / 80), 0, 1);
            if (i >= 2) Assert.Equal(last, bounds);
            last = bounds;
        }
        Assert.Equal(0, unapplied);
        Assert.Single(f.Queue.Records);
        Assert.Equal(10, f.CopyAttempts);
    });

    [Fact]
    public void ExplicitlyResumingFromASiblingReplacesOnlyAClosedDestination() => Run(false, f =>
    {
        var record = f.Persist();
        var link = PinCaptureLink.From(record);
        var first = f.Pins.PinImage(f.Picture, link: link);
        var sibling = f.Pins.PinImage(f.Picture, link: link);
        using var edit = f.Open(first);
        var window = f.Bind(first, edit);
        Controller(window.Editor).CropDocument(new RectD(10, 5, 60, 40));
        var expected = Await(window.Editor.RenderCurrentImageAsync());
        int offered = 0, refreshed = 0;
        f.Pins.SavedEditUnapplied += (_, _) => offered++;
        sibling.ContentChanged += () => refreshed++;
        f.Pins.EditRequested += requested => f.Pins.BindEditor(window, requested);
        Assert.True(sibling.HandleKey(Key.E, ModifierKeys.Control));
        Assert.Null(f.Pins.EditorFor(sibling));
        first.Close();
        Assert.True(sibling.HandleKey(Key.E, ModifierKeys.Control));
        Assert.Same(window, f.Pins.EditorFor(sibling));
        Save(window);
        Assert.True(window.WasCommitted);
        Assert.Null(f.Pins.EditorFor(sibling));
        Assert.Equal(0, offered);
        Assert.Equal(1, refreshed);
        Assert.Same(sibling, Assert.Single(f.Pins.SnapshotOpenPinWindows()));
        Assert.Equal(PinCaptureLink.From(record), sibling.PinnedContent.CaptureLink);
        EqualPixels(expected, sibling.PinnedContent.Image);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedNativeRefreshOffersRecoveryOnlyIfTheWpfDestinationIsLost(bool closeDuringFallback) => Run(true, f =>
    {
        var pin = f.Pins.PinImage(f.Picture);
        Assert.True(pin.IsNativeHosted);
        using var edit = f.Open(pin);
        var window = f.Bind(pin, edit);
        Controller(window.Editor).CropDocument(new RectD(10, 5, 60, 40));
        var expected = Await(window.Editor.RenderCurrentImageAsync());
        var offered = new List<BitmapSource>();
        f.Pins.SavedEditUnapplied += (image, _) => offered.Add(image);
        pin.BeforeNativeEditRefreshForTest = () => throw new InvalidOperationException("fixture native refresh");
        int failures = 0;
        pin.NativeHostFailed += _ =>
        {
            failures++;
            if (closeDuringFallback) pin.Close();
        };
        Save(window);
        Assert.True(window.WasCommitted);
        Assert.Equal(1, failures);
        if (closeDuringFallback)
        {
            EqualPixels(expected, Assert.Single(offered));
            Assert.Empty(f.Pins.SnapshotOpenPinWindows());
            return;
        }
        Assert.Empty(offered);
        Assert.False(pin.IsNativeHosted);
        Assert.Same(pin, Assert.Single(f.Pins.SnapshotOpenPinWindows()));
        EqualPixels(expected, pin.PinnedContent.Image);
        EqualPixels(expected, Assert.IsAssignableFrom<BitmapSource>(pin.ResidentProbeImage.Source));
    });

    [Theory]
    [InlineData("closed")]
    [InlineData("replaced")]
    [InlineData("refresh-error")]
    public void ADetachedOrFailedDestinationOffersOneDurableImageAndDoesNotReopen(string scenario) => Run(false, f =>
    {
        var pin = f.Pins.PinImage(f.Picture);
        using var edit = f.Open(pin);
        var window = f.Bind(pin, edit);
        Controller(window.Editor).CropDocument(new RectD(10, 5, 60, 40));
        var expected = Await(window.Editor.RenderCurrentImageAsync());
        var offered = new List<(BitmapSource Image, PinCaptureLink Link)>();
        f.Pins.SavedEditUnapplied += (image, link) => offered.Add((image, link));
        var other = Solid(120, 80, 0xAB);
        if (scenario == "closed") pin.Close();
        else if (scenario == "replaced")
            Assert.True(f.Pins.ApplyEdit(pin, pin.PinnedContent.Picture, other, new PinCaptureLink(Guid.NewGuid(), 2)));
        else pin.ContentChanged += () => throw new InvalidOperationException("Synthetic refresh failure");
        Save(window);
        Assert.True(window.WasCommitted);
        var saved = Assert.Single(offered);
        EqualPixels(expected, saved.Image);
        Assert.Equal(PinCaptureLink.From(Assert.Single(f.Queue.Records)), saved.Link);
        Assert.Null(f.Pins.EditorFor(pin));
        if (scenario == "closed") Assert.Empty(f.Pins.SnapshotOpenPinWindows());
        else Assert.Same(pin, Assert.Single(f.Pins.SnapshotOpenPinWindows()));
        if (scenario == "replaced") EqualPixels(other, pin.PinnedContent.Image);
    });

    [Fact]
    public void RotatedCropMapsTheVisibleSourceAndAResizeWithoutMetadataKeepsTheVisibleCentre()
    {
        var change = new PinEditTransform(new PointD(20, 10), 0, new PointD(40, 20), 1, 200, 150);
        Assert.Equal(new PointD(75, 30), change.Map(new PointD(30, 25)));
        var work = new RectD(-1600, 0, 1600, 900);
        var before = new RectD(-1900, 100, 2000, 500);
        var position = PinWindow.EditedPictureOrigin(before, new Size(800, 200), new Size(1000, 240),
            new Size(2500, 600), work, null);
        Assert.Equal(new PointD(-2175, 50), position);
    }

    [Fact]
    public void ResizingClampsToWorkAreaWithoutShrinkingOversizeImages()
    {
        var work = new RectD(-1600, 80, 1600, 900);
        Assert.Equal((-700d, 230d), PinWindow.FitEditedPicture(-700, 230, 400, 500, work));
        Assert.Equal((-400d, 480d), PinWindow.FitEditedPicture(-120, 850, 400, 500, work));
        Assert.Equal((-1600d, 80d), PinWindow.FitEditedPicture(-200, 850, 2000, 1800, work));
    }

    private static void Save(AnnotationEditorWindow window)
    {
        window.Editor.SaveAndClose();
        EditorPinCommandTests.PumpUntil(() => !window.Editor.IsCommitInProgress);
    }

    private static void Run(bool native, Action<Fixture> body) => StaTestHost.Run(() =>
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
        try { using var fixture = new Fixture(native); body(fixture); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    });

    private sealed class NoFocus : IPinSelectionFocus
    {
        public bool IsActive(PinWindow owner) => false;
        public void Enter(PinWindow owner, PinTextSelectionView selection) { }
        public void Restore(PinWindow owner) { }
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = OwnedTestDirectory.Create("pin-image-edit-");
        private readonly AppSettings _settings = new();
        internal readonly BitmapSource Picture = Solid(120, 80, 0x30);
        internal readonly AppPaths Paths;
        internal readonly CaptureQueue Queue;
        internal readonly CapturePersistenceService Persistence;
        internal readonly CaptureCommitService Commit;
        internal readonly PinManager Pins;
        internal bool CopySucceeds = true;
        internal int CopyAttempts;

        internal Fixture(bool native)
        {
            _settings.Pin.RestoreOpenPinsOnLaunch = true;
            _settings.Pin.LightweightImagePins = native;
            Paths = AppPaths.CreateForRoot(_root);
            Queue = new CaptureQueue(Paths, _settings.Queue, NullLogger<CaptureQueue>.Instance);
            Persistence = new CapturePersistenceService(Queue, Paths, () => _settings.Queue,
                NullLogger<CapturePersistenceService>.Instance);
            Commit = new CaptureCommitService(Persistence, () => _settings, () => Paths,
                NullLogger<CaptureCommitService>.Instance, (_, _) =>
                {
                    CopyAttempts++;
                    return Task.FromResult(CopySucceeds);
                });
            Pins = new PinManager(() => _settings.Pin, NullLogger.Instance)
            {
                ShowPinForTest = static (_, _) => { },
                ActivatePinForTest = static _ => { },
            };
        }

        internal PinSessionService Session(PinSessionStore store) =>
            new(Pins, store, () => _settings.Pin, Dispatcher.CurrentDispatcher, NullLogger.Instance);

        internal CaptureRecord Persist() => Persistence.PersistOriginal(Picture, 1, "", "");

        internal PinImageEdit Open(PinWindow pin) => Await(PinImageEdit.OpenAsync(pin.PinnedContent, Queue,
            Commit, Persistence, new GalleryReeditLoader(Queue, NullLogger<GalleryReeditLoader>.Instance)));

        internal AnnotationEditorWindow Bind(PinWindow pin, PinImageEdit edit)
        {
            var editor = edit.CreateEditor(null, () => _settings.Queue.ImageRetentionHours);
            editor.CommitRequested = edit.CommitAsync;
            editor.DraftRecordSource = () => edit.DraftRecord;
            Pins.BindEditor(editor, pin);
            return editor;
        }

        internal AnnotationEditingResult Result(EditorCommitAction action)
        {
            var bounds = new RectD(0, 0, Picture.PixelWidth, Picture.PixelHeight);
            return new AnnotationEditingResult(new FrozenFrame(Picture, bounds, null, 0), bounds, Picture,
                AnnotationDocument.CreateFor(Picture.PixelWidth, Picture.PixelHeight), action,
                new Dictionary<string, BitmapSource>(), new Dictionary<string, string>());
        }

        public void Dispose()
        {
            Pins.CloseAllForExit();
            OwnedTestDirectory.Delete(_root);
        }
    }
}
