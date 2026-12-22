using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Capture;
using MyCapture.App.Pinning;
using MyCapture.App.Recording;
using MyCapture.App.Themes;
using MyCapture.Core.Primitives;
using MyCapture.Core.Recording;
using MyCapture.Platform.Capture;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// The pin bar, the recording bar and the windows of a capture keep their own chrome but render
/// text as the standard windows do: the UI font, its formatting, antialiasing and literal shaping,
/// and pixel snapping. Menus, which are their own popup roots, take the same settings from the
/// shared ContextMenu style.
/// </summary>
public sealed class FloatingSurfaceTextTests
{
    [Fact]
    public void PinBarAndRecordingBarUseTheStandardTextSettings() => StaTestHost.Run(() =>
    {
        var bar = new PinHoverBar();
        var recording = new RecordingControlWindow(new RectD(100, 100, 640, 360), new RecordingSettings(),
            () => throw new InvalidOperationException("No recorder in this presentation test."), () => "unused.mp4", NullLogger.Instance);
        try
        {
            foreach (Window window in new Window[] { bar, recording })
            {
                string name = window.GetType().Name;
                Assert.Equal(ThemeFonts.Formatting, TextOptions.GetTextFormattingMode(window));
                Assert.Equal(ThemeFonts.Rendering, TextOptions.GetTextRenderingMode(window));
                Assert.Equal(ThemeFonts.Hinting, TextOptions.GetTextHintingMode(window));
                Assert.Equal(System.Globalization.CultureInfo.CurrentUICulture.IetfLanguageTag, window.Language.IetfLanguageTag, ignoreCase: true);
                Assert.False(Typography.GetContextualAlternates(window), $"{name} draws text as typed");
                Assert.False(Typography.GetStandardLigatures(window), $"{name} draws text as typed");
                Assert.True(window.UseLayoutRounding, $"{name} snaps its layout to device pixels");
                Assert.True(window.SnapsToDevicePixels, $"{name} snaps its edges to device pixels");
                Assert.Equal("Font.Ui", ResourceKey(window, Control.FontFamilyProperty));
            }
        }
        finally
        {
            bar.Close();
            recording.CompleteAndClose();
        }
    });

    /// <summary>
    /// The windows a capture puts on screen are not standard windows either, so the card, the batch
    /// selector, the series bar and the countdown each take the same text settings.
    /// </summary>
    [Fact]
    public void CaptureWindowsUseTheStandardTextSettings() => StaTestHost.Run(() =>
    {
        var picture = System.Windows.Media.Imaging.BitmapSource.Create(64, 36, 96, 96, PixelFormats.Bgr32, null, new byte[64 * 36 * 4], 64 * 4);
        picture.Freeze();
        QuickAccessWindow card = QuickAccessLabelFixture.NewCard();
        var countdown = new CountdownWindow(3);
        var batch = new BatchSelectionWindow(new FrozenFrame(picture, new RectD(0, 0, 64, 36), null, 0), false, false);
        var series = new ContinuousCaptureWindow(new RectD(0, 0, 64, 36), string.Empty,
            _ => throw new InvalidOperationException(), () => Task.FromResult<RectD?>(null), (_, _) => Task.CompletedTask, _ => { });
        try
        {
            foreach (Window window in new Window[] { card, countdown, batch, series })
            {
                string name = window.GetType().Name;
                Assert.Equal((name, "Font.Ui"), (name, ResourceKey(window, Control.FontFamilyProperty)));
                Assert.Equal((name, ThemeFonts.Formatting), (name, TextOptions.GetTextFormattingMode(window)));
                Assert.Equal((name, ThemeFonts.Rendering), (name, TextOptions.GetTextRenderingMode(window)));
                Assert.Equal((name, ThemeFonts.Hinting), (name, TextOptions.GetTextHintingMode(window)));
                Assert.False(Typography.GetContextualAlternates(window), $"{name} draws text as typed");
                // The card's preview and the countdown's ring need the sizes their layout measured.
                Assert.Equal((name, window is not (QuickAccessWindow or CountdownWindow)), (name, window.UseLayoutRounding));
            }
        }
        finally
        {
            card.CloseNow();
            countdown.Close();
            batch.Close();
            series.Close();
        }
    });

    /// <summary>The ring circles the digit and reaches past its line box, so nothing around it may clip.</summary>
    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(1.75)]
    [InlineData(2.0)]
    public void TheCountdownRingIsWholeAtEveryDisplayScale(double scale) => StaTestHost.Run(() =>
    {
        var window = new CountdownWindow(3);
        try
        {
            // The shipped font: its line box is what the rounding cut short.
            window.FontFamily = ThemeFonts.Ui;
            var panel = (FrameworkElement)window.Content;
            VisualTreeHelper.SetRootDpi(panel, new DpiScale(scale, scale));
            panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            panel.Arrange(new Rect(panel.DesiredSize));

            var ring = (DependencyObject)typeof(CountdownWindow).GetField("_ring",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window)!;
            for (DependencyObject? part = ring; part is Visual visual; part = VisualTreeHelper.GetParent(part))
                Assert.True(VisualTreeHelper.GetClip(visual) is null, $"{part.GetType().Name} clips the ring at {scale:P0}");
        }
        finally { window.Close(); }
    });

    /// <summary>
    /// The pin's bottom message ("Copied", a failure, translation progress) is interface text: it
    /// takes the UI font and text settings of the hover bar above it. The pin window itself keeps
    /// the system font, so its selection views keep the fonts their pictures were drawn with.
    /// </summary>
    [Fact]
    public void PinMessageUsesTheUiFontAndItsTextSettings() => StaTestHost.Run(() =>
    {
        var image = System.Windows.Media.Imaging.BitmapSource.Create(8, 8, 96, 96, PixelFormats.Bgra32, null, new byte[8 * 8 * 4], 8 * 4);
        image.Freeze();
        var pin = new PinWindow(PinContent.FromImage(image), new MyCapture.Core.Pin.PinViewState(320, 180, 1, 1, .1), -10000, -10000)
        {
            ShowActivated = false,
        };
        try
        {
            FrameworkElement message = pin.FeedbackSurfaceForTest;
            Assert.Equal("Font.Ui", ResourceKey(message, Control.FontFamilyProperty));
            Assert.Equal(ThemeFonts.Formatting, TextOptions.GetTextFormattingMode(message));
            Assert.Equal(ThemeFonts.Rendering, TextOptions.GetTextRenderingMode(message));
            Assert.Equal(ThemeFonts.Hinting, TextOptions.GetTextHintingMode(message));
            Assert.Equal(System.Globalization.CultureInfo.CurrentUICulture.IetfLanguageTag, message.Language.IetfLanguageTag, ignoreCase: true);
            Assert.False(Typography.GetContextualAlternates(message), "The pin message draws text as typed");
            Assert.Null(ResourceKey(pin, Control.FontFamilyProperty));
        }
        finally { pin.Close(); }
    });

    /// <summary>
    /// The pin's message is a floating surface like the hover bar above it, so it carries the
    /// same one-DIP Border.Subtle outline. The outline takes its DIP from the padding, so the
    /// message keeps its size and its text stays where it was, in DIPs; at fractional scales the
    /// border's device-pixel rounding can still move them by a pixel.
    /// </summary>
    [Fact]
    public void PinMessageHasTheHoverBarOutline() => StaTestHost.Run(() =>
    {
        var image = System.Windows.Media.Imaging.BitmapSource.Create(8, 8, 96, 96, PixelFormats.Bgra32, null, new byte[8 * 8 * 4], 8 * 4);
        image.Freeze();
        var pin = new PinWindow(PinContent.FromImage(image), new MyCapture.Core.Pin.PinViewState(320, 180, 1, 1, .1), -10000, -10000)
        {
            ShowActivated = false,
        };
        var bar = new PinHoverBar();
        try
        {
            Border message = Assert.IsType<Border>(pin.FeedbackSurfaceForTest);
            Border surface = Assert.IsType<Border>(bar.Content);
            Assert.Equal(new Thickness(1), surface.BorderThickness);
            Assert.Equal(surface.BorderThickness, message.BorderThickness);
            Assert.Equal("Border.Subtle", ResourceKey(surface, Border.BorderBrushProperty));
            Color subtle = Application.Current?.Resources["Border.Subtle"] is SolidColorBrush token
                ? token.Color
                : Color.FromRgb(0x2B, 0x3A, 0x50);
            Assert.Equal(subtle, Assert.IsType<SolidColorBrush>(message.BorderBrush).Color);
            Assert.Equal(new Thickness(10, 5, 10, 5), new Thickness(
                message.Padding.Left + message.BorderThickness.Left, message.Padding.Top + message.BorderThickness.Top,
                message.Padding.Right + message.BorderThickness.Right, message.Padding.Bottom + message.BorderThickness.Bottom));
        }
        finally
        {
            bar.Close();
            pin.Close();
        }
    });

    [Fact]
    public void MenusUseTheUiFontAndItsTextSettings() => StaTestHost.Run(() =>
    {
        ResourceDictionary resources = SystemHighContrastThemeTests.LoadTheme();
        Style style = Assert.IsType<Style>(resources[typeof(ContextMenu)]);
        Setter Setter(DependencyProperty property) => style.Setters.OfType<Setter>().Single(setter => setter.Property == property);
        Assert.Equal("Font.Ui", Assert.IsType<DynamicResourceExtension>(Setter(Control.FontFamilyProperty).Value).ResourceKey);
        Assert.Equal(ThemeFonts.Formatting, Setter(TextOptions.TextFormattingModeProperty).Value);
        Assert.Equal(ThemeFonts.Rendering, Setter(TextOptions.TextRenderingModeProperty).Value);
        Assert.Equal(ThemeFonts.Hinting, Setter(TextOptions.TextHintingModeProperty).Value);
        Assert.Equal(false, Setter(Typography.ContextualAlternatesProperty).Value);
        Assert.Equal(true, Setter(FrameworkElement.UseLayoutRoundingProperty).Value);
    });

    private static string? ResourceKey(DependencyObject element, DependencyProperty property) =>
        element.ReadLocalValue(property) is { } value && value.GetType().Name == "ResourceReferenceExpression"
            ? value.GetType().GetProperty("ResourceKey")?.GetValue(value) as string
            : null;
}
