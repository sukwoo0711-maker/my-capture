using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Pinning;
using MyCapture.App.Themes;
using MyCapture.Core.Capture;
using MyCapture.Core.Localization;
using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// Searching the shortcut help lists matches from every tab in one list, tagged with their
/// category, says how many there are, offers to clear an empty search, and returns to the tab
/// that was open. Esc clears a search before it closes the window.
/// </summary>
public sealed class ShortcutHelpSearchTests
{
    [Theory]
    [InlineData("ko-KR", "라이브러리")]
    [InlineData("en-US", "Library")]
    public void LibraryHelpIncludesPinAndKeepShortcuts(string language, string category) => WithHelp((help, view) =>
    {
        Assert.Equal(category, UiText.Get("Workspace.Library"));
        TabItem library = Assert.Single(view.Tabs.Items.OfType<TabItem>(), tab => Equals(tab.Header, category));
        Assert.DoesNotContain(view.Tabs.Items.OfType<TabItem>(), tab => Equals(tab.Header, UiText.Get("Folder410.Title")));
        var panel = (StackPanel)((ScrollViewer)library.Content).Content;
        UniformGrid[] rows = panel.Children.OfType<UniformGrid>().ToArray();
        (string Label, string Shortcut)[] expected =
        [
            ("Gallery.Float", "P"), ("Shortcuts.LibraryCopy", "Ctrl+C"),
            ("Shortcuts.LibraryOpen", "Enter"), ("Shortcuts.LibraryPreview", "Space"),
            ("MediaInfo.Title", "Alt+Enter"),
            ("Folder410.Rename", "F2"), ("LibraryUx_KeepToggleName", "K"), ("Folder410.MoveCaptures", "M"),
            ("Shortcuts.LibraryText", "T"), ("Shortcuts.LibraryGif", "G"), ("Folder410.Delete", "Del"),
            ("Shortcuts.ContextMenu", "Menu / Shift+F10"), ("Shortcuts.Undo", "Ctrl+Z"),
            ("Shortcuts.Search", "Ctrl+F"), ("Folder410.NewFolder", "Ctrl+Shift+N"),
            ("Shortcuts.Back", "Backspace / Alt+←"), ("Shortcuts.Forward", "Alt+→"), ("Shortcuts.Parent", "Alt+↑"), ("Shortcuts.SelectAll", "Ctrl+A"),
            ("Shortcuts.MouseNavigation", UiText.Get("Shortcuts.MouseButtons")), ("Shortcuts.LibraryDrag", UiText.Get("Shortcuts.Drag")),
            ("Shortcuts.PreviewBrowse", "← / →"), ("Shortcuts.PreviewEdit", "E"), ("Shortcuts.PreviewPin", "P / F3"), ("Shortcuts.PreviewCopy", "Ctrl+C"),
            ("Shortcuts.PreviewZoom", "Ctrl++ / Ctrl+−"), ("Shortcuts.PreviewFit", "Ctrl+0"), ("Shortcuts.PreviewActual", "Ctrl+1"),
            ("Shortcuts.PreviewClose", "Esc / Space"), ("Shortcuts.CompareSwap", "Ctrl+Shift+S"), ("Shortcuts.CompareDivider", "← / →"),
            ("Shortcuts.CompareClose", "Esc"), ("Shortcuts.OcrCopy", "Ctrl+C"), ("Shortcuts.OcrExport", "Ctrl+S"), ("Shortcuts.OcrClose", "Esc"),
        ];
        Assert.Equal(expected.Select(entry => UiText.Get(entry.Label)), rows.Select(ShortcutHelpRowAssertions.Title));
        Assert.Equal(expected.Select(entry => entry.Shortcut), rows.Select(row =>
            AutomationProperties.GetName(Assert.Single(row.Children.OfType<WrapPanel>()))));

        view.Search.Text = category;
        help.UpdateLayout();
        Border[] results = view.VisibleResults();
        Assert.Equal(37, results.Length); // 21 library commands, 14 of its windows, Open Library and video Save to Library.
        Border[] libraryResults = results.Where(row => KoreanWordWrap.Strip(Texts(row)[1].Text) == category).ToArray();
        Assert.Equal(35, libraryResults.Length);
        Assert.Equal(expected.Select(entry => UiText.Get(entry.Label)), libraryResults.Select(row => KoreanWordWrap.Strip(Texts(row)[0].Text)));
        Border[] otherResults = results.Where(row => KoreanWordWrap.Strip(Texts(row)[1].Text) != category).ToArray();
        Assert.Equal(2, otherResults.Length);
        Border openLibrary = Assert.Single(otherResults, row => KoreanWordWrap.Strip(Texts(row)[1].Text) == UiText.Get("Help.Capture"));
        Assert.Equal(UiText.Get("Text_66BA5DCDA810"), KoreanWordWrap.Strip(Texts(openLibrary)[0].Text));
        Assert.Equal(UiText.Get("Help.Capture"), KoreanWordWrap.Strip(Texts(openLibrary)[1].Text));
        Border saveVideo = Assert.Single(otherResults, row => KoreanWordWrap.Strip(Texts(row)[1].Text) == UiText.Get("Help.Video"));
        Assert.Equal(UiText.Get("MediaExport_SaveEdits"), KoreanWordWrap.Strip(Texts(saveVideo)[0].Text));
        Assert.Contains(FirstRunWelcomeTests.Descendants(saveVideo).OfType<WrapPanel>(),
            keys => AutomationProperties.GetName(keys) == "Ctrl+S");
        foreach (var (label, shortcut) in expected)
        {
            Border row = Assert.Single(libraryResults, result => KoreanWordWrap.Strip(Texts(result)[0].Text) == UiText.Get(label));
            Assert.Contains(FirstRunWelcomeTests.Descendants(row).OfType<WrapPanel>(),
                keys => AutomationProperties.GetName(keys) == shortcut);
        }
    }, language);

    [Fact]
    public void VideoHelpKeepsStartAndEndShortcutsAndIncludesSaveAndExport() => WithHelp((help, view) =>
    {
        view.Search.Text = UiText.Get("Help.Video");
        help.UpdateLayout();
        foreach (var (label, shortcut) in new[] { ("Video.TrimIn", "I"), ("Video.TrimOut", "O"),
            ("MediaExport_SaveEdits", "Ctrl+S"), ("MediaExport_ExportFormats", "Ctrl+Shift+S"),
            ("VideoFrame_Save", "Shift+S") })
        {
            Border row = Assert.Single(view.VisibleResults(), result => KoreanWordWrap.Strip(Texts(result)[0].Text) == UiText.Get(label));
            Assert.Contains(FirstRunWelcomeTests.Descendants(row).OfType<WrapPanel>(),
                keys => AutomationProperties.GetName(keys) == shortcut);
        }
    });

    [Fact]
    public void SearchListsMatchesFromEveryTab_TaggedWithTheirCategory_AndCountsThem() => WithHelp((help, view) =>
    {
        view.Tabs.SelectedIndex = 0;

        // F2 edits annotation text and a video layer, renames a library item and selects pin text across tabs.
        view.Search.Text = "F2";
        help.UpdateLayout();
        Assert.Equal(Visibility.Collapsed, view.Tabs.Visibility);
        Assert.Equal(Visibility.Visible, view.ResultsView.Visibility);
        Border[] f2Results = view.VisibleResults();
        Assert.Equal(4, f2Results.Length);
        Assert.Single(f2Results, row => KoreanWordWrap.Strip(Texts(row)[0].Text) == UiText.Get("Shortcuts.EditText"));
        Border folder = Assert.Single(f2Results, row => KoreanWordWrap.Strip(Texts(row)[0].Text) == UiText.Get("Folder410.Rename"));
        Assert.Equal(UiText.Get("Folder410.Rename"), KoreanWordWrap.Strip(Texts(folder)[0].Text));
        TextBlock category = Texts(folder)[1];
        Assert.Equal(UiText.Get("Workspace.Library"), KoreanWordWrap.Strip(category.Text));
        Assert.Equal(12, category.FontSize);
        Assert.Equal(new Thickness(12, 4, 12, 4), folder.Padding);
        Assert.True(folder.ActualHeight >= 36, $"A result row is {folder.ActualHeight} high.");
        Assert.Equal(Visibility.Visible, view.Count.Visibility);
        Assert.Equal(UiText.Format("Help.SearchCount", 4), view.Count.Text);
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(view.Count));
        Border selection = Assert.Single(f2Results, row => KoreanWordWrap.Strip(Texts(row)[0].Text) == UiText.Get("Pin_SelectText"));
        Assert.Equal(UiText.Get("Text_33EFD44366A7"), KoreanWordWrap.Strip(Texts(selection)[1].Text));
        Assert.Contains(FirstRunWelcomeTests.Descendants(selection).OfType<WrapPanel>(),
            keys => AutomationProperties.GetName(keys) == "F2");

        view.Search.Text = UiText.Get("Folder410.Rename");
        Assert.Single(view.VisibleResults());
        Assert.Equal(UiText.Format("Help.SearchCountOne", 1), view.Count.Text);

        // Ctrl+C covers the editor, library, its preview, the text recognition window, the pin and the quick-access alias; the
        // pin's original-text row is Ctrl+double-click only, because Ctrl+C also copies the image.
        view.Search.Text = "Ctrl+C";
        Border[] copies = view.VisibleResults();
        Assert.Equal(6, copies.Length);
        Assert.Equal(new[] { UiText.Get("Help.Annotation"), UiText.Get("Workspace.Library"), UiText.Get("Workspace.Library"),
            UiText.Get("Workspace.Library"), UiText.Get("Text_33EFD44366A7"), UiText.Get("Help.QuickAccess") },
            copies.Select(row => KoreanWordWrap.Strip(Texts(row)[1].Text)));
        Assert.All(copies.Take(5), row => Assert.Contains(FirstRunWelcomeTests.Descendants(row).OfType<WrapPanel>(),
            keys => AutomationProperties.GetName(keys) == "Ctrl+C"));
        Assert.Contains(FirstRunWelcomeTests.Descendants(copies[5]).OfType<WrapPanel>(),
            keys => AutomationProperties.GetName(keys) == "C / Ctrl+C");
        Assert.Equal(UiText.Format("Help.SearchCount", 6), view.Count.Text);

        // A category name finds its commands too.
        view.Search.Text = UiText.Get("Help.Video");
        Assert.Equal(21, view.VisibleResults().Length);
        Assert.Contains(view.VisibleResults(), row =>
            KoreanWordWrap.Strip(Texts(row)[0].Text) == UiText.Get("PlaybackAudio_Toggle"));

        // Only spaces is no search: the tabs stay.
        view.Search.Text = "   ";
        Assert.Equal(Visibility.Visible, view.Tabs.Visibility);
        Assert.Equal(Visibility.Collapsed, view.ResultsView.Visibility);
        Assert.Equal(Visibility.Collapsed, view.Count.Visibility);
        Assert.Equal(0, view.Tabs.SelectedIndex);
    });

    [Fact]
    public void PinSectionOffersBothOriginalTextCopyGesturesAfterCopy() => WithHelp((help, view) =>
    {
        TabItem tab = Assert.Single(view.Tabs.Items.OfType<TabItem>(), item => Equals(item.Header, UiText.Get("Text_33EFD44366A7")));
        var panel = (StackPanel)((ScrollViewer)tab.Content).Content;
        UniformGrid[] rows = panel.Children.OfType<UniformGrid>().ToArray();
        int index = Array.FindIndex(rows, row => FirstRunWelcomeTests.Descendants(row).OfType<TextBlock>()
            .Any(text => KoreanWordWrap.Strip(text.Text) == UiText.Get("Text_976A6C92B870")));
        Assert.True(index > 0);
        Assert.Contains(FirstRunWelcomeTests.Descendants(rows[index - 1]).OfType<TextBlock>(),
            text => KoreanWordWrap.Strip(text.Text) == UiText.Get("QuickAccess.Copy"));
        Assert.Contains(FirstRunWelcomeTests.Descendants(rows[index]).OfType<WrapPanel>(),
            keys => AutomationProperties.GetName(keys) == UiText.Get("Text_C7011B8D345C"));
        Assert.Equal("pin-copy", TutorialCatalog.FindHelp("Text_33EFD44366A7", "QuickAccess.Copy")?.Id);
    });

    [Fact]
    public void PinSectionOffersTextSelectionAfterOriginalTextCopy() => WithHelp((help, view) =>
    {
        TabItem tab = Assert.Single(view.Tabs.Items.OfType<TabItem>(), item => Equals(item.Header, UiText.Get("Text_33EFD44366A7")));
        var panel = (StackPanel)((ScrollViewer)tab.Content).Content;
        UniformGrid[] rows = panel.Children.OfType<UniformGrid>().ToArray();
        int index = Array.FindIndex(rows, row => ShortcutHelpRowAssertions.Title(row) == UiText.Get("Text_976A6C92B870"));
        Assert.True(index >= 0 && index + 1 < rows.Length);
        Assert.Equal(UiText.Get("Pin_SelectText"), ShortcutHelpRowAssertions.Title(rows[index + 1]));
        Assert.Equal("F2", ShortcutHelpRowAssertions.Keys(rows[index + 1]));
    });

    [Theory]
    [InlineData("ko-KR", "불투명도")]
    [InlineData("ko-KR", "투명도")]
    [InlineData("ko-KR", "반투명")]
    [InlineData("en-US", "opacity")]
    [InlineData("en-US", "transparency")]
    [InlineData("en-US", "see-through")]
    public void PinOpacityIsFoundByTheNamesPeopleUse(string language, string query) => WithHelp((_, view) =>
    {
        view.Search.Text = query;
        Border opacity = Assert.Single(view.VisibleResults(), row => KoreanWordWrap.Strip(Texts(row)[0].Text) == UiText.Get("Onboard_PinOpacity"));
        Assert.Equal(UiText.Get("Text_33EFD44366A7"), KoreanWordWrap.Strip(Texts(opacity)[1].Text));
        string keys = AutomationProperties.GetName(Assert.Single(FirstRunWelcomeTests.Descendants(opacity).OfType<WrapPanel>()));
        Assert.Equal($"{UiText.Get("Pin_OpacityGesture")} / O", keys);
        Assert.StartsWith("Ctrl+", keys);
    }, language);

    /// <summary>A key added to the pin without a row in its tab fails here, for a picture and while text is selected.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryPinKeyHasARow(bool selectingText) => WithHelp((_, view) =>
    {
        string[] shown = Keys(view, "Text_33EFD44366A7");
        ShortcutDefinition[] documented = ShortcutCatalog.ForScope(ShortcutScope.Pin).ToArray();
        BitmapSource image = PinCollapseTests.Image();
        var area = new RectD(0, 0, 320, 180);
        var manager = new PinManager(() => new PinSettings(), NullLogger.Instance);
        var handled = new HashSet<string>();
        PinWindow? pin = null;
        try
        {
            foreach (Key key in Enum.GetValues<Key>().Distinct())
            foreach (ModifierKeys modifiers in new[] { ModifierKeys.None, ModifierKeys.Control, ModifierKeys.Shift, ModifierKeys.Control | ModifierKeys.Shift, ModifierKeys.Alt })
            {
                if (pin is not { IsClosed: false }) pin = NewPin();
                if (pin.IsTextSelectionMode != selectingText) Assert.True(pin.HandleKey(Key.F2, ModifierKeys.None));
                if (!pin.HandleKey(key, modifiers)) continue;
                // More modifiers than a shortcut names do the same thing, except where they are a shortcut of their own.
                ShortcutDefinition? row = documented.Where(item => item.Key == key && (modifiers & item.Modifiers) == item.Modifiers)
                    .MaxBy(item => item.Modifiers == modifiers);
                Assert.True(row is not null, $"{modifiers}+{key} is not in the shortcut list.");
                Assert.True(shown.Contains(row.Hint), $"{row.Hint} is not in the pin's help.");
                handled.Add(row.Command);
            }
        }
        finally { pin?.Close(); manager.CloseAllForExit(); }
        Assert.Superset(new HashSet<string>(selectingText ? ["SelectText", "SelectAll", "Copy", "Save", "SaveAs", "Opacity", "Close"]
            : ["Copy", "Edit", "Save", "SaveAs", "SelectText", "Recapture", "UndoRecapture", "Opacity", "ZoomIn", "ZoomOut", "ZoomActual",
                "Move", "MoveFast", "Close"]), handled);

        PinWindow NewPin()
        {
            var state = new PinViewState(320, 180, 1, 1, 0.1);
            if (selectingText) return new PinWindow(PinContent.FromText(image, "one two", false), state, 0, 0);
            var created = new PinWindow(PinContent.FromImage(image), state, 0, 0,
                refreshTarget: new PinRefreshTarget(manager, new RegionHistoryEntry(area, "screen", area, 96)));
            created.ApplyRecapture(PinContent.FromImage(image), PinContent.FromImage(image));
            return created;
        }
    });

    [Fact]
    public void EveryVideoEditorCommandHasARow() => WithHelp((_, view) =>
    {
        string[] shown = Keys(view, "Help.Video");
        Assert.All(ShortcutCatalog.ForScope(ShortcutScope.Video).GroupBy(item => item.Command),
            command => Assert.True(command.Any(item => shown.Contains(item.Hint)), $"{command.Key} is not in the video editor's help."));
    });

    [Theory]
    [InlineData(1366 / 1.25, 720 / 1.25, 660, 576)] // 1366 × 768 with the taskbar, at 125 % and 150 %.
    [InlineData(1366 / 1.5, 720 / 1.5, 660, 480)]
    [InlineData(1920, 1040, 660, 600)]
    [InlineData(400, 280, 400, 280)]
    public void TheHelpFitsTheWorkArea(double workWidth, double workHeight, double width, double height) => WithHelp((help, view) =>
    {
        help.FitToWorkArea(new Size(workWidth, workHeight));
        help.UpdateLayout();
        Assert.Equal((width, height), (help.Width, help.Height));
        var rows = (ScrollViewer)((TabItem)view.Tabs.Items[0]).Content;
        Assert.True(rows.ScrollableHeight > 0); // The rows that no longer fit are scrolled to.
        Assert.InRange(rows.TranslatePoint(new Point(0, rows.ActualHeight), help).Y, 0, help.ActualHeight);
    });

    [Fact]
    public void NoResults_SaysSo_AndClearingReturnsToTheTabThatWasOpen() => WithHelp((help, view) =>
    {
        view.Tabs.SelectedIndex = 3;
        view.Search.Text = "no such shortcut";

        Assert.Equal(Visibility.Visible, view.Empty.Visibility);
        Assert.Equal(Visibility.Collapsed, view.ResultsView.Visibility);
        Assert.Equal(Visibility.Collapsed, view.Count.Visibility);
        Assert.Equal(Visibility.Collapsed, view.Tabs.Visibility);
        TextBlock title = view.Empty.Children.OfType<TextBlock>().Single();
        Assert.Equal(UiText.Get("Help.SearchEmpty"), title.Text);
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(title));
        Button clear = view.Empty.Children.OfType<Button>().Single();
        Assert.Equal(UiText.Get("Help.SearchClear"), clear.Content);
        Assert.Equal(UiText.Get("Help.SearchClear"), AutomationProperties.GetName(clear));
        Assert.True(clear.Focusable && clear.IsTabStop);

        clear.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(string.Empty, view.Search.Text);
        Assert.Equal(Visibility.Visible, view.Tabs.Visibility);
        Assert.Equal(3, view.Tabs.SelectedIndex);
        Assert.Equal(Visibility.Collapsed, view.Empty.Visibility);
        Assert.Same(view.Search, FocusManager.GetFocusedElement(help));
    });

    [Fact]
    public void Esc_ClearsTheSearchFirst_ThenCloses() => WithHelp((help, view) =>
    {
        bool closed = false;
        help.Closed += (_, _) => closed = true;
        view.Tabs.SelectedIndex = 2;
        view.Search.Text = "Del";

        PressEscape(view.Search);
        Assert.False(closed);
        Assert.Equal(string.Empty, view.Search.Text);
        Assert.Equal(Visibility.Visible, view.Tabs.Visibility);
        Assert.Equal(2, view.Tabs.SelectedIndex);

        PressEscape(view.Search);
        Assert.True(closed);
    });

    [Fact]
    public void TabsKeepTheirRowsAndNamesWhileTheSearchIsEmpty() => WithHelp((help, view) =>
    {
        Assert.Equal(UiText.Get("Help.Search"), AutomationProperties.GetName(view.Search));
        Assert.Equal(6, view.Tabs.Items.Count);
        Assert.All(view.Tabs.Items.OfType<TabItem>(), tab => Assert.True(tab.Focusable));
        Assert.Equal(Visibility.Collapsed, view.ResultsView.Visibility);
        Assert.Empty(view.VisibleResults());
        // Searching and clearing leaves every tab row in place.
        int rows = TabRows(view.Tabs).Count();
        view.Search.Text = "Ctrl";
        view.Search.Text = string.Empty;
        Assert.Equal(rows, TabRows(view.Tabs).Count(row => row.Visibility == Visibility.Visible));

        static IEnumerable<UniformGrid> TabRows(TabControl tabs) => tabs.Items.OfType<TabItem>()
            .SelectMany(tab => ((StackPanel)((ScrollViewer)tab.Content).Content).Children.OfType<UniformGrid>());
    });

    internal sealed record HelpView(TextBox Search, TabControl Tabs, ScrollViewer ResultsView, TextBlock Count, StackPanel Empty)
    {
        internal Border[] VisibleResults() =>
            ((StackPanel)ResultsView.Content).Children.OfType<Border>().Where(row => row.Visibility == Visibility.Visible).ToArray();
    }

    internal static HelpView View(ShortcutHelpWindow help)
    {
        var root = Assert.IsType<DockPanel>(help.Content);
        return new HelpView(
            root.Children.OfType<Grid>().Single().Children.OfType<TextBox>().Single(),
            root.Children.OfType<TabControl>().Single(),
            root.Children.OfType<ScrollViewer>().Single(),
            root.Children.OfType<TextBlock>().Single(),
            root.Children.OfType<StackPanel>().Single());
    }

    private static TextBlock[] Texts(Border row) => FirstRunWelcomeTests.Descendants(row).OfType<TextBlock>().ToArray();

    // Every shortcut the rows of one tab show, one by one.
    private static string[] Keys(HelpView view, string category)
    {
        TabItem tab = Assert.Single(view.Tabs.Items.OfType<TabItem>(), item => Equals(item.Header, UiText.Get(category)));
        return ((StackPanel)((ScrollViewer)tab.Content).Content).Children.OfType<UniformGrid>()
            .SelectMany(row => ShortcutHelpRowAssertions.Keys(row).Split(" / ")).ToArray();
    }

    private static void PressEscape(UIElement target) =>
        target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target), 0, Key.Escape)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        });

    private static void WithHelp(Action<ShortcutHelpWindow, HelpView> verify, string language = "ko-KR") => StaTestHost.Run(() =>
    {
        using var locale = UiText.UseLanguage(language);
        Func<HotkeySettings> previous = ShortcutHelpWindow.ReadHotkeys;
        ShortcutHelpWindow.ReadHotkeys = () => new HotkeySettings();
        var help = new ShortcutHelpWindow
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false,
        };
        bool closed = false;
        help.Closed += (_, _) => closed = true;
        try
        {
            help.Show();
            help.UpdateLayout();
            verify(help, View(help));
        }
        finally
        {
            ShortcutHelpWindow.ReadHotkeys = previous;
            if (!closed) help.Close();
        }
    });
}
