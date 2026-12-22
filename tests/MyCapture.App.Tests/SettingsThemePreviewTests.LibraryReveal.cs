using System.Windows.Controls;
using System.Windows.Input;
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
    public Task OpenCapture_ShowsAndEditsACaptureTheCurrentSearchOrViewHides() =>
        RunIsolated(nameof(OpenCapture_ShowsAndEditsACaptureTheCurrentSearchOrViewHides), () =>
        {
            var application = CreateLibraryMotionApplication();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            using var language = UiText.UseLanguage("ko-KR");
            ThemeService.Apply(AppTheme.GlassLight);
            EvidenceLibrary library = CreateEvidenceLibrary(3, "mc-library-reveal-");
            GalleryWindow window = library.Window;
            GalleryViewModel vm = library.ViewModel;
            try
            {
                var search = (TextBox)window.FindName("SearchBox");
                var status = (TextBlock)window.FindName("LibraryActionStatus");
                CaptureFolder folder = PumpUiTask(window, () => library.Queue.CreateFolderAsync("Folder"));
                // No files: asking for the editor ends in the missing-original message instead of a dialog.
                CaptureRecord Add(string title, Guid? folderId = null)
                {
                    var record = new CaptureRecord { Title = title, FolderId = folderId, Width = 160, Height = 100 };
                    library.Queue.Add(record);
                    return record;
                }

                // The result card's Edit, with a search left in the library that the new capture does not match.
                search.Text = "sample 1";
                Assert.Equal(1, vm.VisibleCount);
                vm.Select(library.Records[0].Id);
                CaptureRecord loose = Add("new capture");
                window.OpenCapture(loose.Id, edit: true);
                Assert.Empty(vm.SearchQuery);
                Assert.Empty(search.Text);
                Assert.Equal(loose.Id, vm.SingleSelectedTile?.Id);
                PumpLibraryUntil(window, () => KoreanWordWrap.Strip(status.Text),
                    text => text == UiText.Get("Text_2618DA07C831"), "editor request");

                // The search is one step back, like any place left behind; it is not the clipboard's return.
                Assert.False(vm.CanReturnFromClipboard);
                Assert.True(vm.CanNavigateBack);
                PressLibraryKey((ListBox)window.FindName("RowsList"), Key.Back);
                Assert.Equal("sample 1", vm.SearchQuery);
                Assert.Equal("sample 1", search.Text);
                Assert.Equal(library.Records[0].Id, vm.SingleSelectedTile?.Id);

                // A filed capture opens in its folder. A search that matches it stays.
                CaptureRecord filed = Add("sample 12", folder.Id);
                window.OpenCapture(filed.Id, edit: false);
                Assert.Equal(CaptureFolderScope.ForFolder(folder.Id), vm.SelectedScope);
                Assert.Equal("sample 1", search.Text);
                Assert.Equal(filed.Id, vm.SingleSelectedTile?.Id);
                CaptureRecord other = Add("other", folder.Id);
                window.OpenCapture(other.Id, edit: false);
                Assert.Empty(search.Text);
                Assert.Equal(CaptureFolderScope.ForFolder(folder.Id), vm.SelectedScope);
                Assert.Equal(other.Id, vm.SingleSelectedTile?.Id);

                // A view of the whole library that leaves the capture out gives way too.
                vm.ShowView(GalleryFilter.Videos);
                window.OpenCapture(loose.Id, edit: false);
                Assert.Equal(GalleryFilter.All, vm.Filter);
                Assert.Equal(loose.Id, vm.SingleSelectedTile?.Id);

                // A capture that is already listed keeps the view and adds no step.
                vm.ShowView(GalleryFilter.Images);
                search.Text = "new";
                bool back = vm.CanNavigateForward;
                window.OpenCapture(loose.Id, edit: false);
                Assert.Equal((GalleryFilter.Images, "new", back), (vm.Filter, vm.SearchQuery, vm.CanNavigateForward));
                Assert.Equal(loose.Id, vm.SingleSelectedTile?.Id);
            }
            finally { window.CloseForExit(); application.Shutdown(); }
        });

    [Fact]
    public Task OpenCapture_IsNotHiddenAgainByASearchStillWaiting() =>
        RunIsolated(nameof(OpenCapture_IsNotHiddenAgainByASearchStillWaiting), () =>
        {
            var application = CreateLibraryMotionApplication();
            using var language = UiText.UseLanguage("ko-KR");
            ThemeService.Apply(AppTheme.GlassLight);
            EvidenceLibrary library = CreateEvidenceLibrary(180, "mc-library-reveal-wait-");
            GalleryWindow window = library.Window;
            try
            {
                window.Show();
                SettleLibrary(window);
                var search = (TextBox)window.FindName("SearchBox");
                search.Text = "nothing matches this";
                Task waiting = window.PendingSearch;
                Assert.False(waiting.IsCompleted);
                window.OpenCapture(library.Records[7].Id, edit: false);
                PumpLibraryUntil(window, () => waiting.IsCompleted, "superseded search");
                Assert.Empty(search.Text);
                Assert.Empty(library.ViewModel.SearchQuery);
                Assert.Equal(library.Records[7].Id, library.ViewModel.SingleSelectedTile?.Id);
            }
            finally { window.CloseForExit(); application.Shutdown(); }
        });
}
