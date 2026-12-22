using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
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

    [Fact]
    public Task SearchWhileComposing_FollowsTheWordWithoutLosingResultsOrTheSelection() =>
        RunIsolated(nameof(SearchWhileComposing_FollowsTheWordWithoutLosingResultsOrTheSelection), () =>
        {
            Application application = CreateLibraryMotionApplication();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            using var language = UiText.UseLanguage("ko-KR");
            ThemeService.Apply(AppTheme.GlassLight);
            try
            {
                // Without a composition a small library is searched at once and a large one after the typing delay.
                foreach (int count in new[] { 6, 180 })
                {
                    EvidenceLibrary library = CreateEvidenceLibrary(count, "mc-search-compose-");
                    GalleryWindow window = library.Window;
                    GalleryViewModel vm = library.ViewModel;
                    try
                    {
                        library.Records[0].Title = "사양 검토";
                        library.Records[1].Title = "사용자 설명서";
                        library.Records[2].Title = "회의록";
                        Guid chosen = library.Records[0].Id;
                        window.Show();
                        vm.Refresh();
                        SettleLibrary(window);
                        vm.Select(chosen);
                        var search = (TextBox)window.FindName("SearchBox");
                        var queries = new List<string>();
                        vm.PropertyChanged += (_, e) =>
                        {
                            if (e.PropertyName == nameof(vm.SearchQuery)) queries.Add(vm.SearchQuery);
                        };

                        void Expect(string typed, string query, int found, bool composing)
                        {
                            PumpLibraryUntil(window, () => window.PendingSearch.IsCompletedSuccessfully, $"search for {typed}");
                            Assert.Equal((typed, query, found, composing), (search.Text, vm.SearchQuery, vm.VisibleCount, vm.IsSearchComposing));
                            Assert.Equal(chosen, vm.SingleSelectedTile?.Id);
                        }

                        // A lone consonant is not a word yet: nothing is looked for and no row is built again.
                        GalleryRow[] rows = vm.Rows.ToArray();
                        Compose(search, "ㅅ");
                        Expect("ㅅ", "", count, composing: false);
                        Assert.Equal(rows, vm.Rows);
                        Assert.Empty(queries);
                        // "사양" is found from its first syllable on, also while it reads "상" and "사야".
                        Compose(search, "사");
                        Expect("사", "사", 2, composing: true);
                        Compose(search, "상");
                        Expect("상", "상", 2, composing: true);
                        EndComposition(search);
                        Compose(search, "사야");
                        Expect("사야", "사야", 1, composing: true);
                        Compose(search, "사양");
                        Expect("사양", "사양", 1, composing: true);
                        // The finished word is compared as it is, without another key.
                        EndComposition(search);
                        PumpLibraryUntil(window, () => !vm.IsSearchComposing, "finished word");
                        Expect("사양", "사양", 1, composing: false);
                        Assert.Equal(["사", "상", "사야", "사양", "사양"], queries);

                        // A consonant that starts the next word leaves the results alone.
                        Compose(search, "사양 ㄱ");
                        Expect("사양 ㄱ", "사양 ", 1, composing: false);
                        EndComposition(search);
                        search.Text = "사양";
                        Expect("사양", "사양", 1, composing: false);

                        // Another input method rewrites the text until it is finished, so that waits.
                        Compose(search, "사양 か");
                        Expect("사양 か", "사양", 1, composing: false);
                        EndComposition(search);
                        PumpLibraryUntil(window, () => vm.SearchQuery == "사양 か", "finished conversion");
                        Assert.Equal(0, vm.VisibleCount);
                    }
                    finally { window.CloseForExit(); }
                }
            }
            finally { application.Shutdown(); }
        });

    [Fact]
    public Task SearchBoxAndGridKeys_ReachTheResultsAndTheEndsOfTheList() =>
        RunIsolated(nameof(SearchBoxAndGridKeys_ReachTheResultsAndTheEndsOfTheList), () =>
        {
            Application application = CreateLibraryMotionApplication();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            using var language = UiText.UseLanguage("ko-KR");
            ThemeService.Apply(AppTheme.GlassLight);
            EvidenceLibrary library = CreateEvidenceLibrary(180, "mc-search-keys-");
            GalleryWindow window = library.Window;
            GalleryViewModel vm = library.ViewModel;
            try
            {
                var focused = new List<Guid>();
                window.TileFocusForTest = tile => focused.Add(tile.Id);
                window.KeyModifiersForTest = ModifierKeys.None;
                window.Show();
                SettleLibrary(window);
                var search = (TextBox)window.FindName("SearchBox");
                var list = (ListBox)window.FindName("RowsList");

                // Enter does not wait for the typing delay.
                search.Text = "sample 4";
                Assert.True(PressLibraryKey(search, Key.Enter).Handled);
                PumpLibraryUntil(window, () => focused.Count == 1, "first result");
                Assert.Equal("sample 4", vm.SearchQuery);
                Guid first = Tiles()[0].Id;
                Assert.Equal((first, first), (focused[^1], vm.SingleSelectedTile!.Id));
                vm.ClearSelection();
                Assert.True(PressLibraryKey(search, Key.Down).Handled);
                PumpLibraryUntil(window, () => focused.Count == 2, "first result again");
                Assert.Equal(first, vm.SingleSelectedTile!.Id);

                // Nothing found leaves the focus in the box. A key the input method uses stays its own.
                search.Text = "nothing matches this";
                Assert.True(PressLibraryKey(search, Key.Enter).Handled);
                PumpLibraryUntil(window, () => vm.SearchQuery == "nothing matches this", "empty result");
                SettleLibrary(window);
                Assert.Equal(2, focused.Count);
                Assert.False(PressLibraryKey(search, Key.Enter, ime: true).Handled);

                // Esc empties the box; in an empty box it is left to the window.
                Assert.True(PressLibraryKey(search, Key.Escape).Handled);
                Assert.Equal(("", 180), (search.Text, vm.VisibleCount));
                Assert.False(PressLibraryKey(search, Key.Escape).Handled);

                // Home and End reach the ends, Page Down moves by what fits, and Shift extends the selection.
                GalleryItemViewModel[] all = Tiles();
                vm.Select(all[0].Id);
                SettleLibrary(window);
                PressLibraryKey(list, Key.End);
                Assert.Equal(all[^1].Id, vm.SingleSelectedTile!.Id);
                SettleLibrary(window);
                Assert.Equal(all[^1].Id, focused[^1]);
                PressLibraryKey(list, Key.Home);
                Assert.Equal(all[0].Id, vm.SingleSelectedTile!.Id);
                SettleLibrary(window);
                int fits = (int)(list.ActualHeight / window.RealizedCards().First().ActualHeight);
                Assert.True(fits >= 1);
                PressLibraryKey(list, Key.PageDown);
                Assert.Equal(all[fits * vm.ColumnCount].Id, vm.SingleSelectedTile!.Id);
                SettleLibrary(window);
                PressLibraryKey(list, Key.PageUp);
                Assert.Equal(all[0].Id, vm.SingleSelectedTile!.Id);
                window.KeyModifiersForTest = ModifierKeys.Shift;
                PressLibraryKey(list, Key.End);
                Assert.Equal(180, vm.SelectedTiles.Count);

                // The pane is walked in the order it is drawn.
                int[] order = ((Grid)window.FindName("GalleryFilterRail")).Children.Cast<UIElement>().Select(Grid.GetRow).ToArray();
                Assert.Equal(order.Order(), order);

                GalleryItemViewModel[] Tiles() => vm.Rows.OfType<GalleryTileRow>().SelectMany(row => row.Tiles).ToArray();
            }
            finally { window.CloseForExit(); application.Shutdown(); }
        });

    /// <summary>What an input method raises while it composes the end of <paramref name="text"/>.</summary>
    private static void Compose(TextBox search, string text)
    {
        RaiseComposition(search, TextCompositionManager.PreviewTextInputStartEvent, text[^1..]);
        search.Text = text;
        search.CaretIndex = text.Length;
    }

    private static void EndComposition(TextBox search) =>
        RaiseComposition(search, TextCompositionManager.PreviewTextInputEvent, search.Text[^1..]);

    private static void RaiseComposition(TextBox search, RoutedEvent routed, string text) =>
        search.RaiseEvent(new TextCompositionEventArgs(InputManager.Current.PrimaryKeyboardDevice,
            new TextComposition(InputManager.Current, search, text)) { RoutedEvent = routed, Source = search });
}
