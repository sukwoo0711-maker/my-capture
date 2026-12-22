using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MyCapture.App.Gallery;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Queue;
using MyCapture.Core.Themes;
using Xunit;

namespace MyCapture.App.Tests;

public sealed partial class SettingsThemePreviewTests
{
    [Fact]
    public Task LibraryDrags_StartAtOnce_AndCopyOnlyWhatLeavesTheLibrary() =>
        RunIsolated(nameof(LibraryDrags_StartAtOnce_AndCopyOnlyWhatLeavesTheLibrary), () =>
        {
            var application = CreateLibraryMotionApplication();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            using var language = UiText.UseLanguage("ko-KR");
            ThemeService.Apply(AppTheme.GlassLight);
            EvidenceLibrary library = CreateEvidenceLibrary(4, "mc-library-drag-out-");
            GalleryWindow window = library.Window;
            GalleryViewModel vm = library.ViewModel;
            try
            {
                foreach (CaptureRecord record in library.Records)
                    File.Copy(library.Queue.GetFilePath(record, CaptureFileNames.Original),
                        library.Queue.GetFilePath(record, CaptureFileNames.Rendered));
                window.Show();
                SettleLibrary(window);
                CaptureFolder folder = PumpUiTask(window, () => library.Queue.CreateFolderAsync("Review"));
                int copied = 0;
                window.DragExport.StagedFileForTest = _ => Interlocked.Increment(ref copied);

                // Moving a named capture into a folder: the drag runs before, and without, any copy.
                CaptureRecord moved = library.Records[0];
                bool ran = false;
                vm.Select(moved.Id);
                window.DragPointerForTest = () => new Point(40, 40);
                window.DragLoopForTest = data =>
                {
                    ran = true;
                    RaiseDragPointerMove(window);
                    Assert.True(data.GetDataPresent(DataFormats.FileDrop));
                    DropInLibrary(window, data);
                    return DragDropEffects.Copy;
                };
                window.DragSelectedCaptures();
                Assert.True(ran);
                PumpLibraryUntil(window, () => library.Queue.Remove(moved.Id), "the moved capture is released");
                Assert.Equal(0, Volatile.Read(ref copied));

                // Leaving the window starts the copy while the drag goes on; the target then gets the file.
                CaptureRecord dropped = library.Records[1];
                string[] files = [];
                vm.Select(dropped.Id);
                window.DragPointerForTest = () => new Point(-50, 40);
                window.DragLoopForTest = data =>
                {
                    Assert.Equal(0, Volatile.Read(ref copied));
                    RaiseDragPointerMove(window);
                    PumpLibraryUntil(window, () => Volatile.Read(ref copied) == 1, "the copy starts outside the window");
                    files = Assert.IsType<string[]>(data.GetData(DataFormats.FileDrop));
                    return DragDropEffects.Copy;
                };
                window.DragSelectedCaptures();
                PumpLibraryUntil(window, () => library.Queue.Remove(dropped.Id), "the dropped capture is released");
                Assert.True(File.Exists(Assert.Single(files)));

                // A whole folder leaves the same way.
                Assert.Equal(1, PumpUiTask(window, () => library.Queue.MoveCapturesAsync([library.Records[2].Id], folder.Id)));
                window.RefreshFromQueue();
                GalleryFolderNode node = vm.FolderRoots.Single(item => item.FolderId == folder.Id);
                window.DragLoopForTest = data =>
                {
                    Assert.Equal(folder.Id, ((GalleryFolderDragPayload)data.GetData(GalleryFolderDragPayload.Format, false)!).FolderId);
                    files = Assert.IsType<string[]>(data.GetData(DataFormats.FileDrop));
                    return DragDropEffects.Copy;
                };
                window.DragFolderOut(node);
                Assert.Single(Directory.EnumerateFiles(Assert.Single(files), "*.png", SearchOption.AllDirectories));

                // A copy that cannot be made is explained once the drag is over.
                TestRecycleBin.DeleteFile(library.Queue.GetFilePath(library.Records[3], CaptureFileNames.Rendered));
                vm.Select(library.Records[3].Id);
                window.DragLoopForTest = data =>
                    data.GetData(DataFormats.FileDrop) is null ? DragDropEffects.None : DragDropEffects.Copy;
                window.DragSelectedCaptures();
                var status = (TextBlock)window.FindName("LibraryActionStatus");
                PumpLibraryUntil(window, () => KoreanWordWrap.Strip(status.Text),
                    text => text?.Contains(UiText.Get("Folder410.ExportMissing"), StringComparison.Ordinal) == true, "the reason is shown");
            }
            finally
            {
                window.CloseForExit();
                application.Shutdown();
            }
        });

    [Fact]
    public Task LibraryDrags_FilesReadInPassing_GoWhenNothingIsDropped() =>
        VerifyDraggedFiles(nameof(LibraryDrags_FilesReadInPassing_GoWhenNothingIsDropped), DragDropEffects.None, kept: false);

    [Fact]
    public Task LibraryDrags_FilesOfADrop_StayForTheTargetToRead() =>
        VerifyDraggedFiles(nameof(LibraryDrags_FilesOfADrop_StayForTheTargetToRead), DragDropEffects.Copy, kept: true);

    [Fact]
    public Task LibraryDrags_FilesAskedForAtTheDrop_StayWhateverTheTargetAnswers() =>
        VerifyDraggedFiles(nameof(LibraryDrags_FilesAskedForAtTheDrop_StayWhateverTheTargetAnswers), DragDropEffects.None,
            kept: true, readAtDrop: true);

    // Unless told otherwise the target reads the files as soon as the pointer enters it, as browsers do; then
    // only the result tells whether they were dropped there.
    private static Task VerifyDraggedFiles(string name, DragDropEffects taken, bool kept, bool readAtDrop = false) =>
        RunIsolated(name, () =>
    {
        var application = CreateLibraryMotionApplication();
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        ThemeService.Apply(AppTheme.GlassLight);
        EvidenceLibrary library = CreateEvidenceLibrary(2, "mc-library-drag-result-");
        GalleryWindow window = library.Window;
        try
        {
            // One capture has a title and one has none; they are staged differently.
            Assert.Equal([true, false], library.Records.Select(record => record.Title.Length > 0));
            foreach (CaptureRecord record in library.Records)
                File.Copy(library.Queue.GetFilePath(record, CaptureFileNames.Original),
                    library.Queue.GetFilePath(record, CaptureFileNames.Rendered));
            window.Show();
            SettleLibrary(window);
            window.DragPointerForTest = () => new Point(-50, 40);
            foreach (CaptureRecord record in library.Records)
            {
                string file = string.Empty;
                window.DragLoopForTest = data =>
                {
                    if (readAtDrop) RaiseDragStep(window, DragDropKeyStates.None);
                    file = Assert.Single(Assert.IsType<string[]>(data.GetData(DataFormats.FileDrop)));
                    Assert.True(File.Exists(file));
                    if (!readAtDrop) RaiseDragStep(window, DragDropKeyStates.None);
                    return taken;
                };
                library.ViewModel.Select(record.Id);
                window.DragSelectedCaptures();
                PumpLibraryUntil(window, () => library.Queue.Remove(record.Id), "the dragged capture is released");
                Assert.Equal(kept, File.Exists(file));
            }
        }
        finally
        {
            window.CloseForExit();
            application.Shutdown();
        }
    });

    // The system creates these for every step of a drag, so they have no public constructor.
    private static void RaiseDragPointerMove(GalleryWindow window) => RaiseDragStep(window, DragDropKeyStates.LeftMouseButton);

    private static void RaiseDragStep(GalleryWindow window, DragDropKeyStates keys)
    {
        var step = (QueryContinueDragEventArgs)Activator.CreateInstance(typeof(QueryContinueDragEventArgs),
            BindingFlags.Instance | BindingFlags.NonPublic, null, [false, keys], null)!;
        step.RoutedEvent = DragDrop.QueryContinueDragEvent;
        window.RaiseEvent(step);
    }

    private static void DropInLibrary(GalleryWindow window, DataObject data)
    {
        var drop = (DragEventArgs)Activator.CreateInstance(typeof(DragEventArgs), BindingFlags.Instance | BindingFlags.NonPublic,
            null, [data, DragDropKeyStates.None, DragDropEffects.Copy, window, new Point(40, 40)], null)!;
        drop.RoutedEvent = DragDrop.DropEvent;
        ((FrameworkElement)window.FindName("LibraryRoot")).RaiseEvent(drop);
    }
}
