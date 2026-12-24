using System.IO;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Capture;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;
using Xunit;
using static MyCapture.App.Tests.EditorKeysTests;

namespace MyCapture.App.Tests;

/// <summary>New marks grow with the display a capture came from, and the settings keep their size at 100%.</summary>
public sealed class MarkScaleTests
{
    [Theory]
    [InlineData(1.0, 3, 20, 18, 36)]
    [InlineData(1.25, 4, 25, 23, 45)]
    [InlineData(1.5, 5, 30, 27, 54)]
    [InlineData(2.0, 6, 40, 36, 72)]
    public void NewMarksFollowTheDisplayTheCaptureCameFrom(double scale, double line, double highlighter, double text, double step) => StaTestHost.Run(() =>
    {
        using var preferences = new HighlighterColorTests.PreferencesScope(NewInstallDefaults.Create().Annotation);
        using EditorWindowHost host = EditorWindowHost.Create(scale: scale);
        AnnotationEditorControl editor = host.Editor;
        AnnotationEditorController controller = Controller(editor);

        T Draw<T>(EditorTool tool) where T : AnnotationItem
        {
            Invoke(editor, "SelectTool", tool);
            controller.PointerDown(new PointD(60, 80));
            controller.PointerMove(new PointD(180, 140));
            controller.PointerUp(new PointD(260, 200));
            return Assert.IsType<T>(controller.Document.Items[^1]);
        }

        Assert.Equal(line, Draw<RectangleAnnotation>(EditorTool.Rectangle).StrokeThickness);
        Assert.Equal(line, Draw<PolylineAnnotation>(EditorTool.Arrow).StrokeThickness);
        Assert.Equal(line, Draw<PenAnnotation>(EditorTool.Pen).StrokeThickness);
        Assert.Equal(line, Shown(editor));
        Assert.Equal(highlighter, Draw<PenAnnotation>(EditorTool.Highlighter).StrokeThickness);
        Assert.Equal(highlighter, Shown(editor));

        Invoke(editor, "SelectTool", EditorTool.StepNumber);
        Assert.Equal(step, controller.AddStepNumber(new PointD(320, 180)).Rect.Width);

        Invoke(editor, "SelectTool", EditorTool.Text);
        editor.SimulatePointerDown(editor.ViewportPointOf(new PointD(100, 240)), 1, false);
        Field<TextBox>(editor, "_activeTextBox").Text = "Caption";
        Invoke(editor, "CommitActiveText");
        Assert.Equal(text, Assert.IsType<TextAnnotation>(controller.Document.Items[^1]).FontSize);
    });

    [Fact]
    public void OnlyASizeChangedOnTheCaptureIsStoredAgain() => StaTestHost.Run(() =>
    {
        using var preferences = new HighlighterColorTests.PreferencesScope(new AnnotationDefaults
        {
            SizesRevision = AnnotationSizes.Revision, StrokeThickness = 2, HighlighterThickness = 40, FontSize = 18,
        });

        (double, double, double) Stored() => (preferences.Read().StrokeThickness, preferences.Read().HighlighterThickness, preferences.Read().FontSize);
        static (double, double, double) InUse(AnnotationEditorController controller) =>
            (controller.StrokeThickness, controller.HighlighterThickness, controller.DefaultFontSize);

        using (EditorWindowHost host = EditorWindowHost.Create(scale: 2))
        {
            // The editor's limit holds the highlighter back to 64 on this capture.
            Assert.Equal((4, 64, 36), InUse(Controller(host.Editor)));
            Invoke(host.Editor, "SelectTool", EditorTool.Highlighter);
            Assert.Equal((2, 40, 18), Stored());

            Invoke(host.Editor, "SelectTool", EditorTool.Pen);
            Field<Slider>(host.Editor, "_thicknessSlider").Value = 9;
            Assert.Equal((9, 64, 36), InUse(Controller(host.Editor)));
            Assert.Equal((4.5, 40, 18), Stored());
        }

        using (EditorWindowHost sameDisplay = EditorWindowHost.Create(scale: 2))
            Assert.Equal((9, 64, 36), InUse(Controller(sameDisplay.Editor)));
        using EditorWindowHost other = EditorWindowHost.Create();
        Assert.Equal((4.5, 40, 18), InUse(Controller(other.Editor)));
        Assert.Equal(AnnotationSizes.Revision, preferences.Read().SizesRevision);
    });

    [Fact]
    public void TheWidthAThickDashedLineNeedsIsStillRemembered() => StaTestHost.Run(() =>
    {
        using var preferences = new HighlighterColorTests.PreferencesScope(new AnnotationDefaults
        {
            SizesRevision = AnnotationSizes.Revision, StrokeThickness = 2, StrokeStyle = AnnotationStrokeStyle.ThickDashed,
        });
        using EditorWindowHost host = EditorWindowHost.Create(scale: 1.5);

        Assert.Equal(6, Controller(host.Editor).StrokeThickness);
        Invoke(host.Editor, "SelectTool", EditorTool.Rectangle);

        Assert.Equal(4, preferences.Read().StrokeThickness);
    });

    [Theory]
    [InlineData(4, 1.0)]
    [InlineData(40, 1.5)]
    public void ARegionOfTheDesktopKeepsTheScaleOfItsDisplay(double left, double scale) => StaTestHost.Run(() =>
    {
        // Far off the real desktop, so that the editor never shows on screen.
        const double x = -30000, y = -20000;
        using var preferences = new HighlighterColorTests.PreferencesScope(new AnnotationDefaults());
        using CaptureOverlayCoordinator coordinator = Coordinator();
        coordinator.ReadMonitors = () =>
        [
            new MonitorInfo("left", new RectD(x, y, 32, 24), new RectD(x, y, 32, 24), 96, true),
            new MonitorInfo("right", new RectD(x + 32, y, 1600, 1000), new RectD(x + 32, y, 1600, 1000), 144, false),
        ];
        double? kept = null;
        coordinator.SelectionPersistRequested = selection => { kept = selection.Frame.DpiScale; return Task.CompletedTask; };

        Assert.True(coordinator.StartWithSelection(new FrozenFrame(Solid(64, 24, 0x30), new RectD(x, y, 64, 24), null, 0), new RectD(left, 2, 20, 20)));
        EditorPinCommandTests.PumpUntil(() => coordinator.LastTransitionForTest.IsCompleted);

        Assert.Equal(scale, kept);
        AnnotationEditorControl editor = Assert.IsType<AnnotationEditorControl>(coordinator.CurrentEditor);
        Assert.Equal(18 * scale, Controller(editor).DefaultFontSize);
        coordinator.Cancel();
    });

    [Fact]
    public void ACaptureOfOneDisplayKeepsItsOwnScale() => StaTestHost.Run(() =>
    {
        using CaptureOverlayCoordinator coordinator = Coordinator();
        coordinator.OpenEditorAfterCapture = () => false;
        coordinator.ReadMonitors = () => [new MonitorInfo("now", new RectD(0, 0, 32, 24), new RectD(0, 0, 32, 24), 96, true)];
        var display = new MonitorInfo("captured", new RectD(0, 0, 32, 24), new RectD(0, 0, 32, 24), 120, true);
        double? kept = null;
        coordinator.SelectionPersistRequested = selection => { kept = selection.Frame.DpiScale; return Task.CompletedTask; };

        Assert.True(coordinator.StartWithSelection(new FrozenFrame(Solid(32, 24, 0x30), display.Bounds, display, 0), new RectD(0, 0, 32, 24)));
        EditorPinCommandTests.PumpUntil(() => coordinator.LastTransitionForTest.IsCompleted);

        Assert.Equal(1.25, kept);
    });

    [Theory]
    [InlineData(1.5, false, 1.5)]
    [InlineData(1.0, true, 1.0)]
    [InlineData(1.0, false, null)]
    public void ACaptureOpenedAgainFromTheLibraryKeepsItsScale(double scale, bool said, double? known) => StaTestHost.Run(() =>
    {
        string root = OwnedTestDirectory.Create("mycapture-mark-scale-");
        try
        {
            var queue = new CaptureQueue(AppPaths.CreateForRoot(root), new QueueSettings(), NullLogger<CaptureQueue>.Instance);
            var record = new CaptureRecord { RelativeDirectory = "capture", Width = 64, Height = 24, DpiScale = scale, DpiScaleKnown = said };
            string directory = queue.GetDirectory(record);
            Directory.CreateDirectory(directory);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(Solid(64, 24, 0x30)));
            using (FileStream stream = File.Create(Path.Combine(directory, CaptureFileNames.Original))) encoder.Save(stream);

            GalleryReeditContext context = Assert.IsType<GalleryReeditContext>(
                new GalleryReeditLoader(queue, NullLogger<GalleryReeditLoader>.Instance).TryLoad(record, out _));

            Assert.Equal(known, context.Frame.KnownScale);
        }
        finally
        {
            OwnedTestDirectory.Delete(root);
        }
    });

    [Fact]
    public void APictureFromElsewhereTakesTheSizesOfTheMainDisplay() => StaTestHost.Run(() =>
    {
        // 6 pixels at 150% in the version before: what the settings keep of them must not come out as 4 here.
        using var preferences = new HighlighterColorTests.PreferencesScope(new AnnotationDefaults { SizesRevision = AnnotationSizes.Revision, StrokeThickness = 4 });
        Func<double>? before = AnnotationEditorPreferences.MainDisplayScale;
        try
        {
            AnnotationEditorPreferences.MainDisplayScale = static () => 1.5;
            using EditorWindowHost elsewhere = EditorWindowHost.Create(scale: null), atHundred = EditorWindowHost.Create(scale: 1);

            Assert.Equal((6, 54), (Controller(elsewhere.Editor).StrokeThickness, Controller(elsewhere.Editor).StepSize));
            Assert.Equal((4, 36), (Controller(atHundred.Editor).StrokeThickness, Controller(atHundred.Editor).StepSize));
        }
        finally
        {
            AnnotationEditorPreferences.MainDisplayScale = before;
        }
    });

    [Fact]
    public void AnImageOpenedAgainGoesOnWithTheNumbersItHas() => StaTestHost.Run(() =>
    {
        using var preferences = new HighlighterColorTests.PreferencesScope(new AnnotationDefaults());
        AnnotationDocument document = AnnotationDocument.CreateFor(640, 360);
        document.Add(new TextAnnotation { IsStepNumber = true, Text = "1", Rect = new RectD(20, 20, 36, 36), FontSize = 18 });
        document.Add(new TextAnnotation { IsStepNumber = true, Text = "2", Rect = new RectD(80, 20, 48, 48), FontSize = 24 });
        document.Add(new RectangleAnnotation { Rect = new RectD(200, 20, 90, 60) });
        using EditorWindowHost host = EditorWindowHost.Create(document: document, scale: 1.5);

        TextAnnotation added = Controller(host.Editor).AddStepNumber(new PointD(320, 180));

        Assert.Equal(("3", 48.0, AnnotationLook.Classic), (added.Text, added.Rect.Width, added.Look));
    });

    [Theory]
    [InlineData(1.0, "", true, 1.0)]
    [InlineData(1.0, "DISPLAY1", false, 1.0)]
    [InlineData(1.5, "", false, 1.5)]
    [InlineData(1.0, "", false, null)]
    public void ARecordSaysWhetherItsScaleIsKnown(double scale, string display, bool said, double? known)
    {
        var record = new CaptureRecord { DpiScale = scale, SourceMonitor = display, DpiScaleKnown = said };
        string json = System.Text.Json.JsonSerializer.Serialize(record);

        Assert.Equal(known, record.KnownDpiScale);
        Assert.Equal(known, System.Text.Json.JsonSerializer.Deserialize<CaptureRecord>(json)!.KnownDpiScale);
        Assert.Equal(said, json.Contains(nameof(CaptureRecord.DpiScaleKnown), StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null, 1.0, null)]
    [InlineData(1.0, 1.0, 1.0)]
    [InlineData(1.25, 1.25, 1.25)]
    public void ANewRecordKeepsWhatIsKnownOfTheDisplay(double? taken, double stored, double? known) => StaTestHost.Run(() =>
    {
        CaptureRecord record = CapturePersistenceService.CreatePendingRecord(Solid(8, 8, 0x30), taken, string.Empty, string.Empty);

        Assert.Equal(stored, record.DpiScale);
        Assert.Equal(known, record.KnownDpiScale);
    });

    /// <summary>The width in the property bar.</summary>
    private static double Shown(AnnotationEditorControl editor) => Field<Slider>(editor, "_thicknessSlider").Value;

    private static CaptureOverlayCoordinator Coordinator() => new(
        new ScreenCaptureEngine(NullLogger<ScreenCaptureEngine>.Instance),
        new WindowCandidateService(NullLogger<WindowCandidateService>.Instance),
        NullLogger<CaptureOverlayCoordinator>.Instance,
        _ => throw new InvalidOperationException("The test brings its own frame."),
        static () => new RectD(0, 0, 32, 24),
        static _ => []);
}
