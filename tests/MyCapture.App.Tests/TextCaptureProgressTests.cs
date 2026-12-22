using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Capture;
using MyCapture.App.Themes;
using MyCapture.Core.Settings;
using MyCapture.Ocr;
using Xunit;
using Shell = MyCapture.App.Tests.QuickAccessCardFirstTests.Shell;

namespace MyCapture.App.Tests;

/// <summary>A text capture says that it is running once it takes a while, and its result takes that card over.</summary>
public sealed class TextCaptureProgressTests : KoreanCaptionTest
{
    private const string Recognizing = "텍스트 인식 중…";

    [Fact]
    public void AfterAMomentTheCardSaysItIsRecognisingAndThenShowsTheResult() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        ThemedShellPresenter presenter = fixture.Presenter;
        Task capture = fixture.Capture();
        presenter.AdvanceProgressForTest!(FeedbackTiming.ProgressRevealDelay - TimeSpan.FromMilliseconds(1));
        Assert.False(presenter.HasNotification);

        presenter.AdvanceProgressForTest!(TimeSpan.FromMilliseconds(1));
        Window card = presenter.NotificationWindowForTest!;
        Assert.Equal((true, FeedbackKind.Progress, (TimeSpan?)null), presenter.NotificationForTest);
        Assert.Contains(Recognizing, SelectorPinDeliveryTests.Texts(card));
        Assert.Contains(Descendants<ProgressBar>(card), bar => bar.IsIndeterminate);
        int closed = 0;
        card.Closed += (_, _) => closed++;

        fixture.Ocr.Finish(OcrResult.Success("가나다", "ko-KR", [], TimeSpan.Zero));
        fixture.Shell.Wait(capture);
        // The same window: nothing left the screen and nothing entered it.
        Assert.Same(card, presenter.NotificationWindowForTest);
        Assert.Equal(0, closed);
        Assert.Empty(presenter.LeavingCardsForTest);
        Assert.Equal((true, FeedbackKind.Result), (presenter.NotificationForTest.Open, presenter.NotificationForTest.Kind));
        Assert.NotNull(presenter.NotificationForTest.Remaining);
        Assert.Contains("텍스트 복사됨", SelectorPinDeliveryTests.Texts(card));
        Assert.DoesNotContain(Recognizing, SelectorPinDeliveryTests.Texts(card));
        Assert.Single(Descendants<Button>(card), button => Equals(button.Content, "텍스트 인식 창 열기"));
        Assert.Equal(["가나다"], fixture.Copied);

        // It then leaves like any other result.
        presenter.AdvanceNotificationForTest(FeedbackTiming.Result);
        Assert.False(presenter.HasNotification);
        Assert.Equal(1, closed);
    });

    [Fact]
    public void AQuickRecognitionShowsOnlyItsResult() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        ThemedShellPresenter presenter = fixture.Presenter;
        fixture.Ocr.Finish(OcrResult.Success("가나다", "ko-KR", [], TimeSpan.Zero));
        fixture.Shell.Wait(fixture.Capture());
        Window card = presenter.NotificationWindowForTest!;
        Assert.Equal(FeedbackKind.Result, presenter.NotificationForTest.Kind);

        // Progress that never appeared does not follow its result.
        presenter.AdvanceProgressForTest!(TimeSpan.FromSeconds(1));
        Assert.Same(card, presenter.NotificationWindowForTest);
        Assert.Equal(FeedbackKind.Result, presenter.NotificationForTest.Kind);
    });

    [Theory]
    [InlineData("noText", FeedbackKindName.Result, "텍스트를 찾지 못했습니다.")]
    [InlineData("unavailable", FeedbackKindName.Warning, "엔진이 없습니다.")]
    [InlineData("failed", FeedbackKindName.ActionRequired, "텍스트를 인식하지 못했습니다. 다시 시도하십시오.")]
    public void EveryOutcomeTakesTheProgressCardOver(string kind, string feedback, string message) => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        ThemedShellPresenter presenter = fixture.Presenter;
        Task capture = fixture.Capture();
        presenter.AdvanceProgressForTest!(FeedbackTiming.ProgressRevealDelay);
        Window card = presenter.NotificationWindowForTest!;

        fixture.Ocr.Finish(kind switch
        {
            "noText" => OcrResult.NoText("ko-KR", TimeSpan.Zero),
            "unavailable" => OcrResult.Unavailable("엔진이 없습니다."),
            _ => OcrResult.Failed("decode"),
        });
        fixture.Shell.Wait(capture);
        Assert.Same(card, presenter.NotificationWindowForTest);
        Assert.Equal(feedback, presenter.NotificationForTest.Kind.ToString());
        Assert.Contains(message, SelectorPinDeliveryTests.Texts(card));
        Assert.Empty(fixture.Copied);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CancellingStopsTheRecognitionAndKeepsTheClipboard(bool byKeyboard) => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        ThemedShellPresenter presenter = fixture.Presenter;
        Task capture = fixture.Capture();
        presenter.AdvanceProgressForTest!(FeedbackTiming.ProgressRevealDelay);
        Window card = presenter.NotificationWindowForTest!;
        Button cancel = Assert.Single(Descendants<Button>(card));
        Assert.Equal("취소", cancel.Content);

        if (byKeyboard)
            card.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(card)!, 0, Key.Escape)
                { RoutedEvent = Keyboard.KeyDownEvent });
        else
            cancel.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.False(presenter.HasNotification);
        fixture.Shell.Wait(capture);
        Assert.True(fixture.Ocr.Token.IsCancellationRequested);
        Assert.Empty(fixture.Copied);
        Assert.False(presenter.HasNotification);

        // A second click on the leaving card has nothing left to cancel.
        cancel.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    });

    [Fact]
    public void ANewerTextCaptureHasACardOfItsOwn() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        ThemedShellPresenter presenter = fixture.Presenter;
        Task first = fixture.Capture();
        presenter.AdvanceProgressForTest!(FeedbackTiming.ProgressRevealDelay);
        Window replaced = presenter.NotificationWindowForTest!;

        Task second = fixture.Capture();
        fixture.Shell.Wait(first);
        Assert.NotSame(replaced, presenter.NotificationWindowForTest);
        presenter.AdvanceProgressForTest!(FeedbackTiming.ProgressRevealDelay);
        Window card = presenter.NotificationWindowForTest!;
        Assert.NotSame(replaced, card);
        Assert.Contains(Recognizing, SelectorPinDeliveryTests.Texts(card));

        fixture.Ocr.Finish(OcrResult.Success("둘째", "ko-KR", [], TimeSpan.Zero));
        fixture.Shell.Wait(second);
        Assert.Same(card, presenter.NotificationWindowForTest);
        Assert.Equal(["둘째"], fixture.Copied);
    });

    [Fact]
    public void ACaptureSessionShowsNeitherTheProgressNorTheResult() => StaTestHost.Run(() =>
    {
        using var fixture = new Fixture();
        ThemedShellPresenter presenter = fixture.Presenter;
        Task capture = fixture.Capture();
        fixture.InSession = true;
        presenter.AdvanceProgressForTest!(FeedbackTiming.ProgressRevealDelay);
        Assert.False(presenter.HasNotification);
        fixture.Ocr.Finish(OcrResult.Success("가나다", "ko-KR", [], TimeSpan.Zero));
        fixture.Shell.Wait(capture);
        Assert.False(presenter.HasNotification);
        Assert.Equal(["가나다"], fixture.Copied);

        // A card already open when the session starts goes instead of staying on "recognising".
        fixture.InSession = false;
        fixture.Ocr.Reset();
        capture = fixture.Capture();
        presenter.AdvanceProgressForTest!(FeedbackTiming.ProgressRevealDelay);
        Assert.True(presenter.HasNotification);
        fixture.InSession = true;
        fixture.Ocr.Finish(OcrResult.Success("라마바", "ko-KR", [], TimeSpan.Zero));
        fixture.Shell.Wait(capture);
        Assert.False(presenter.HasNotification);
    });

    private static class FeedbackKindName
    {
        internal const string Result = nameof(FeedbackKind.Result);
        internal const string Warning = nameof(FeedbackKind.Warning);
        internal const string ActionRequired = nameof(FeedbackKind.ActionRequired);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root)
    {
        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is T match) yield return match;
            if (child is DependencyObject parent)
                foreach (T nested in Descendants<T>(parent)) yield return nested;
        }
    }

    private sealed class Fixture : IDisposable
    {
        private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;

        internal Fixture()
        {
            Presenter = new ThemedShellPresenter(() => InSession)
            {
                NotificationMonitor = () => Shell.Frame.Monitor!,
                MonitorOfWindow = _ => Shell.Frame.Monitor!,
            };
            Shell.UseReceiptPresenter(Presenter);
            Set("_textCapture", new TextCaptureService(Ocr, () => new OcrSettings(),
                text => { Copied.Add(text); return Task.FromResult(true); }, NullLogger.Instance));
            // Only asked whether it is there; opening the extraction window is not part of these tests.
            FieldInfo advanced = typeof(App).GetField("_ocrPresenter", Flags)!;
            advanced.SetValue(Shell.App, RuntimeHelpers.GetUninitializedObject(advanced.FieldType));
        }

        internal Shell Shell { get; } = new();
        internal ThemedShellPresenter Presenter { get; }
        internal HeldOcr Ocr { get; } = new();
        internal List<string> Copied { get; } = [];
        internal bool InSession { get; set; }

        internal Task Capture() => (Task)typeof(App).GetMethod("RunTextCaptureAsync", Flags)!
            .Invoke(Shell.App, [Shell.Selection.SelectedBitmap, "A document"])!;

        private void Set(string field, object value) => typeof(App).GetField(field, Flags)!.SetValue(Shell.App, value);

        public void Dispose()
        {
            Presenter.Dispose();
            Shell.Dispose();
        }
    }

    /// <summary>An engine whose recognition ends when the test says so.</summary>
    private sealed class HeldOcr : IOcrService
    {
        private TaskCompletionSource<OcrResult> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal CancellationToken Token { get; private set; }
        public bool IsAvailable => true;
        public IReadOnlyList<string> SupportedLanguages => ["ko-KR"];

        internal void Finish(OcrResult result) => _result.SetResult(result);
        internal void Reset() => _result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<OcrResult> RecognizeAsync(OcrRequest request, CancellationToken cancellationToken = default)
        {
            Token = cancellationToken;
            return _result.Task.WaitAsync(cancellationToken);
        }
    }
}
