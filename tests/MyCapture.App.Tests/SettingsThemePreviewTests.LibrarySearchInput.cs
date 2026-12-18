using System.Windows;
using System.Windows.Controls;
using MyCapture.App.Gallery;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Themes;
using Xunit;

namespace MyCapture.App.Tests;

public sealed partial class SettingsThemePreviewTests
{
    [Fact]
    public Task LargeLibraryTyping_OnlyAppliesTheLatestSearchAndClearsImmediately() =>
        RunIsolated(nameof(LargeLibraryTyping_OnlyAppliesTheLatestSearchAndClearsImmediately), () =>
        {
            Application application = CreateLibraryMotionApplication();
            using var language = UiText.UseLanguage("ko-KR");
            ThemeService.Apply(AppTheme.GlassLight);
            var fixture = CreateEvidenceLibrary(180, "mc-search-input-");
            GalleryWindow window = fixture.Window;
            GalleryViewModel vm = fixture.ViewModel;
            try
            {
                var first = fixture.Records[0];
                first.Title = "회계 검토";
                window.Show();
                vm.Refresh();
                vm.Select(first.Id);
                var search = (TextBox)window.FindName("SearchBox");
                var changes = new List<string>();
                vm.PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName == nameof(vm.SearchQuery)) changes.Add(vm.SearchQuery);
                };
                foreach (var text in new[] { "ㅎ", "회", "회ㄱ", "회계", "회계 검토" }) search.Text = text;
                Assert.Empty(changes);
                PumpLibraryUntil(window, () => window.PendingSearch.IsCompletedSuccessfully, "Korean input");
                Assert.Equal(["회계 검토"], changes);
                Assert.Equal(first.Id, vm.SingleSelectedTile!.Id);
                Assert.Equal(1, vm.VisibleCount);
                search.Text = "missing";
                Task obsolete = window.PendingSearch;
                search.Clear();
                Assert.Empty(vm.SearchQuery);
                Assert.Equal(180, vm.VisibleCount);
                PumpLibraryUntil(window, () => obsolete.IsCompletedSuccessfully, "superseded input");
                Assert.Equal(first.Id, vm.SingleSelectedTile!.Id);
                Assert.Equal(["회계 검토", ""], changes);
                search.Text = "회계";
                window.Hide();
                window.Show();
                PumpLibraryUntil(window, () => window.PendingSearch.IsCompletedSuccessfully, "resume search");
                Assert.Equal("회계", vm.SearchQuery);
                Assert.Equal(1, vm.VisibleCount);
            }
            finally { window.CloseForExit(); application.Shutdown(); }
        });
}
