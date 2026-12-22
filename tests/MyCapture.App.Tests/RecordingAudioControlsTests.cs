using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Recording;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using MyCapture.Core.Recording;
using MyCapture.Platform.Recording;
using MyCapture.Platform.Capture;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class RecordingAudioControlsTests
{
    public static IEnumerable<object[]> Labels()
    {
        foreach (string culture in new[] { "ko-KR", "en-US" })
        foreach (int state in Enumerable.Range(0, 3))
        foreach (double scale in new[] { 1d, 1.5d, 2d }) yield return [culture, state, scale];
    }

    [Theory, MemberData(nameof(Labels))]
    public void StateLabelFitsEveryScale(string culture, int state, double scale) => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage(culture);
        var window = Create();
        try
        {
            window.PreviewAudioSessionForTest(true, Snapshot(state));
            Border strip = RecordingAudioEvidenceTests.Field<Border>(window, "_controlStrip");
            TextBlock label = RecordingAudioEvidenceTests.Field<TextBlock>(window, "_audioStatusText");
            string[] expected = culture == "ko-KR" ? ["소리 없음", "시스템 소리", "시스템 소리 · 사용 불가"]
                : ["No audio", "System audio", "System audio · Unavailable"];
            strip.Width /= scale; strip.Height /= scale;
            Layout(strip);
            Assert.Equal(expected[state], label.Text);
            var natural = new TextBlock
            {
                Text = label.Text, FontFamily = label.FontFamily, FontSize = label.FontSize,
                FontWeight = label.FontWeight, UseLayoutRounding = label.UseLayoutRounding,
            };
            TextOptions.SetTextFormattingMode(natural, TextOptions.GetTextFormattingMode(label));
            natural.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert.True(label.ActualWidth >= natural.DesiredSize.Width,
                $"{culture}/{state}/{scale}: actual {label.ActualWidth}, natural {natural.DesiredSize.Width}, desired {label.DesiredSize.Width}, layout rounding {label.UseLayoutRounding}.");
            Assert.Equal(TextTrimming.None, label.TextTrimming);
            Rect bounds = label.TransformToAncestor(strip).TransformBounds(new Rect(label.RenderSize));
            Assert.True(bounds.Left >= 0 && bounds.Right <= strip.ActualWidth);
            Assert.True(bounds.Top >= 0 && bounds.Bottom <= strip.ActualHeight);
            var peer = new ButtonAutomationPeer(window.AudioButtonForTest);
            Assert.Equal(AutomationControlType.Button, peer.GetAutomationControlType());
            Assert.Equal(expected[state], peer.GetName());
            Assert.True(window.AudioButtonForTest.Focusable);
            Assert.Equal(UiText.Get(state == 0 ? "RecordingAudio_TurnOn" : "RecordingAudio_TurnOff"),
                AutomationProperties.GetHelpText(window.AudioButtonForTest));
        }
        finally { window.Close(); }
    });

    [Fact]
    public void OnePressSwitchesAndKeepsTheChoiceUntilASilentRecordingStarts() => StaTestHost.Run(() =>
    {
        var settings = new RecordingSettings();
        var window = Create(settings);
        var saved = new List<bool>();
        window.SystemAudioChanged += saved.Add;
        Button button = window.AudioButtonForTest;
        try
        {
            // Before recording, the button itself says that nothing will be heard.
            Assert.Equal(UiText.Get("Recording_NoAudio"), AutomationProperties.GetName(button));
            Press(button);
            Assert.Equal([true], saved);
            Assert.True(settings.RecordSystemAudio);
            Assert.Equal(UiText.Get("RecordingAudio_System"), AutomationProperties.GetName(button));
            Press(button);
            Assert.Equal([true, false], saved);
            Assert.False(settings.RecordSystemAudio);
            window.RefreshSystemAudio(true);
            Assert.Equal(UiText.Get("RecordingAudio_System"), AutomationProperties.GetName(button));
            window.RefreshSystemAudio(false);
            Assert.Equal(2, saved.Count);

            window.PreviewAudioSessionForTest(false, Snapshot(0));
            Assert.False(button.IsEnabled);
            Assert.True(ToolTipService.GetShowOnDisabled(button));
            Assert.Equal(UiText.Get("RecordingAudio_NextRecording"), button.ToolTip);
            Assert.Equal(UiText.Get("RecordingAudio_NextRecording"), AutomationProperties.GetHelpText(button));
            Assert.False(window.SetSystemAudio(true));
            window.RefreshSystemAudio(true);
            Assert.Equal(UiText.Get("Recording_NoAudio"), AutomationProperties.GetName(button));
            Assert.Equal(2, saved.Count);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void UnavailableEncoderShowsOneFailureMessageAndTheRequestedState() => StaTestHost.Run(() =>
    {
        var window = Create(new RecordingSettings { RecordSystemAudio = true });
        var messages = new List<string>();
        window.AudioMessageShown += messages.Add;
        RecordingAudioDiagnostics unavailable = RecordingAudioSession.InactiveSnapshot(AudioEncoderState.Unavailable, true);
        try
        {
            window.PreviewAudioSessionForTest(true, unavailable);
            Assert.Equal([UiText.Get("RecordingAudio_Failed")], messages);
            Assert.Equal(UiText.Format("RecordingAudio_Unavailable", UiText.Get("RecordingAudio_System")),
                AutomationProperties.GetName(window.AudioButtonForTest));
            Assert.True(window.SetSystemAudio(false));
            window.PresentAudioState(RecordingAudioSession.InactiveSnapshot(AudioEncoderState.Unavailable));
            Assert.Equal(UiText.Get("Recording_NoAudio"), AutomationProperties.GetName(window.AudioButtonForTest));
            Assert.True(window.AudioButtonForTest.IsEnabled);
            Assert.True(window.SetSystemAudio(true));
            window.PresentAudioState(unavailable);
            Assert.Equal(UiText.Format("RecordingAudio_Unavailable", UiText.Get("RecordingAudio_System")),
                AutomationProperties.GetName(window.AudioButtonForTest));
            Assert.Single(messages);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void AMutedOutputIsMentionedOnceWhenNothingHasBeenHeardForASecond() => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        var window = Create(new RecordingSettings { RecordSystemAudio = true });
        var messages = new List<string>();
        window.AudioMessageShown += messages.Add;
        RecordingAudioDiagnostics capturing = Snapshot(1);
        RecordingAudioDiagnostics muted = capturing with { System = capturing.System with { OutputMuted = true } };
        try
        {
            window.PreviewAudioSessionForTest(true, capturing with { TrailingSilentFrames = 480_000 });
            window.PresentAudioState(muted with { TrailingSilentFrames = 47_999 });
            Assert.Empty(messages); // quiet is fine, and so is a device that records before its volume
            window.PresentAudioState(muted with { TrailingSilentFrames = 48_000 });
            window.PresentAudioState(muted with { TrailingSilentFrames = 96_000 });
            Assert.Equal(["소리 출력이 음소거되어 있어 녹화에 소리가 담기지 않을 수 있습니다."], messages);
            // The recording itself has sound switched on and goes on.
            Assert.Equal("시스템 소리", AutomationProperties.GetName(window.AudioButtonForTest));
            Assert.True(window.AudioButtonForTest.IsEnabled);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void StartedWithSoundTurnsItOffAndOnImmediately() => StaTestHost.Run(() =>
    {
        var sources = new FakeSources();
        var clock = new FakeClock();
        var grabber = new RegionFrameGrabber(new ScreenCaptureEngine(NullLogger<ScreenCaptureEngine>.Instance),
            false, false, null, null, (pixels, _, _, _) => Array.Fill(pixels, (byte)60));
        var recorder = new RegionRecorder(grabber, _ => new FakeEncoder(), NullLogger.Instance, clock, sources.Create);
        var window = new RecordingControlWindow(new RectD(100, 100, 32, 24), new RecordingSettings { RecordSystemAudio = true },
            () => recorder, () => System.IO.Path.Combine(OwnedTestDirectory.Create("mc-audio-controls-"), "synthetic.mp4"), NullLogger.Instance);
        try
        {
            window.PrimaryButtonForTest.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Wait(() => recorder.IsReady);
            _ = sources.Get();
            Border strip = RecordingAudioEvidenceTests.Field<Border>(window, "_controlStrip");
            var words = (TextBlock)window.AudioButtonForTest.Content;
            Wait(() => { Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle); return strip.Width < 560; });
            double stripWidth = strip.Width, wordsWidth = words.DesiredSize.Width;
            Press(window.AudioButtonForTest);
            // The recording bar follows the words at once, not at the next layout pass.
            Assert.NotEqual(wordsWidth, words.DesiredSize.Width);
            Assert.InRange(strip.Width - stripWidth - (words.DesiredSize.Width - wordsWidth), -.01, .01);
            Wait(() => recorder.AudioDiagnostics.System.ActiveObjects == 0);
            window.PresentAudioState(recorder.AudioDiagnostics);
            Assert.Equal(UiText.Get("Recording_NoAudio"), AutomationProperties.GetName(window.AudioButtonForTest));
            Assert.Equal(UiText.Get("RecordingAudio_TurnOn"), window.AudioButtonForTest.ToolTip);
            Assert.True(window.AudioButtonForTest.IsEnabled);
            Press(window.AudioButtonForTest);
            _ = sources.Get(2);
            Wait(() => recorder.AudioDiagnostics.System.Status.State == AudioSourceState.Capturing);
            window.PresentAudioState(recorder.AudioDiagnostics);
            Assert.Equal(UiText.Get("RecordingAudio_System"), AutomationProperties.GetName(window.AudioButtonForTest));
        }
        finally { window.Close(); }
        Assert.Equal(0, recorder.AudioDiagnostics.SourceThreadsStillRunning);
        Assert.Equal(0, recorder.AudioDiagnostics.System.ActiveObjects);
    });

    [Fact]
    public void FocusedSoundButtonKeepsSpaceFromStartingTheRecorder() => StaTestHost.Run(() =>
    {
        var window = Create();
        try
        {
            window.ShowActivated = false; window.ShowInTaskbar = false;
            window.Left = -30000; window.Top = -30000;
            window.Show();
            _ = SetActiveWindow(new WindowInteropHelper(window).Handle);
            window.AudioButtonForTest.Focus();
            Assert.True(window.AudioButtonForTest.IsKeyboardFocusWithin);
            // Use the product's routed key handling; no SendInput or foreground requirement.
            var key = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!, 0, Key.Space)
                { RoutedEvent = Keyboard.KeyDownEvent };
            window.RaiseEvent(key);
            Assert.False(key.Handled);
            Press(window.AudioButtonForTest);
            Assert.Equal(UiText.Get("RecordingAudio_System"), AutomationProperties.GetName(window.AudioButtonForTest));
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("no endpoint", unchecked((int)0x80070490), "RecordingAudio_NoDevice")]
    [InlineData("unplug", unchecked((int)0x88890004), "RecordingAudio_Disconnected")]
    [InlineData("exclusive use", unchecked((int)0x8889000A), "RecordingAudio_InUse")]
    [InlineData("format changed", unchecked((int)0x88890008), "RecordingAudio_Failed")]
    [InlineData("service missing", unchecked((int)0x88890010), "RecordingAudio_Failed")]
    [InlineData("timestamp error", unchecked((int)0x80004005), "RecordingAudio_Failed")]
    public void FakeSourceFailureShowsOneMessageAndRecoveryIsSilent(string failure, int hresult, string message) => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        var clock = new FakeClock();
        var sources = new FakeSources();
        using var session = new RecordingAudioSession(clock.GetTimestamp(), clock.TimestampFrequency, sources.Create, clock);
        FakeSource first = sources.Get();
        var window = Create(new RecordingSettings { RecordSystemAudio = true });
        var messages = new List<string>();
        window.AudioMessageShown += messages.Add;
        try
        {
            window.PreviewAudioSessionForTest(true, session.Snapshot());
            first.Fail(new COMException(failure, hresult));
            Wait(() => session.Snapshot().System.Status.State == AudioSourceState.Unavailable);
            RecordingAudioDiagnostics failed = session.Snapshot();
            window.PresentAudioState(failed);
            window.PresentAudioState(failed);
            Assert.Equal([UiText.Get(message)], messages);
            Assert.EndsWith("녹화는 계속합니다.", messages[0]);
            Assert.Equal("시스템 소리 · 사용 불가", AutomationProperties.GetName(window.AudioButtonForTest));
            Assert.True(window.AudioButtonForTest.IsEnabled);
            FakeSource recovered = sources.Get(2);
            window.PresentAudioState(session.Snapshot());
            Assert.Equal("시스템 소리", AutomationProperties.GetName(window.AudioButtonForTest));
            Assert.Single(messages);
            // The same failure after recovery is still the same failure in this recording.
            recovered.Fail(new COMException(failure, hresult));
            Wait(() => session.Snapshot().System.Status.State == AudioSourceState.Unavailable);
            window.PresentAudioState(session.Snapshot());
            Assert.Single(messages);
        }
        finally
        {
            window.Close();
            session.RequestStop(clock.GetTimestamp()); session.JoinSource();
        }
        Assert.Equal(0, session.Snapshot().SourceThreadsStillRunning);
        Assert.Equal(0, session.Snapshot().System.ActiveObjects);
    });

    internal static RecordingControlWindow Create(RecordingSettings? settings = null) => new(new RectD(100, 100, 640, 360),
        settings ?? new(), () => throw new InvalidOperationException("This fixture cannot open a recorder."),
        () => throw new InvalidOperationException("This fixture cannot create a recording."), NullLogger.Instance);

    /// <summary>0 is a silent recording, 1 system audio being captured, 2 a playback device that cannot be opened.</summary>
    internal static RecordingAudioDiagnostics Snapshot(int state)
    {
        RecordingAudioDiagnostics result = RecordingAudioSession.InactiveSnapshot(AudioEncoderState.Available, state != 0);
        return result with
        {
            System = result.System with
            {
                Status = result.System.Status with
                {
                    State = state switch { 0 => AudioSourceState.Off, 1 => AudioSourceState.Capturing, _ => AudioSourceState.Unavailable },
                },
            },
        };
    }

    internal static void Layout(FrameworkElement element)
    {
        // As in a shown window: pending changes are measured before their parents are arranged.
        element.UpdateLayout();
        element.Measure(new Size(element.Width, element.Height));
        element.Arrange(new Rect(0, 0, element.Width, element.Height)); element.UpdateLayout();
    }
    private static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    private static void Wait(Func<bool> condition) => Assert.True(SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(5)));
    private sealed class FakeClock : TimeProvider
    {
        public override long TimestampFrequency => 10_000_000;
        public override long GetTimestamp() => 10_000_000;
    }
    private sealed class FakeSources
    {
        private readonly ConcurrentQueue<FakeSource> _sources = new();
        internal IRecordingAudioPacketSource Create() { var source = new FakeSource(); _sources.Enqueue(source); return source; }
        internal FakeSource Get(int number = 1)
        {
            Wait(() => _sources.Count >= number);
            FakeSource source = _sources.ToArray()[number - 1];
            Assert.True(source.Started.Wait(TimeSpan.FromSeconds(5))); return source;
        }
    }
    private sealed class FakeSource : IRecordingAudioPacketSource
    {
        internal readonly ManualResetEventSlim Started = new();
        private readonly BlockingCollection<Exception> _failures = new();
        internal void Fail(Exception failure) => _failures.Add(failure);
        public void Run(Action<RecordingAudioPacket> packet, Action<RecordingAudioSourceEvent> state, CancellationToken cancellation)
        { state(RecordingAudioSourceEvent.Opened); Started.Set(); throw _failures.Take(cancellation); }
        public void Dispose() { Started.Dispose(); _failures.Dispose(); }
    }
    private sealed class FakeEncoder : IAudioVideoEncoder
    {
        public AudioEncoderState AudioState => AudioEncoderState.Available;
        public string? AudioUnavailableReason => null;
        public int Width => 32;
        public int Height => 24;
        public void WriteFrame(in EncoderFrame frame) { }
        public void WriteAudio(in RecordingAudioBlock block) { }
        public void Complete() { }
        public void Dispose() { }
    }
    [DllImport("user32.dll")] private static extern IntPtr SetActiveWindow(IntPtr window);
}
