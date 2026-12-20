using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using MyCapture.App.Diagnostics;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Themes;
using MyCapture.Tests;
using Xunit;

namespace MyCapture.App.Tests;

public sealed partial class SettingsThemePreviewTests
{
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendClipboardUpdate(nint hwnd, uint message, nint wParam, nint lParam);

    [Fact]
    public Task LibraryClipboard_CopyKeepsSelectionIndependent() =>
        RunIsolated(nameof(LibraryClipboard_CopyKeepsSelectionIndependent), () =>
        {
            Application application = CreateLibraryMotionApplication();
            using var language = UiText.UseLanguage("ko-KR");
            ThemeService.Apply(AppTheme.GlassLight);
            FluidMotion.AnimationsEnabledOverrideForTest = false;
            LibraryUxFixture fixture = CreateLibraryUxFixture("mc-clipboard-card-");
            GalleryWindow window = fixture.Window;
            GalleryViewModel vm = fixture.ViewModel;
            try
            {
                string[] titles = ["화면 구성", "디자인 검토", "참고 자료", "일정 확인"];
                for (int i = 0; i < titles.Length; i++) fixture.Records[i].Title = titles[i];
                vm.Refresh();
                window.Width = 1060;
                window.Height = 660;
                window.Show();
                window.SetDetailsPaneOpen(false);
                WaitForAestheticCards(window, 3);
                var copied = Assert.IsType<GalleryItemViewModel>(vm.FindTile(fixture.Records[1].Id));
                var selected = Assert.IsType<GalleryItemViewModel>(vm.FindTile(fixture.Records[0].Id));
                vm.Select(selected.Id);
                SettleGalleryLayout(window);
                var card = window.RealizedCards().Single(c => ReferenceEquals(c.DataContext, copied));
                Button copy = Descendants(card).OfType<Button>().Single(b => b.Name == "CopyButton");
                long writes = RecordingClipboard.WriteCount;
                _ = window.Dispatcher.InvokeAsync(() => copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
                PumpLibraryUntil(window, () => RecordingClipboard.WriteCount > writes, "card copy");
                SettleGalleryLayout(window);
                PumpLibraryUntil(window, () => copied.IsOnClipboard, "saved image on clipboard");
                Assert.Contains(UiText.Get("Library.ClipboardCurrent"), copied.AccessibleName);
                Assert.False(selected.IsOnClipboard);
                var badge = Descendants(card).OfType<Border>().Single(b => b.Name == "ClipboardBadge");
                Assert.True(badge.IsVisible);
                Assert.False(badge.IsHitTestVisible);
                Assert.Same(selected, vm.SingleSelectedTile);
                Assert.False(copied.IsSelected);
                if (Environment.GetEnvironmentVariable("MYCAPTURE_LIBRARY_CLIPBOARD_EVIDENCE") is { Length: > 0 } path)
                    SaveOverhaulEvidence(window, DiagnosticOutputPaths.Create(path), "library.png");

                var locate = (Button)window.FindName("LocateClipboardButton");
                var back = (Button)window.FindName("ReturnFromClipboardButton");
                var search = (TextBox)window.FindName("SearchBox");
                Assert.True(locate.IsVisible);
                locate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Same(selected, vm.SingleSelectedTile);
                back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                search.Text = "화면 구성";
                Assert.False(vm.Selection.IsVisible(copied.Id));
                locate.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                SettleGalleryLayout(window);
                Assert.True(back.IsVisible);
                Assert.True(vm.Selection.IsVisible(copied.Id));
                Assert.Same(selected, vm.SingleSelectedTile);
                Assert.Empty(search.Text);
                back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal("화면 구성", search.Text);
                Assert.Same(selected, vm.SingleSelectedTile);
                search.Clear();
                Assert.True(vm.FindTile(copied.Id)!.IsOnClipboard);
                vm.Select(selected.Id);
                window.Hide();
                var image = selected.Thumbnail ?? fixture.Window.DecodeCopyForTest(
                    fixture.Queue.GetFilePath(selected.Record, Core.Queue.CaptureFileNames.Rendered))!;
                Assert.True(ClipboardImageService.CopyImageWithProvenanceAsync(image, null, null,
                    copied: ClipboardCapture.From(selected.Record).Publish).GetAwaiter().GetResult());
                window.Show();
                Assert.True(vm.FindTile(selected.Id)!.IsOnClipboard);
                Assert.False(vm.FindTile(copied.Id)!.IsOnClipboard);
                Assert.Equal(selected.Id, vm.SingleSelectedTile!.Id);
                selected.Record.ContentRevision++;
                vm.Refresh();
                Assert.False(vm.FindTile(selected.Id)!.IsOnClipboard);

                Assert.True(ClipboardImageService.CopyImageWithProvenanceAsync(image, null, null,
                    copied: ClipboardCapture.From(selected.Record).Publish).GetAwaiter().GetResult());
                PumpLibraryUntil(window, () => vm.FindTile(selected.Id)!.IsOnClipboard, "new clipboard version");
                ClipboardWriter.SetText("other app");
                // The hook coalesces WM_CLIPBOARDUPDATE and OLE notifications at DataBind.
                // Drain that turn before checking the badge, without forcing a view-model refresh.
                SendClipboardUpdate(new System.Windows.Interop.WindowInteropHelper(window).Handle, 0x031D, 0, 0);
                window.Dispatcher.Invoke(static () => { }, DispatcherPriority.DataBind);
                Assert.False(vm.FindTile(selected.Id)!.IsOnClipboard);
                Assert.Equal(selected.Id, vm.SingleSelectedTile!.Id);

                // Copy from an unselected card while two other cards remain selected.
                Guid other = fixture.Records[2].Id;
                vm.Select(other, control: true);
                SettleGalleryLayout(window);
                Guid[] selection = vm.Selection.SelectedIds.ToArray();
                Assert.Equal(2, selection.Length);
                Assert.Contains(selected.Id, selection);
                Assert.Contains(other, selection);
                var target = Assert.IsType<GalleryItemViewModel>(vm.FindTile(copied.Id));
                var targetCard = window.RealizedCards().Single(c => ReferenceEquals(c.DataContext, target));
                Button copyAgain = Descendants(targetCard).OfType<Button>().Single(b => b.Name == "CopyButton");
                writes = RecordingClipboard.WriteCount;
                _ = window.Dispatcher.InvokeAsync(() => copyAgain.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)));
                PumpLibraryUntil(window, () => RecordingClipboard.WriteCount > writes && target.IsOnClipboard,
                    "card copy with multiple selections");
                SettleGalleryLayout(window);
                Assert.Equal(selection, vm.Selection.SelectedIds);
                Assert.Equal(other, vm.Selection.Anchor);
                Assert.True(vm.FindTile(selected.Id)!.IsSelected);
                Assert.True(vm.FindTile(other)!.IsSelected);
                Assert.False(target.IsSelected);
            }
            finally
            {
                window.CloseForExit();
                FluidMotion.AnimationsEnabledOverrideForTest = null;
                application.Shutdown();
            }
        });
}
