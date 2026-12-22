using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Editing;
using MyCapture.App.Recording;
using MyCapture.Core.Recording;
using MyCapture.Core.Storage;
using MyCapture.Platform.Display;
using MyCapture.Platform.Recording;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// An export can take minutes. While its dialog is open only the editor it belongs to waits: pins,
/// the library and new captures stay usable, and closing that editor or the app stops the export
/// before anything else.
/// </summary>
public sealed class VideoExportLockTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    [Fact]
    public void AnOpenExportLocksItsEditorAndNothingElse() => WithEditor((editor, _) =>
    {
        var pin = new Window
        {
            Width = 120, Height = 80, Left = -10_000, Top = -10_000, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
        };
        pin.Show();
        try
        {
            VideoExportDialog dialog = OpenExport(editor);

            Assert.True(dialog.IsVisible && WindowForeground.IsEnabled(dialog));
            Assert.False(WindowForeground.IsEnabled(editor));
            Assert.True(WindowForeground.IsEnabled(pin), "A window that has nothing to do with the export must keep its input.");
            Assert.False(editor.IsCaptureBusy, "An open export must not keep a new capture or recording from starting.");
            // A command that brings the editor forward lands on the dialog it waits for.
            Assert.Same(dialog, WindowForeground.WaitingDialog(editor));

            // Windows hands the input to the owner only if the owner takes it before the dialog is gone.
            bool? unlockedFirst = null;
            dialog.IsVisibleChanged += (_, _) => unlockedFirst ??= WindowForeground.IsEnabled(editor);
            bool closed = false;
            dialog.Closed += (_, _) => closed = true;
            dialog.Close();
            PumpUntil(() => closed);
            Assert.True(unlockedFirst);
            Assert.True(WindowForeground.IsEnabled(editor));

            VideoExportDialog next = OpenExport(editor);
            Assert.NotSame(dialog, next);
            closed = false;
            next.Closed += (_, _) => closed = true;
            next.Close();
            PumpUntil(() => closed);
        }
        finally { pin.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosingTheEditorStopsTheExportThenAsksAboutTheEdits(bool stay) => WithEditor((editor, folder) =>
    {
        List<string> order = Observe(editor, stay ? EditorCloseChoice.Cancel : EditorCloseChoice.DontSave);
        (VideoExportDialog dialog, Task export, string destination) = StartExport(editor, folder, order);

        editor.MarkUserCloseRequestedForTest();
        editor.Close();

        Assert.True(editor.IsVisible, "The editor holds the recording the export is reading, so it closes last.");
        PumpUntil(() => export.IsCompleted && order.Contains(stay ? "asked" : "editor closed"));
        Assert.Equal(stay ? ["export closed", "asked"] : ["export closed", "asked", "editor closed"], order);
        AssertNothingWasLeftBehind(folder, destination);
        if (!stay) return;
        Assert.True(editor.IsVisible && WindowForeground.IsEnabled(editor) && !editor.IsCaptureBusy,
            "Staying gives the editor back.");
        Assert.False(dialog.IsVisible);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AppExitStopsTheExportThenAsksOnceAndClosesTheEditor(bool closingAlready) => WithEditor((editor, folder) =>
    {
        List<string> order = Observe(editor, EditorCloseChoice.DontSave);
        (_, Task export, string destination) = StartExport(editor, folder, order);
        if (closingAlready)
        {
            editor.MarkUserCloseRequestedForTest();
            editor.Close();
        }

        Task<bool> exit = editor.PrepareForAppExitAsync();

        PumpUntil(() => exit.IsCompleted && export.IsCompleted);
        Assert.True(exit.Result, "The app may exit once the export stopped and the editor closed.");
        PumpUntil(() => order.Contains("editor closed"));
        Assert.Equal(["export closed", "asked", "editor closed"], order);
        AssertNothingWasLeftBehind(folder, destination);
    });

    [Fact]
    public void ADialogThatCannotBeShownGivesItsOwnerBack() => StaTestHost.Run(() =>
    {
        var owner = new Window
        {
            Width = 120, Height = 80, Left = -10_000, Top = -10_000, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.Manual,
        };
        owner.Show();
        try
        {
            var dialog = new Window { Owner = owner, ShowActivated = false, ShowInTaskbar = false };
            dialog.SourceInitialized += (_, _) => throw new InvalidOperationException("fixture");

            Assert.Throws<InvalidOperationException>(() => WindowForeground.ShowOverOwner(dialog));

            Assert.True(WindowForeground.IsEnabled(owner));
        }
        finally { owner.Close(); }
    });

    [Fact]
    public void AnOwnerWaitsUntilTheLastOfItsDialogsHasClosed() => StaTestHost.Run(() =>
    {
        Window owner = OffScreen(null);
        owner.Show();
        try
        {
            Window first = OffScreen(owner), second = OffScreen(owner);
            bool stay = true;
            first.Closing += (_, e) => e.Cancel = stay;
            Task firstClosed = WindowForeground.ShowOverOwnerAsync(first), secondClosed = WindowForeground.ShowOverOwnerAsync(second);
            Assert.False(WindowForeground.IsEnabled(owner));

            first.Close();
            Assert.True(first.IsVisible && !firstClosed.IsCompleted);
            second.Close();
            Assert.True(secondClosed.IsCompleted);
            Assert.False(WindowForeground.IsEnabled(owner), "A dialog that stays open still has its owner waiting.");

            stay = false;
            first.Close();
            Assert.True(firstClosed.IsCompleted);
            Assert.True(WindowForeground.IsEnabled(owner));

            // The count starts over: the next dialog locks and unlocks on its own.
            Window next = OffScreen(owner);
            WindowForeground.ShowOverOwner(next);
            Assert.False(WindowForeground.IsEnabled(owner));
            next.Close();
            Assert.True(WindowForeground.IsEnabled(owner));
        }
        finally { owner.Close(); }

        static Window OffScreen(Window? over) => new()
        {
            Owner = over, Width = 120, Height = 80, Left = -10_000, Top = -10_000, ShowActivated = false,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual,
        };
    });

    /// <summary>Gives the editor an unsaved edit and notes what closes and what is asked, in order.</summary>
    private static List<string> Observe(VideoEditorWindow editor, EditorCloseChoice answer)
    {
        var order = new List<string>();
        var document = (VideoEditDocument)typeof(VideoEditorWindow)
            .GetField("_editDocument", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(editor)!;
        document.TextOverlays.Add(new TimedTextOverlay { StartMs = 0, EndMs = 500, Text = "unsaved" });
        Assert.True(editor.HasUnsavedEditsForTest);
        editor.UnsavedEditsPromptForTest = () => { order.Add("asked"); return answer; };
        editor.Closed += (_, _) => order.Add("editor closed");
        return order;
    }

    private static (VideoExportDialog Dialog, Task Export, string Destination) StartExport(
        VideoEditorWindow editor, string folder, List<string> order)
    {
        VideoExportDialog dialog = OpenExport(editor);
        dialog.Closed += (_, _) => order.Add("export closed");
        string destination = Path.Combine(folder, "exported.mp4");
        dialog.DestinationChooserForTest = () => destination;
        Task export = dialog.ExportAsync();
        Assert.True(dialog.IsExporting, dialog.StatusText);
        return (dialog, export, destination);
    }

    private static void AssertNothingWasLeftBehind(string folder, string destination)
    {
        Assert.False(File.Exists(destination), "An export that was stopped leaves no file under the chosen name.");
        Assert.Empty(Directory.GetFiles(folder, ".export-*"));
    }

    /// <summary>Opens the export with its shortcut, which must return while the dialog stays open.</summary>
    private static VideoExportDialog OpenExport(VideoEditorWindow editor)
    {
        bool returned = false;
        bool held = false;
        // A modal dialog would run the dispatcher inside the call below and never come back.
        _ = editor.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            if (returned) return;
            held = true;
            foreach (VideoExportDialog open in editor.OwnedWindows.OfType<VideoExportDialog>()) open.Close();
        }));
        Assert.True(editor.HandleShortcut(Key.S, ModifierKeys.Control | ModifierKeys.Shift));
        returned = true;
        Assert.False(held, "The export dialog kept every window of the app waiting.");
        return Assert.Single(editor.OwnedWindows.OfType<VideoExportDialog>());
    }

    private static void WithEditor(Action<VideoEditorWindow, string> body) => StaTestHost.Run(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        string folder = OwnedTestDirectory.Create("video-export-lock-");
        VideoEditorWindow? editor = null;
        bool closed = false;
        try
        {
            string clip = Path.Combine(folder, "clip.mp4");
            FrameIndexClip.Encode(clip, 320, 240, 15, FrameIndexClip.Constant(15, 30));
            editor = new VideoEditorWindow(new RecordingResult(clip, 2_000, 15, 30, 320, 240), AppPaths.CreateForRoot(folder),
                NullLoggerFactory.Instance, pointerMonitor: MonitorEnumerator.GetAll().First(monitor => monitor.IsPrimary))
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -10_000,
                Top = -10_000,
                ShowActivated = false,
                ShowInTaskbar = false,
            };
            editor.Closed += (_, _) => closed = true;
            VideoEditorWindow opened = editor;
            editor.Show();
            PumpUntil(() => opened.IsMediaReadyForTest || opened.HasMediaFailedForTest);
            Assert.True(editor.IsMediaReadyForTest, "The editor did not become ready: " + editor.MediaFailureForTest);

            body(editor, folder);
        }
        finally
        {
            if (editor is not null && !closed)
            {
                editor.Close();
                PumpUntil(() => closed);
            }

            OwnedTestDirectory.Delete(folder);
        }
    });

    private static void PumpUntil(Func<bool> done)
    {
        var frame = new DispatcherFrame();
        var limit = System.Diagnostics.Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
        timer.Tick += (_, _) => { if (done() || limit.Elapsed > Limit) frame.Continue = false; };
        timer.Start();
        Dispatcher.PushFrame(frame);
        timer.Stop();
        Assert.True(done(), "The windows did not settle in time.");
    }
}
