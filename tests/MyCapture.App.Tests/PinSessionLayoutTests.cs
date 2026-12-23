using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Pinning;
using MyCapture.Core.Capture;
using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using MyCapture.Platform.Display;
using MyCapture.Platform.Imaging;
using MyCapture.Tests;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>Text pins of 7.0.0 after an update, and the look of a formatted pin from one session to the next.</summary>
public sealed class PinSessionLayoutTests
{
    private const string Message = "내일 회의 2시로 옮겼습니다.\r\n장소는 3층 대회의실이고\r\n지난주 자료 최신본으로 챙겨 주세요.";
    private const string Notes = "## 일정\n\n- 설계 검토\n- 배포";
    private const string Cells = "품목\t수량\r\n모니터\t4\r\n키보드\t12";

    [Theory]
    [InlineData(1)]
    [InlineData(1.5)]
    [InlineData(2)]
    public void TextOfAnEarlierVersionOpensWholeOnEveryMonitor(double scale) => StaTestHost.Run(() =>
    {
        using var session = new Session();
        PinSessionSnapshot[] earlier =
        [
            Earlier(Message, PinTextStyle.PlainText, 324, 136),
            Earlier(Notes, PinTextStyle.Markdown, 640, 162),
            Earlier(Cells, PinTextStyle.Grid, 200, 134),
        ];
        Assert.True(session.Store.Save(earlier));
        PinContent[] fresh =
        [
            PinContent.FromText(ClipboardTextRenderer.Render(Message, false), Message, false),
            PinContent.FromMarkdown(ClipboardMarkdownRenderer.Render(Notes), Notes),
            PinContent.FromText(ClipboardTextRenderer.Render(Cells, true), Cells, true),
        ];

        session.Open(scale);
        PinWindow[] windows = session.Pins;
        Assert.Equal(fresh.Length, windows.Length);
        for (int index = 0; index < fresh.Length; index++)
        {
            PinWindow pin = windows[index];
            Assert.Equal(fresh[index].OriginalText, pin.PinnedContent.OriginalText);
            // The window, the picture and what a later monitor draws have one size, at the place and zoom of the saved pin.
            Assert.Equal((fresh[index].LayoutWidthDip, fresh[index].LayoutHeightDip), (pin.State.ImageWidthDip, pin.State.ImageHeightDip));
            Assert.Equal((fresh[index].LayoutWidthDip * 1.25, fresh[index].LayoutHeightDip * 1.25), (pin.Width, pin.Height));
            Assert.Equal((300 / scale, 200 / scale, 1.25, .7), (pin.Left, pin.Top, pin.State.Zoom, pin.State.Opacity));
            double raster = PinWindow.ZoomRasterScale(scale, 1.25);
            PinHistoryTestSupport.EqualPixels(fresh[index].RenderedAt(raster).Image, pin.PinnedContent.Image);
            Assert.Equal(raster * 96, pin.PinnedContent.Image.DpiX, 1);
        }

        // From the next save they are pins of this version.
        Assert.True(session.Service.SaveNow().IsComplete);
        IReadOnlyList<PinSessionSnapshot> saved = session.Store.Load();
        Assert.All(saved, static item => Assert.Equal(PinContent.CurrentTextLayout, item.Pin.TextLayout));
        Assert.Empty(saved.Select(static item => item.Pin.Id).Intersect(earlier.Select(static item => item.Pin.Id)));
        for (int index = 0; index < fresh.Length; index++)
            PinHistoryTestSupport.EqualPixels(windows[index].PinnedContent.Image, ImageCodec.TryDecodePng(saved[index].PngBytes!)!);

        session.Open(scale);
        Assert.Equal((0, 0), (session.DrawnAgain, session.Encoded));
        Assert.True(session.Service.SaveNow().IsComplete);
        Assert.Equal(0, session.Encoded);
        Assert.Equal(saved.Select(static item => item.Pin.Id), session.Store.Load().Select(static item => item.Pin.Id));
    });

    /// <summary>The update must never cost a pin: it opens with the picture and size it was saved with.</summary>
    [Fact]
    public void TextThatCannotBeDrawnAgainOpensAsItWasSaved() => StaTestHost.Run(() =>
    {
        using var session = new Session { DrawAgain = static _ => throw new InvalidOperationException("no fonts") };
        PinSessionSnapshot earlier = Earlier(Message, PinTextStyle.PlainText, 324, 136);
        Assert.True(session.Store.Save([earlier]));

        // Another monitor asks for another picture, which would have other lines than the size of the pin.
        session.Open(2);
        PinWindow pin = Assert.Single(session.Pins);
        Assert.Equal((324, 136), (pin.State.ImageWidthDip, pin.State.ImageHeightDip));
        Assert.Equal((324, 136), (pin.PinnedContent.Image.PixelWidth, pin.PinnedContent.Image.PixelHeight));
        Assert.True(session.Service.SaveNow().IsComplete);
        PinSessionPin saved = Assert.Single(session.Store.Load()).Pin;
        // The next start tries again.
        Assert.Equal((earlier.Pin.Id, 0), (saved.Id, saved.TextLayout));
    });

    [Theory]
    [InlineData(1)]
    [InlineData(1.5)]
    public void FormattedTextAndATableKeepTheirLook(double scale) => StaTestHost.Run(() =>
    {
        using var session = new Session();
        PinContent text = Formatted(PinHtmlSamples.GitHubDark), table = Table();
        session.Open(1);
        foreach (PinContent content in new[] { text, table })
            session.Manager.RestoreSessionPin(new PinManager.ClosedPin(content, content.LayoutWidthDip, content.LayoutHeightDip, 1, 1, null));
        Assert.True(session.Service.SaveNow().IsComplete);

        session.Open(scale);
        Assert.Equal(0, session.DrawnAgain);
        PinContent[] opened = session.Pins.Select(static pin => pin.PinnedContent).ToArray();
        Assert.Equal(PinHtmlSamples.Describe(text.RichDocument!), PinHtmlSamples.Describe(opened[0].RichDocument!));
        Assert.Equal(table.TableLook!.Cells, opened[1].TableLook!.Cells);
        Assert.Equal([text.LayoutWidthDip, table.LayoutWidthDip], opened.Select(static content => content.LayoutWidthDip));
        Assert.Equal([text.LayoutHeightDip, table.LayoutHeightDip], opened.Select(static content => content.LayoutHeightDip));
        PinHistoryTestSupport.EqualPixels(ClipboardRichTextRenderer.Render(text.RichDocument!, scale), opened[0].Image);
        PinHistoryTestSupport.EqualPixels(ClipboardTextRenderer.Render(table.OriginalText!, true, scale, table.TableLook), opened[1].Image);
    });

    [Fact]
    public void AUnreadableLookLeavesThePlainTextOfThePin() => StaTestHost.Run(() =>
    {
        using var session = new Session();
        PinContent text = Formatted(PinHtmlSamples.WebArticle);
        session.Open(1);
        session.Manager.RestoreSessionPin(new PinManager.ClosedPin(text, text.LayoutWidthDip, text.LayoutHeightDip, 1, 1, null));
        Assert.True(session.Service.SaveNow().IsComplete);
        session.EditManifest(static manifest => manifest["pins"]![0]!["richDocument"]!["background"] = "white");

        session.Open(1);
        PinWindow pin = Assert.Single(session.Pins);
        Assert.Equal(1, session.DrawnAgain);
        Assert.Null(pin.PinnedContent.RichDocument);
        Assert.Equal(text.OriginalText, pin.PinnedContent.OriginalText);
        BitmapSource plain = ClipboardTextRenderer.Render(text.OriginalText!, false);
        PinHistoryTestSupport.EqualPixels(plain, pin.PinnedContent.Image);
        Assert.Equal((plain.Width, plain.Height), (pin.State.ImageWidthDip, pin.State.ImageHeightDip));
    });

    [Fact]
    public void AClosedPinOpensAgainWithItsLook() => StaTestHost.Run(() =>
    {
        using var session = new Session();
        session.Open(1);
        PinContent[] contents = [Formatted(PinHtmlSamples.GitHubDark), Table()];
        foreach (PinContent content in contents)
        {
            session.Manager.RestoreSessionPin(new PinManager.ClosedPin(content, content.LayoutWidthDip, content.LayoutHeightDip, 1, 1, null)).Close();
            PinHistoryTestSupport.Await(session.Manager.LastClosedEncodingForTest);
            PinContent reopened = PinHistoryTestSupport.Restore(session.Manager)!.PinnedContent;
            Assert.Same(content.RichDocument, reopened.RichDocument);
            Assert.Same(content.TableLook, reopened.TableLook);
            PinHistoryTestSupport.EqualPixels(content.Image, reopened.Image);
            PinHistoryTestSupport.EqualPixels(content.RenderedAt(2).Image, reopened.RenderedAt(2).Image);
        }
    });

    private static PinContent Formatted(PinHtmlSample sample)
    {
        PinRichDocument document = PinHtmlReader.Read(sample.Html, sample.Text, PinHtmlSamples.IsInstalled)!;
        return PinContent.FromRichText(ClipboardRichTextRenderer.Render(document, 1), sample.Text, document);
    }

    private static PinContent Table()
    {
        PinHtmlSample sample = PinHtmlSamples.WebTable;
        ClipboardTextRenderer.TablePreview cells = ClipboardTextRenderer.ParseTablePreview(sample.Text);
        PinTableLook look = PinTableLook.Of(PinHtmlReader.Read(sample.Html, sample.Text, PinHtmlSamples.IsInstalled)!, cells.Rows, cells.Continued)!;
        return PinContent.FromText(ClipboardTextRenderer.Render(sample.Text, true, 1, look), sample.Text, true) with { TableLook = look };
    }

    /// <summary>What 7.0.0 stores: a picture in the size of its own fonts and lines, and none of the later properties.</summary>
    private static PinSessionSnapshot Earlier(string text, PinTextStyle style, int width, int height)
    {
        BitmapSource picture = BitmapSource.Create(width, height, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null, new byte[width * height * 4], width * 4);
        picture.Freeze();
        return new(new PinSessionPin(Guid.NewGuid(), style == PinTextStyle.Grid ? PinSessionContentKind.Table : PinSessionContentKind.Text, text, "", true,
            width, height, 1.25, .7, new PinClosedPlacement(new RectD(300, 200, width * 1.25, height * 1.25), "fake", new RectD(0, 0, 3840, 2160)),
            TextStyle: style), ImageCodec.EncodePng(picture));
    }

    /// <summary>A session folder and the pins of its last start, which show no window.</summary>
    private sealed class Session : IDisposable
    {
        private readonly string _root = OwnedTestDirectory.Create("mycapture-pin-session-layout-");
        private readonly PinSettings _settings = new() { RestoreOpenPinsOnLaunch = true };

        internal Session() => Store = new PinSessionStore(_root, NullLogger.Instance);

        internal PinSessionStore Store { get; }

        internal PinManager Manager { get; private set; } = null!;

        internal PinSessionService Service { get; private set; } = null!;

        /// <summary>In the order of the saved session.</summary>
        internal PinWindow[] Pins => Manager.SnapshotOpenPinWindows().Reverse().ToArray();

        internal Func<PinContent, PinContent> DrawAgain { get; init; } = static content => content.WithCurrentLayout();

        internal int DrawnAgain { get; private set; }

        internal int Encoded { get; private set; }

        /// <summary>Starts again with what the last start saved, on a monitor of this scale.</summary>
        internal void Open(double scale)
        {
            Close();
            (DrawnAgain, Encoded) = (0, 0);
            var monitor = new MonitorInfo("fake", new RectD(0, 0, 3840, 2160), new RectD(0, 0, 3840, 2100), (uint)(96 * scale), true);
            Manager = new PinManager(() => _settings, NullLogger.Instance)
            {
                ReadPlacementMonitorForTest = () => monitor,
                ReadRestoreMonitorsForTest = () => [monitor],
                ShowPinForTest = static (_, _) => { },
                ActivatePinForTest = static _ => { },
            };
            Service = new PinSessionService(Manager, Store, () => _settings, Dispatcher.CurrentDispatcher, NullLogger.Instance,
                encode: image => { Encoded++; return ImageCodec.EncodePng(image); },
                drawAgain: content => { DrawnAgain++; return DrawAgain(content); })
            {
                SynchronousSaveTimeout = TimeSpan.FromSeconds(30),
            };
            PinHistoryTestSupport.Await(Service.RestoreAsync());
        }

        internal void EditManifest(Action<JsonNode> edit)
        {
            string path = Path.Combine(_root, "session.json");
            JsonNode manifest = JsonNode.Parse(PinSessionProtection.Read(File.ReadAllBytes(path), PinSessionFilePurpose.Manifest, out _))!;
            edit(manifest);
            File.WriteAllBytes(path, PinSessionProtection.Protect(Encoding.UTF8.GetBytes(manifest.ToJsonString()), PinSessionFilePurpose.Manifest));
        }

        private void Close()
        {
            Service?.Dispose();
            Manager?.CloseAllForExit();
        }

        public void Dispose()
        {
            Close();
            OwnedTestDirectory.Delete(_root);
        }
    }
}
