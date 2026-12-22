using System.IO;
using System.Windows;
using System.Windows.Threading;
using MyCapture.App.Diagnostics;
using MyCapture.App.Gallery;
using MyCapture.App.Recording;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Queue;
using MyCapture.Core.Themes;
using Xunit;

namespace MyCapture.App.Tests;

public sealed partial class SettingsThemePreviewTests
{
    /// <summary>
    /// Every recording and most pictures are edited from the library. Its editors keep the library
    /// itself waiting, never the pins, so an export that takes minutes leaves them usable.
    /// </summary>
    [Fact]
    public Task LibraryEditors_KeepOnlyTheLibraryWaiting() =>
        RunIsolated(nameof(LibraryEditors_KeepOnlyTheLibraryWaiting), () =>
        {
            var application = CreateLibraryMotionApplication();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            using var language = UiText.UseLanguage("ko-KR");
            ThemeService.Apply(AppTheme.GlassLight);
            EvidenceLibrary library = CreateEvidenceLibrary(3, "mc-library-editors-");
            GalleryWindow window = library.Window;
            var pin = new Window
            {
                Width = 120, Height = 80, Left = -10_000, Top = -10_000, ShowActivated = false, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual,
            };
            ResidentProbeWindowHook.SourceInitialized = MoveOffScreen;
            try
            {
                window.Show();
                SettleLibrary(window);
                pin.Show();

                Window first = Open(library.Records[0].Id);
                Assert.IsType<GalleryEditorWindow>(first);
                AssertOnlyTheLibraryWaits(first);
                Assert.Same(first, WindowForeground.WaitingDialog(window));

                // A result card or a pin can open another capture; the library then waits for both.
                Window second = Open(library.Records[1].Id);
                AssertOnlyTheLibraryWaits(first, second);
                first.Close();
                SettleLibrary(window);
                AssertOnlyTheLibraryWaits(second);
                second.Close();
                Assert.True(WindowForeground.IsEnabled(window), "The library must take the input before the editor is gone.");
                SettleLibrary(window);

                // The first capture's edit ended with its window: it opens again.
                Window again = Open(library.Records[0].Id);
                again.Close();
                SettleLibrary(window);

                var recording = new CaptureRecord
                {
                    MediaKind = CaptureMediaKind.Video, RelativeDirectory = Guid.NewGuid().ToString("N"),
                    Width = 64, Height = 64, DurationMs = 3000, Title = "Recording",
                };
                Directory.CreateDirectory(library.Queue.GetDirectory(recording));
                _ = RecordingAudioEditingTests.Encode(library.Queue.GetFilePath(recording, CaptureFileNames.VideoSource), 0);
                library.Queue.Add(recording);
                Window video = Open(recording.Id);
                Assert.IsType<VideoEditorWindow>(video);
                AssertOnlyTheLibraryWaits(video);
                video.Close();
                Assert.True(WindowForeground.IsEnabled(window));
                SettleLibrary(window);
                Assert.Empty(window.OwnedWindows);
            }
            finally
            {
                ResidentProbeWindowHook.SourceInitialized = null;
                pin.Close();
                window.CloseForExit();
                application.Shutdown();
            }

            Window Open(Guid id)
            {
                Window[] before = [.. window.OwnedWindows.Cast<Window>()];
                window.OpenCapture(id, edit: true);
                PumpLibraryUntil(window, () => window.OwnedWindows.Count > before.Length, "editor");
                Window opened = window.OwnedWindows.Cast<Window>().Except(before).Single();
                MoveOffScreen(opened);
                SettleLibrary(window);
                return opened;
            }

            void AssertOnlyTheLibraryWaits(params Window[] editors)
            {
                Assert.False(WindowForeground.IsEnabled(window), "The library waits for the editors opened from it.");
                Assert.All(editors.Append(pin), usable => Assert.True(WindowForeground.IsEnabled(usable), usable.Title));
            }

            static void MoveOffScreen(Window opened) => (opened.Left, opened.Top) = (-10_000, -10_000);
        });
}
