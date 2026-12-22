using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyCapture.App.Ocr;
using MyCapture.App.Recording;
using MyCapture.App.Themes;
using MyCapture.Core.Recording;
using MyCapture.Ocr;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// Going from the mouse to the keyboard and back only changes focus marks. It must not redraw every
/// element of every open window, and an element that draws its own mark must still redraw it.
/// </summary>
public sealed class KeyboardFocusCueRedrawTests
{
    [Fact]
    public void SwitchingInputDoesNotRedrawElementsThatShowNoFocusMark() => StaTestHost.Run(() =>
    {
        RenderCounter[] elements = [new(), new(), new()];
        var panel = new StackPanel();
        foreach (RenderCounter element in elements) panel.Children.Add(element);
        WithWindow(panel, window =>
        {
            KeyboardFocusCue.NotifyPointerInput(window);
            Drain(window);
            int drawn = elements.Sum(element => element.Renders);
            Assert.True(drawn >= elements.Length);
            for (int round = 0; round < 3; round++)
            {
                KeyboardFocusCue.NotifyKeyboardInput(window);
                Drain(window);
                // The value still reaches every element, or the triggers of the controls would stop working.
                Assert.All(elements, element => Assert.True(KeyboardFocusCue.GetIsVisible(element)));
                KeyboardFocusCue.NotifyPointerInput(window);
                Drain(window);
                Assert.All(elements, element => Assert.False(KeyboardFocusCue.GetIsVisible(element)));
            }

            Assert.Equal(drawn, elements.Sum(element => element.Renders));
        });
    });

    [Fact]
    public void TheRecognizedTextOverlayStillRedrawsItsFocusMark() => StaTestHost.Run(() =>
    {
        var overlay = new OcrImageOverlay { Width = 360, Height = 180 };
        overlay.SetImage(BitmapSource.Create(360, 180, 96, 96, PixelFormats.Gray8, null, new byte[360 * 180], 360));
        overlay.SetRegions([new OcrRect(60, 40, 220, 95)]);
        AssertFocusMarkFollowsInput(overlay);
    });

    [Fact]
    public void TheVideoLayerTimelineStillRedrawsItsFocusMark() => StaTestHost.Run(() =>
    {
        var timeline = new VideoLayerTimeline { Width = 480 };
        timeline.Initialize(10_000);
        timeline.SetLayers([new TimedTextOverlay { Text = "Caption", StartMs = 500, EndMs = 9_500 }], []);
        AssertFocusMarkFollowsInput(timeline);
    });

    /// <summary>
    /// Shift, Ctrl and the Windows key alone are held for a drag or a Ctrl+click, so they leave the marks as
    /// they are. Alt starts keyboard use (key hints and menus), like every key that moves or acts.
    /// </summary>
    [Theory]
    [InlineData(Key.LeftShift, false)]
    [InlineData(Key.RightShift, false)]
    [InlineData(Key.LeftCtrl, false)]
    [InlineData(Key.RightCtrl, false)]
    [InlineData(Key.LWin, false)]
    [InlineData(Key.RWin, false)]
    [InlineData(Key.LeftAlt, true)]
    [InlineData(Key.RightAlt, true)]
    [InlineData(Key.Tab, true)]
    [InlineData(Key.Right, true)]
    [InlineData(Key.Enter, true)]
    [InlineData(Key.F6, true)]
    [InlineData(Key.C, true)]
    public void OnlyKeysThatMoveOrActShowTheFocusMarks(Key key, bool shown) => StaTestHost.Run(() =>
    {
        var button = new Button { Content = "Next" };
        WithWindow(button, window =>
        {
            KeyboardFocusCue.NotifyPointerInput(window);
            KeyEventArgs press = EditorKeysTests.KeyArgs(button, key, ime: false, Keyboard.PreviewKeyDownEvent);
            if (key is Key.LeftAlt or Key.RightAlt)
            {
                // Windows reports Alt as a system key.
                typeof(KeyEventArgs).GetMethod("MarkSystem", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(press, null);
                Assert.Equal(Key.System, press.Key);
            }

            button.RaiseEvent(press);
            Assert.Equal(shown, KeyboardFocusCue.GetIsVisible(button));
            KeyboardFocusCue.NotifyPointerInput(window);
        });
    });

    /// <summary>
    /// The inherited value no longer redraws anything by itself, so code that draws from it has to ask for
    /// the change. Triggers in styles need nothing: the properties they set redraw their own element.
    /// </summary>
    [Fact]
    public void EveryFileThatDrawsFromTheCueListensForItsChange()
    {
        string source = Path.Combine(RepositoryRoot(), "src", "MyCapture.App");
        string[] readers = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Where(file => Path.GetFileName(file) != "KeyboardFocusCue.cs")
            .Where(file => File.ReadAllText(file).Contains("KeyboardFocusCue.GetIsVisible(", StringComparison.Ordinal))
            .ToArray();
        Assert.Contains(readers, file => Path.GetFileName(file) == "OcrImageOverlay.cs");
        Assert.All(readers, file => Assert.Contains("KeyboardFocusCue.AddVisibilityChangedHandler(", File.ReadAllText(file)));
    }

    private static void AssertFocusMarkFollowsInput(FrameworkElement element)
    {
        // The bitmap is taken from the parent's origin.
        element.HorizontalAlignment = HorizontalAlignment.Left;
        element.VerticalAlignment = VerticalAlignment.Top;
        WithWindow(element, window =>
        {
            KeyboardFocusCue.NotifyPointerInput(window);
            Assert.Same(element, Keyboard.Focus(element));
            Drain(window);
            byte[] pointer = Pixels(element);
            Assert.Contains(pointer, value => value != 0);
            KeyboardFocusCue.NotifyKeyboardInput(window);
            Drain(window);
            Assert.True(element.IsKeyboardFocused);
            Assert.NotEqual(pointer, Pixels(element));
            KeyboardFocusCue.NotifyPointerInput(window);
            Drain(window);
            Assert.True(element.IsKeyboardFocused);
            Assert.Equal(pointer, Pixels(element));
        });
    }

    private static byte[] Pixels(FrameworkElement element)
    {
        int width = (int)Math.Ceiling(element.ActualWidth), height = (int)Math.Ceiling(element.ActualHeight);
        var image = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        image.Render(element);
        byte[] pixels = new byte[width * height * 4];
        image.CopyPixels(pixels, width * 4, 0);
        return pixels;
    }

    private static void WithWindow(UIElement content, Action<Window> body)
    {
        var window = new Window
        {
            Content = content, Left = -32000, Top = -32000, Width = 520, Height = 320,
            WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false,
        };
        ModernWindowChrome.SetEnabled(window, false);
        FluidMotion.SetWindowEntrance(window, false);
        try
        {
            window.Show();
            Drain(window);
            body(window);
        }
        finally
        {
            KeyboardFocusCue.NotifyPointerInput();
            window.Close();
        }
    }

    private static void Drain(DispatcherObject owner) =>
        owner.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(static () => { }));

    private static string RepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "MyCapture.slnx"))) return directory.FullName;
        throw new DirectoryNotFoundException("The source checkout is required for the focus cue audit.");
    }

    private sealed class RenderCounter : FrameworkElement
    {
        internal RenderCounter()
        {
            Width = 40;
            Height = 20;
        }

        internal int Renders { get; private set; }

        protected override void OnRender(DrawingContext drawingContext)
        {
            Renders++;
            drawingContext.DrawRectangle(Brushes.Gray, null, new Rect(RenderSize));
        }
    }
}
