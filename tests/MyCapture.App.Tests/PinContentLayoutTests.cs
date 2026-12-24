using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Pinning;
using MyCapture.Core.Capture;
using MyCapture.Core.Pin;
using MyCapture.Tests;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>The size of a pin and the look of its text through everything that draws or keeps it again.</summary>
public sealed class PinContentLayoutTests
{
    private const string Message = "내일 회의 2시로 옮겼습니다.\r\n장소는 3층 대회의실이고\r\n지난주 자료 최신본으로 챙겨 주세요.";

    /// <summary>
    /// 7.0.0 drew text in another font and in other lines. Its pin takes the size of what this version draws, or it
    /// would be cut off, stretched or left with a gap as soon as a monitor of another scale draws it again.
    /// </summary>
    [Theory]
    [InlineData(Message, false, 324, 136)]
    [InlineData("## 일정\n\n- 설계 검토\n- 배포", true, 640, 162)]
    public void APinOfAnEarlierVersionTakesTheSizeOfItsNewPicture(string text, bool markdown, int width, int height) => StaTestHost.Run(() =>
    {
        PinContent saved = Earlier(text, markdown ? PinTextStyle.Markdown : PinTextStyle.PlainText, width, height, 1.5);
        // The picture it was saved with never gets the lines of this version squeezed into its size.
        Assert.Same(saved, saved.RenderedAt(2));
        Assert.Equal((width, height), (saved.RenderedAt(1).LayoutWidthDip, saved.RenderedAt(1).LayoutHeightDip));

        PinContent current = saved.WithCurrentLayout();
        PinContent fresh = (markdown ? PinContent.FromMarkdown(ClipboardMarkdownRenderer.Render(text), text)
            : PinContent.FromText(ClipboardTextRenderer.Render(text, false), text, false)).RenderedAt(1.5);
        Assert.NotEqual((width, height), (current.LayoutWidthDip, current.LayoutHeightDip));
        Assert.Equal((fresh.LayoutWidthDip, fresh.LayoutHeightDip), (current.LayoutWidthDip, current.LayoutHeightDip));
        PinHistoryTestSupport.EqualPixels(fresh.Image, current.Image);
        Assert.Equal((PinContent.CurrentTextLayout, text, saved.TextStyle), (current.TextLayout, current.OriginalText, current.TextStyle));
        Assert.Equal(saved.Provenance, current.Provenance);
        // It is a pin of this version from now on.
        Assert.Same(current, current.WithCurrentLayout());
        Assert.Equal(192, current.RenderedAt(2).Image.DpiX, 1);
    });

    [Fact]
    public void OnlyTextThisVersionPlacesDifferentlyIsDrawnAgain() => StaTestHost.Run(() =>
    {
        const string diagram = "## 흐름\n\n```mermaid\ngraph TD; A-->B\n```";
        var code = new PinCodeDocument("var x = 1;", [], "#1E1E1E", "#DCDCDC");
        PinContent[] contents =
        [
            PinContent.FromCode(ClipboardCodeRenderer.Render(code), "var x = 1;", code) with { TextLayout = 0 },
            // Its diagrams are drawn again after it opens, and the page with them.
            Earlier(diagram, PinTextStyle.Markdown, 640, 300, 1),
            PinContent.FromImage(Blank(20, 10, 1)) with { TextLayout = 0 },
            PinContent.FromTablePicture(Blank(20, 10, 1), "a\tb") with { TextLayout = 0 },
            // A session from before pins could be drawn again.
            PinContent.FromSession(Blank(200, 80, 1), PinContentKind.Text, "old text", string.Empty, true) with { TextLayout = 0 },
        ];
        Assert.All(contents, static content => Assert.Same(content, content.WithCurrentLayout()));
    });

    [Fact]
    public void ATableOfAnEarlierVersionIsDrawnAgain() => StaTestHost.Run(() =>
    {
        const string text = "품목\t수량\r\n모니터\t4\r\n키보드\t12";
        PinContent current = Earlier(text, PinTextStyle.Grid, 200, 134, 1).WithCurrentLayout();
        Assert.Equal(PinContentKind.Table, current.Kind);
        PinHistoryTestSupport.EqualPixels(ClipboardTextRenderer.Render(text, true), current.Image);
    });

    [Fact]
    public void FormattedTextKeepsItsLook() => StaTestHost.Run(() =>
    {
        PinHtmlSample sample = PinHtmlSamples.GitHubDark;
        PinRichDocument document = PinHtmlReader.Read(sample.Html, sample.Text, PinHtmlSamples.IsInstalled)!;
        PinContent content = PinContent.FromRichText(ClipboardRichTextRenderer.Render(document, 1), sample.Text, document);
        PinContent plain = PinContent.FromText(content.Image, sample.Text, false);
        Assert.True(content.IsDocument && !content.IsMarkdown && content.CanRerender);
        Assert.Equal(document.EstimatedBytes, content.EstimatedRetainedBytes - plain.EstimatedRetainedBytes);

        PinContent[] later =
        [
            content.RenderedAt(1.5),
            content.WithProvenance(CaptureProvenance.Create(url: "https://example.com/readme")),
            content.WithCurrentProvenance(CaptureProvenance.None),
            // Closed and opened again.
            EncodedPinContent.Encode(content).Decode(),
            content.WithProvenance(CaptureProvenance.None).RenderedAt(2).RenderedAt(1),
        ];
        Assert.All(later, each => Assert.Same(document, each.RichDocument));
        Assert.All(later, each => Assert.Equal((content.LayoutWidthDip, content.LayoutHeightDip), (each.LayoutWidthDip, each.LayoutHeightDip)));
        PinHistoryTestSupport.EqualPixels(content.Image, later[^1].Image);
        PinHistoryTestSupport.EqualPixels(ClipboardRichTextRenderer.Render(document, 1.5), later[0].Image);
        Assert.Equal(EncodedPinContent.Encode(plain).MetadataBytes + document.EstimatedBytes, EncodedPinContent.Encode(content).MetadataBytes);
    });

    private static PinContent Earlier(string text, PinTextStyle style, int width, int height, double scale) => PinContent.FromSession(
        Blank(width, height, scale), style == PinTextStyle.Grid ? PinContentKind.Table : PinContentKind.Text, text, string.Empty, true, style,
        provenance: CaptureProvenance.Create(url: "https://example.com/chat"), layoutWidthDip: width, layoutHeightDip: height) with { TextLayout = 0 };

    private static BitmapSource Blank(int width, int height, double scale)
    {
        int pixelWidth = (int)Math.Ceiling(width * scale), pixelHeight = (int)Math.Ceiling(height * scale);
        BitmapSource image = BitmapSource.Create(pixelWidth, pixelHeight, 96 * scale, 96 * scale, PixelFormats.Bgr32, null, new byte[pixelWidth * pixelHeight * 4], pixelWidth * 4);
        image.Freeze();
        return image;
    }
}
