using System.Net;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyCapture.App.Pinning;
using MyCapture.App.Themes;
using MyCapture.Core.Pin;
using MyCapture.Tests;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>The picture and the selectable text (F2) of formatted clipboard text.</summary>
public sealed class ClipboardRichTextRendererTests
{
    public static TheoryData<string> Samples => new(PinHtmlSamples.Rich.Select(static sample => sample.Name));

    [Theory]
    [MemberData(nameof(Samples))]
    public void TheSelectionDrawsThePicturesGlyphsAndReturnsTheCopiedText(string name) => StaTestHost.Run(() =>
    {
        PinHtmlSample sample = PinHtmlSamples.Rich.Single(item => item.Name == name);
        PinRichDocument document = PinHtmlReader.Read(sample.Html, sample.Text, PinHtmlSamples.IsInstalled)!;
        PinContent content = PinContent.FromRichText(ClipboardRichTextRenderer.Render(document, 1), sample.Text, document);
        foreach ((double scale, double zoom) in new[] { (1d, 1d), (1.25, 1.1), (1.5, 1), (1.5, 1.1), (1.5, 1.25), (1.5, 1.75) })
        {
            double moved = PinSelectionComparison.MovedInk(content, scale, zoom, out PinTextSelectionView view);
            Assert.True(moved < 0.02, $"{name}, scale {scale}, zoom {zoom}: {100 * moved:0.0}% of the ink is elsewhere in the selection.");
            view.SelectAll();
            Assert.Equal(sample.Text, view.SelectedOriginalText);
        }
    });

    [Theory]
    [InlineData("select")]
    [InlineData("end")]
    [InlineData("scroll")]
    [InlineData("command")]
    [InlineData("pending")]
    [InlineData("reload")]
    public void LongRichPinsReachTheRealEndAndKeepTheSelectedWords(string action) => StaTestHost.Run(() =>
    {
        string[] lines = Enumerable.Range(1, 450).Select(i => $"{i:0000} 회의 기록입니다. 다음 작업과 담당자를 확인하고 진행 상황을 기록합니다.").ToArray();
        string text = string.Join("\r\n", lines);
        var source = new PinRichDocument(lines.Select(line => new PinRichBlock(PinRichBlockKind.Paragraph,
            [new PinRichRun(line) { Style = PinRichTextStyle.Bold }])).ToArray());
        PinContent content = PinContent.FromRichText(ClipboardRichTextRenderer.Render(source, 1), text, source);
        var view = new PinTextSelectionView(content);
        var box = view.MarkdownBox!;
        FlowDocument document = box.Document;
        var first = Assert.IsType<Paragraph>(document.Blocks.FirstBlock);
        if (document.Blocks.Count < lines.Length)
        {
            box.Selection.Select(document.ContentStart, document.ContentEnd);
            Assert.Contains(lines[0], view.SelectedOriginalText);
            Assert.DoesNotContain(lines[^1], view.SelectedOriginalText);
            box.Selection.Select(first.ContentStart, first.ContentStart);
        }

        var window = new Window
        {
            Content = view, Width = content.LayoutWidthDip, Height = 440, Left = -32000, Top = -32000,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowActivated = false, ShowInTaskbar = false,
        };
        try
        {
            if (action == "select") view.SelectAll();
            window.Show();
            Drain();
            if (action == "scroll")
            {
                box.Selection.Select(first.ContentStart, first.ContentEnd);
                int before = document.Blocks.Count;
                box.ScrollToVerticalOffset(box.ExtentHeight - (1.5 * box.ViewportHeight));
                Drain();
                Assert.True(document.Blocks.Count > before || before == lines.Length);
                Assert.Equal(lines[0], view.SelectedOriginalText);
                view.SetZoom(1.25);
                Drain();
                box.ScrollToEnd();
                Drain();
                Assert.True(box.VerticalOffset + box.ViewportHeight >= box.ExtentHeight - 1);
            }
            if (action is "pending" or "reload")
            {
                box.ScrollToVerticalOffset(box.ExtentHeight - (1.5 * box.ViewportHeight));
                box.UpdateLayout();
                if (action == "reload")
                {
                    int atUnload = document.Blocks.Count;
                    window.Content = null;
                    Drain();
                    Assert.Equal(atUnload, document.Blocks.Count);
                    window.Content = view;
                }
                view.SelectAll();
                Drain();
                Assert.Equal(text, view.SelectedOriginalText);
            }
            if (action == "end") EditingCommands.MoveToDocumentEnd.Execute(null, box);
            if (action == "command") ApplicationCommands.SelectAll.Execute(null, box);
            Assert.Same(first, document.Blocks.FirstBlock);
            Assert.Equal(lines.Length, document.Blocks.Count);
            if (action == "select" || action == "command") Assert.Equal(text, view.SelectedOriginalText);
            var last = Assert.IsType<Paragraph>(document.Blocks.LastBlock);
            Assert.Equal(FontWeights.Bold, last.Inlines.FirstInline!.FontWeight);
            box.Selection.Select(last.ContentStart, last.ContentEnd);
            Assert.Equal(lines[^1], view.SelectedOriginalText);
            view.SelectAll();
            Assert.Equal(text, view.SelectedOriginalText);
            FlowDocument reference = ClipboardRichTextRenderer.CreateDocument(source);
            PinDocumentLayout.Fit(reference, content.LayoutWidthDip);
            Assert.Equal(new TextRange(reference.ContentStart, reference.ContentEnd).Text,
                new TextRange(document.ContentStart, document.ContentEnd).Text);
        }
        finally { window.Close(); }

        void Drain() => view.Dispatcher.Invoke(static () => { }, DispatcherPriority.ContextIdle);
    });

    [Fact]
    public void SelectedWordsStayReadable() => StaTestHost.Run(() =>
    {
        PinHtmlSample sample = PinHtmlSamples.NewsArticle;
        PinRichDocument document = PinHtmlReader.Read(sample.Html, sample.Text, PinHtmlSamples.IsInstalled)!;
        PinContent content = PinContent.FromRichText(ClipboardRichTextRenderer.Render(document, 1), sample.Text, document);
        var view = new PinTextSelectionView(content);
        var window = new Window
        {
            Content = view, Width = content.LayoutWidthDip, Height = content.LayoutHeightDip, Left = -32000, Top = -32000,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowActivated = false, ShowInTaskbar = false,
        };
        ModernWindowChrome.SetEnabled(window, false);
        FluidMotion.SetWindowEntrance(window, false);
        try
        {
            window.Show();
            Assert.Same(view.MarkdownBox, Keyboard.Focus(view.MarkdownBox));
            view.SelectAll();
            // The document draws its selection once its own background work is done.
            view.Dispatcher.Invoke(static () => { }, DispatcherPriority.ContextIdle);
            var drawn = new RenderTargetBitmap((int)content.LayoutWidthDip, (int)content.LayoutHeightDip, 96, 96, PixelFormats.Pbgra32);
            drawn.Render(view);
            // The beginning of the title: the selection and the darkest of its letters.
            var pixels = new byte[60 * 30 * 4];
            drawn.CopyPixels(new Int32Rect(24, 24, 60, 30), pixels, 60 * 4, 0);
            Color[] colors = Enumerable.Range(0, 60 * 30).Select(index => Color.FromRgb(pixels[(index * 4) + 2], pixels[(index * 4) + 1], pixels[index * 4])).ToArray();
            Color fill = colors.GroupBy(static color => color).MaxBy(static same => same.Count())!.Key;
            Assert.NotEqual(Colors.White, fill);
            Assert.True(colors.Max(color => Contrast(color, fill)) > 4.5, $"The letters of the selection do not stand out from {fill}.");
        }
        finally { window.Close(); }

        static double Contrast(Color first, Color second)
        {
            double one = Luminance(first), other = Luminance(second);
            return (Math.Max(one, other) + 0.05) / (Math.Min(one, other) + 0.05);
        }

        static double Luminance(Color color)
        {
            static double Channel(byte value) => value / 255d <= 0.03928 ? value / 255d / 12.92 : Math.Pow(((value / 255d) + 0.055) / 1.055, 2.4);
            return (0.2126 * Channel(color.R)) + (0.7152 * Channel(color.G)) + (0.0722 * Channel(color.B));
        }
    });

    [Theory]
    [InlineData("알림은 <code>stock-alert</code> 채널로 갑니다.")]
    [InlineData("확인했습니다 ✅ 😀 다음 주에 뵙겠습니다.")]
    [InlineData("漢字와 かな가 섞여 있는 줄입니다.")]
    [InlineData("물은 H<sub>2</sub>O이고 넓이는 m<sup>2</sup>로 적습니다.")]
    [InlineData("설정한 값은 <span style=\"font-size: 12px\">작은 글자로</span> 적었습니다.")]
    public void ALineOfSeveralFontsStandsWhereItsNeighboursExpectIt(string line) => StaTestHost.Run(() =>
    {
        List<(string Text, Point At)> glyphs = Glyphs(Read($"<p>첫 줄입니다.</p><p>{line}</p><p>마지막 줄입니다.</p>"));
        double first = glyphs.First(run => run.Text.StartsWith('첫')).At.Y, last = glyphs.First(run => run.Text.StartsWith('마')).At.Y;
        // What is raised or lowered stands beside the usual text of its line.
        double middle = glyphs.Where(run => run.At.Y > first + 12 && run.At.Y < last - 12)
            .GroupBy(run => Math.Round(run.At.Y, 1)).MaxBy(runs => runs.Sum(run => run.Text.Length))!.Key;
        Assert.InRange(middle, ((first + last) / 2) - 0.1, ((first + last) / 2) + 0.1);
        Assert.Equal(2 * 31, last - first, 1);
    });

    /// <summary>WPF's own alignments go by the other text of a line, and drew a line without any over the next one.</summary>
    [Theory]
    [InlineData("<sup>가나다</sup>", -4, 0)]
    [InlineData("<sup><u>가나다</u></sup>", -4, 0)]
    [InlineData("<sub>가나다</sub>", 0, 4)]
    public void ALineOfRaisedTextOnlyStaysInItsPlace(string line, double highest, double lowest) => StaTestHost.Run(() =>
    {
        const int Scale = 2;
        var gray = new FormatConvertedBitmap(ClipboardRichTextRenderer.Render(Read($"<p><b>가나다</b><br>{line}<br><b>가나다</b></p>"), Scale), PixelFormats.Gray8, null, 0);
        byte[] pixels = new byte[gray.PixelWidth * gray.PixelHeight];
        gray.CopyPixels(pixels, gray.PixelWidth, 0);
        var inked = new List<(int Top, int Bottom)>();
        for (int row = 0; row < gray.PixelHeight; row++)
        {
            if (!pixels.AsSpan(row * gray.PixelWidth, gray.PixelWidth).ContainsAnyInRange<byte>(0, 150)) continue;
            if (inked.Count > 0 && inked[^1].Bottom == row) inked[^1] = inked[^1] with { Bottom = row + 1 };
            else inked.Add((row, row + 1));
        }
        Assert.Equal(3, inked.Count);
        double[] middles = [.. inked.Select(static band => (band.Top + band.Bottom) / 2.0 / Scale)];
        Assert.InRange(middles[1] - ((middles[0] + middles[2]) / 2), highest, lowest);
    });

    [Fact]
    public void RaisedTextGoesByTheSizeOfTheTextBesideIt() => StaTestHost.Run(() =>
    {
        PinRichDocument document = Read("<p>넓이를 적은 문단입니다.</p><p style=\"font-size: 32px\">m<sup>2</sup></p><p style=\"font-size: 12px\"><sup>1)</sup> 각주입니다.</p>");
        double[][] sizes = [.. ClipboardRichTextRenderer.CreateDocument(document).Blocks.Skip(1)
            .Select(static block => ((Paragraph)block).Inlines.OfType<Run>().Where(static run => !string.IsNullOrWhiteSpace(run.Text)).Select(static run => run.FontSize).ToArray())];
        Assert.Equal([[32, 24], [9, 12]], sizes);
    });

    [Fact]
    public void ListItemsBeginInOnePlaceWhateverTheirMarker() => StaTestHost.Run(() =>
    {
        List<(string Text, Point At)> glyphs = Glyphs(new PinRichDocument([
            Item("숫자", PinRichMarker.Number), Item("점", PinRichMarker.Bullet), Item("완료", PinRichMarker.Checked), Item("남음", PinRichMarker.Unchecked),
            Item("이름", PinRichMarker.Label, label: "가."), Item("고리", PinRichMarker.Bullet, indent: 2), Item("둘째", PinRichMarker.Number, indent: 2),
            Item("네모", PinRichMarker.Bullet, indent: 3), Item("셋째", PinRichMarker.Number, indent: 3)]));
        double Start(string text) => glyphs.First(run => run.Text.StartsWith(text[0])).At.X;
        foreach ((string item, string number) in new[] { ("점", "숫자"), ("완료", "숫자"), ("남음", "숫자"), ("이름", "숫자"), ("고리", "둘째"), ("네모", "셋째") })
            Assert.True(Math.Abs(Start(item) - Start(number)) < 0.6, $"{item} begins at {Start(item):0.00}, the numbered item at {Start(number):0.00}.");
        Assert.Equal(Start("숫자") - PinDocumentLayout.SidePadding, Start("둘째") - Start("숫자"), 1);
    });

    [Theory]
    [InlineData("<ol start=\"0\">", "0.", "1.", "2.")]
    [InlineData("<ol type=\"a\" start=\"0\">", "0.", "a.", "b.")]
    [InlineData("<ol start=\"3\">", "3.", "4.", "5.")]
    public void AListShowsTheNumbersOfItsSource(string list, params string[] numbers) => StaTestHost.Run(() =>
    {
        List<(string Text, Point At)> glyphs = Glyphs(Read(list + "<li>가</li><li>나</li><li>다</li></ol>"));
        // The number, the space after it and the item.
        (string Text, Point At)[][] lines = [.. glyphs.GroupBy(static run => Math.Round(run.At.Y)).OrderBy(static line => line.Key).Select(static line => line.OrderBy(static run => run.At.X).ToArray())];
        Assert.Equal(numbers.Zip(["가", "나", "다"], static (number, item) => number + " " + item), lines.Select(static line => line[0].Text + " " + line[2].Text));
        // The numbers end in one place, and the items begin in one.
        foreach (int part in new[] { 1, 2 })
            Assert.All(lines, line => Assert.True(Math.Abs(line[part].At.X - lines[1][part].At.X) < 0.6, $"Part {part} of {line[0].Text} is at {line[part].At.X:0.00}, of {lines[1][0].Text} at {lines[1][part].At.X:0.00}."));
    });

    [Theory]
    [InlineData(PinRichMarker.Bullet, null)]
    [InlineData(PinRichMarker.Checked, null)]
    [InlineData(PinRichMarker.Label, "제12조의3.")]
    public void TheLinesOfAnItemBeginBelowEachOther(PinRichMarker marker, string? label) => StaTestHost.Run(() =>
    {
        const string text = "고객이 결제를 마치면 주문 상태는 결제 확인으로 바뀌고 재고가 부족하면 담당자에게 알림이 갑니다. 알림을 받은 담당자는 두 시간 안에 답해야 합니다.";
        List<(string Text, Point At)> glyphs = Glyphs(new PinRichDocument([Item(text, marker, indent: 2, label: label)]));
        (string Text, Point At)[] lines = glyphs.Where(run => run.Text.Length > 8).GroupBy(run => Math.Round(run.At.Y)).Select(static runs => runs.First()).ToArray();
        Assert.True(lines.Length >= 2);
        Assert.All(lines, line => Assert.True(Math.Abs(line.At.X - lines[0].At.X) < 0.6, $"{line.Text} begins at {line.At.X:0.00}, the first line at {lines[0].At.X:0.00}."));
    });

    [Fact]
    public void ADarkPageStaysDarkInThePictureAndInTheSelection() => StaTestHost.Run(() =>
    {
        PinHtmlSample sample = PinHtmlSamples.GitHubDark;
        PinRichDocument document = PinHtmlReader.Read(sample.Html, sample.Text, PinHtmlSamples.IsInstalled)!;
        var paper = (Color)ColorConverter.ConvertFromString(document.Background);
        BitmapSource picture = ClipboardRichTextRenderer.Render(document, 1.25);
        foreach ((int x, int y) in new[] { (0, 0), (picture.PixelWidth - 1, 0), (0, picture.PixelHeight - 1), (picture.PixelWidth - 1, picture.PixelHeight - 1) })
        {
            var pixel = new byte[4];
            picture.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
            Assert.Equal(paper, Color.FromRgb(pixel[2], pixel[1], pixel[0]));
            Assert.Equal(255, pixel[3]);
        }
        var view = new PinTextSelectionView(PinContent.FromRichText(picture, sample.Text, document));
        Assert.Equal(paper, Assert.IsType<SolidColorBrush>(view.Background).Color);
    });

    [Fact]
    public void ATableKeepsItsHeadingsMergedCellsAndColours() => StaTestHost.Run(() =>
    {
        FlowDocument document = ClipboardRichTextRenderer.CreateDocument(Read("<p>분기별 결과</p><table>"
            + "<tr><th>구분</th><th>수량</th><th>비고</th></tr>"
            + "<tr><td rowspan=\"2\">상반기</td><td>1,200</td><td style=\"text-align: center; background-color: #FFF2CC\">봄</td></tr>"
            + "<tr><td>950</td><td>여름</td></tr>"
            + "<tr><td colspan=\"3\">단위: 개</td></tr></table>"));
        TableRow[] rows = document.Blocks.OfType<Table>().Single().RowGroups[0].Rows.ToArray();
        Assert.Equal([3, 3, 2, 1], rows.Select(static row => row.Cells.Count));
        Assert.All(rows[0].Cells, static cell => Assert.Equal(FontWeights.SemiBold, cell.FontWeight));
        Assert.All(rows[0].Cells, static cell => Assert.NotEqual(Colors.Transparent, ((SolidColorBrush)cell.Background).Color));
        // A column of numbers ends at the right with its heading; the source's own alignment wins.
        Assert.Equal([TextAlignment.Left, TextAlignment.Right, TextAlignment.Left], rows[0].Cells.Select(Alignment));
        Assert.Equal([TextAlignment.Left, TextAlignment.Right, TextAlignment.Center], rows[1].Cells.Select(Alignment));
        Assert.Equal([TextAlignment.Right, TextAlignment.Left], rows[2].Cells.Select(Alignment));
        Assert.Equal(2, rows[1].Cells[0].RowSpan);
        Assert.Equal(3, rows[3].Cells[0].ColumnSpan);
        Assert.Equal(Color.FromRgb(0xFF, 0xF2, 0xCC), ((SolidColorBrush)rows[1].Cells[2].Background).Color);

        static TextAlignment Alignment(TableCell cell) => ((Paragraph)cell.Blocks.FirstBlock).TextAlignment;
    });

    [Fact]
    public void AShortLineOnAColourOfItsOwnIsTheTitleOfTheCodeBelowIt() => StaTestHost.Run(() =>
    {
        const string code = "<pre style=\"background-color: #202127\"><code>const a = 1;</code></pre>";
        Assert.Equal(0, Gap("<div style=\"background-color: #161618\">js</div>" + code));
        Assert.True(Gap("<div style=\"background-color: #161618\">" + string.Concat(Enumerable.Repeat("설정을 바꾸기 전에 지금 값을 적어 둡니다. ", 3)) + "</div>" + code) > 10);
        Assert.True(Gap("<div>js</div>" + code) > 0);

        static double Gap(string html)
        {
            Block[] blocks = [.. ClipboardRichTextRenderer.CreateDocument(Read("<p>예:</p>" + html)).Blocks];
            Assert.Equal(3, blocks.Length);
            return blocks[1].Margin.Bottom + blocks[2].Margin.Top;
        }
    });

    [Fact]
    public void ALongTextIsShortenedInItsPictureOnly() => StaTestHost.Run(() =>
    {
        string line = string.Concat(Enumerable.Repeat("the quick brown fox jumps over ", 5))[..128];
        PinRichDocument Of(int paragraphs) => new(Enumerable.Range(0, paragraphs).Select(index =>
            new PinRichBlock(PinRichBlockKind.Paragraph, [new PinRichRun(index == 128 ? "the last paragraph" : line) { Style = PinRichTextStyle.Bold }])).ToArray());
        BitmapSource whole = ClipboardRichTextRenderer.Render(Of(128), 1), shortened = ClipboardRichTextRenderer.Render(Of(129), 1);
        // The note below the text says that the copy goes on.
        Assert.Equal(whole.PixelHeight + 32, shortened.PixelHeight);
        FlowDocument selectable = ClipboardRichTextRenderer.CreateDocument(Of(129));
        Assert.Contains("the last paragraph", new TextRange(selectable.ContentStart, selectable.ContentEnd).Text, StringComparison.Ordinal);
    });

    [Fact]
    public void AHeadingStandsNearerToWhatItNamesThanToWhatCameBefore() => StaTestHost.Run(() =>
    {
        const string html = "<h2>첫 제목</h2><p>가나다 글입니다.</p><h2>둘째 제목</h2><p>라마바 글입니다.</p><h3>셋째 제목</h3><p>사아자 글입니다.</p>";
        const string markdown = "## 첫 제목\n\n가나다 글입니다.\n\n## 둘째 제목\n\n라마바 글입니다.\n\n### 셋째 제목\n\n사아자 글입니다.";
        foreach (FlowDocument document in new[] { ClipboardRichTextRenderer.CreateDocument(Read(html)), ClipboardMarkdownRenderer.CreateDocument(markdown) })
        {
            Paragraph[] blocks = document.Blocks.Cast<Paragraph>().ToArray();
            Assert.Equal(6, blocks.Length);
            // The pin's own margin is above the first heading.
            Assert.Equal(0, blocks[0].Margin.Top);
            foreach (int heading in new[] { 2, 4 })
                Assert.True(Gap(blocks[heading - 1], blocks[heading]) > 1.9 * Gap(blocks[heading], blocks[heading + 1]),
                    $"{Gap(blocks[heading - 1], blocks[heading]):0.0} above heading {heading}, {Gap(blocks[heading], blocks[heading + 1]):0.0} below.");
        }
    });

    [Fact]
    public void AListStandsApartFromWhatFollowsItAndNotFromTheListsInIt() => StaTestHost.Run(() =>
    {
        const string html = "<ul><li>하나<ul><li>안쪽 하나</li><li>안쪽 둘</li></ul></li><li>둘</li></ul><p>이어지는 글입니다.</p>";
        foreach (FlowDocument document in new[] { ClipboardRichTextRenderer.CreateDocument(Read(html)),
            ClipboardMarkdownRenderer.CreateDocument("- 하나\n  - 안쪽 하나\n  - 안쪽 둘\n- 둘\n\n이어지는 글입니다.") })
        {
            List list = Assert.IsType<List>(document.Blocks.FirstBlock);
            List inner = Assert.Single(list.ListItems.FirstListItem.Blocks.OfType<List>());
            Assert.Equal(0, inner.Margin.Bottom);
            Assert.True(list.Margin.Bottom > ((Paragraph)document.Blocks.LastBlock).Margin.Bottom);
        }
    });

    [Theory]
    [InlineData("14px", 14)]
    [InlineData("18px", 18)]
    [InlineData("40px", 22)]
    [InlineData("8px", 11)]
    public void TheTextHasTheSizeItWasCopiedIn(string size, double expected) => StaTestHost.Run(() =>
    {
        PinRichDocument document = Read($"<div style=\"font-size: {size}\"><p>회의에서 정한 내용을 정리했습니다.</p><p>일정은 <b>다음 주</b>에 다시 확인합니다.</p></div>");
        Assert.Equal(expected, ClipboardRichTextRenderer.CreateDocument(document).FontSize);
        double[] lines = Glyphs(document).Select(static run => Math.Round(run.At.Y, 1)).Distinct().Order().ToArray();
        Assert.Equal(2, lines.Length);
        // The rhythm of a Markdown pin in that size.
        Assert.Equal(Math.Round(expected * 1.52) + Math.Round(7 * expected / 15), lines[1] - lines[0], 1);
    });

    /// <summary>The space between two paragraphs. The larger of their margins is what a document leaves.</summary>
    private static double Gap(Paragraph above, Paragraph below) => Math.Max(above.Margin.Bottom, below.Margin.Top);

    private static PinRichBlock Item(string text, PinRichMarker marker, int indent = 1, string? label = null) =>
        new(PinRichBlockKind.Paragraph, [new PinRichRun(text)]) { Marker = marker, Indent = indent, Number = marker == PinRichMarker.Number ? 1 : 0, Label = label };

    private static PinRichDocument Read(string html) => PinHtmlReader.Read(PinHtmlSamples.Clipboard(html),
        WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]*>", "\n")), PinHtmlSamples.IsInstalled) ?? throw new InvalidOperationException("The HTML was not read.");

    /// <summary>The text the pin's page draws, with the point on the baseline each run begins at.</summary>
    private static List<(string Text, Point At)> Glyphs(PinRichDocument source)
    {
        FlowDocument document = ClipboardRichTextRenderer.CreateDocument(source);
        double width = PinDocumentLayout.PageWidth(document);
        PinDocumentLayout.Fit(document, width);
        DocumentPaginator paginator = ((IDocumentPaginatorSource)document).DocumentPaginator;
        paginator.PageSize = new Size(width, 8_192);
        using DocumentPage page = paginator.GetPage(0);
        var found = new List<(string, Point)>();
        Walk(page.Visual);
        return found;

        void Walk(Visual visual)
        {
            if (VisualTreeHelper.GetDrawing(visual) is { } drawing)
                foreach (GlyphRun run in Runs(drawing))
                    found.Add((new string(run.Characters.ToArray()), visual.TransformToAncestor(page.Visual).Transform(run.BaselineOrigin)));
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(visual); index++)
                if (VisualTreeHelper.GetChild(visual, index) is Visual child) Walk(child);
        }
    }

    private static IEnumerable<GlyphRun> Runs(Drawing drawing) => drawing switch
    {
        DrawingGroup group => group.Children.SelectMany(Runs),
        GlyphRunDrawing glyphs => [glyphs.GlyphRun],
        _ => [],
    };
}
