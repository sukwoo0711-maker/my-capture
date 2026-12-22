using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using MyCapture.App.Diagnostics;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Themes;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// A timer or a redraw that keeps failing raises the same error many times a second. The person gets one
/// dialog that counts it, never a stack of dialogs or one that comes back each time it is closed.
/// </summary>
public sealed class RepeatedErrorDialogTests
{
    [Fact]
    public void AnErrorThatKeepsComingIsCountedInOneDialogAndStaysQuietAfterwards()
    {
        var clock = new Clock();
        UnhandledErrorDialogs? dialogs = null;
        var shown = new List<UnhandledErrorDialogs.Entry>();
        dialogs = new UnhandledErrorDialogs(clock) { Show = entry =>
        {
            shown.Add(entry);
            // What a timer does while the dialog is modal. The message changes, the failure does not.
            for (int i = 0; i < 4; i++) dialogs!.Report(Failure($"tick {i}"));
        } };

        dialogs.Report(Failure("tick"));
        Assert.Equal(4, Assert.Single(shown).Repeats);
        for (int i = 0; i < 50; i++)
        {
            clock.Now += TimeSpan.FromSeconds(1);
            dialogs.Report(Failure("tick"));
        }
        Assert.Single(shown);

        // It stopped for a while, so the next one is news again.
        clock.Now += UnhandledErrorDialogs.QuietPeriod;
        dialogs.Report(Failure("tick"));
        Assert.Equal(2, shown.Count);
    }

    [Fact]
    public void AFailureThePersonCausesAgainIsShownAgainButNotEachTimeItsDialogIsClosed()
    {
        int shown = 0;
        var clock = new Clock();
        var dialogs = new UnhandledErrorDialogs(clock) { Show = _ => shown++ };
        dialogs.Report(Failure("first press"));
        dialogs.Report(Failure("second press"));
        Assert.Equal(2, shown);

        // A timer slower than the person closes its dialog: nothing was counted, and it comes back every time.
        for (int i = 0; i < 20; i++)
        {
            clock.Now += UnhandledErrorDialogs.QuietPeriod - TimeSpan.FromSeconds(1);
            dialogs.Report(Failure("tick"));
        }
        Assert.Equal(2, shown);
        clock.Now += UnhandledErrorDialogs.QuietPeriod;
        dialogs.Report(Failure("much later"));
        Assert.Equal(3, shown);
    }

    [Fact]
    public void AnErrorIsTheSameAfterTheRuntimeCompiledItsCallersAgain()
    {
        // A busy path is compiled again and loses framework frames, so only the app's own frame stays the same.
        Exception first = Assert.Throws<InvalidOperationException>(() => Array.ForEach([1], Fail));
        Exception later = Assert.Throws<InvalidOperationException>(() => new List<int> { 1 }.ForEach(Fail));
        Assert.NotEqual(Signature(first), Signature(later));

        UnhandledErrorDialogs? dialogs = null;
        var shown = new List<UnhandledErrorDialogs.Entry>();
        dialogs = new UnhandledErrorDialogs(new Clock()) { Show = entry =>
        {
            shown.Add(entry);
            dialogs!.Report(later);
        } };
        dialogs.Report(first);
        Assert.Equal(1, Assert.Single(shown).Repeats);

        static string Signature(Exception error) =>
            SafeErrorRecord.From(default, LogLevel.Error, 0, null, null, error).StackSignature;
    }

    [Fact]
    public void AnotherErrorWaitsForTheOpenDialogInsteadOfCoveringIt()
    {
        UnhandledErrorDialogs? dialogs = null;
        int open = 0;
        var shown = new List<(Type Error, int Repeats)>();
        dialogs = new UnhandledErrorDialogs(new Clock()) { Show = entry =>
        {
            Assert.Equal(1, ++open);
            if (shown.Count == 0)
            {
                dialogs!.Report(new ArgumentException("other"));
                dialogs.Report(new ArgumentException("other"));
                for (int i = 0; i <= UnhandledErrorDialogs.WaitingLimit; i++) dialogs.Report(new Numbered(i));
            }
            shown.Add((entry.Error.GetType(), entry.Repeats));
            open--;
        } };

        dialogs.Report(Failure("first"));
        Assert.Equal([(typeof(InvalidOperationException), 0), (typeof(ArgumentException), 1),
            (typeof(Numbered), 0), (typeof(Numbered), 0)], shown);
    }

    [Fact]
    public Task TheAppOpensOneDialogForATimerThatKeepsFailing() =>
        SettingsThemePreviewTests.RunIsolated(nameof(TheAppOpensOneDialogForATimerThatKeepsFailing), () =>
        {
            using IDisposable language = UiText.UseLanguage("ko-KR");
            Application application = CreateApplication();
            var app = (App)RuntimeHelpers.GetUninitializedObject(typeof(App));
            MethodInfo handler = typeof(App).GetMethod("OnDispatcherUnhandledException", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Dispatcher.CurrentDispatcher.UnhandledException += (sender, args) => handler.Invoke(app, [sender, args]);
            int ticks = 0, most = 0, counted = 0;
            var shown = new HashSet<ThemedDialog>();
            var failing = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(100) };
            failing.Tick += (_, _) =>
            {
                ticks++;
                // A tick that throws is not armed again by the timer itself.
                failing.Stop();
                failing.Start();
                throw new InvalidOperationException("tick " + ticks);
            };
            var watch = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromMilliseconds(20) };
            bool closing = false;
            watch.Tick += (_, _) =>
            {
                ThemedDialog[] open = application.Windows.OfType<ThemedDialog>().Where(window => window.IsVisible).ToArray();
                foreach (ThemedDialog dialog in open)
                {
                    shown.Add(dialog);
                    dialog.Left = -20000;
                }
                most = Math.Max(most, open.Length);
                // The count is drawn when the dialog has nothing more urgent to do, so it may follow the tick.
                if (!closing && (ticks < 8 || !Text(open[^1]).Contains(UiText.Format("Dialog.Repeated", ticks - 1), StringComparison.Ordinal))) return;
                if (!closing) counted = ticks - 1;
                closing = true;
                foreach (ThemedDialog dialog in open) dialog.Close();
            };
            watch.Start();
            failing.Start();
            // The first tick opens the dialog; the later ones arrive while it is open and after it was closed.
            PumpUntil(() => closing && ticks >= counted + 7);
            failing.Stop();
            PumpUntil(() => !application.Windows.OfType<ThemedDialog>().Any(window => window.IsVisible));
            watch.Stop();

            Assert.Equal(1, most);
            Assert.Single(shown);
            Assert.True(counted >= 7);
            application.Shutdown();
        }, typeof(RepeatedErrorDialogTests));

    private static string Text(ThemedDialog dialog) => string.Join('\n',
        ((StackPanel)((ScrollViewer)dialog.Content).Content).Children.OfType<TextBlock>().Select(block => KoreanWordWrap.Strip(block.Text)));

    private static Application CreateApplication()
    {
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (string name in new[] { "Tokens", "Symbols", "Controls" })
            application.Resources.MergedDictionaries.Add(new ResourceDictionary
            { Source = new Uri($"pack://application:,,,/MyCapture;component/Themes/{name}.xaml") });
        ThemeService.Apply(AppTheme.Daylight);
        return application;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Exception Failure(string message)
    {
        try { throw new InvalidOperationException(message); }
        catch (InvalidOperationException error) { return error; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Fail(int number) => throw new InvalidOperationException("item " + number);

    private static void PumpUntil(Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(20)) throw new TimeoutException("The expected state did not arrive.");
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
            timer.Start();
            Dispatcher.PushFrame(frame);
        }
    }

    private sealed class Numbered : Exception
    {
        internal Numbered(int number) => HResult = number + 1;
    }

    private sealed class Clock : TimeProvider
    {
        internal TimeSpan Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.Ticks;
    }
}
