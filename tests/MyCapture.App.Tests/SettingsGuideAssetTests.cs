using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Capture;
using MyCapture.App.Editing;
using MyCapture.App.Ocr;
using MyCapture.App.Pinning;
using MyCapture.App.Settings;
using MyCapture.App.Themes;
using MyCapture.Core.Annotations;
using MyCapture.Core.Capture;
using MyCapture.Core.Localization;
using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using MyCapture.Core.Themes;
using MyCapture.Ocr;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;
using MyCapture.Platform.Recording;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>Opt-in asset production from real controls and synthetic documents. No desktop/clipboard/profile access.</summary>
public sealed class SettingsGuideAssetTests
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
    private static bool Korean => UiText.Culture.TwoLetterISOLanguageName == "ko";
    private static string L(string ko, string en) => Korean ? ko : en;
    private static string Root => Environment.GetEnvironmentVariable("MYCAPTURE_SETTINGS_GUIDES_SOURCE")!;

    [Fact]
    public Task GenerateProductAssets() => SettingsThemePreviewTests.RunIsolated(nameof(GenerateProductAssets), () =>
    {
        if (string.IsNullOrWhiteSpace(Root)) return;
        Assert.True(Path.IsPathFullyQualified(Root));
        string output = Path.Combine(Root, "src", "MyCapture.App", "Assets", "SettingsGuides");
        Directory.CreateDirectory(output);
        var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown, Resources = Resources() };
        bool? previous = FluidMotion.AnimationsEnabledOverrideForTest;
        FluidMotion.AnimationsEnabledOverrideForTest = false;
        try
        {
            foreach (string language in new[] { "ko", "en" })
            {
                using var culture = UiText.UseLanguage(language);
                foreach (var guide in SettingsGuideCatalog.All)
                foreach (var comparison in guide.Comparisons)
                {
                    string? selectedGuide = Environment.GetEnvironmentVariable("MYCAPTURE_SETTINGS_GUIDES_ONLY");
                    if (!string.IsNullOrWhiteSpace(selectedGuide) && guide.Id != selectedGuide) continue;
                    // G09 is produced by the separate real-engine test, never from a synthetic OCR result.
                    if (guide.Id == "G09") continue;
                    Write(Render(comparison.Id, false), Path.Combine(output, comparison.AssetFile(language, "before")));
                    Write(Render(comparison.Id, true), Path.Combine(output, comparison.AssetFile(language, "after")));
                    for (int frame = 0; frame < comparison.MotionFrames; frame++)
                        Write(Render(comparison.Id, true, frame), Path.Combine(output, comparison.AssetFile(language, $"motion{frame}")));
                }
            }
        }
        finally { FluidMotion.AnimationsEnabledOverrideForTest = previous; application.Shutdown(); }
    }, typeof(SettingsGuideAssetTests));

    private static BitmapSource Render(string id, bool after, int frame = -1) => id switch
    {
        "G01.card" => after ? QuickCard() : Sample(),
        "G01.editor" => after ? Editor() : Sample(),
        "G01.clipboard" => after ? Diagram(L("캡처 → 클립보드 → 붙여넣기", "Capture → Clipboard → Paste"), Sample()) : Sample(),
        "G02.magnifier" or "G02.grid" or "G02.windows" or "G03.keys" or "G04.size" => Selector(id, after, frame),
        "G05.highlight" => CursorScene(true, after, frame == 1),
        "G05.hidden" => CursorScene(!after, true, false),
        "G06.method" => RecordingMethod(after),
        "G07.mosaic" or "G07.highlighter" or "G07.blur" => Effect(id, after),
        "G08.restart" => Diagram(after ? L("앱 종료 → 다시 실행 → 열린 핀 복원", "Exit → Relaunch → Restore open pins") : L("앱 종료 → 다시 실행", "Exit → Relaunch"), after ? Pin() : null),
        "G08.reopen" => Diagram(after ? L("핀 닫기 → 닫은 핀 다시 열기", "Close pin → Reopen closed pin") : L("열린 핀 → 닫기", "Open pin → Close"), after ? Pin() : null),
        "G08.none" => Diagram(after ? L("핀 닫기 → 복원 기록 없음", "Close pin → No restore history") : L("핀 닫기 → 최근 10개 기록", "Close pin → Keep latest 10"), after ? null : Pin()),
        "G10.alt" or "G10.always" => ShortcutLabels(id, after),
        "G11.time" => Timeline(after ? L("7일 경과 → 보관 기간 도달", "7 days later → Retention period reached") : L("시간 경과 → 기간 제한 없음", "Time passes → No time limit"), after ? ["1", "2", "3", "4", "5", "6", "7"] : ["1", "7", "30", "90"], after),
        "G11.items" => Timeline(after ? L("10개 + 새 캡처 → 오래된 항목 정리 대상", "10 items + new capture → Oldest eligible item") : L("항목 수 9개 / 한도 10개", "9 items / limit 10"), after ? ["1", "…", "9", "10", "+11"] : ["1", "…", "9"], after),
        "G12.folder" => Diagram(after ? L("새 캡처 → 라이브러리 / 업무", "New capture → Library / Work") : L("새 캡처 → 라이브러리 / 기본 폴더", "New capture → Library / Default folder"), Sample()),
        "G12.storage" => Diagram(after ? L("다시 실행 → 새 캡처 → 지정 보관 폴더", "Relaunch → New capture → Custom storage") : L("새 캡처 → 기본 보관 폴더", "New capture → Default storage"), Sample()),
        "G12.export" => Diagram(after ? L("빠른 저장 → 그림 / 예시 / capture.png", "Quick save → Pictures / Example / capture.png") : L("캡처 → 라이브러리 / 업무", "Capture → Library / Work"), Sample()),
        "G13.title" => AnnotationFlattener.Flatten(Sample(), AnnotationDocument.CreateFor(720, 400), new AnnotationRenderer(new AnnotationImageStore()), after ? WindowTitle : null),
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, null),
    };

    internal static ResourceDictionary Resources()
    {
        var resources = SystemHighContrastThemeTests.LoadTheme();
        ThemeService.ApplyResources(AppTheme.Daylight, resources, systemHighContrast: false);
        return resources;
    }

    private static readonly Brush Ink = Grey(0x1F), QuietInk = Grey(0x5F), Desk = Tint(0xDC, 0xE3, 0xEA), Page = Tint(0xF3, 0xF5, 0xF7);
    private static readonly Pen SheetLine = Hairline(0xE3), SheetEdge = Hairline(0xD4), HeadingLine = Hairline(0xA6), TotalLine = Hairline(0x7F);

    /// <summary>Pixels of <see cref="Sample"/>: the amounts of the five requests, the middle of their total's row, and a bare spot beside a name.</summary>
    private static readonly RectD Amounts = new(401, 101, 158, 248);
    private static readonly PointD[] TotalRow = [new(24, 375), new(544, 375)];
    private static readonly Point Spot = new(262, 172);

    private static string WindowTitle => L("장비 구매 요청.xlsx - Excel", "Equipment request.xlsx - Excel");

    /// <summary>
    /// The purchase request that the practice picture and the tutorials show, as far as its total: 360 x 200
    /// layout units at twice their size.
    /// </summary>
    internal static BitmapSource Sample()
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new ScaleTransform(2, 2));
            DrawSheet(dc);
        }
        return Bitmap(visual, 720, 400);
    }

    private static void DrawSheet(DrawingContext dc)
    {
        const double width = 360, height = 200, row = 25;
        double[] edges = [0, 150, 200, 280, width];
        string[][] cells = Korean
            ?
            [
                ["품목", "수량", "금액", "상태"],
                ["27형 모니터", "4", "1,556,000", "승인"],
                ["무선 키보드", "6", "354,000", "승인"],
                ["USB-C 도크", "4", "856,000", "검토 중"],
                ["노트북 거치대", "6", "192,000", "검토 중"],
                ["웹캠", "2", "178,000", "반려"],
                ["합계", "22", "3,136,000", ""],
            ]
            :
            [
                ["Item", "Qty", "Amount", "Status"],
                ["27-inch monitor", "4", "1,156", "Approved"],
                ["Wireless keyboard", "6", "270", "Approved"],
                ["USB-C dock", "4", "636", "In review"],
                ["Laptop stand", "6", "144", "In review"],
                ["Webcam", "2", "258", "Declined"],
                ["Total", "22", "2,464", ""],
            ];
        dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
        dc.DrawRectangle(Grey(0xF2), null, new Rect(0, row, width, row));
        for (int line = 1; line <= cells.Length; line++)
        {
            Pen pen = line == 1 ? HeadingLine : line == cells.Length ? TotalLine : SheetLine;
            dc.DrawLine(pen, new Point(0, (line * row) - .5), new Point(width, (line * row) - .5));
        }
        foreach (double edge in edges[1..^1]) dc.DrawLine(SheetLine, new Point(edge - .5, row), new Point(edge - .5, height));
        Cell(L("2분기 장비 구매 요청", "Q2 equipment request"), new Rect(0, 0, width, row), 14, bold: true, TextAlignment.Left);
        for (int r = 0; r < cells.Length; r++)
            for (int c = 0; c < cells[r].Length; c++)
                Cell(cells[r][c], new Rect(edges[c], (r + 1) * row, edges[c + 1] - edges[c], row), 13, bold: r == 0 || r == cells.Length - 1,
                    r == 0 ? TextAlignment.Center : c is 1 or 2 ? TextAlignment.Right : TextAlignment.Left);
        dc.DrawRectangle(null, SheetEdge, new Rect(.5, .5, width - 1, height - 1));

        void Cell(string text, Rect cell, double size, bool bold, TextAlignment alignment)
        {
            // Korean spreadsheets default to Malgun Gothic, English ones to a Segoe-like sans.
            var face = new Typeface(new FontFamily(L("Malgun Gothic", "Segoe UI")), FontStyles.Normal, bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
            var formatted = new FormattedText(text, UiText.Culture, FlowDirection.LeftToRight, face, size, Ink, 1);
            double x = alignment switch
            {
                TextAlignment.Right => cell.Right - 6 - formatted.WidthIncludingTrailingWhitespace,
                TextAlignment.Center => cell.X + ((cell.Width - formatted.WidthIncludingTrailingWhitespace) / 2),
                _ => cell.X + 6,
            };
            dc.DrawText(formatted, new Point(Math.Round(x), Math.Round(cell.Y + ((cell.Height - formatted.Height) / 2))));
        }
    }

    /// <summary>A desktop with the sheet open in <paramref name="window"/>: a caption of 20 units above it, all at <paramref name="scale"/>.</summary>
    private static BitmapSource Desktop(int width, int height, RectD window, double scale)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Desk, null, new Rect(0, 0, width, height));
            var frame = new Rect(window.X, window.Y, window.Width, window.Height);
            for (int ring = 3; ring > 0; ring--)
                dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(10, 0, 0, 0)), null, Rect.Inflate(frame, ring * 3, ring * 3), 12, 12);
            dc.DrawRectangle(Page, null, frame);
            double caption = 20 * scale, middle = window.Y + (caption / 2);
            Text(dc, WindowTitle, window.X + (6 * scale), middle - (7.5 * scale), 10 * scale, Ink);
            var glyph = new Pen(QuietInk, scale / 2);
            double size = 4 * scale, right = window.Right - (10 * scale);
            dc.DrawLine(glyph, new Point(right - size, middle - (size / 2)), new Point(right, middle + (size / 2)));
            dc.DrawLine(glyph, new Point(right, middle - (size / 2)), new Point(right - size, middle + (size / 2)));
            dc.DrawRectangle(null, glyph, new Rect(right - (23 * scale), middle - (size / 2), size, size));
            dc.DrawLine(glyph, new Point(right - (42 * scale), middle), new Point(right - (42 * scale) + size, middle));
            dc.PushTransform(new TranslateTransform(window.X, window.Y + caption));
            dc.PushTransform(new ScaleTransform(scale, scale));
            DrawSheet(dc);
        }
        return Bitmap(visual, width, height);
    }

    private static void Text(DrawingContext dc, string text, double x, double y, double size, Brush brush) =>
        dc.DrawText(new FormattedText(text, UiText.Culture, FlowDirection.LeftToRight,
            new Typeface(ThemeFonts.Ui, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), size, brush, 1), new Point(x, y));

    private static SolidColorBrush Tint(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue)); brush.Freeze(); return brush;
    }
    private static SolidColorBrush Grey(byte level) => Tint(level, level, level);
    private static Pen Hairline(byte level) { var pen = new Pen(Grey(level), 1); pen.Freeze(); return pen; }

    private static BitmapSource QuickCard()
    {
        var window = new QuickAccessWindow(Sample(), () => Task.FromResult(true), () => { }, () => Task.CompletedTask,
            () => Task.FromResult(true), () => { }, () => Task.FromResult(string.Empty), excludeFromCapture: false);
        var content = (FrameworkElement)window.Content; window.Content = null;
        try { return Snapshot(content, 430, 340); }
        finally { window.Close(); }
    }

    private static BitmapSource Editor(bool? alt = null)
    {
        BitmapSource sample = Sample(); var region = new RectD(0, 0, 720, 400);
        var editor = new AnnotationEditorControl(new FrozenFrame(sample, region, null, 0), region, sample, null, null);
        var host = Host(editor, 1000, 640);
        try
        {
            host.Show();
            if (alt.HasValue) ShortcutPresentation.SetAltRevealed(host, alt.Value);
            ShortcutPresentation.Refresh(); Drain(host);
            // The guide shows the commands alone enlarged, so they are drawn at twice their size.
            return alt.HasValue
                ? new CroppedBitmap(Snapshot(editor, 1000, 640, scale: 2), new Int32Rect(1180, 0, 820, 124))
                : Snapshot(editor, 1000, 640);
        }
        finally { host.Close(); }
    }

    private static BitmapSource Selector(string id, bool after, int frame)
    {
        bool fixedSize = id == "G04.size";
        int width = fixedSize ? 1600 : 960, height = fixedSize ? 900 : 620;
        double scale = fixedSize ? 3 : 2;
        var sheet = new RectD(fixedSize ? 260 : 120, fixedSize ? 130 : 96, 360 * scale, 220 * scale);
        var desktop = Desktop(width, height, sheet, scale);
        var bounds = new RectD(0, 0, width, height);
        var monitor = new MonitorInfo("Guide", bounds, bounds, 96, true);
        // The magnifier stands on the first amount, so the enlarged pixels are those of its digits.
        var point = id == "G02.magnifier" ? new PointD(sheet.X + 500, sheet.Y + 165) : new PointD(width * .6, height * .42);
        var view = new CaptureOverlayView(new FrozenFrame(desktop, bounds, monitor, 0),
            showMagnifier: id == "G02.magnifier" && after, showSelectionGrid: id == "G02.grid" && after)
        {
            ReadCursor = () => point, PlaceCursor = _ => false, ReadMonitors = () => [monitor],
            SimulatedPointerInside = true, DetectWindows = id == "G02.windows" && after,
            WindowCandidates = [new WindowCandidate(new IntPtr(1), sheet, WindowTitle)],
            ShowModeBar = !fixedSize, RecordingSelection = fixedSize, ShowKeyPanel = id == "G03.keys" && after,
        };
        var host = Host(view, width, height);
        try
        {
            host.Show(); view.InitializePointer(); view.NotifyFirstFramePresented();
            if (fixedSize)
            {
                if (after)
                {
                    Assert.True(view.PlaceFixedSize(new FixedSelectionSize(1280, 720)));
                    var source = PresentationSource.FromVisual(view)!;
                    int moves = frame switch { 0 => 0, 1 => 35, _ => 80 };
                    for (int i = 0; i < moves; i++)
                        view.HandleKeyDown(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Right) { RoutedEvent = Keyboard.KeyDownEvent }, ModifierKeys.None);
                }
                else
                {
                    point = new PointD(230, 110); view.SimulatePointerDown();
                    point = new PointD(1120, 640); view.SimulatePointerMove();
                }
            }
            view.FlushFeedbackForTest(); Drain(host);
            return Snapshot(view, width, height);
        }
        finally { view.ReleaseResources(); host.Close(); }
    }

    private static BitmapSource CursorScene(bool include, bool highlight, bool pressed)
    {
        BitmapSource sample = Sample();
        byte[] pixels = new byte[720 * 400 * 4]; sample.CopyPixels(pixels, 720 * 4, 0);
        if (include && highlight) RegionFrameGrabber.PaintRing(pixels, 720 * 4, 720, 400, (int)Spot.X, (int)Spot.Y, pressed);
        var baseImage = BitmapSource.Create(720, 400, 96, 96, PixelFormats.Pbgra32, null, pixels, 720 * 4);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawImage(baseImage, new Rect(0, 0, 720, 400));
            if (include)
            {
                dc.PushTransform(new TranslateTransform(Spot.X, Spot.Y));
                dc.DrawGeometry(Brushes.White, new Pen(Brushes.Black, 1.4), Geometry.Parse("M0,0 L0,21 L5,16 L10,25 L14,23 L9,14 L17,14 Z"));
                dc.Pop();
            }
        }
        return Bitmap(visual, 720, 400);
    }

    private static BitmapSource RecordingMethod(bool compatibility)
    {
        // Parse the actual product selector, preserving its real option text and order.
        var xml = XDocument.Load(Path.Combine(Root, "src", "MyCapture.App", "Settings", "SettingsWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var node = new XElement(xml.Descendants().Single(e => (string?)e.Attribute(x + "Name") == "RecordingCaptureModeSelector"));
        node.Add(new XAttribute(XNamespace.Xmlns + "loc", "clr-namespace:MyCapture.App.Localization;assembly=MyCapture"));
        node.Add(new XAttribute(XNamespace.Xmlns + "x", x));
        var selector = (ComboBox)XamlReader.Parse(node.ToString());
        selector.SelectedValue = compatibility ? "gdi" : "auto";
        selector.FontSize = 18; selector.MinHeight = 40; selector.MinWidth = 320;
        var stack = new StackPanel { Margin = new Thickness(20, 30, 20, 20) };
        stack.Children.Add(new TextBlock { Text = UiText.Get("RecordingBackend_Label"), FontSize = 18, Margin = new Thickness(0, 0, 0, 14) });
        stack.Children.Add(selector);
        stack.Children.Add(new TextBlock { Text = compatibility ? L("창이 제대로 녹화되지 않을 때 → 호환", "Window not recorded correctly → Compatibility") : L("녹화 방식 → 자동", "Recording method → Automatic"), FontSize = 18, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 26, 0, 0) });
        return Snapshot(new Border { Background = Brushes.White, Child = stack }, 440, 280);
    }

    [Theory]
    [InlineData(false, 51)]
    [InlineData(true, 179)]
    public void HighlighterGuideUsesTheDisplayedOpacity(bool after, int alpha) => StaTestHost.Run(() =>
    {
        using var culture = UiText.UseLanguage("ko");
        var sample = Effect("G07.highlighter", after);
        byte[] pixel = new byte[4];
        // Bare paper between the total's name and its quantity.
        sample.CopyPixels(new Int32Rect(200, 375, 1, 1), pixel, 4, 0);
        ColorRgba inked = HighlighterInk.Over(ColorRgba.White, AnnotationDefaults.DefaultHighlighterColor.WithAlpha((byte)alpha));
        Assert.Equal((inked.B, inked.G, inked.R), (pixel[0], pixel[1], pixel[2]));
    });

    private static BitmapSource Effect(string id, bool after)
    {
        BitmapSource sample = Sample();
        var doc = AnnotationDocument.CreateFor(720, 400);
        var store = new AnnotationImageStore();
        RectD rect = Amounts;
        if (id == "G07.blur") doc.Add(new BlurAnnotation { Rect = rect, Radius = after ? 18 : 4 });
        else if (id == "G07.highlighter")
            doc.Add(new PenAnnotation { Look = AnnotationLook.Current, Points = [.. TotalRow], IsHighlighter = true, UseStrokeAlpha = after,
                StrokeThickness = 36, Stroke = AnnotationDefaults.DefaultHighlighterColor.WithAlpha(after ? (byte)179 : (byte)51) });
        else
        {
            var compute = typeof(AnnotationEditorControl).GetMethod("BuildMosaicBitmap", Members)!;
            var mosaic = (BitmapSource)compute.Invoke(null, [new AnnotationEditorControl.MosaicInput(sample, rect, after ? 20 : 4), CancellationToken.None])!;
            string asset = store.RegisterInMemory(mosaic).AssetFileName;
            doc.Add(new ImageAnnotation { AssetFileName = asset, SourceWidth = mosaic.PixelWidth, SourceHeight = mosaic.PixelHeight, Rect = rect });
        }
        return AnnotationFlattener.Flatten(sample, doc, new AnnotationRenderer(store));
    }

    private static BitmapSource Pin()
    {
        var pin = new PinWindow(PinContent.FromImage(Sample()), new PinViewState(720, 400, 1, 1, .1), -10000, -10000) { ShowActivated = false };
        var content = (FrameworkElement)pin.Content; pin.Content = null;
        try { return Snapshot(content, 720, 400); }
        finally { pin.Close(); }
    }

    private static BitmapSource ShortcutLabels(string id, bool after)
    {
        Func<bool>? previous = ShortcutPresentation.ReadEnabled;
        ShortcutPresentation.ReadEnabled = () => id == "G10.always" && after;
        try
        {
            return Diagram(L("편집기 명령 · Ctrl+C 복사 후 닫기", "Editor commands · Ctrl+C copies and closes"), Editor(id == "G10.alt" && after));
        }
        finally { ShortcutPresentation.ReadEnabled = previous; ShortcutPresentation.Refresh(); }
    }

    private static BitmapSource Timeline(string title, string[] ticks, bool limit)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, 720, 400));
            Text(dc, title, 32, 34, 22, Ink);
            dc.DrawLine(new Pen(Grey(0xC4), 2), new Point(60, 200), new Point(660, 200));
            for (int i = 0; i < ticks.Length; i++)
            {
                double at = 60 + (i * 600.0 / Math.Max(1, ticks.Length - 1));
                bool due = limit && i == 0;
                dc.DrawEllipse(due ? (Brush)Application.Current.Resources["Accent.Default"] : Grey(0x4A), null, new Point(at, 200), 9, 9);
                var label = new FormattedText(ticks[i], UiText.Culture, FlowDirection.LeftToRight,
                    new Typeface(ThemeFonts.Ui, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 20, Ink, 1);
                dc.DrawText(label, new Point(at - (label.Width / 2), 226));
            }
            Text(dc, L("보관 예외 유지", "Retention exceptions remain"), 32, 334, 18, QuietInk);
        }
        return Bitmap(visual, 720, 400);
    }

    private static BitmapSource Diagram(string title, BitmapSource? image, int width = 720, int height = 400)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Page, null, new Rect(0, 0, width, height));
            Text(dc, title, 32, 32, 22, Ink);
            if (image is not null)
            {
                double scale = Math.Min((width - 64.0) / image.PixelWidth, (height - 110.0) / image.PixelHeight);
                double w = image.PixelWidth * scale, h = image.PixelHeight * scale;
                dc.DrawImage(image, new Rect((width - w) / 2, 90 + ((height - 110 - h) / 2), w, h));
            }
            else
            {
                var none = new FormattedText(L("열린 핀 없음", "No open pins"), UiText.Culture, FlowDirection.LeftToRight,
                    new Typeface(ThemeFonts.Ui, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), 24, QuietInk, 1);
                dc.DrawText(none, new Point((width - none.Width) / 2, 208));
            }
        }
        return Bitmap(visual, width, height);
    }

    private static Window Host(FrameworkElement content, int width, int height) => new()
    {
        Content = content, Resources = Resources(), Width = width, Height = height, Left = -10000, Top = -10000,
        ShowActivated = false, ShowInTaskbar = false, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
    };
    private static void Drain(FrameworkElement element) => element.Dispatcher.Invoke(element.UpdateLayout, DispatcherPriority.ApplicationIdle);
    internal static BitmapSource Snapshot(FrameworkElement content, int width, int height, int scale = 1)
    {
        content.Resources = Resources();
        content.Measure(new Size(width, height)); content.Arrange(new Rect(0, 0, width, height)); content.UpdateLayout();
        return Bitmap(content, width, height, scale);
    }
    private static BitmapSource Bitmap(Visual visual, int width, int height, int scale = 1)
    {
        var bitmap = new RenderTargetBitmap(width * scale, height * scale, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bitmap.Render(visual); bitmap.Freeze(); return bitmap;
    }
    internal static void Write(BitmapSource bitmap, string path)
    {
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(Compact(bitmap)));
        using var file = File.Create(path); encoder.Save(file);
    }

    /// <summary>The same picture without what makes its file larger: these pictures ship with the app.</summary>
    private static BitmapSource Compact(BitmapSource bitmap)
    {
        int width = bitmap.PixelWidth, height = bitmap.PixelHeight;
        byte[] pixels = new byte[width * height * 4], indices = new byte[width * height];
        new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0).CopyPixels(pixels, width * 4, 0);
        // Text drawn over an opaque page can leave it a hair short of opaque.
        for (int at = 3; at < pixels.Length; at += 4)
            if (pixels[at] < 250) return bitmap;
        var places = new Dictionary<Color, byte>();
        for (int i = 0; i < indices.Length; i++)
        {
            var color = Color.FromRgb(pixels[(i * 4) + 2], pixels[(i * 4) + 1], pixels[i * 4]);
            if (!places.TryGetValue(color, out byte place))
            {
                if (places.Count == 256) return new FormatConvertedBitmap(bitmap, PixelFormats.Bgr24, null, 0);
                places.Add(color, place = (byte)places.Count);
            }
            indices[i] = place;
        }
        return BitmapSource.Create(width, height, 96, 96, PixelFormats.Indexed8, new BitmapPalette([.. places.OrderBy(entry => entry.Value).Select(entry => entry.Key)]), indices, width);
    }
}
