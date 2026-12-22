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
using MyCapture.Platform.Display;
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
            LibraryUxFixture library = CreateLibraryUxFixture("mc-text-scale-");
            SettingsWindow settings = TextScaleSettings();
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
                    double room = MonitorEnumerator.GetAll().Min(monitor => monitor.WorkArea.Width / monitor.ScaleFactor);
                    Assert.Equal(Math.Max(leastWidth, Math.Min(leastWidth * 1.5, room)), settings.MinWidth);
                    // A window that does not follow the text size keeps the sizes it was drawn for.
                    Assert.Equal(14, other.FontSize);
                }

                Change(100);
                Assert.Empty(OwnSizes(library.Window).Concat(OwnSizes(settings)));
                Assert.Equal((14d, 14d, leastWidth), (settings.FontSize, library.Window.FontSize, settings.MinWidth));
            }
            finally
            {
                other.Close();
                settings.CloseForExit();
                library.Window.CloseForExit();
                TextScale.ReaderForTest = null;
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
                foreach (int percentage in new[] { 130, 150 })
                {
                    using var language = UiText.UseLanguage(name);
                    TextScale.ReaderForTest = () => percentage;

                    SettingsWindow settings = TextScaleSettings();
                    try
                    {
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
                                Check(settings, $"settings-{section.ToString().ToLowerInvariant()}-{name}-{percentage}{size}");
                            }
                        }
                    }
                    finally { settings.CloseForExit(); }

                    LibraryUxFixture library = CreateLibraryUxFixture("mc-text-scale-layout-");
                    try
                    {
                        library.Window.Show();
                        foreach ((string size, double width, double height) in new[] { ("", 1280d, 760d), ("-narrow", library.Window.MinWidth, library.Window.MinHeight) })
                        {
                            (library.Window.Width, library.Window.Height) = (width, height);
                            SettleGalleryLayout(library.Window);
                            WaitForAestheticCards(library.Window, 1);
                            Check(library.Window, $"library-{name}-{percentage}{size}");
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
                FluidMotion.AnimationsEnabledOverrideForTest = null;
                application.Shutdown();
            }

            void Check(Window window, string name)
            {
                foreach (TextBlock text in Descendants(window).OfType<TextBlock>().Where(text => text.IsVisible && text.Text.Length > 0))
                {
                    texts++;
                    if (CutBy(text) is { } element) cut.Add($"{name}: \"{text.Text}\" by {element.GetType().Name} {element.Name}");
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
