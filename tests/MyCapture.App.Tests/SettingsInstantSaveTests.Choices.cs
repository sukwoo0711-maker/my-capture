using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using MyCapture.App.Settings;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Recording;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>Values that are picked or adjusted instead of typed from memory, and what a typed pattern gives.</summary>
public sealed partial class SettingsInstantSaveTests
{
    [Fact]
    public Task OpacityIsTypedInPercentOrSetWithItsSlider() => Isolated(nameof(OpacityIsTypedInPercentOrSetWithItsSlider), () =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        Application app = CreateApplication();
        try
        {
            using var host = new LibraryLimitHost(captures: 0, configure: settings =>
            {
                settings.Pin.InitialOpacity = .753;
                settings.Annotation.HighlighterAlpha = 102;
            });
            // An opacity finer than a whole percent stays as it was until the field is edited.
            TextBox pin = host.Focus(nameof(SettingsDraft.InitialOpacityPercent));
            var pinSlider = (Slider)host.Window.FindName("InitialOpacitySlider");
            Assert.Equal(("75", 75.0, 20.0, 100.0), (pin.Text, pinSlider.Value, pinSlider.Minimum, pinSlider.Maximum));
            Assert.Equal(AutomationProperties.GetName(pin), AutomationProperties.GetName(pinSlider));
            host.Draft.PlayCaptureSound = !host.Draft.PlayCaptureSound;
            host.Settle();
            Assert.Equal(.753, host.Store.Load().Pin.InitialOpacity);

            // Out of range: the text and its message stay, and the slider rests at its end.
            Type(pin, "5");
            host.Clock.Advance(1000);
            Assert.Equal(("5", 20.0), (pin.Text, pinSlider.Value));
            Assert.True(Validation.GetHasError(pin));
            Type(pin, "35");
            host.Clock.Advance(1000);
            Assert.Equal(35, pinSlider.Value);
            Assert.Equal(.753, host.Store.Load().Pin.InitialOpacity);
            host.Focus(nameof(SettingsDraft.ZoomStep));
            host.Clock.Advance(1000);
            Assert.Equal(.35, host.Store.Load().Pin.InitialOpacity);
            pinSlider.Value = 55;
            host.Clock.Advance(1000);
            Assert.Equal("55", pin.Text);
            Assert.Equal(.55, host.Store.Load().Pin.InitialOpacity);

            // 3 on the way to 35 is a valid highlighter opacity, and still not one to save.
            TextBox highlighter = host.Focus(nameof(SettingsDraft.HighlighterOpacityPercent));
            var slider = (Slider)host.Window.FindName("HighlighterOpacitySlider");
            Assert.Equal(("40", 40.0, 0.0, 100.0), (highlighter.Text, slider.Value, slider.Minimum, slider.Maximum));
            Type(highlighter, "3");
            host.Draft.PlayCaptureSound = !host.Draft.PlayCaptureSound;
            host.Clock.Advance(1000);
            Assert.Equal(host.Draft.PlayCaptureSound, host.Store.Load().General.PlayCaptureSound);
            Assert.Equal(102, host.Store.Load().Annotation.HighlighterAlpha);
            Type(highlighter, "35");
            host.Focus(nameof(SettingsDraft.FontSize));
            host.Clock.Advance(1000);
            Assert.Equal(89, host.Store.Load().Annotation.HighlighterAlpha);
            slider.Value = 0;
            host.Clock.Advance(1000);
            Assert.Equal(("0", (byte)0), (highlighter.Text, host.Store.Load().Annotation.HighlighterAlpha));
        }
        finally { app.Shutdown(); }
    });

    [Fact]
    public Task TheFrameRateIsPickedFromTheRatesARecordingCanUse() => Isolated(nameof(TheFrameRateIsPickedFromTheRatesARecordingCanUse), () =>
    {
        using var language = UiText.UseLanguage("en-US");
        Application app = CreateApplication();
        try
        {
            using var host = new LibraryLimitHost(captures: 0);
            var box = Assert.IsType<ComboBox>(host.Window.FindSettingControl(nameof(SettingsDraft.RecordingFrameRate)));
            Assert.Equal(SettingsRanges.RecordingFrameRates.Select(rate => rate.ToString()), box.Items.Cast<ComboBoxItem>().Select(item => (string)item.Tag));
            Assert.Equal(box.Items.Cast<ComboBoxItem>().Select(item => item.Tag), box.Items.Cast<ComboBoxItem>().Select(item => item.Content));
            Assert.Equal("30", box.SelectedValue);
            box.SelectedValue = "60";
            host.Settle();
            Assert.Equal(RecordingFrameRate.Fps60, host.Store.Load().Recording.FrameRate);
        }
        finally { app.Shutdown(); }
    });

    [Fact]
    public Task RecognitionLanguagesArePickedByName() => Isolated(nameof(RecognitionLanguagesArePickedByName), () =>
    {
        Application app = CreateApplication();
        try
        {
            using (UiText.UseLanguage("ko-KR"))
            using (var host = new LibraryLimitHost(captures: 0, configure: settings => settings.Ocr.PreferredLanguages = ["ko-KR", "en-US"]))
            {
                host.Window.ReadableLanguages = () => ["en-US", "ja", "ko"];
                Assert.Equal(("영어, 일본어, 한국어", "한국어"), Shown(host, "RecognitionLanguageBox"));
                Assert.Equal(("없음, 영어, 일본어", "영어"), Shown(host, "SecondRecognitionLanguageBox"));

                // The second as the first: the two trade places. What was typed as ko-KR is saved as such.
                Pick(host, "RecognitionLanguageBox", "영어", "en-US", "ko-KR");
                Assert.Equal(("없음, 일본어, 한국어", "한국어"), Shown(host, "SecondRecognitionLanguageBox"));
                Pick(host, "SecondRecognitionLanguageBox", "일본어", "en-US", "ja");
                Pick(host, "RecognitionLanguageBox", "한국어", "ko-KR", "ja");
                Pick(host, "SecondRecognitionLanguageBox", "없음", "ko-KR");
                Pick(host, "SecondRecognitionLanguageBox", "영어", "ko-KR", "en-US");
            }

            using (UiText.UseLanguage("en-US"))
            using (var host = new LibraryLimitHost(captures: 0, configure: settings =>
            {
                settings.Ocr.Quality = OcrQuality.Balanced;
                settings.Ocr.PreferredLanguages = ["en-GB", "ko", "zh-Hant-TW", "ja"];
            }))
            {
                // Until the installed languages are known, none is called missing.
                Assert.Equal(("Chinese (Traditional), English, Japanese, Korean", "English"), Shown(host, "RecognitionLanguageBox"));
                // en-GB reads with the installed en-US; a language this PC lacks stays, and says so.
                host.Window.ReadableLanguages = () => ["en-US", "ja"];
                Assert.Equal(("Chinese (Traditional) (not installed), English, Japanese, Korean (not installed)", "English"),
                    Shown(host, "RecognitionLanguageBox"));
                Assert.Equal("Korean (not installed)", Shown(host, "SecondRecognitionLanguageBox").Selected);
                // The accurate model reads Korean itself.
                host.Draft.OcrQuality = OcrQualityNames.Accurate;
                Assert.Equal("Korean", Shown(host, "SecondRecognitionLanguageBox").Selected);
                // Languages after the second were typed in an earlier version; changing the first two keeps them.
                Pick(host, "SecondRecognitionLanguageBox", "Japanese", "en-GB", "ja", "zh-Hant-TW");
                Pick(host, "SecondRecognitionLanguageBox", "Korean", "en-GB", "ko", "zh-Hant-TW");
            }
        }
        finally { app.Shutdown(); }

        static (string Names, string? Selected) Shown(LibraryLimitHost host, string box)
        {
            var list = (ComboBox)host.Window.FindName(box);
            return (string.Join(", ", list.Items.Cast<RecognitionLanguage>().Select(language => language.Name)), (list.SelectedItem as RecognitionLanguage)?.Name);
        }

        static void Pick(LibraryLimitHost host, string box, string name, params string[] saved)
        {
            var list = (ComboBox)host.Window.FindName(box);
            list.SelectedItem = list.Items.Cast<RecognitionLanguage>().Single(language => language.Name == name);
            host.Settle();
            Assert.Equal(saved, host.Store.Load().Ocr.PreferredLanguages);
            Assert.Equal(name, Shown(host, box).Selected);
        }
    });

    [Fact]
    public Task TheFilenamePatternShowsTheNameItGives() => Isolated(nameof(TheFilenamePatternShowsTheNameItGives), () =>
    {
        Application app = CreateApplication();
        try
        {
            using (UiText.UseLanguage("ko-KR"))
            using (var host = new LibraryLimitHost(captures: 0))
            {
                var preview = (TextBlock)host.Window.FindName("FileNamePreview");
                string Name() => KoreanWordWrap.Strip(preview.Text);
                Assert.Matches(@"^결과: 창 제목_\d{8}_\d{6}\.png$", Name());
                TextBox box = host.Focus(nameof(SettingsDraft.FileNamePattern));
                box.Text = " memo:{yyyy} ";
                Assert.Equal($"결과: {QuickSaveNaming.BuildStem("memo:{yyyy}", DateTimeOffset.Now)}.png", Name());
                Assert.DoesNotContain("memo:", Name(), StringComparison.Ordinal);
                // No name to show: the message under the box says why.
                box.Text = " ";
                Assert.Equal(Visibility.Collapsed, preview.Visibility);
                Assert.True(Validation.GetHasError(box));
                box.Text = "zebra";
                Assert.Equal((Visibility.Visible, "결과: zebra.png"), (preview.Visibility, Name()));
                // The search finds labels, not what the user typed.
                host.Window.FilterSettings("zebra");
                Assert.Null(host.Window.FirstSearchMatch);
                host.Window.FilterSettings(string.Empty);
            }

            using (UiText.UseLanguage("en-US"))
            using (var host = new LibraryLimitHost(captures: 0))
                Assert.Matches(@"^Result: Window title_\d{8}_\d{6}\.png$", ((TextBlock)host.Window.FindName("FileNamePreview")).Text);
        }
        finally { app.Shutdown(); }
    });

    [Fact]
    public Task ShortcutRowsKeepOneRowAtEveryWidth() => Isolated(nameof(ShortcutRowsKeepOneRowAtEveryWidth), () =>
    {
        Application app = CreateApplication();
        try
        {
            foreach (string name in new[] { "ko-KR", "en-US" })
            {
                using var language = UiText.UseLanguage(name);
                using var host = new LibraryLimitHost(captures: 0);
                Assert.True(host.Window.NavigateToSetting(nameof(SettingsDraft.CaptureWindowHotkey)));
                Assert.True(host.Window.NavigateToSetting(nameof(SettingsDraft.CaptureHotkey)));
                foreach ((string size, double width, double height, bool named) in new[]
                    { ("", 940.0, 700.0, true), ("-narrow", 780, 560, false), ("-wide-again", 940, 700, true) })
                {
                    host.Window.Width = width;
                    host.Window.Height = height;
                    Pump(300);
                    HotkeyRecorder[] recorders = Descendants(host.Window).OfType<HotkeyRecorder>().ToArray();
                    Assert.Equal(15, recorders.Length);
                    foreach (HotkeyRecorder recorder in recorders)
                    {
                        string row = $"{name}{size} {AutomationProperties.GetName(recorder)}";
                        var commands = (WrapPanel)recorder.Children[0];
                        Button[] buttons = commands.Children.OfType<Button>().ToArray();
                        Assert.True(commands.ActualHeight <= buttons[0].ActualHeight + .5, $"{row}: {commands.ActualHeight} for a {buttons[0].ActualHeight} box");
                        Assert.All(buttons.Where(button => button.IsVisible), button => Assert.True(
                            button.TranslatePoint(new Point(button.ActualWidth, 0), recorder).X <= recorder.ActualWidth + .5, row));
                        Assert.Equal(buttons[0].ActualWidth, ((WrapPanel)recorders[0].Children[0]).Children.OfType<Button>().First().ActualWidth, .5);
                        Button reset = buttons[2];
                        Assert.Equal(recorder.DefaultText.Length > 0, reset.IsVisible);
                        Assert.Equal(UiText.Get("Hotkey.Reset"), AutomationProperties.GetName(reset));
                        if (!reset.IsVisible) continue;
                        if (named) Assert.Equal((UiText.Get("Hotkey.Reset"), null), (reset.Content, reset.ToolTip));
                        else
                        {
                            Assert.IsType<SymbolIcon>(reset.Content);
                            Assert.Equal(UiText.Get("Hotkey.Reset"), reset.ToolTip);
                            Assert.Equal(reset.ActualHeight, reset.ActualWidth, .5);
                        }
                    }

                    if (size != "-wide-again") RenderShown(host.Window, $"settings-shortcuts-{name}{size}.png");
                }
            }
        }
        finally { app.Shutdown(); }
    });

    [Fact]
    public Task ChoicesAndFolderCommandsFitAtEveryWidth() => Isolated(nameof(ChoicesAndFolderCommandsFitAtEveryWidth), () =>
    {
        Application app = CreateApplication();
        try
        {
            foreach (string name in new[] { "ko-KR", "en-US" })
            {
                using var language = UiText.UseLanguage(name);
                using var host = new LibraryLimitHost(captures: 0);
                host.Window.ReadableLanguages = () => ["en-US", "ja", "ko", "zh-Hans-CN", "zh-Hant-TW"];
                foreach ((string page, string setting) in new[]
                {
                    ("recording", nameof(SettingsDraft.RecordingFrameRate)), ("editing", nameof(SettingsDraft.HighlighterOpacityPercent)),
                    ("pins", nameof(SettingsDraft.InitialOpacityPercent)), ("text", nameof(SettingsDraft.PreferredLanguages)),
                    ("storage", nameof(SettingsDraft.FileNamePattern)),
                })
                {
                    Assert.True(host.Window.NavigateToSetting(setting));
                    foreach ((string size, double width, double height) in new[] { ("", 940.0, 700.0), ("-narrow", 780, 560) })
                    {
                        host.Window.Width = width;
                        host.Window.Height = height;
                        Pump(300);
                        var content = (FrameworkElement)host.Window.Content;
                        foreach (string control in new[] { "RecordingFrameRateSelector", "HighlighterOpacityBox", "HighlighterOpacitySlider",
                            "InitialOpacityBox", "InitialOpacitySlider", "RecognitionLanguageBox", "SecondRecognitionLanguageBox", "FileNamePreview" })
                        {
                            var element = (FrameworkElement)host.Window.FindName(control);
                            if (!element.IsVisible) continue;
                            Rect bounds = element.TransformToAncestor(content).TransformBounds(new Rect(element.RenderSize));
                            Assert.True(bounds.Width > 40 && bounds.Right <= content.ActualWidth + .5, $"{name}{size} {control}: {bounds}");
                            Assert.True(element.ActualHeight + .5 >= element.DesiredSize.Height - element.Margin.Top - element.Margin.Bottom, $"{name}{size} {control}");
                        }

                        if (page == "storage")
                        {
                            // The folder commands are as large as any other command (design-system/mycapture/MASTER.md).
                            Button[] folders = Visuals(content).OfType<Button>().Where(button =>
                                ReferenceEquals(button.Style, host.Window.FindResource("Settings.BrowseButton"))).ToArray();
                            Assert.Equal(3, folders.Length);
                            Assert.All(folders, button =>
                            {
                                Assert.Equal((36.0, true), (button.ActualHeight, button.ActualWidth >= 96));
                                TextBlock text = Assert.Single(Visuals(button).OfType<TextBlock>(), text => text.IsVisible && text.Text.Length > 0);
                                Assert.Equal((button.FontSize, host.Window.FindResource("Text.Primary")), (text.FontSize, text.Foreground));
                            });
                        }

                        RenderShown(host.Window, $"settings-choices-{page}-{name}{size}.png");
                    }
                }
            }
        }
        finally { app.Shutdown(); }

        // A field's note is shown by its template, not kept in the logical tree.
        static IEnumerable<DependencyObject> Visuals(DependencyObject root) => Enumerable.Range(0, VisualTreeHelper.GetChildrenCount(root))
            .Select(index => VisualTreeHelper.GetChild(root, index)).SelectMany(child => Visuals(child).Prepend(child));
    });
}
