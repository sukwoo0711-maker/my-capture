using System.IO;
using System.Security;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Settings;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Settings;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>The Windows text size in the settings, the library and the shortcut help. No test writes the Windows setting.</summary>
public sealed partial class SettingsThemePreviewTests
{
    [Theory]
    [InlineData(null, 1)]
    [InlineData(100, 1)]
    [InlineData(130, 1.3)]
    [InlineData(225, 2.25)]
    [InlineData(40, 1)]
    [InlineData(900, 2.25)]
    [InlineData("150", 1)]
    public void TheWindowsTextSizeIsReadAsAScale(object? stored, double expected) =>
        Assert.Equal(expected, TextScale.Read(() => stored));

    [Fact]
    public void AWindowsTextSizeThatCannotBeReadIsTheNormalOne()
    {
        Assert.Equal(1, TextScale.Read(() => throw new IOException()));
        Assert.Equal(1, TextScale.Read(() => throw new UnauthorizedAccessException()));
        Assert.Equal(1, TextScale.Read(() => throw new SecurityException()));
    }

    [Fact]
    public Task AChangedWindowsTextSizeReachesOpenWindowsAndGoesBack() =>
        RunIsolated(nameof(AChangedWindowsTextSizeReachesOpenWindowsAndGoesBack), () =>
        {
            Application application = CreateLibraryApplication();
            FluidMotion.AnimationsEnabledOverrideForTest = false;
            int percentage = 100;
            TextScale.ReaderForTest = () => percentage;
            var room = new Size(1920, 1040);
            TextScale.RoomForTest = () => room;
            LibraryUxFixture library = CreateLibraryUxFixture("mc-text-scale-");
            SettingsWindow settings = TextScaleSettings();
            using var tracking = new WindowTrackSizeScope(settings, new Size(1960, 1100));
            var other = new Window { Width = 400, Height = 300, Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false };
            StandardWindowTheme.Apply(other);
            double leastWidth = settings.MinWidth;
            try
            {
                library.Window.Show();
                settings.Show();
                other.Show();
                Assert.Empty(OwnSizes(library.Window).Concat(OwnSizes(settings)));

                foreach (int larger in new[] { 150, 225 })
                {
                    Change(larger);
                    Assert.Equal((21d, 18d), (settings.FontSize, (double)settings.FindResource("FontSize.Caption")));
                    Assert.Equal((21d, 18d), (library.Window.FontSize, library.Window.TagEmptyHint.FontSize));
                    // The window takes the width its rows need.
                    Assert.Equal(leastWidth * 1.5, settings.MinWidth);
                    Assert.True(settings.ActualWidth >= settings.MinWidth);
                    // A window that does not follow the text size keeps the sizes it was drawn for.
                    Assert.Equal(14, other.FontSize);
                }

                Change(100);
                Assert.Empty(OwnSizes(library.Window).Concat(OwnSizes(settings)));
                Assert.Equal((14d, 14d, leastWidth), (settings.FontSize, library.Window.FontSize, settings.MinWidth));

                // A monitor too narrow for the settings at 150 % gets the text that still fits it, or the normal text.
                room = new Size(1000, 700);
                Change(150);
                Assert.Equal((1000, 14 * 1000 / leastWidth), (settings.MinWidth, settings.FontSize));
                Assert.Equal(21, library.Window.FontSize);
                settings.Hide();
                room = new Size(768, 1318);
                settings.ShowSettings();
                Assert.Equal((leastWidth, 14d), (settings.MinWidth, settings.FontSize));

                // Opened again on a wide monitor it takes the whole text size.
                settings.Hide();
                room = new Size(1920, 1040);
                settings.ShowSettings();
                Assert.Equal((leastWidth * 1.5, 21d), (settings.MinWidth, settings.FontSize));
            }
            finally
            {
                other.Close();
                settings.CloseForExit();
                library.Window.CloseForExit();
                TextScale.ReaderForTest = null;
                TextScale.RoomForTest = null;
                FluidMotion.AnimationsEnabledOverrideForTest = null;
                application.Shutdown();
            }

            void Change(int value)
            {
                percentage = value;
                // What Windows announces reaches the application here.
                ThemeService.QueueSystemRefresh();
                Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            }

            static IEnumerable<string> OwnSizes(Window window) => window.Resources.Keys.OfType<string>()
                .Where(key => key.StartsWith("FontSize.", StringComparison.Ordinal) || key == "CommandButton.FontSize");
        });

    [Fact]
    public Task TheLowestLibraryGivesTheRoomOfItsHintsToTheDates() =>
        RunIsolated(nameof(TheLowestLibraryGivesTheRoomOfItsHintsToTheDates), () =>
        {
            Application application = CreateLibraryApplication();
            FluidMotion.AnimationsEnabledOverrideForTest = false;
            try
            {
                foreach (string name in new[] { "ko-KR", "en-US" })
                {
                    using var language = UiText.UseLanguage(name);
                    TextScale.ReaderForTest = () => 100;
                    LibraryUxFixture library = CreateLibraryUxFixture("mc-library-lowest-");
                    using var tracking = new WindowTrackSizeScope(library.Window, new Size(1320, 800));
                    try
                    {
                        library.Window.Show();
                        var rail = (FrameworkElement)library.Window.FindName("GalleryFilterRail");
                        var surface = (FrameworkElement)library.Window.FindName("LibraryNavigationSurface");
                        var searchHint = (TextBlock)library.Window.FindName("SavedSearchEmptyHint");
                        foreach ((double height, bool hints) in new[] { (760d, true), (library.Window.MinHeight, false), (760d, true) })
                        {
                            (library.Window.Width, library.Window.Height) = (1280, height);
                            SettleGalleryLayout(library.Window);
                            WaitForAestheticCards(library.Window, 1);
                            Assert.Equal((hints, hints), (library.Window.TagEmptyHint.IsVisible, searchHint.IsVisible));
                            Assert.True(rail.ActualHeight <= surface.ActualHeight - rail.Margin.Top + 1,
                                $"{name}, {height}: the column needs {rail.ActualHeight} of {surface.ActualHeight - rail.Margin.Top}.");
                        }
                    }
                    finally { library.Window.CloseForExit(); }
                }
            }
            finally
            {
                TextScale.ReaderForTest = null;
                FluidMotion.AnimationsEnabledOverrideForTest = null;
                application.Shutdown();
            }
        });

    [Fact]
    public Task LargerWindowsTextFitsTheSettingsTheLibraryAndTheHelp() =>
        RunIsolated(nameof(LargerWindowsTextFitsTheSettingsTheLibraryAndTheHelp), () =>
        {
            Application application = CreateLibraryApplication();
            FluidMotion.AnimationsEnabledOverrideForTest = false;
            var cut = new List<string>();
            int texts = 0;
            try
            {
                foreach (string name in new[] { "ko-KR", "en-US" })
                foreach ((int percentage, string monitor, Size room) in new[]
                {
                    (130, "", new Size(1920, 1040)), (150, "", new Size(1920, 1040)),
                    // Too narrow for the settings at 150 %, which take what fits.
                    (150, "-1024", new Size(1024, 728)),
                })
                {
                    using var language = UiText.UseLanguage(name);
                    TextScale.ReaderForTest = () => percentage;
                    TextScale.RoomForTest = () => room;

                    SettingsWindow settings = TextScaleSettings();
                    using var settingsTracking = new WindowTrackSizeScope(settings, new Size(1960, 1100));
                    try
                    {
                        Assert.True(settings.Width <= room.Width && settings.Height <= room.Height && settings.MinWidth <= room.Width);
                        Assert.Equal(TypeScale.Body * Math.Min(percentage / 100d, room.Width / 780), settings.FontSize, 3);
                        (string, double, double)[] sizes = [("", settings.Width, settings.Height), ("-narrow", settings.MinWidth, settings.MinHeight)];
                        settings.Show();
                        foreach ((string size, double width, double height) in sizes)
                        {
                            (settings.Width, settings.Height) = (width, height);
                            foreach (SettingsSection section in Enum.GetValues<SettingsSection>())
                            {
                                Assert.True(settings.NavigateToSection(section));
                                SettleGalleryLayout(settings);
                                foreach (Expander group in Descendants(settings).OfType<Expander>()) group.IsExpanded = true;
                                SettleGalleryLayout(settings);
                                Check(settings, $"settings-{section.ToString().ToLowerInvariant()}-{name}-{percentage}{monitor}{size}");
                            }
                        }
                    }
                    finally { settings.CloseForExit(); }

                    // The library keeps its size on every monitor.
                    if (monitor.Length > 0) continue;
                    LibraryUxFixture library = CreateLibraryUxFixture("mc-text-scale-layout-");
                    using var libraryTracking = new WindowTrackSizeScope(library.Window, new Size(1320, 800));
                    try
                    {
                        library.Window.Show();
                        var searchHint = (TextBlock)library.Window.FindName("SavedSearchEmptyHint");
                        foreach ((string size, double width, double height) in new[]
                        {
                            ("", 1280d, 760d), ("-narrow", library.Window.MinWidth, library.Window.MinHeight), ("-again", 1280d, 760d),
                        })
                        {
                            (library.Window.Width, library.Window.Height) = (width, height);
                            SettleGalleryLayout(library.Window);
                            WaitForAestheticCards(library.Window, 1);
                            Check(library.Window, $"library-{name}-{percentage}{size}");
                            // The lowest window gives the room of the two hints to the folders and the dates.
                            Assert.Equal((size != "-narrow", size != "-narrow"), (library.Window.TagEmptyHint.IsVisible, searchHint.IsVisible));
                        }
                    }
                    finally { library.Window.CloseForExit(); }

                    var help = new ShortcutHelpWindow
                    {
                        WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000,
                        ShowActivated = false, ShowInTaskbar = false,
                    };
                    try
                    {
                        help.Show();
                        TabControl tabs = Assert.Single(Descendants(help).OfType<TabControl>());
                        for (int index = 0; index < tabs.Items.Count; index++)
                        {
                            tabs.SelectedIndex = index;
                            SettleGalleryLayout(help);
                            Check(help, $"help-{index}-{name}-{percentage}");
                        }
                    }
                    finally { help.Close(); }
                }

                Assert.True(texts > 1000, $"Only {texts} texts were read.");
                Assert.True(cut.Count == 0, string.Join(Environment.NewLine, cut.Distinct()));
            }
            finally
            {
                TextScale.ReaderForTest = null;
                TextScale.RoomForTest = null;
                FluidMotion.AnimationsEnabledOverrideForTest = null;
                application.Shutdown();
            }

            void Check(Window window, string name)
            {
                // Below the smallest size of the window's own scale, a text kept a size that does not follow it.
                double smallest = TypeScale.Micro * window.FontSize / TypeScale.Body;
                foreach (TextBlock text in Descendants(window).OfType<TextBlock>().Where(text => text.IsVisible && text.Text.Length > 0))
                {
                    texts++;
                    if (CutBy(text) is { } element) cut.Add($"{name}: \"{text.Text}\" by {element.GetType().Name} {element.Name}");
                    if (text.FontSize < smallest - 0.01) cut.Add($"{name}: \"{text.Text}\" stays at {text.FontSize:0.#}");
                }

                SaveEvidence(window, $"text-size-{name}.png");
            }
        });

    private static SettingsWindow TextScaleSettings()
    {
        AppSettings saved = NewInstallDefaults.Create();
        return new SettingsWindow(() => saved, _ => new SettingsApplyResult(true, true, true, false, []), NullLogger.Instance, settingsStore: null)
        {
            WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000, Top = -10000, ShowActivated = false, ShowInTaskbar = false,
        };
    }

    /// <summary>The element whose slot is too small for a text, or null. What a page scrolls to is not cut.</summary>
    private static FrameworkElement? CutBy(TextBlock text)
    {
        for (FrameworkElement? element = text; element is not null and not ScrollContentPresenter;
            element = VisualTreeHelper.GetParent(element) as FrameworkElement)
        {
            if (LayoutInformation.GetLayoutClip(element) is not { } clip) continue;
            Rect bounds = text.TransformToAncestor(element).TransformBounds(new Rect(text.RenderSize));
            Rect shown = Rect.Intersect(bounds, clip.Bounds);
            if (shown.IsEmpty || bounds.Width - shown.Width > 1 || bounds.Height - shown.Height > 1) return element;
        }

        return null;
    }
}
