using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Pinning;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>The selectable text (F2) of a prose pin: the picture's lines, and copies of the original text.</summary>
public sealed class PinProseSelectionTests
{
    private const string Korean = "고객이 결제를 마치면 주문 상태는 '결제 확인'으로 바뀌고, 재고가 부족하면 담당자에게 알림이 갑니다. "
        + "알림을 받은 담당자는 두 시간 안에 대체 상품을 제안하거나 환불을 진행해야 합니다.";

    [Fact]
    public void SelectionShowsThePicturesLines() => StaTestHost.Run(() =>
    {
        string original = Korean + "\r\n\r\n" + Korean;
        PinTextSelectionView view = Open(original, 1, 1, out _);
        List<PlainTextLayout.Line> lines = PlainTextLayout.ProseLines(original);
        Assert.Equal(5, lines.Count);
        Assert.Equal(lines.Count, view.TextBox!.LineCount);
        Assert.Equal(lines.Select(line => original[line.Start..line.End]), view.TextBox.Text.Split("\r\n"));
    });

    [Fact]
    public void ACopyAcrossAWrapIsTheOriginalText() => StaTestHost.Run(() =>
    {
        PinTextSelectionView view = Open(Korean, 1, 1, out _);
        TextBox box = view.TextBox!;
        int wrap = box.Text.IndexOf("\r\n", StringComparison.Ordinal);
        Assert.InRange(wrap, 1, box.Text.Length - 6);
        // Three characters before the wrap to three after it, over the space the wrap hides.
        box.Select(wrap - 3, 8);
        string line = PlainTextLayout.ProseLines(Korean) is [var first, ..] ? Korean[(first.End - 3)..(first.Next + 3)] : "";
        Assert.Equal(7, line.Length);
        Assert.Equal(line, view.SelectedOriginalText);
        // The break itself is the space it stands for.
        box.Select(wrap, 2);
        Assert.Equal(" ", view.SelectedOriginalText);
        view.SelectAll();
        Assert.Equal(Korean, view.SelectedOriginalText);
    });

    [Fact]
    public void ABreakInsideALongWordAddsNothingToACopy() => StaTestHost.Run(() =>
    {
        const string original = "문서 https://learn.microsoft.com/ko-kr/windows/win32/winmsg/wm-activate?view=netdesktop-10.0&tabs=windows&preserve-view=true#parameters 확인";
        PinTextSelectionView view = Open(original, 1, 1, out _);
        TextBox box = view.TextBox!;
        int start = box.Text.IndexOf("https", StringComparison.Ordinal), end = box.Text.IndexOf("#parameters", StringComparison.Ordinal) + 11;
        Assert.Contains("\r\n", box.Text[start..end], StringComparison.Ordinal);
        box.Select(start, end - start);
        Assert.Equal(original[3..^3], view.SelectedOriginalText);
    });

    [Theory]
    [InlineData("\r\n\r\n  첫 줄입니다.\r\n둘째 줄입니다.\r\n\r\n")]
    [InlineData("첫 줄입니다. \n\n둘째 줄입니다.\n")]
    public void EverythingSelectedIsTheWholeTextWithItsBlankLines(string original) => StaTestHost.Run(() =>
    {
        PinTextSelectionView view = Open(original, 1, 1, out _);
        view.SelectAll();
        Assert.Equal(original, view.SelectedOriginalText);
        view.TextBox!.Select(view.TextBox.Text.IndexOf("둘째", StringComparison.Ordinal), 2);
        Assert.Equal("둘째", view.SelectedOriginalText);
    });

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1.25, 1)]
    [InlineData(1.5, 1)]
    [InlineData(1.5, 1.1)]
    [InlineData(1.5, 1.3)]
    [InlineData(1.5, 2)]
    [InlineData(2, 1)]
    public void TheSelectionDrawsThePicturesGlyphsInTheirPlaces(double scale, double zoom) => StaTestHost.Run(() =>
    {
        // Mixed scripts, the pairs Pretendard would rewrite, wrapped lines and a blank line between them.
        string original = "주문 번호 20261223-0142 (438,000원)\r\n0x1F 1280x720 --> != <= :)\r\n\r\n漢字 かな 한글 ①②③ ★ → ₩1,200\r\n" + Korean;
        PinTextSelectionView view = Open(original, scale, zoom, out BitmapSource picture);
        var drawn = new RenderTargetBitmap(picture.PixelWidth, picture.PixelHeight, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        drawn.Render(view);
        byte[] expected = Gray(picture), actual = Gray(drawn);
        long ink = 0, moved = 0;
        for (int index = 0; index < expected.Length; index++)
        {
            ink += 252 - Math.Min((byte)252, expected[index]);
            moved += Math.Abs(expected[index] - actual[index]);
        }
        // A shift by one pixel moves about all of the ink.
        Assert.True(moved < ink / 10, $"{100.0 * moved / ink:0.0}% of the ink is elsewhere in the selection.");
        Assert.False(Typography.GetStandardLigatures(view.TextBox) || Typography.GetContextualAlternates(view.TextBox)
            || Typography.GetContextualLigatures(view.TextBox));
    });

    [Theory]
    [InlineData("한 줄 메모입니다.")]
    [InlineData("내일 회의 2시로 옮겼습니다.\r\n장소는 3층 대회의실이고\r\n지난주 자료 최신본으로 챙겨 주세요.\r\n확인하시면 답장 부탁드립니다.")]
    [InlineData("The release goes out on Thursday.\r\nPlease test it before noon.\r\nThanks")]
    [InlineData("int total = 0;\r\nforeach (var line in lines)\r\n    total += line.Length;\r\nreturn total;")]
    public void ATextThatFitsItsPinHasNoScrollBarAtAnyZoom(string original) => StaTestHost.Run(() =>
    {
        foreach (double scale in new[] { 1, 1.25, 1.5, 2 })
        foreach (double zoom in new[] { 0.7, 0.9, 1, 1.1, 1.25, 1.3, 1.75, 2.35 })
        {
            TextBox box = Open(original, scale, zoom, out _).TextBox!;
            Assert.True(box.ExtentWidth <= box.ViewportWidth && box.ExtentHeight <= box.ViewportHeight,
                $"scale {scale}, zoom {zoom}: the text of {box.ExtentWidth:0.00} x {box.ExtentHeight:0.00} has a room of {box.ViewportWidth:0.00} x {box.ViewportHeight:0.00}.");
        }
    });

    [Fact]
    public void ALongTextScrollsToItsEnd() => StaTestHost.Run(() =>
    {
        string original = string.Join("\r\n\r\n", Enumerable.Repeat(Korean, 40)) + "\r\n마지막 줄입니다.";
        PinTextSelectionView view = Open(original, 1, 1, out BitmapSource picture);
        Assert.Equal(900, picture.PixelHeight);
        Assert.True(view.TextBox!.ExtentHeight > view.TextBox.ViewportHeight + 1_000);
        view.TextBox.ScrollToEnd();
        view.UpdateLayout();
        Rect last = view.TextBox.GetRectFromCharacterIndex(view.TextBox.Text.IndexOf("마지막", StringComparison.Ordinal));
        Assert.InRange(last.Bottom, 0, view.TextBox.ActualHeight);
        view.SelectAll();
        Assert.Equal(original, view.SelectedOriginalText);
    });

    private static PinTextSelectionView Open(string original, double scale, double zoom, out BitmapSource picture)
    {
        PinContent content = PinContent.FromText(ClipboardTextRenderer.Render(original, false), original, false);
        picture = content.RenderedAt(scale * zoom).Image;
        var view = new PinTextSelectionView(content) { UseLayoutRounding = true, SnapsToDevicePixels = true };
        view.SetZoom(zoom);
        VisualTreeHelper.SetRootDpi(view, new DpiScale(scale, scale));
        double width = content.LayoutWidthDip * zoom, height = content.LayoutHeightDip * zoom;
        view.Measure(new Size(width, height));
        view.Arrange(new Rect(0, 0, width, height));
        view.UpdateLayout();
        return view;
    }

    private static byte[] Gray(BitmapSource image)
    {
        var gray = new FormatConvertedBitmap(image, PixelFormats.Gray8, null, 0);
        var pixels = new byte[gray.PixelWidth * gray.PixelHeight];
        gray.CopyPixels(pixels, gray.PixelWidth, 0);
        return pixels;
    }
}
