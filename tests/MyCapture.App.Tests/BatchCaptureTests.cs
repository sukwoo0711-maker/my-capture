using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Capture;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class BatchCaptureTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void F6MovesTheBarAndTabRemainsAvailableForFocus(bool single) => StaTestHost.Run(() =>
    {
        var window = new BatchSelectionWindow(WindowDetectOverlayTests.Frame(), single, false);
        try
        {
            var root = Assert.IsType<Grid>(window.Content);
            root.Measure(new Size(640, 360));
            root.Arrange(new Rect(0, 0, 640, 360));
            root.UpdateLayout();
            var toolbar = Assert.Single(root.Children.OfType<Viewbox>());
            var rows = Assert.IsType<StackPanel>(Assert.IsType<Border>(toolbar.Child).Child);
            Assert.Equal(KeyboardNavigationMode.Cycle, KeyboardNavigation.GetTabNavigation(rows.Children[0]));
            Assert.Contains("F6", Assert.IsType<TextBlock>(rows.Children[1]).Text);
            double top = toolbar.Margin.Top;
            bool Press(Key key)
            {
                var args = new KeyEventArgs(Keyboard.PrimaryDevice, new WindowDetectOverlayTests.TestPresentationSource(), 0, key)
                    { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                window.RaiseEvent(args);
                return args.Handled;
            }
            Assert.False(Press(Key.Tab));
            Assert.Equal(top, toolbar.Margin.Top);
            Assert.True(Press(Key.F6));
            Assert.True(toolbar.Margin.Top > top);
            Assert.True(Press(Key.F6));
            Assert.Equal(top, toolbar.Margin.Top);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void SeveralRegionsAreDroppedOnlyByASecondEscape() => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        var window = new BatchSelectionWindow(WindowDetectOverlayTests.Frame(), single: false, abortOnFocusLoss: false);
        try
        {
            var root = Assert.IsType<Grid>(window.Content);
            var toolbar = Assert.Single(root.Children.OfType<Viewbox>());
            var hint = Assert.IsType<TextBlock>(Assert.IsType<StackPanel>(Assert.IsType<Border>(toolbar.Child).Child).Children[1]);
            bool closed = false;
            window.Closed += (_, _) => closed = true;
            void Layout()
            {
                root.Measure(new Size(1280, 720));
                root.Arrange(new Rect(0, 0, 1280, 720));
                root.UpdateLayout();
            }
            void Add(double left)
            {
                window.Regions.Begin(new PointD(left, 40), 4, false);
                window.Regions.Update(new PointD(left + 60, 90));
                window.Regions.End();
                window.Redraw();
            }
            string Text() => AutomationProperties.GetName(hint);
            Layout();
            string guide = Text();
            Assert.Contains("Enter 각각 저장", guide);
            Assert.Contains("Ctrl+Enter 합치기", guide);
            Add(20);
            Add(120);
            Add(220);
            Layout();
            Thickness place = toolbar.Margin;

            Escape(window);
            Layout();
            Assert.False(closed);
            Assert.Equal(3, window.Areas.Count);
            Assert.Equal(-1, window.Regions.Selected);
            Assert.Equal("Esc 한 번 더: 취소", Text());
            Assert.Equal(place, toolbar.Margin);
            // The key held down is one press.
            Escape(window, repeat: true);
            Assert.False(closed);

            // Another region takes the pending cancel back.
            Add(320);
            Assert.Equal(guide, Text());
            Escape(window);
            Assert.False(closed);
            Escape(window);
            Assert.True(closed);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void OneRegionOrNoneIsLeftWithOneEscape(bool single, bool region) => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        var window = new BatchSelectionWindow(WindowDetectOverlayTests.Frame(), single, abortOnFocusLoss: false);
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        if (region)
        {
            window.Regions.Begin(new PointD(20, 40), 4, false);
            window.Regions.Update(new PointD(80, 90));
            window.Regions.End();
        }
        Escape(window);
        Assert.True(closed);
    });

    private static void Escape(Window window, bool repeat = false)
    {
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, new WindowDetectOverlayTests.TestPresentationSource(), 0, Key.Escape)
            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
        if (repeat) typeof(KeyEventArgs).GetMethod("SetRepeat", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(args, [true]);
        window.RaiseEvent(args);
        Assert.True(args.Handled);
    }

    [Fact]
    public void RegionsRememberPhysicalPixelsOrderAndHistory()
    {
        var model = new BatchRegions(new(-1600, -100, 3520, 1180), false);
        void Drag(PointD start, PointD end, bool create = false)
        {
            model.Begin(start, 6, create);
            model.Update(end);
            model.End();
        }
        Drag(new(100, 100), new(-200, -40));
        Drag(new(30, 20), new(400, 700), true);
        Assert.Equal([new RectD(-200, -40, 300, 140), new RectD(30, 20, 370, 680)], model.Areas);
        Drag(new(399, 699), new(700, 500));
        Assert.Equal(new(30, 20, 670, 480), model.Areas[1]);
        Drag(new(400, 300), new(3000, 3000));
        Assert.Equal(new(1250, 600, 670, 480), model.Areas[1]);
        model.Delete();
        Assert.Single(model.Areas);
        model.Undo();
        Assert.Equal(2, model.Areas.Count);
        model.Undo();
        model.Undo();
        Assert.Equal(300 * 140 + 370 * 680, model.Pixels);
        model.Begin(new(-100, 20), 4, false);
        model.Update(new(200, 200));
        model.End(true);
        Assert.Equal(-200, model.Areas[0].X);
    }

    [Fact]
    public void SingleAreaReplacesAndTinyClicksDoNotOverwrite()
    {
        var model = new BatchRegions(new(0, 0, 640, 480), true);
        foreach (var p in new[] { 1, 40, 80 })
        {
            model.Begin(new(p, p), 4, false);
            model.Update(new(p + 32, p + 28));
            model.End();
        }
        model.Begin(new(200, 240), 4, false);
        model.End();
        Assert.Equal(new(80, 80, 32, 28), Assert.Single(model.Areas));
        model.Undo();
        Assert.Equal(new(40, 40, 32, 28), Assert.Single(model.Areas));
    }

    [Fact]
    public void MoreMenuDispatchesBatchCommandsAndRecordingDoesNotOfferThem() => StaTestHost.Run(() =>
    {
        var bar = new CaptureModeBar();
        var actions = new List<CaptureSelectorAction>();
        bar.ActionRequested += request => actions.Add(request.Action);
        bar.Configure(true, true, true, otherActions: true);
        foreach (var item in bar.CreateMoreMenu().Items.Cast<MenuItem>().Take(2))
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal([CaptureSelectorAction.MultipleRegions, CaptureSelectorAction.Continuous], actions);
        bar.Configure(false, false, false, otherActions: true, recording: true);
        Assert.Single(bar.CreateMoreMenu().Items);
    });

    [Fact]
    public void ContinuousWindowAcceptsTenImmediateGrabsAndDrainsThemInOrderWithoutActivating() => StaTestHost.Run(() =>
    {
        RectD area = new(-960, 0, 960, 540);
        var frames = new List<BitmapSource>();
        var writes = new List<int>();
        var errors = new List<Exception>();
        var allowSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new ContinuousCaptureWindow(area, "Ctrl+Shift+C", region =>
        {
            Assert.Equal(area, region);
            var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr32, null, new byte[4], 4);
            image.Freeze();
            frames.Add(image);
            return Task.FromResult(image);
        }, () => Task.FromResult<RectD?>(area), async (image, _) =>
        {
            await allowSave.Task;
            writes.Add(frames.IndexOf(image));
        }, errors.Add);
        bool activated = false;
        window.Activated += (_, _) => activated = true;
        try
        {
            // Exercise the real request/refresh path without displaying or reading the desktop.
            typeof(ContinuousCaptureWindow).GetField("_excluded", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(window, true);
            Assert.False(window.ShowActivated);
            for (int i = 0; i < 10; i++) window.RequestCapture();
            WindowDetectOverlayTests.PumpUntil(() => frames.Count == 10);
            Assert.Empty(writes);
            Assert.False(window.Drained.IsCompleted);
        }
        finally
        {
            allowSave.TrySetResult();
            WindowDetectOverlayTests.PumpUntil(() => window.Drained.IsCompleted);
            window.Close();
        }
        Assert.True(window.Drained.IsCompletedSuccessfully);
        Assert.Empty(errors);
        Assert.False(activated);
        Assert.Equal(Enumerable.Range(0, 10), writes);
    });

    [Fact]
    public async Task SeriesRecomputesTheMemoryBoundWhenTheAreaChangesAndStopsAtFifty()
    {
        var series = new CaptureSeries();
        var image = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Bgr32, null, new byte[4], 4);
        image.Freeze();
        var errors = new List<Exception?>();
        async Task Burst(int width, int height, int accepted)
        {
            series.SetArea(new RectD(0, 0, width, height));
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int grabs = 0;
            bool Submit() => series.TryTake(() => { grabs++; return Task.FromResult(image); }, _ => gate.Task, errors.Add);
            try
            {
                for (int i = 0; i < accepted; i++) Assert.True(Submit());
                Assert.False(Submit());
                Assert.Equal(accepted, grabs);
                Assert.Throws<InvalidOperationException>(() => series.SetArea(new RectD(0, 0, 10, 10)));
            }
            finally { gate.TrySetResult(); }
            await series.Drained;
        }
        await Burst(7680, 4320, 1);
        await Burst(3840, 2160, 3);
        await Burst(960, 540, 12);
        await Burst(960, 540, 12);
        await Burst(960, 540, 12);
        await Burst(960, 540, 10);
        Assert.Equal(50, series.Count);
        Assert.False(series.CanTake);
        Assert.All(errors, Assert.Null);
    }

    [Fact]
    public async Task SeriesAcquiresBeforePriorWriteFinishesBoundsBacklogAndContinuesAfterFailure()
    {
        var series = new CaptureSeries();
        var first = new TaskCompletionSource<BitmapSource>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bitmap = BitmapSource.Create(5, 5, 96, 96, PixelFormats.Bgr32, null, new byte[100], 20);
        bitmap.Freeze();
        var writes = new List<int>();
        var results = new List<Exception?>();
        int grabs = 0;
        bool Submit(int number) => series.TryTake(() =>
        {
            grabs++;
            return number == 1 ? first.Task : Task.FromResult(bitmap);
        }, image =>
        {
            Assert.Same(bitmap, image);
            writes.Add(number);
            return number == 2 ? Task.FromException(new IOException()) : Task.CompletedTask;
        }, results.Add);
        Assert.True(Submit(1));
        Assert.True(Submit(2));
        Assert.True(Submit(3));
        Assert.False(Submit(4));
        Assert.Equal(3, grabs);
        Assert.Empty(writes);
        first.SetResult(bitmap);
        await series.Drained;
        Assert.Equal([1, 2, 3], writes);
        Assert.Equal(2, series.Count);
        Assert.Equal(0, series.Pending);
        Assert.IsType<IOException>(results[1]);
        Assert.True(Submit(4));
        await series.Drained;
        Assert.Equal(3, series.Count);
    }
}
