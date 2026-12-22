using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Capture;
using MyCapture.App.Recording;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Core.Recording;
using MyCapture.Core.Settings;
using MyCapture.Core.Themes;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;
using MyCapture.Platform.Recording;
using Xunit;
using static MyCapture.App.Tests.CaptureCueEvidenceTests;

namespace MyCapture.App.Tests;

/// <summary>Offscreen presentation and routed commands: no live capture, input injection or persisted settings.</summary>
public sealed class CompactCaptureBarTests
{
    [Theory]
    [InlineData("ko-KR", "일시 정지됨")]
    [InlineData("en-US", "Paused")]
    public void RecordingPillKeepsAccessibleIconCommandsAndCompactPausedTime(string culture, string pausedLabel) => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage(culture);
        bool? motion = FluidMotion.AnimationsEnabledOverrideForTest;
        FluidMotion.AnimationsEnabledOverrideForTest = false;
        var window = new RecordingControlWindow(new RectD(100, 100, 640, 360), new RecordingSettings(),
            () => throw new InvalidOperationException("No recorder in this presentation test."), () => "unused.mp4", NullLogger.Instance)
        {
            ReadPauseHotkey = () => new Hotkey(HotkeyModifiers.Control | HotkeyModifiers.Shift, 0x50),
        };
        try
        {
            Assert.Equal(UiText.Get("Text_255C28FD0AC2"), AutomationProperties.GetName(window.PrimaryButtonForTest));
            Assert.Equal(UiText.Get("Text_E1C96EF1EA0F"), AutomationProperties.GetName(window.CancelButtonForTest));
            Assert.Equal("Esc", AutomationProperties.GetAcceleratorKey(window.CancelButtonForTest));
            window.PreviewRecordingForTest(false, TimeSpan.FromSeconds(83));
            Border strip = Field<Border>(window, "_controlStrip");
            TextBlock status = Field<TextBlock>(window, "_statusText");
            TextBlock clock = Field<TextBlock>(window, "_timerText");
            SymbolIcon indicator = Field<SymbolIcon>(window, "_recordingIndicator");
            TextBlock audio = Field<TextBlock>(window, "_audioStatusText");
            double audioWidth = window.AudioButtonForTest.DesiredSize.Width;
            Arrange(strip);
            var pauseCaption = new TextBlock
            {
                Text = "Ctrl+Shift+P", FontSize = ShortcutPresentation.CaptionFontSize,
                FontFamily = window.PauseButtonForTest.FontFamily, FontWeight = FontWeights.Normal,
            };
            pauseCaption.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double pauseWidth = Math.Max(36, Math.Ceiling(pauseCaption.DesiredSize.Width) + 6);
            Assert.Equal(pauseWidth, window.PauseButtonForTest.Width);
            Assert.Equal(RoundedWidth(window.PauseButtonForTest, pauseWidth), window.PauseButtonForTest.ActualWidth);
            // The compact pill keeps its clock room plus three 36-DIP targets; only the
            // assigned pause chord and measured audio label need additional horizontal room.
            AssertStripWidth(window, strip, 216 + pauseWidth - 36 + audioWidth);
            Assert.Equal(Visibility.Collapsed, status.Visibility);
            Assert.Equal(FontNumeralAlignment.Tabular, Typography.GetNumeralAlignment(clock));
            Assert.Equal("01:23", clock.Text);
            Geometry recordGlyph = Assert.IsAssignableFrom<Geometry>(indicator.Data);
            Assert.False(indicator.HasAnimatedProperties);
            // The live dot is a mark, not text: it takes the one recording red the region frame uses.
            Assert.Equal("Recording.Live", ResourceKey(indicator, SymbolIcon.FillProperty));
            foreach (Button button in new[] { window.PauseButtonForTest, window.PrimaryButtonForTest, window.MoreButtonForTest })
            {
                Rect glyph = Assert.IsType<SymbolIcon>(SurfaceShortcutHintTests.PrimaryContent(button)).Data!.Bounds;
                Assert.Equal(10, (glyph.Top + glyph.Bottom) / 2, 1); // every symbol sits on the middle of its 20x20 grid
                double requestedWidth = ReferenceEquals(button, window.PauseButtonForTest) ? pauseWidth : 36;
                Assert.Equal(requestedWidth, button.Width);
                Assert.Equal(RoundedWidth(button, requestedWidth), button.ActualWidth);
                Assert.Equal(36, button.ActualHeight);
                Rect bounds = button.TransformToAncestor(strip).TransformBounds(new Rect(button.RenderSize));
                Assert.True(bounds.Left >= 0 && bounds.Right <= strip.ActualWidth && bounds.Top >= 0 && bounds.Bottom <= strip.ActualHeight);
                var peer = new ButtonAutomationPeer(button);
                Assert.False(string.IsNullOrWhiteSpace(peer.GetName()));
                Assert.False(string.IsNullOrWhiteSpace(peer.GetHelpText()));
                Assert.True(button.Focusable && button.IsTabStop);
            }
            Assert.Contains("Ctrl+Shift+X", (string)window.PrimaryButtonForTest.ToolTip);
            Assert.Equal(UiText.Get("Text_74C6AEBB2B6D"), AutomationProperties.GetName(window.PrimaryButtonForTest));
            Assert.Equal(UiText.Get("Onboard_RecordMore"), AutomationProperties.GetName(window.MoreButtonForTest));
            Assert.Equal(UiText.Get("RecordingPause_PauseName"), AutomationProperties.GetName(window.PauseButtonForTest));
            Assert.Equal("Esc", AutomationProperties.GetAcceleratorKey(window.PrimaryButtonForTest));
            Assert.Contains("Ctrl+Shift+X", AutomationProperties.GetHelpText(window.PrimaryButtonForTest));
            Assert.Contains("Ctrl+Shift+P", (string)window.PauseButtonForTest.ToolTip);
            Assert.Contains("Ctrl+Shift+P", AutomationProperties.GetHelpText(window.PauseButtonForTest));
            AutomationPeer clockPeer = UIElementAutomationPeer.CreatePeerForElement(clock);
            Assert.Contains("01:23", clockPeer.GetName());
            Assert.Contains(status.Text, clockPeer.GetName());

            audioWidth = window.AudioButtonForTest.DesiredSize.Width;
            window.PreviewRecordingForTest(true, TimeSpan.FromSeconds(83));
            Arrange(strip);
            AssertStripWidth(window, strip, 236 + pauseWidth - 36 + audioWidth);
            Assert.Equal(pausedLabel, status.Text);
            Assert.Equal(Visibility.Visible, status.Visibility);
            Assert.Equal(Grid.GetColumn(clock), Grid.GetColumn(status));
            Assert.NotSame(recordGlyph, indicator.Data);
            Assert.False(indicator.HasAnimatedProperties);
            Assert.Contains(pausedLabel, clockPeer.GetName());
            Assert.Contains("Ctrl+Shift+X", clockPeer.GetHelpText());
            Assert.Equal(UiText.Get("RecordingPause_ResumeName"), new ButtonAutomationPeer(window.PauseButtonForTest).GetName());
            Assert.Equal("Ctrl+Shift+P", AutomationProperties.GetAcceleratorKey(window.PauseButtonForTest));

            window.ShowCompletionStatus(UiText.Get("Text_542965B456C7"));
            Arrange(strip);
            Assert.True(double.IsNaN(window.PrimaryButtonForTest.Width));
            Assert.True(window.PrimaryButtonForTest.ActualWidth >= 108);
            Assert.Equal(Visibility.Visible, status.Visibility);
            Assert.Equal(Visibility.Collapsed, indicator.Visibility);
            Assert.True(strip.ActualWidth > 400);
        }
        finally
        {
            window.CompleteAndClose();
            FluidMotion.AnimationsEnabledOverrideForTest = motion;
        }
    });

    [Theory]
    [InlineData("ko-KR")]
    [InlineData("en-US")]
    public void ModesExposeOnlyAvailableCommandsWithinCompactWidthAndFillOnlyTheChosenModeWithTheAccent(string culture) => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage(culture);
        foreach (AppTheme theme in Enum.GetValues<AppTheme>())
        {
            var bar = new CaptureModeBar();
            bar.ApplyPalette(CaptureGuidePalette.Create(theme, null, false));
            // The runtime accent and its ink, as the application's theme provides them.
            var accent = new SolidColorBrush(Color.FromRgb(0xC9, 0x35, 0x2C));
            var onAccent = new SolidColorBrush(Colors.White);
            bar.Resources["Accent.Default"] = accent;
            bar.Resources["Text.OnAccent"] = onAccent;
            bar.Configure(true, true, true, otherActions: true);
            bar.ShowMode(CaptureSelectorMode.Capture);
            bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            bar.Arrange(new Rect(bar.DesiredSize));
            // Per-monitor fit, including mixed DPI, is checked below using the overlay's real layout.
            foreach ((ButtonBase command, string nameKey) in new (ButtonBase, string)[]
                     {
                         (bar.CaptureKindButton, "Onboard_BarCapture"), (bar.RecordKindButton, "Onboard_BarRecord"),
                         (bar.CaptureButton, "CaptureGuide2_Region"), (bar.WindowButton, "CaptureBar_Window"),
                         (bar.FullScreenButton, "CaptureGuide2_FullScreen"), (bar.ScrollButton, "Text_4DBA30197C0A"),
                         (bar.DelayButton, "CaptureBar_Delay"), (bar.RatioButton, "Crop.Ratio"), (bar.TextButton, "CaptureGuide2_Text"),
                         (bar.ColorButton, "CaptureGuide2_Color"), (bar.MoreButton, "Onboard_BarMore"),
                         (bar.HelpButton, "CaptureGuide2_Help"), (bar.CancelButton, "CaptureGuide2_Cancel"),
                     })
            {
                Assert.Equal(Visibility.Visible, command.Visibility);
                Assert.Equal(UiText.Get(nameKey), AutomationProperties.GetName(command));
                Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetHelpText(command)));
                Assert.NotNull(command.ToolTip);
                Assert.Equal(CaptureModeBar.ButtonSize, command.ActualWidth);
                Assert.Equal(CaptureModeBar.ButtonSize, command.ActualHeight);
            }
            Assert.Equal("T", AutomationProperties.GetAcceleratorKey(bar.TextButton));
            Assert.Equal("C", AutomationProperties.GetAcceleratorKey(bar.ColorButton));
            Assert.Equal("S", AutomationProperties.GetAcceleratorKey(bar.ScrollButton));
            Assert.Equal("D", AutomationProperties.GetAcceleratorKey(bar.DelayButton));
            foreach (ButtonBase command in new ButtonBase[] { bar.TextButton, bar.ColorButton, bar.ScrollButton, bar.DelayButton, bar.CancelButton })
            {
                string key = AutomationProperties.GetAcceleratorKey(command);
                Assert.EndsWith($"({key})", AutomationProperties.GetHelpText(command), StringComparison.Ordinal);
                Assert.EndsWith($"({key})", Assert.IsType<string>(command.ToolTip), StringComparison.Ordinal);
            }
            Assert.Equal(string.Empty, AutomationProperties.GetAcceleratorKey(bar.CaptureButton));
            // The chosen mode is the one accent fill, with on-accent ink and no underline.
            bar.CaptureButton.ApplyTemplate();
            var chosen = Assert.IsType<Border>(bar.CaptureButton.Template.FindName("CheckedLayer", bar.CaptureButton));
            Assert.Same(accent, chosen.Background);
            Assert.Equal(1, chosen.Opacity);
            Assert.Same(onAccent, bar.CaptureButton.Foreground);
            Assert.Null(bar.CaptureButton.Template.FindName("SelectedUnderline", bar.CaptureButton));
            // The capture/record switch is a state, not the mode: a neutral key-cap wash and hairline.
            bar.CaptureKindButton.ApplyTemplate();
            var kind = Assert.IsType<Border>(bar.CaptureKindButton.Template.FindName("CheckedLayer", bar.CaptureKindButton));
            Assert.Same(bar.Resources[CaptureModeBar.HoverKey], kind.Background);
            Assert.Same(bar.Resources[CaptureModeBar.HairlineKey], kind.BorderBrush);
            Assert.NotSame(accent, kind.Background);
            Assert.Same(bar.Resources[CaptureModeBar.TextKey], bar.CaptureKindButton.Foreground);
            Assert.Null(bar.CaptureKindButton.Template.FindName("SelectedUnderline", bar.CaptureKindButton));
            // Unchosen modes keep the guide text colour on the bar's surface.
            Assert.Same(bar.Resources[CaptureModeBar.TextKey], bar.WindowButton.Foreground);

            bar.Configure(false, false, false, otherActions: true, recording: true);
            bar.ShowMode(CaptureSelectorMode.Capture);
            Assert.True(bar.RecordKindButton.IsChecked);
            Assert.False(bar.CaptureKindButton.IsChecked);
            foreach (FrameworkElement unavailable in new FrameworkElement[]
                     { bar.WindowButton, bar.ScrollButton, bar.DelayButton, bar.TextButton, bar.ColorButton, bar.MoreButton })
                Assert.Equal(Visibility.Collapsed, unavailable.Visibility);
            Assert.Equal(Visibility.Visible, bar.FullScreenButton.Visibility);
            var requests = new List<CaptureSelectorRequest>();
            bar.ActionRequested += requests.Add;
            ((ISelectionItemProvider)new RadioButtonAutomationPeer(bar.CaptureKindButton)).Select();
            Assert.Equal([new CaptureSelectorRequest(CaptureSelectorAction.Capture)], requests);
            Assert.True(bar.RecordKindButton.IsChecked);
        }
    });

    [Theory]
    [InlineData(1.0, 1.0)]
    [InlineData(1.25, 1.0)]
    [InlineData(1.5, 1.0)]
    [InlineData(1.0, 1.5)]
    [InlineData(1.25, 1.5)]
    [InlineData(1.5, 1.5)]
    [InlineData(2.0, 1.0)]
    public void EveryCommandFitsThePortraitMonitorAtItsOwnScale(double monitorScale, double overlayScale) => StaTestHost.Run(() =>
    {
        var desktop = new RectD(-768, 0, 4208, 1440);
        var portrait = new RectD(-768, 74, 768, 1366);
        var view = new CaptureOverlayView(desktop, frame: null, showMagnifier: false)
        {
            ReadCursor = () => new PointD(-400, 400),
            ReadMonitors = () =>
            [
                new MonitorInfo("portrait", portrait, portrait, (uint)(monitorScale * 96), false),
                new MonitorInfo("primary", new RectD(0, 0, 3440, 1440), new RectD(0, 0, 3440, 1400), 96, true),
            ],
            DetectWindows = true,
            TextCaptureAvailable = true,
            CopyColorText = _ => Task.FromResult(true),
            OffersOtherActions = true,
            ShowModeBar = true,
        };
        var viewport = new Size(desktop.Width / overlayScale, desktop.Height / overlayScale);
        var host = new Window
        {
            Content = view,
            Width = viewport.Width,
            Height = viewport.Height,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Left = -10000,
            Top = -10000,
        };
        try
        {
            // InputHitTest filters invisible trees. A detached layout has no presentation source
            // and cannot establish whether a user can hit a command, even with valid bounds.
            host.Show();
            VisualTreeHelper.SetRootDpi(host, new DpiScale(overlayScale, overlayScale));
            view.Measure(viewport);
            view.Arrange(new Rect(viewport));
            view.UpdateLayout();
            WindowDetectOverlayTests.Pump();
            Assert.NotNull(PresentationSource.FromVisual(view));
            Assert.True(view.IsLoaded && view.IsVisible);
            CaptureModeBar bar = view.ModeBarForTest!;
            Rect barBounds = view.ModeBarBoundsForTest!.Value;
            Assert.InRange(barBounds.Left * overlayScale, 0, 768);
            Assert.InRange(barBounds.Right * overlayScale, 0, 768);
            Assert.InRange(barBounds.Top * overlayScale, 74, 1440);
            Assert.InRange(barBounds.Bottom * overlayScale, 74, 1440);
            foreach (ButtonBase command in QuickAccessDetachedFixture.Descendants(bar).OfType<ButtonBase>()
                         .Where(button => button.Visibility == Visibility.Visible))
            {
                Assert.True(command.IsVisible && command.IsEnabled && command.IsHitTestVisible);
                Assert.True(command.ActualWidth > 0 && command.ActualHeight > 0);
                Rect bounds = command.TransformToAncestor(view).TransformBounds(new Rect(command.RenderSize));
                Assert.True(bounds.Left * overlayScale >= 0 && bounds.Right * overlayScale <= 768,
                    $"{AutomationProperties.GetName(command)} leaves the portrait monitor: {bounds}");
                Assert.True(bounds.Top * overlayScale >= 74 && bounds.Bottom * overlayScale <= 1440);
                var center = new Point(bounds.Left + bounds.Width / 2, bounds.Top + bounds.Height / 2);
                var hit = Assert.IsAssignableFrom<DependencyObject>(view.InputHitTest(center));
                Assert.True(ReferenceEquals(hit, command) || command.IsAncestorOf(hit),
                    $"{AutomationProperties.GetName(command)} at {bounds}, center {center}, hit {hit.GetType().Name} "
                    + $"({AutomationProperties.GetName(hit)}); view {view.RenderSize}, scale {view.GuideScaleForTest}, "
                    + $"bar actual {bar.RenderSize}, desired {bar.DesiredSize}, panel actual {bar.Child.RenderSize}, "
                    + $"panel width {((FrameworkElement)bar.Child).Width}, desired {bar.Child.DesiredSize}");
            }

            bool compact = monitorScale >= 1.5;
            Assert.Equal(compact ? Visibility.Collapsed : Visibility.Visible, bar.ScrollButton.Visibility);
            Assert.Equal(compact ? Visibility.Collapsed : Visibility.Visible, bar.DelayButton.Visibility);
            if (compact)
            {
                var requests = new List<CaptureSelectorRequest>();
                var modes = new List<CaptureSelectorMode>();
                var delays = new List<int>();
                bar.ActionRequested += requests.Add;
                bar.ModeRequested += modes.Add;
                bar.DelayRequested += delays.Add;
                ContextMenu menu = bar.CreateMoreMenu();
                MenuItem scroll = menu.Items.OfType<MenuItem>().Single(item => (string)item.Header == UiText.Get("Text_4DBA30197C0A"));
                MenuItem delay = menu.Items.OfType<MenuItem>().Single(item => (string)item.Header == UiText.Get("CaptureBar_Delay"));
                scroll.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                ((MenuItem)delay.Items[1]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                // The compact menu switches to scroll mode and arms the delay like the direct buttons.
                Assert.Empty(requests);
                Assert.Equal([CaptureSelectorMode.Scroll], modes);
                Assert.Equal([CaptureModeBar.DelayChoices[1]], delays);

                // A wider constraint restores the direct buttons and the original more menu.
                bar.ConstrainWidth(768);
                Assert.Equal(Visibility.Visible, bar.ScrollButton.Visibility);
                Assert.Equal(Visibility.Visible, bar.DelayButton.Visibility);
                Assert.Equal(new[] { "Batch.Many", "Batch.Series", "Text_878A28AF568C" }.Select(UiText.Get),
                    bar.CreateMoreMenu().Items.Cast<MenuItem>().Select(item => (string)item.Header));
            }
        }
        finally
        {
            view.ReleaseResources();
            host.Close();
        }
    });

    [Fact]
    public void WindowAndRegionSelectionWorkThroughAutomationIncludingInitialRegionChoice() => StaTestHost.Run(() =>
    {
        CaptureOverlayView view = EvidenceView(Desktop(), AppTheme.Glass, "window-hover");
        try
        {
            Render(view);
            CaptureModeBar bar = view.ModeBarForTest!;
            Assert.True(bar.WindowButton.IsChecked);
            Assert.NotNull(view.HoverRegionForTest);
            ((ISelectionItemProvider)new RadioButtonAutomationPeer(bar.CaptureButton)).Select();
            view.UpdatePointer(false, false);
            Assert.True(bar.CaptureButton.IsChecked);
            Assert.Null(view.HoverRegionForTest);
            ((ISelectionItemProvider)new RadioButtonAutomationPeer(bar.WindowButton)).Select();
            view.UpdatePointer(false, false);
            Assert.True(bar.WindowButton.IsChecked);
            Assert.NotNull(view.HoverRegionForTest);
        }
        finally { view.ReleaseResources(); }
    });

    [Fact]
    public void RecordingSelectorConfirmsOnlyGeometryAndSwitchesKindWithoutCapturing() => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("en-US");
        CaptureOverlayView MakeView() => new(Desktop(), showMagnifier: false)
        {
            ReadCursor = () => new PointD(300, 300), ReadMonitors = () => Monitors,
            RecordingSelection = true, ShowModeBar = true, OffersOtherActions = true,
        };
        CaptureOverlayView view = MakeView();
        try
        {
            view.InitializePointer();
            Render(view);
            Assert.True(view.ModeBarForTest!.RecordKindButton.IsChecked);
            view.ModeBarForTest.HelpButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Contains("record", view.StartGuideCardForTest!.HelpText);
            RegionSelectionEventArgs? chosen = null;
            view.SelectionConfirmed += (_, selection) => chosen = selection;
            view.ModeBarForTest.FullScreenButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.NotNull(chosen);
            Assert.Equal(new RectD(0, 0, Width, Height), chosen!.BitmapRegion);
            Assert.False(chosen.TextCapture);
        }
        finally { view.ReleaseResources(); }
        CaptureOverlayView switching = MakeView();
        try
        {
            switching.InitializePointer();
            Render(switching);
            var requests = new List<CaptureSelectorRequest>();
            int captures = 0;
            switching.ActionRequested += (_, request) => requests.Add(request);
            switching.SelectionConfirmed += (_, _) => captures++;
            ((ISelectionItemProvider)new RadioButtonAutomationPeer(switching.ModeBarForTest!.CaptureKindButton)).Select();
            Assert.Equal([new CaptureSelectorRequest(CaptureSelectorAction.Capture)], requests);
            Assert.Equal(0, captures);
        }
        finally { switching.ReleaseResources(); }
    });

    [Theory]
    [InlineData("ko-KR")]
    [InlineData("en-US")]
    public void PausingBeforeTheFirstFrameBecomesReadyShowsCompactPausedState(string culture) => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage(culture);
        using var firstCaptureEntered = new ManualResetEventSlim();
        using var releaseFirstCapture = new ManualResetEventSlim();
        int captures = 0;
        var grabber = new RegionFrameGrabber(new ScreenCaptureEngine(NullLogger<ScreenCaptureEngine>.Instance), false)
        {
            CaptureFrameForTest = pixels =>
            {
                Interlocked.Increment(ref captures);
                firstCaptureEntered.Set();
                if (!releaseFirstCapture.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("First frame was not released.");
                Array.Fill(pixels, (byte)0xA0);
            },
        };
        var sink = new FirstFrameSink();
        using var recorder = new RegionRecorder(grabber, _ => sink, NullLogger.Instance);
        var window = new RecordingControlWindow(new RectD(100, 100, 640, 360),
            new RecordingSettings { UseStartDelay = false, IncludeCursor = false },
            () => recorder, () => "unused-first-frame.mp4", NullLogger.Instance) { ReadPauseHotkey = () => Hotkey.None };
        RecordingResult? finished = null;
        Exception? failure = null;
        window.RecordingFinished += (_, result) => finished = result;
        window.Failed += (_, args) => failure = args.Exception;
        try
        {
            // Start the real recorder offscreen, with only the acquisition replaced by synthetic pixels.
            window.PrimaryButtonForTest.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.True(firstCaptureEntered.Wait(TimeSpan.FromSeconds(5)));
            Assert.True(window.IsRecording);
            Assert.False(recorder.IsReady);
            Assert.True(window.TogglePause());
            Assert.True(window.IsPaused && recorder.IsPaused);
            Border strip = Field<Border>(window, "_controlStrip");
            SymbolIcon indicator = Field<SymbolIcon>(window, "_recordingIndicator");
            TextBlock status = Field<TextBlock>(window, "_statusText");
            TextBlock timer = Field<TextBlock>(window, "_timerText");
            Assert.Equal(560, strip.Width);
            Assert.Equal(Visibility.Collapsed, indicator.Visibility);
            Geometry pausedGlyph = Assert.IsAssignableFrom<Geometry>(indicator.Data);
            string pausedHelp = UiText.Format("RecordingPause_StatusHelp",
                UiText.Format("RecordingStatus_StopHelp", window.ReadStopHotkey()));
            Assert.Equal(pausedHelp, AutomationProperties.GetHelpText(status));

            releaseFirstCapture.Set();
            WindowDetectOverlayTests.PumpUntil(() => recorder.IsReady && Field<bool>(window, "_readyAnnounced")
                && !window.IsPauseTransitionPending);

            double audioWidth = window.AudioButtonForTest.DesiredSize.Width;
            Arrange(strip);
            Assert.Equal(1, Volatile.Read(ref captures));
            Assert.Equal(1, sink.Frames);
            Assert.Null(grabber.ActiveBackend); // Neither GDI nor WGC is opened for this lifecycle test.
            Assert.True(window.IsPaused && recorder.IsPaused);
            AssertStripWidth(window, strip, 236 + Math.Max(0, window.PauseButtonForTest.Width - 36) + audioWidth);
            Assert.Equal(Visibility.Visible, indicator.Visibility);
            Assert.Same(pausedGlyph, indicator.Data);
            Assert.False(indicator.HasAnimatedProperties);
            Assert.Equal(UiText.Get("RecordingPause_Status"), status.Text);
            Assert.Equal(Visibility.Visible, status.Visibility);
            Assert.Equal(Grid.GetColumn(timer), Grid.GetColumn(status));
            Assert.Equal("00:00", timer.Text);
            Assert.Equal(pausedHelp, AutomationProperties.GetHelpText(status));
            Assert.Equal(pausedHelp, status.ToolTip);
            AutomationPeer timerPeer = UIElementAutomationPeer.CreatePeerForElement(timer);
            Assert.Contains(status.Text, timerPeer.GetName());
            Assert.Equal(pausedHelp, timerPeer.GetHelpText());
            Assert.Equal(UiText.Get("RecordingPause_ResumeName"), new ButtonAutomationPeer(window.PauseButtonForTest).GetName());
            Assert.Equal(UiText.Get("RecordingPause_ResumeHelp"), AutomationProperties.GetHelpText(window.PauseButtonForTest));
        }
        finally
        {
            releaseFirstCapture.Set();
            if (window.IsRecording)
            {
                window.RequestStop();
                WindowDetectOverlayTests.PumpUntil(() => finished is not null || failure is not null);
            }
            window.CompleteAndClose();
        }
        Assert.Null(failure);
        Assert.True(sink.Completed);
    });

    [Theory]
    [InlineData("click", false)]
    [InlineData("click", true)]
    [InlineData("enter", false)]
    [InlineData("enter", true)]
    [InlineData("automation", false)]
    public void RegionButtonRequestsCaptureOncePerActivation(string activation, bool alreadySelected) => StaTestHost.Run(() =>
    {
        CaptureOverlayView view = EvidenceView(Desktop(), AppTheme.Glass, "window-hover");
        try
        {
            Render(view);
            CaptureModeBar bar = view.ModeBarForTest!;
            bar.ShowMode(CaptureSelectorMode.Capture, windowSelected: !alreadySelected);
            var requests = new List<CaptureSelectorMode>();
            bar.ModeRequested += requests.Add;
            switch (activation)
            {
                case "click":
                    // WPF mouse/Space activation reaches this virtual method; no system input is injected.
                    ClickRadio(bar.CaptureButton);
                    break;
                case "enter":
                    KeyEventArgs key = WindowDetectOverlayTests.KeyArgs(Key.Enter);
                    bar.CaptureButton.RaiseEvent(key);
                    Assert.True(key.Handled);
                    break;
                case "automation":
                    ((ISelectionItemProvider)new RadioButtonAutomationPeer(bar.CaptureButton)).Select();
                    break;
            }
            Assert.Equal([CaptureSelectorMode.Capture], requests);
            Assert.True(bar.CaptureButton.IsChecked);
            Assert.Null(view.HoverRegionForTest);
        }
        finally { view.ReleaseResources(); }
    });

    [Fact]
    public void RegionButtonClickAfterAutomationSelectionStillRequestsCaptureOnce() => StaTestHost.Run(() =>
    {
        var bar = new CaptureModeBar();
        bar.ShowMode(CaptureSelectorMode.Capture, windowSelected: true);
        var requests = new List<CaptureSelectorMode>();
        bar.ModeRequested += requests.Add;
        ((ISelectionItemProvider)new RadioButtonAutomationPeer(bar.CaptureButton)).Select();
        Assert.Equal([CaptureSelectorMode.Capture], requests);
        requests.Clear();
        ClickRadio(bar.CaptureButton);
        Assert.Equal([CaptureSelectorMode.Capture], requests);
    });

    private static void ClickRadio(RadioButton button) => button.GetType()
        .GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(button, null);

    private sealed class FirstFrameSink : IVideoEncoder
    {
        private int _frames;
        public int Width => 640;
        public int Height => 360;
        public bool Completed { get; private set; }
        internal int Frames => Volatile.Read(ref _frames);
        public void WriteFrame(in EncoderFrame frame) => Interlocked.Increment(ref _frames);
        public void Complete() => Completed = true;
        public void Dispose() { }
    }

    private static double RoundedWidth(Visual element, double width)
    {
        double scale = VisualTreeHelper.GetDpi(element).DpiScaleX;
        return Math.Round(width * scale) / scale;
    }

    private static void AssertStripWidth(RecordingControlWindow window, Border strip, double requestedWidth)
    {
        // The inner composition keeps the requested DIP budget. The opaque HWND's
        // palette expands its physical left/right edges outward before WPF layout.
        Assert.Equal(requestedWidth - 2, Assert.IsType<Border>(Assert.IsType<Viewbox>(strip.Child).Child).Width);
        RectD region = Field<RectD>(window, "_screenRegion");
        RectD work = MonitorEnumerator.GetFromPoint(region.Center).WorkArea;
        double scale = VisualTreeHelper.GetDpi(window).DpiScaleX;
        double widthPixels = Math.Min(work.Width, requestedWidth * scale);
        double leftPixels = Math.Clamp(region.Center.X - widthPixels / 2,
            work.Left, Math.Max(work.Left, work.Right - widthPixels));
        if (!window.AllowsTransparency)
            widthPixels = Math.Ceiling(leftPixels + widthPixels) - Math.Floor(leftPixels);
        Assert.Equal(Math.Round(widthPixels), strip.ActualWidth * scale, 6);
    }

    private static void Arrange(FrameworkElement element)
    {
        element.Measure(new Size(element.Width, element.Height));
        element.Arrange(new Rect(0, 0, element.Width, element.Height));
        element.UpdateLayout();
    }

    private static T Field<T>(object instance, string name) => (T)instance.GetType()
        .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(instance)!;

    private static string? ResourceKey(DependencyObject element, DependencyProperty property) =>
        element.ReadLocalValue(property) is { } value && value.GetType().Name == "ResourceReferenceExpression"
            ? value.GetType().GetProperty("ResourceKey")?.GetValue(value) as string
            : null;
}
