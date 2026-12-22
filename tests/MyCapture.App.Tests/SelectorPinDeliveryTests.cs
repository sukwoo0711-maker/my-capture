using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Capture;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.App.Pinning;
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
/// F3 in the selector: the pin opens on the turn after the save and the copy have started and waits for
/// neither. A source read later reaches that same pin, and a failed save leaves the pin open.
/// </summary>
public sealed class SelectorPinDeliveryTests : KoreanCaptionTest
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly RectD Desktop = new(-12000, -12000, 1600, 1000);
    private static readonly MonitorInfo Screen = new("TEST", Desktop, Desktop, 96, false);
    private static readonly RectD Region = new(100, 60, 64, 48);

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ThePinOpensWhileTheSaveAndTheCopyStillRun(bool lightweight, bool title) => Run(lightweight, (shell, pins) =>
    {
        shell.Settings.Export.ShowSourceWindowTitle = title;
        using var held = new HeldDelivery(shell);
        Task delivery = held.Start(Selection(shell));
        Assert.Empty(pins.SnapshotOpenPinWindows());

        // One turn: the selector closes first, and nothing of the save or the copy is waited for. Only a window
        // title drawn into the picture takes its own thread.
        if (title) shell.PumpUntil(() => pins.Count > 0);
        else shell.RunSendTurn();
        PinWindow pin = Assert.Single(pins.SnapshotOpenPinWindows());
        Assert.Equal(lightweight, pin.IsNativeHosted);
        Assert.Equal(1, pin.State.Zoom);
        Assert.False(delivery.IsCompleted);
        Assert.Empty(shell.Queue.Records);
        Assert.Equal(1, shell.CopyCalls);
        PinCaptureLink link = Assert.IsType<PinCaptureLink>(pin.PinnedContent.CaptureLink);

        held.ReleaseSave();
        held.Copy.SetResult(true);
        shell.Wait(delivery);
        // One capture: one library item, one copy, and the pin already open belongs to that item.
        CaptureRecord saved = Assert.Single(shell.Queue.Records);
        Assert.Same(pin, Assert.Single(pins.SnapshotOpenPinWindows()));
        Assert.Equal(1, shell.CopyCalls);
        Assert.Equal(saved.Id, link.Id);
        Assert.True(GalleryImageEdit.Matches(shell.Queue, saved, link.Revision));
        Assert.Equal(CaptureProvenance.FromRecord(saved), pin.Provenance);
        Assert.Null(shell.Card);
        Assert.Empty(shell.Notices);
        // The pin counts as this use, once.
        Assert.False(shell.Settings.StoreRating.LastCaptureFailed);
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ASourceReadLaterReachesTheOpenPinAndTheLibraryItem(bool lightweight, bool beforeTheSave) => Run(lightweight, (shell, pins) =>
    {
        const string Page = "https://example.com/spec";
        using var held = new HeldDelivery(shell);
        var read = new TaskCompletionSource<CaptureSelectionSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task delivery = held.Start(Selection(shell, read.Task));
        shell.RunSendTurn();
        PinWindow pin = Assert.Single(pins.SnapshotOpenPinWindows());
        Assert.Equal(string.Empty, pin.Provenance.Url);
        PinHoverBar bar = pin.CreateHoverBarForTest();

        var source = new CaptureSelectionSource("Specification", Page, CaptureSourceDetails.Empty);
        if (beforeTheSave) read.SetResult(source);
        else
        {
            held.ReleaseSave();
            held.Copy.SetResult(true);
            shell.Wait(delivery);
            read.SetResult(source);
        }
        shell.PumpUntil(() => pin.Provenance.Url == Page);
        Assert.Equal(Visibility.Visible, bar.SourceButton.Visibility);

        held.ReleaseSave();
        held.Copy.TrySetResult(true);
        shell.Wait(delivery);
        CaptureRecord saved = Assert.Single(shell.Queue.Records);
        shell.Wait(shell.SourceBackfill);
        Assert.Equal(Page, saved.SourcePageUrl);
        Assert.Same(pin, Assert.Single(pins.SnapshotOpenPinWindows()));
        Assert.Equal(CaptureProvenance.FromRecord(saved).Url, pin.Provenance.Url);
        // The late source changes no pixels, so the pin still edits this item.
        Assert.Equal(saved.Id, pin.PinnedContent.CaptureLink?.Id);
        Assert.True(GalleryImageEdit.Matches(shell.Queue, saved, pin.PinnedContent.CaptureLink!.Value.Revision));
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFailedSaveKeepsThePinOpenAndSaysWhy(bool lightweight) => Run(lightweight, (shell, pins) =>
    {
        shell.Persistence.BeforeRecordMetadataCommit = _ => throw new IOException("synthetic library save failure");
        shell.Wait(shell.Select(Selection(shell)));

        PinWindow pin = Assert.Single(pins.SnapshotOpenPinWindows());
        Assert.False(pin.IsClosed);
        Assert.Equal(UiText.Get("Text_4033027EAEDB"), Assert.Single(shell.Notices).Title);
        // The recovery editor still opens on the untouched original.
        Assert.Null(shell.CurrentRecord);
        Assert.NotNull(shell.PendingRecord);
        Assert.NotNull(shell.App.EditorWrite?.RecoveryOriginal);
        Assert.True(shell.Settings.StoreRating.LastCaptureFailed);
    });

    [Fact]
    public void EditingAPinWhoseCaptureIsStillBeingSavedSaysSo() => Run(false, (shell, pins) =>
    {
        using ThemedShellPresenter presenter = Presenter();
        shell.UseReceiptPresenter(presenter);
        shell.Set("_reeditLoader", new GalleryReeditLoader(shell.Queue, NullLogger<GalleryReeditLoader>.Instance));
        shell.Set("_openingPinEditors", new HashSet<PinWindow>());
        using var held = new HeldDelivery(shell);
        Task delivery = held.Start(Selection(shell));
        shell.RunSendTurn();
        PinWindow pin = Assert.Single(pins.SnapshotOpenPinWindows());

        // Its capture is on its way to the library: an editor opened now would save a second item.
        typeof(App).GetMethod("EditPin", Flags)!.Invoke(shell.App, [pin]);
        shell.PumpUntil(() => presenter.NotificationForTest.Open);
        Assert.Contains(UiText.Get("Text_E20E28D53DCE"), Texts(presenter.NotificationWindowForTest!));
        Assert.Null(pins.EditorFor(pin));

        held.ReleaseSave();
        held.Copy.SetResult(true);
        shell.Wait(delivery);
        Assert.Single(shell.Queue.Records);
    });

    internal static CaptureSelectionCompletedEventArgs Selection(Shell shell, Task<CaptureSelectionSource>? pending = null, bool pin = true)
    {
        var frame = new FrozenFrame(shell.Frame.Bitmap, new RectD(Desktop.Left + 200, Desktop.Top + 200, 320, 200), Screen, 0);
        return new(frame, Region, ScreenCaptureEngine.Crop(frame, Region), "CaptureService.cs - Visual Studio Code")
        {
            PinRequested = pin,
            PendingSource = pending,
        };
    }

    internal static ThemedShellPresenter Presenter() => new(() => false) { NotificationMonitor = () => Screen, MonitorOfWindow = _ => Screen };

    internal static IReadOnlyList<string> Texts(DependencyObject root)
    {
        var texts = new List<string>();
        void Walk(object node)
        {
            if (node is TextBlock block) texts.Add(KoreanWordWrap.Strip(block.Text));
            if (node is DependencyObject parent)
                foreach (object child in LogicalTreeHelper.GetChildren(parent)) Walk(child);
        }
        Walk(root);
        return texts;
    }

    internal static void Run(bool lightweight, Action<Shell, PinManager> body) => StaTestHost.Run(() =>
    {
        var scale = NativePinWindow.ReadWindowScaleForTest;
        NativePinWindow.ReadWindowScaleForTest = _ => null;
        using var shell = new Shell();
        var pins = new PinManager(() => new PinSettings { LightweightImagePins = lightweight }, NullLogger.Instance)
        {
            ActivatePinForTest = _ => { },
            BeforeShowForTest = pin =>
            {
                pin.ShowActivated = false;
                pin.ReadWorkArea = _ => Desktop;
                pin.DragDesktopForTest = () => Desktop;
            },
            ReadRestoreMonitorsForTest = () => [Screen],
            ReadPlacementMonitorForTest = () => Screen,
        };
        shell.UsePins(pins);
        try { body(shell, pins); }
        finally
        {
            pins.CloseAllForExit();
            NativePinWindow.ReadWindowScaleForTest = scale;
        }
    });

    /// <summary>One capture whose first disk step and whose copy wait until the test lets them go on.</summary>
    private sealed class HeldDelivery : IDisposable
    {
        private readonly Shell _shell;
        private readonly ManualResetEventSlim _save = new();
        private Task _delivery = Task.CompletedTask;

        internal HeldDelivery(Shell shell)
        {
            _shell = shell;
            shell.CopyResult = Copy.Task;
            // The disk steps run on the save's own thread.
            shell.Persistence.OriginalStageCompleted = (_, stage, _) =>
            {
                if (stage == "directory") _save.Wait(TimeSpan.FromSeconds(20));
            };
        }

        internal TaskCompletionSource<bool> Copy { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task Start(CaptureSelectionCompletedEventArgs selection) => _delivery = _shell.Select(selection);

        internal void ReleaseSave() => _save.Set();

        public void Dispose()
        {
            ReleaseSave();
            Copy.TrySetResult(true);
            _shell.PumpUntil(() => _delivery.IsCompleted, throwOnTimeout: false);
        }
    }
}
