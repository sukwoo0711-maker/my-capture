using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.TextFormatting;
using MyCapture.App.Pinning;
using MyCapture.App.Themes;
using MyCapture.Core.Pin;
using MyCapture.Tests;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>How a table pin places and colours its cells, in its picture and in the selectable table (F2).</summary>
public sealed class PinTableStyleTests
{
    [Fact]
    public void AColumnOfNumbersEndsAtTheRightWithItsHeading() => StaTestHost.Run(() =>
    {
        PinTableStyle style = StyleOf("품목\t수량\t단가\t입고일\t연락처\t코드\n모니터\t4\t389,000원\t2026-12-23\t010-1234-5678\t0042\n키보드\t12\t9,900원\t2026-12-24\t02-123-4567\t0107\n합계\t16\t\t\t-\t");
        TextAlignment[] expected = [TextAlignment.Left, TextAlignment.Right, TextAlignment.Right, TextAlignment.Left, TextAlignment.Left, TextAlignment.Left];
        for (int row = 0; row < 4; row++)
            Assert.Equal(expected, Enumerable.Range(0, 6).Select(column => style.At(row, column).Alignment));
        // Nothing says that the first row is a heading, so it looks like the others.
        Assert.Equal(style.At(1, 0), style.At(0, 0));
        Assert.Same(ClipboardTextRenderer.AlternateRowBackground, style.Stripe);
        Assert.Same(ClipboardTextRenderer.CardBackground, style.Paper);
    });

    [Fact]
    public void TheSourcesOwnAlignmentWins() => StaTestHost.Run(() =>
    {
        const string text = "이름\t점수\t등급\n가\t90\t1\n나\t85\t2";
        PinTableCellLook Cell(int row, int column, PinRichAlignment? alignment, bool header = false) => new(row, column) { Alignment = alignment, IsHeader = header };
        PinTableStyle style = StyleOf(text, new PinTableLook([
            Cell(0, 0, null, header: true), Cell(0, 1, null, header: true), Cell(0, 2, null, header: true),
            Cell(1, 1, PinRichAlignment.Center), Cell(2, 1, PinRichAlignment.Center), Cell(1, 2, PinRichAlignment.Left)]));
        // Every value of the column is centred, so its heading and the rows after the picture's are too.
        Assert.Equal([TextAlignment.Center, TextAlignment.Center, TextAlignment.Center, TextAlignment.Center], new[] { 0, 1, 2, 40 }.Select(row => style.At(row, 1).Alignment));
        // One cell with an alignment of its own does not decide about the column.
        Assert.Equal([TextAlignment.Right, TextAlignment.Left, TextAlignment.Right], new[] { 0, 1, 2 }.Select(row => style.At(row, 2).Alignment));
        Assert.Equal(FontWeights.SemiBold, style.At(0, 0).Weight);
        Assert.NotNull(style.At(0, 0).Background);
        Assert.Equal(FontWeights.Normal, style.At(1, 0).Weight);
        Assert.Null(style.At(1, 0).Background);
        // Its rows had no stripes.
        Assert.Null(style.Stripe);
    });

    [Fact]
    public void ACellKeepsItsColoursAndADarkTableStaysDark() => StaTestHost.Run(() =>
    {
        PinTableStyle style = StyleOf("a\tb\nc\td", new PinTableLook([
            new(0, 0) { IsHeader = true }, new(1, 1) { Color = "#FF7B72", Background = "#1F232A", IsBold = true }]) { Background = "#0D1117", Foreground = "#F0F6FC" });
        Assert.Equal(Color.FromRgb(0x0D, 0x11, 0x17), ColorOf(style.Paper));
        Assert.Equal(Color.FromRgb(0x0D, 0x11, 0x17), ColorOf(style.Background));
        Assert.Equal(Color.FromRgb(0xF0, 0xF6, 0xFC), ColorOf(style.Ink));
        Assert.Equal(Color.FromRgb(0xF0, 0xF6, 0xFC), ColorOf(style.At(1, 0).Ink));
        PinTableStyle.Cell own = style.At(1, 1);
        Assert.Equal((Color.FromRgb(0xFF, 0x7B, 0x72), Color.FromRgb(0x1F, 0x23, 0x2A), FontWeights.Bold), (ColorOf(own.Ink), ColorOf(own.Background!), own.Weight));
        // The shade of a heading and the lines stand out from the dark page without a glare.
        foreach (Brush brush in new[] { style.At(0, 0).Background!, style.Line.Brush, style.Border.Brush })
            Assert.InRange(ColorOf(brush).R, 0x10, 0x80);
    });

    [Theory]
    [InlineData(1, 1)]
    [InlineData(1.25, 1)]
    [InlineData(1.5, 1)]
    [InlineData(1.5, 1.25)]
    [InlineData(2, 1)]
    public void TheSelectableTableLooksLikeItsPicture(double scale, double zoom) => StaTestHost.Run(() =>
    {
        foreach (PinHtmlSample sample in new[] { PinHtmlSamples.WebTable, PinHtmlSamples.ExcelTable, PinHtmlSamples.GoogleSheet })
        {
            PinRichDocument document = PinHtmlReader.Read(sample.Html, sample.Text, PinHtmlSamples.IsInstalled)!;
            ClipboardTextRenderer.TablePreview preview = ClipboardTextRenderer.ParseTablePreview(sample.Text);
            foreach (PinTableLook? look in new[] { null, PinTableLook.Of(document, preview.Rows, preview.Continued), PinTableLook.Of(document, preview.Rows, preview.Continued)! with { Background = "#0D1117", Foreground = "#F0F6FC" } })
            {
                PinContent content = PinContent.FromText(ClipboardTextRenderer.Render(sample.Text, true, 1, look), sample.Text, true) with { TableLook = look };
                double moved = PinSelectionComparison.MovedInk(content, scale, zoom, out PinTextSelectionView view);
                Assert.True(moved < 0.02, $"{sample.Name}, look {look is not null}, scale {scale}, zoom {zoom}: {100 * moved:0.0}% of the ink is elsewhere in the selection.");
                view.SelectAll();
                Assert.Equal(sample.Text.TrimEnd('\r', '\n'), view.SelectedOriginalText!.TrimEnd('\r', '\n'));
            }
        }
    });

    [Fact]
    public void AStyledTableKeepsItsLookAtAnotherScale() => StaTestHost.Run(() =>
    {
        PinHtmlSample sample = PinHtmlSamples.GoogleSheet;
        ClipboardTextRenderer.TablePreview preview = ClipboardTextRenderer.ParseTablePreview(sample.Text);
        PinTableLook look = PinTableLook.Of(PinHtmlReader.Read(sample.Html, sample.Text, PinHtmlSamples.IsInstalled)!, preview.Rows, preview.Continued)!;
        PinContent content = PinContent.FromText(ClipboardTextRenderer.Render(sample.Text, true, 1, look), sample.Text, true) with { TableLook = look };
        PinContent larger = content.RenderedAt(1.5);
        Assert.NotSame(content, larger);
        Assert.Same(look, larger.TableLook);
        Assert.Equal((content.LayoutWidthDip, content.LayoutHeightDip), (larger.LayoutWidthDip, larger.LayoutHeightDip));
        Assert.Equal(Color.FromRgb(0x43, 0x43, 0x43), Pixel(content.Image, 20, 20));
        Assert.Equal(Color.FromRgb(0x43, 0x43, 0x43), Pixel(larger.Image, 30, 30));
    });

    [Fact]
    public void FiguresOfAColumnHaveOneWidth() => StaTestHost.Run(() =>
    {
        using TextFormatter formatter = TextFormatter.Create(ThemeFonts.Formatting);
        double ones = PinTableCellText.Measure(formatter, "1,111,111", FontWeights.Normal), eights = PinTableCellText.Measure(formatter, "8,888,888", FontWeights.Normal);
        Assert.Equal(ones, eights, 3);
        Assert.Equal(PinTableCellText.Measure(formatter, "10.01", FontWeights.SemiBold), PinTableCellText.Measure(formatter, "88.88", FontWeights.SemiBold), 3);
        // Right-aligned, the last digits of a column stand below each other.
        double[] ends = new[] { "1,450,000", "98,111", "7" }.Select(value =>
        {
            GlyphRun run = Assert.Single(Runs(Place(formatter, value, 160, TextAlignment.Right).Drawing));
            return run.BaselineOrigin.X + run.AdvanceWidths.Sum();
        }).ToArray();
        Assert.All(ends, end => Assert.Equal(160 - ClipboardTextRenderer.TableHorizontalPadding, end, 0.05));
    });

    [Fact]
    public void ACellShowsItsCharactersUnchangedOnOneBaseline() => StaTestHost.Run(() =>
    {
        using TextFormatter formatter = TextFormatter.Create(ThemeFonts.Formatting);
        // Pretendard would draw the x of a size as a multiplication sign and join the arrow.
        const string literal = "0x1F 1280x720 --> != <=";
        GlyphRun[] drawn = Runs(Place(formatter, literal, 320).Drawing).ToArray();
        ushort[] glyphs = drawn.SelectMany(static run => run.GlyphIndices).ToArray();
        Assert.Equal(literal.Length, glyphs.Length);
        // The figures are the font's own of one width.
        Assert.All(literal.Select((character, index) => (character, index)).Where(static item => !char.IsDigit(item.character)),
            item => Assert.Equal(drawn[0].GlyphTypeface.CharacterToGlyphMap[item.character], glyphs[item.index]));
        double baseline = drawn[0].BaselineOrigin.Y;
        foreach (string value in new[] { "한글", "漢字と仮名", "완료 \u2705", "\u2611 확인", "Größe" })
            Assert.All(Runs(Place(formatter, value, 320).Drawing), run => Assert.Equal(baseline, run.BaselineOrigin.Y, 2));
    });

    [Fact]
    public void AValueThatDoesNotFitEndsWithAnEllipsisInsideItsCell() => StaTestHost.Run(() =>
    {
        using TextFormatter formatter = TextFormatter.Create(ThemeFonts.Formatting);
        const string value = "배송지 변경 요청이 들어온 주문은 출고 전에 담당자가 확인합니다";
        PinTableCellText cut = Place(formatter, value, 120), whole = Place(formatter, value, 600);
        Assert.True(cut.IsTrimmed);
        Assert.False(whole.IsTrimmed);
        Assert.Equal(value, cut.Text);
        Assert.InRange(cut.Width, 60, 120 - (2 * ClipboardTextRenderer.TableHorizontalPadding));
        Assert.Equal('\u2026', Runs(cut.Drawing).Last().Characters.Last());
        Assert.False(Place(formatter, "", 120).IsTrimmed);
    });

    private static PinTableCellText Place(TextFormatter formatter, string value, double width, TextAlignment alignment = TextAlignment.Left) =>
        new(formatter, value, width, alignment, FontWeights.Normal, Brushes.Black);

    private static PinTableStyle StyleOf(string text, PinTableLook? look = null)
    {
        IReadOnlyList<IReadOnlyList<string>> rows = text.Split('\n').Select(static line => (IReadOnlyList<string>)line.Split('\t')).ToArray();
        return new PinTableStyle(rows, rows.Max(static row => row.Count), look);
    }

    private static Color ColorOf(Brush brush) => Assert.IsType<SolidColorBrush>(brush).Color;

    private static Color Pixel(BitmapSource image, int x, int y)
    {
        var pixel = new byte[4];
        image.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        return Color.FromRgb(pixel[2], pixel[1], pixel[0]);
    }

    private static IEnumerable<GlyphRun> Runs(Drawing drawing) => drawing switch
    {
        DrawingGroup group => group.Children.SelectMany(Runs),
        GlyphRunDrawing glyphs => [glyphs.GlyphRun],
        _ => [],
    };
}
