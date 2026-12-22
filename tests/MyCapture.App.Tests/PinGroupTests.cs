using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Diagnostics;
using MyCapture.App.Pinning;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using MyCapture.Core.Themes;
using MyCapture.Platform.Display;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class PinGroupTests
{
    private static readonly RectD Desktop = new(-1200, 0, 3120, 1080);
    private static readonly MonitorInfo Screen = new("fake", Desktop, Desktop, 96, true);
    private static readonly PinSettings Settings = new()
    {
        RestoreOpenPinsOnLaunch = true, LightweightImagePins = false, ClosedWindowRestoreLimit = 0,
    };

    private static PinManager Manager() => new(() => Settings, NullLogger.Instance)
    {
        ReadRestoreMonitorsForTest = () => [Screen],
        ReadPlacementMonitorForTest = () => Screen,
        ShowPinForTest = (_, _) => { },
        ActivatePinForTest = _ => { },
        BeforeShowForTest = pin =>
        {
            pin.DragDesktopForTest = () => Desktop;
            pin.ReadWorkArea = _ => pin.GroupDesktop;
        },
    };

    private static PinWindow Add(PinManager pins, int x, int y, int w = 240, int h = 120)
    {
        BitmapSource image = EditorKeysTests.Solid(w, h, 0x70);
        var placement = new PinClosedPlacement(new RectD(x, y, w, h), Screen.DeviceName, Desktop);
        return pins.RestoreSessionPin(new PinManager.ClosedPin(PinContent.FromImage(image), w, h, 1, 1, placement));
    }

    [Fact]
    public void GroupDragAndKeyboardUseOneClampedDeltaAndLeaveHiddenPinsAlone() => StaTestHost.Run(() =>
    {
        PinManager pins = Manager();
        try
        {
            PinWindow a = Add(pins, -1000, 200), b = Add(pins, 1500, 30), c = Add(pins, 80, 70);
            pins.GroupWith(a, b.PracticeId);
            Assert.True(a.TryMoveGroup(1000, -100));
            Assert.Equal(Desktop.Right - PinWindow.GrabMarginDip, b.Left);
            Assert.Equal(0, b.Top);
            Assert.Equal(2500, b.Left - a.Left);
            Assert.Equal(170, a.Top - b.Top);
            Assert.True(b.HandleKey(Key.Left, ModifierKeys.Shift));
            Assert.Equal(2500, b.Left - a.Left);
            Assert.True(b.Left < Desktop.Right - PinWindow.GrabMarginDip);
            Assert.Equal(80, c.Left);
            pins.GroupWith(b, c.PracticeId);
            c.State.IsHidden = true;
            Assert.True(a.TryMoveGroup(-900, 300));
            Assert.Equal(1600, b.Left);
            Assert.Equal(80, c.Left);
            pins.Ungroup(a, all: false);
            Assert.Null(a.GroupId);
            Assert.False(a.TryMoveGroup(0, 100));
            Assert.Equal(b.GroupId, c.GroupId);
            Assert.NotNull(b.GroupId);
            pins.Ungroup(b, all: true);
            Assert.All(pins.SnapshotOpenPins(), pin => Assert.Null(pin.GroupId));
        }
        finally { pins.CloseAllForExit(); }
    });

    [Fact]
    public void AlignmentAndSpacingPreserveOrderAndAspectRatio() => StaTestHost.Run(() =>
    {
        PinManager pins = Manager();
        try
        {
            PinWindow a = Add(pins, -500, 70), b = Add(pins, -120, 180, 160, 160), c = Add(pins, 500, 650);
            pins.GroupVisiblePins(a);
            pins.LayoutGroup(a, PinGroupLayout.SpaceAcross);
            Assert.Equal(b.Left - a.Left - a.Width, c.Left - b.Left - b.Width);
            Assert.Equal(180, b.Top);
            pins.LayoutGroup(a, PinGroupLayout.SpaceDown);
            Assert.Equal(b.Top - a.Top - a.Height, c.Top - b.Top - b.Height);
            pins.LayoutGroup(a, PinGroupLayout.SameWidth);
            Assert.Equal(a.Width, b.Width);
            Assert.Equal(b.Width, b.Height);
            pins.LayoutGroup(a, PinGroupLayout.SameHeight);
            Assert.Equal(a.Height, b.Height);
            Assert.Equal(b.Width, b.Height);
            Assert.Equal(1, a.State.Zoom);
            pins.LayoutGroup(a, PinGroupLayout.Row);
            Assert.Equal(a.Top, b.Top);
            Assert.Equal(a.Top, c.Top);
            Assert.Equal(a.Left + a.Width + 12, b.Left);
            pins.LayoutGroup(a, PinGroupLayout.Column);
            Assert.Equal(a.Left, c.Left);
            Assert.Equal(b.Top + b.Height + 12, c.Top);
            b.State.SetCollapsed(true);
            Assert.False(Item(Menu(a), "Pin.Group.SameWidth").IsEnabled);
            Assert.False(Item(Menu(a), "Pin.Group.SameHeight").IsEnabled);
        }
        finally { pins.CloseAllForExit(); }
    });

    [Fact]
    public void OversizedRowsKeepDistinctPositionsInsteadOfStackingPinsAtTheEdge() => StaTestHost.Run(() =>
    {
        PinManager pins = Manager();
        try
        {
            PinWindow a = Add(pins, 0, 50);
            a.DragDesktopForTest = () => new RectD(0, 0, 320, 200);
            Add(pins, 150, 30);
            Add(pins, 300, 40);
            Add(pins, 450, 20);
            pins.GroupVisiblePins(a);
            pins.LayoutGroup(a, PinGroupLayout.Row);
            Assert.Equal(4, pins.GroupMembers(a).Select(member => member.Left).Distinct().Count());
            Assert.All(pins.GroupMembers(a), member => Assert.InRange(member.Left, 0, 320 - PinWindow.GrabMarginDip));
        }
        finally { pins.CloseAllForExit(); }
    });

    [Fact]
    public void GroupsRemainSeparateAndAStaleMenuCannotGroupAClosedPin() => StaTestHost.Run(() =>
    {
        PinManager pins = Manager();
        try
        {
            PinWindow a = Add(pins, 10, 20), b = Add(pins, 400, 90);
            MenuItem stale = Assert.Single(Menu(a).Items.OfType<MenuItem>());
            b.Close();
            Click(stale);
            Assert.Null(a.GroupId);
            b = Add(pins, 400, 90);
            PinWindow c = Add(pins, 600, 400), d = Add(pins, 800, 60);
            pins.GroupWith(a, b.PracticeId);
            pins.GroupWith(c, d.PracticeId);
            pins.GroupWith(a, d.PracticeId);
            Assert.Equal(a.GroupId, b.GroupId);
            Assert.NotEqual(a.GroupId, c.GroupId);
            Assert.Equal(c.GroupId, d.GroupId);
            Click(Item(Menu(a), "Pin.Group.Ungroup"));
            Assert.Null(b.GroupId);
            Assert.NotNull(c.GroupId);
        }
        finally { pins.CloseAllForExit(); }
    });

    [Fact]
    public void SessionRoundTripRetainsGroupAndDoesNotGroupUnrelatedPins() => StaTestHost.Run(() =>
    {
        string root = TestRecycleBin.CreateTempSubdirectory("pin-groups-").FullName;
        PinManager pins = Manager();
        try
        {
            var store = new PinSessionStore(root, NullLogger.Instance);
            PinSessionService Session() => new(pins, store, () => Settings, Dispatcher.CurrentDispatcher, NullLogger.Instance);
            PinWindow a = Add(pins, 20, 30), b = Add(pins, 400, 90);
            Add(pins, 870, 320);
            pins.GroupWith(a, b.PracticeId);
            Guid? group = a.GroupId;
            Assert.NotNull(group);
            using (var save = Session()) Assert.True(save.SaveNow().IsComplete);
            pins.CloseAllForExit();
            using var restore = Session();
            Task task = restore.RestoreAsync();
            var frame = new DispatcherFrame();
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            _ = task.ContinueWith(_ => dispatcher.BeginInvoke(new Action(() => frame.Continue = false)), TaskScheduler.Default);
            var timer = new DispatcherTimer(TimeSpan.FromSeconds(15), DispatcherPriority.Send,
                (_, _) => frame.Continue = false, dispatcher);
            try { Dispatcher.PushFrame(frame); }
            finally { timer.Stop(); }
            Assert.True(task.IsCompletedSuccessfully, task.Exception?.ToString());
            IReadOnlyList<PinWindow> restored = pins.SnapshotOpenPinWindows();
            Assert.Equal(2, restored.Count(p => p.GroupId == group));
            Assert.Single(restored, p => p.GroupId is null);
            Assert.All(restored, p => Assert.False(p.IsShown));
        }
        finally
        {
            pins.CloseAllForExit();
            TestRecycleBin.DeleteDirectory(root, recursive: true);
        }
    });

    [Fact]
    public void IdenticallySizedCandidatesUseTextOrWindowTitleWithoutLoadingImagePixels() => StaTestHost.Run(() =>
    {
        PinManager pins = Manager();
        try
        {
            PinWindow a = Add(pins, 0, 0);
            var picture = EditorKeysTests.Solid(240, 120, 0x70);
            pins.PinImage(picture, MyCapture.Core.Capture.CaptureProvenance.Create(windowTitle: "Build queue"));
            pins.PinRenderedText(picture, "Item\tCount\r\nBlue\t1", true);
            string[] labels = Menu(a).Items.OfType<MenuItem>().Select(item => (string)item.Header).ToArray();
            Assert.Contains(labels, label => label.Contains("Build queue", StringComparison.Ordinal));
            Assert.Contains(labels, label => label.Contains("Item", StringComparison.Ordinal) && label.Contains("Count", StringComparison.Ordinal));
        }
        finally { pins.CloseAllForExit(); }
    });

    private static MenuItem Menu(PinWindow pin)
    {
        ContextMenu menu = pin.ContextMenu!;
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        return Assert.Single(menu.Items.OfType<MenuItem>(), item => Equals(item.Header,
            pin.GroupId is not null ? UiText.Format("Pin.Group.Count", pin.GroupManager!.GroupMembers(pin).Count)
            : UiText.Get("Pin.Group.Create")));
    }

    private static MenuItem Item(MenuItem parent, string key) =>
        Assert.Single(parent.Items.OfType<MenuItem>(), item => Equals(item.Header, UiText.Get(key)));

    private static void Click(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    [Theory]
    [InlineData("ko-KR")]
    [InlineData("en-US")]
    public void ContextMenuGroupsThreePinsAndOffersTheLayoutCommands(string language) => StaTestHost.Run(() =>
    {
        using var culture = UiText.UseLanguage(language);
        PinManager pins = Manager();
        try
        {
            PinWindow a = Add(pins, 25, 35);
            ContextMenu menu = a.ContextMenu!;
            menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
            RenderRows(menu.Items, $"single-{language}");
            Add(pins, 400, 90, 140, 85);
            Add(pins, 640, 30, 180, 110);
            MenuItem group = Menu(a);
            RenderRows(group.Items, $"create-{language}");
            Click(Item(group, "Pin.Group.All"));
            Assert.Equal(3, pins.GroupMembers(a).Count);
            group = Menu(a);
            Assert.True(Item(group, "Pin.Group.SpaceAcross").IsEnabled);
            Assert.True(Item(group, "Pin.Group.Grid").IsEnabled);
            Click(Item(group, "Pin.Group.Row"));
            Assert.All(pins.GroupMembers(a), p => Assert.Equal(a.Top, p.Top));
            RenderRows(menu.Items, $"group-{language}");
            RenderRows(group.Items, $"commands-{language}");
            Click(Item(group, "Pin.Group.Leave"));
            Assert.Null(a.GroupId);
            Assert.All(pins.SnapshotOpenPinWindows(), p => Assert.False(p.IsShown));
        }
        finally { pins.CloseAllForExit(); }
    });

    // Render the real menu rows without ever opening a window or popup.
    private static void RenderRows(ItemCollection items, string name)
    {
        string? requested = Environment.GetEnvironmentVariable("MYCAPTURE_PIN_GROUP_EVIDENCE");
        if (string.IsNullOrWhiteSpace(requested)) return;
        string output = DiagnosticOutputPaths.Create(requested);
        var rows = new StackPanel();
        var border = new Border { Child = rows, Padding = new Thickness(5) };
        foreach (string part in new[] { "Tokens", "Symbols", "Controls" })
            border.Resources.MergedDictionaries.Add(new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/MyCapture;component/Themes/{part}.xaml"),
            });
        ThemeService.ApplyResources(AppTheme.Midnight, border.Resources, systemHighContrast: false);
        border.SetResourceReference(Border.BackgroundProperty, "Surface.Floating");
        UIElement[] original = items.Cast<UIElement>().ToArray();
        items.Clear();
        try
        {
            foreach (UIElement row in original) rows.Children.Add(row);
            border.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            int width = (int)Math.Ceiling(border.DesiredSize.Width), height = (int)Math.Ceiling(border.DesiredSize.Height);
            border.Arrange(new Rect(0, 0, width, height));
            border.UpdateLayout();
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(border);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using FileStream stream = File.Create(DiagnosticOutputPaths.Child(output, name + ".png"));
            encoder.Save(stream);
        }
        finally
        {
            rows.Children.Clear();
            foreach (UIElement row in original) items.Add(row);
        }
    }
}
