using MyCapture.App.Themes;
using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;
using System.Buffers;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Media.TextFormatting;

namespace MyCapture.App.Pinning;

/// <summary>
/// Creates a bounded, immutable preview bitmap for exact text captured from the clipboard.
/// </summary>
/// <remarks>
/// The caller continues to own the original string (and can therefore put that exact value
/// back on the clipboard). This renderer only builds a capped visual preview: plain text is
/// presented as a readable card in a reading or a fixed-width font (<see cref="PlainTextFont"/>),
/// while tab-delimited text is presented as a grid whose empty cells remain visible. Layout uses
/// fixed DIP typography, while the target DPI controls rasterisation independently of the current
/// monitor scale.
/// </remarks>
internal static class ClipboardTextRenderer
{
    private const int Dpi = 96;
    private const int MaxBitmapWidth = 1200;
    private const int MaxBitmapHeight = 900;

    private const int PlainMinimumWidth = 240;
    // One line and its padding.
    internal const int PlainMinimumHeight = 64;
    private const int PlainHorizontalPadding = 24;
    private const int PlainVerticalPadding = 20;
    private const double PlainFontSize = TypeScale.Content.PlainText;
    private const int PlainLineHeight = 24;
    private const int MaxPreviewPixels = 16_000_000;
    private const int ContinuationHeight = 32;
    private const int MaxPlainPreviewCharacters = 16_384;

    internal const int TableMargin = 16;
    internal const int TableRowHeight = 34;
    internal const double TableFontSize = TypeScale.Content.TableText;
    internal const int TableHorizontalPadding = 12;
    internal const int MinimumColumnWidth = 72;
    internal const int MaximumColumnWidth = 320;
    internal const int MaxTableRows = 24;
    internal const int MaxTableColumns = 12;
    private const int MaxCellPreviewCharacters = 160;
    private const int MaxTableInspectedCharacters = 65_536;

    private static readonly CultureInfo TextCulture = CultureInfo.GetCultureInfo("ko-KR");
    internal static readonly Typeface TextTypeface = new(
        new FontFamily("Segoe UI"),
        FontStyles.Normal,
        FontWeights.Normal,
        FontStretches.Normal);

    // The text formatter takes only a finite line width; a prose line never reaches this one.
    private const double UnboundedLineWidth = 100_000;

    internal static readonly SolidColorBrush CardBackground = FrozenBrush(0xFF, 0xFC, 0xFC, 0xFD);
    internal static readonly Brush TableBackground = FrozenBrush(0xFF, 0xFF, 0xFF, 0xFF);
    internal static readonly Brush AlternateRowBackground = FrozenBrush(0xFF, 0xF8, 0xFA, 0xFC);
    internal static readonly Brush TextForeground = FrozenBrush(0xFF, 0x1F, 0x29, 0x37);
    internal static readonly Pen GridLine = FrozenPen(0xFF, 0xD1, 0xD5, 0xDB);
    internal static readonly Pen GridBorder = FrozenPen(0xFF, 0x9C, 0xA3, 0xAF);

    /// <summary>Whether <paramref name="color"/> is the paper of a text or a translation picture.</summary>
    internal static bool IsCardBackground(Color color) => color == CardBackground.Color || color == Colors.White;

    /// <summary>The colour of the lines between a table picture's cells.</summary>
    internal static Brush TableGridLineBrush => GridLine.Brush;

    /// <summary>
    /// Renders <paramref name="sourceText"/> as a frozen bitmap. The input string is never
    /// retained; only a bounded visual projection is materialised.
    /// </summary>
    /// <remarks>
    /// Invoke this WPF rasterisation entry point from an STA thread. The frozen result can be
    /// consumed safely from any thread after this method returns.
    /// </remarks>
    internal static BitmapSource Render(string sourceText, bool isTabularContent) =>
        Render(sourceText, isTabularContent, 1);

    /// <param name="tableLook">The look of tabular content in its source, when the clipboard had one.</param>
    internal static BitmapSource Render(string sourceText, bool isTabularContent, double scale, PinTableLook? tableLook = null)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        ValidateScale(scale);
        return isTabularContent
            ? RenderTable(sourceText, scale, tableLook)
            : RenderPlainText(sourceText, scale);
    }

    internal static BitmapSource RenderTranslation(string sourceText, double scale = 1, double? pageWidth = null)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        ValidateScale(scale);
        return RenderPlainText(sourceText, scale, borderless: true, pageWidth);
    }

    /// <summary>
    /// The page width for a plain text that takes the place of another one in <paramref name="frame"/>; null for a text
    /// that keeps the lines it has.
    /// </summary>
    internal static double? PageWidthFor(string sourceText, Size frame)
    {
        ArgumentNullException.ThrowIfNull(sourceText);
        if (PlainTextFont.NeedsFixedWidth(sourceText)) return null;
        sourceText = HangulText.Compose(sourceText);
        // A text that long gets the page that shows the most of it.
        if (PlainTextLayout.ProseLines(sourceText, PlainTextLayout.MaxPictureLines + 1, frame.Width).Count > PlainTextLayout.MaxPictureLines) return null;
        return Math.Min(MaxBitmapWidth, PinDocumentLayout.WidthFor(frame, width =>
            Math.Max(PlainMinimumHeight, ProseHeight(PlainTextLayout.ProseLines(sourceText, pageWidth: width).Count))));
    }

    /// <param name="pageWidth">The width of the page prose is broken for, or null for a comfortable one.</param>
    private static BitmapSource RenderPlainText(string sourceText, double scale, bool borderless = false, double? pageWidth = null)
    {
        Brush background = borderless ? Brushes.White : CardBackground;
        string shown = HangulText.Compose(sourceText);
        return PlainTextFont.NeedsFixedWidth(sourceText)
            // A copy of whole lines ends with a line break, which begins no line of the picture.
            ? RenderFixedWidthText(shown.TrimEnd('\r', '\n'), background, scale)
            : RenderProse(shown, background, scale, pageWidth);
    }

    private static BitmapSource RenderFixedWidthText(string sourceText, Brush background, double scale)
    {
        FormattedText text = CreateFormattedText(
            CreatePlainPreview(sourceText).Replace("\t", "    ", StringComparison.Ordinal),
            PlainFontSize,
            MaxBitmapWidth - (PlainHorizontalPadding * 2),
            MaxBitmapHeight - (PlainVerticalPadding * 2));
        text.LineHeight = PlainLineHeight;
        text.SetFontFamily(PlainTextFont.FixedWidth);
        Keycaps.Show(text);
        return RenderCard(CreateVisual(), text.WidthIncludingTrailingWhitespace, text.Height + (PlainVerticalPadding * 2), background, scale,
            drawing => drawing.DrawText(text, new Point(PlainHorizontalPadding, PlainVerticalPadding)));
    }

    /// <summary>Draws the lines <see cref="PlainTextLayout"/> breaks the text into, which the selectable text shows too.</summary>
    private static BitmapSource RenderProse(string sourceText, Brush background, double scale, double? pageWidth)
    {
        List<PlainTextLayout.Line> lines = PlainTextLayout.ProseLines(sourceText, PlainTextLayout.MaxPictureLines + 1, pageWidth);
        int count = Math.Min(lines.Count, PlainTextLayout.MaxPictureLines);
        var drawn = new DrawingGroup();
        double width = 0;
        using (TextFormatter formatter = TextFormatter.Create(ThemeFonts.Formatting))
        using (DrawingContext drawing = drawn.Open())
        {
            var source = new SingleStyleText(sourceText, PlainTextLayout.Prose);
            for (int index = 0; index < count; index++)
            {
                (int start, int end, _) = lines[index];
                bool cut = index == count - 1 && lines.Count > count;
                if (start == end && !cut) continue;
                TextLine line = cut
                    ? LastLine(formatter, sourceText[start..end])
                    : source.Format(formatter, start, end, UnboundedLineWidth, TextWrapping.NoWrap, PlainTextLayout.LineHeightDip);
                using (line)
                {
                    line.Draw(drawing, new Point(PlainHorizontalPadding, PlainTextLayout.TopPaddingDip + (index * PlainTextLayout.LineHeightDip)), InvertAxes.None);
                    width = Math.Max(width, line.WidthIncludingTrailingWhitespace);
                }
            }
        }
        return RenderCard(new ThemeTextVisual(), width, ProseHeight(count), background, scale, drawing => drawing.DrawDrawing(drawn));
    }

    private static int ProseHeight(int lines) => PlainTextLayout.TopPaddingDip + (lines * PlainTextLayout.LineHeightDip) + PlainTextLayout.BottomPaddingDip;

    /// <summary>The last line of a picture whose text goes on, ending with an ellipsis.</summary>
    private static TextLine LastLine(TextFormatter formatter, string text)
    {
        text += "\u2026";
        TextLine line = new SingleStyleText(text, PlainTextLayout.Prose)
            .Format(formatter, 0, text.Length, PlainTextLayout.MaxLineWidth, TextWrapping.NoWrap, PlainTextLayout.LineHeightDip);
        if (!line.HasOverflowed) return line;
        using (line) return line.Collapse(new TextTrailingWordEllipsis(PlainTextLayout.MaxLineWidth, PlainTextLayout.Prose));
    }

    private static BitmapSource RenderCard(DrawingVisual visual, double textWidth, double cardHeight, Brush background, double scale,
        Action<DrawingContext> drawText)
    {
        int width = Math.Clamp((int)Math.Ceiling(textWidth + (PlainHorizontalPadding * 2)), PlainMinimumWidth, MaxBitmapWidth);
        int height = Math.Clamp((int)Math.Ceiling(cardHeight), PlainMinimumHeight, MaxBitmapHeight);
        scale = BoundedScale(width, height, scale);
        using (DrawingContext drawing = visual.RenderOpen())
        {
            // The card fills its whole rectangle, as the table, code, Markdown and translation
            // pictures do, so the pin's outline is its only edge and follows the window's corners.
            // A card with its own rounded border left transparent corners: the desktop showed
            // through them inside a square Windows 10 pin, a second arc appeared inside a Windows 11
            // pin's outline, and they turned black wherever a copied bitmap's alpha is dropped.
            Rect card = PixelBounds(width, height, scale);
            drawing.DrawRectangle(background, null, card);
            // Without a clip of its own, smooth text leaves the edges of its letters a level short of opaque, and
            // what lies under the pin shows through them.
            bool smooth = visual is ThemeTextVisual;
            if (smooth) drawing.PushClip(new RectangleGeometry(card));
            drawText(drawing);
            if (smooth) drawing.Pop();
        }
        return RenderFrozen(visual, width, height, scale);
    }

    internal static bool NeedsTableFooter(string sourceText, double heightDip)
    {
        TablePreview preview = ParseTablePreview(sourceText);
        int gridHeight = 2 * TableMargin + preview.Rows.Count * TableRowHeight;
        return preview.Continued && heightDip < gridHeight + ContinuationHeight / 2;
    }

    private static BitmapSource RenderTable(string sourceText, double scale, PinTableLook? look)
    {
        TablePreview preview = ParseTablePreview(sourceText);
        var style = new PinTableStyle(preview.Rows, preview.ColumnCount, look);
        int[] columnWidths = MeasureColumnWidths(preview.Rows, preview.ColumnCount, fitColumns: true, style);
        int tableWidth = columnWidths.Sum();
        int width = Math.Min(MaxBitmapWidth, tableWidth + (TableMargin * 2));
        int gridBottom = TableMargin + preview.Rows.Count * TableRowHeight;
        int height = gridBottom + TableMargin + (preview.Continued ? ContinuationHeight : 0);
        FormattedText? note = null;
        if (preview.Continued)
        {
            note = PinDocumentPicture.ContinuationNote(style.Note);
            width = Math.Max(width, (int)Math.Ceiling(note.Width) + 2 * TableMargin);
        }
        scale = BoundedScale(width, height, scale);

        var visual = new ThemeTextVisual();
        using (TextFormatter formatter = TextFormatter.Create(ThemeFonts.Formatting))
        using (DrawingContext drawing = visual.RenderOpen())
        {
            Rect card = PixelBounds(width, height, scale);
            drawing.DrawRectangle(style.Paper, null, card);
            drawing.PushClip(new RectangleGeometry(card));
            var tableBounds = new Rect(
                TableMargin + 0.5,
                TableMargin + 0.5,
                tableWidth - 1,
                (preview.Rows.Count * TableRowHeight) - 1);
            drawing.DrawRectangle(style.Background, null, tableBounds);

            for (int rowIndex = 0; rowIndex < preview.Rows.Count; rowIndex++)
            {
                double rowTop = TableMargin + (rowIndex * TableRowHeight);
                if (style.Stripe is { } stripe && (rowIndex & 1) == 1)
                {
                    drawing.DrawRectangle(
                        stripe,
                        null,
                        new Rect(TableMargin, rowTop, tableWidth, TableRowHeight));
                }

                DrawTableRow(drawing, formatter, preview.Rows[rowIndex], rowIndex, columnWidths, style, scale);
            }

            DrawGrid(drawing, columnWidths, preview.Rows.Count, tableWidth, style, scale);
            if (note is not null)
                drawing.DrawText(note, new Point(TableMargin, gridBottom + (ContinuationHeight - note.Height) / 2));
            drawing.Pop();
        }

        return RenderFrozen(visual, width, height, scale);
    }

    private static DrawingVisual CreateVisual()
    {
        var visual = new DrawingVisual();
        TextOptions.SetTextFormattingMode(visual, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(visual, TextRenderingMode.Grayscale);
        return visual;
    }

    private static void DrawTableRow(
        DrawingContext drawing,
        TextFormatter formatter,
        IReadOnlyList<string> row,
        int rowIndex,
        IReadOnlyList<int> columnWidths,
        PinTableStyle style,
        double scale)
    {
        double left = TableMargin;
        double rowTop = TableMargin + (rowIndex * TableRowHeight);
        for (int columnIndex = 0; columnIndex < columnWidths.Count; columnIndex++)
        {
            int columnWidth = columnWidths[columnIndex];
            PinTableStyle.Cell cell = style.At(rowIndex, columnIndex);
            if (cell.Background is { } background)
            {
                // From the pixel of one grid line to the pixel of the next one, without a blended edge beside them.
                var start = new Point(PixelStart(left, scale), PixelStart(rowTop, scale));
                drawing.DrawRectangle(background, null, new Rect(start, new Point(PixelStart(left + columnWidth, scale), PixelStart(rowTop + TableRowHeight, scale))));
            }
            string value = columnIndex < row.Count ? row[columnIndex] : string.Empty;
            if (value.Length > 0)
            {
                drawing.PushTransform(new TranslateTransform(left, rowTop));
                drawing.DrawDrawing(new PinTableCellText(formatter, value, columnWidth, cell.Alignment, cell.Weight, cell.Ink).Drawing);
                drawing.Pop();
            }

            left += columnWidth;
        }
    }

    private static double PixelStart(double position, double scale) => Math.Floor(position * scale) / scale;

    private static void DrawGrid(
        DrawingContext drawing,
        IReadOnlyList<int> columnWidths,
        int rowCount,
        int tableWidth,
        PinTableStyle style,
        double scale)
    {
        double top = SnapLine(TableMargin, scale);
        double bottom = SnapLine(TableMargin + (rowCount * TableRowHeight), scale) - (1 / scale);
        double left = SnapLine(TableMargin, scale);
        double right = SnapLine(TableMargin + tableWidth, scale) - (1 / scale);
        Pen gridLine = DevicePixelPen(style.Line, scale);

        double x = TableMargin;
        for (int columnIndex = 1; columnIndex < columnWidths.Count; columnIndex++)
        {
            x += columnWidths[columnIndex - 1];
            double snappedX = SnapLine(x, scale);
            drawing.DrawLine(gridLine, new Point(snappedX, top), new Point(snappedX, bottom));
        }

        for (int rowIndex = 1; rowIndex < rowCount; rowIndex++)
        {
            double y = SnapLine(TableMargin + (rowIndex * TableRowHeight), scale);
            drawing.DrawLine(gridLine, new Point(left, y), new Point(right, y));
        }

        drawing.DrawRectangle(
            null,
            DevicePixelPen(style.Border, scale),
            new Rect(left, top, right - left, bottom - top));
    }

    // Every character WPF's line formatting breaks at; CRLF becomes one space.
    internal static readonly SearchValues<char> LineBreaks = SearchValues.Create("\r\n\u000B\u000C\u0085\u2028\u2029");

    internal static string SingleLine(string value)
    {
        int first = value.AsSpan().IndexOfAny(LineBreaks);
        if (first < 0) return value;
        var line = new StringBuilder(value.Length);
        line.Append(value, 0, first);
        for (int index = first; index < value.Length; index++)
        {
            char current = value[index];
            if (!LineBreaks.Contains(current))
            {
                line.Append(current);
                continue;
            }
            if (current == '\r' && index + 1 < value.Length && value[index + 1] == '\n') index++;
            line.Append(' ');
        }
        return line.ToString();
    }

    internal static int[] MeasureColumnWidths(IReadOnlyList<IReadOnlyList<string>> rows, int columnCount,
        bool fitColumns, PinTableStyle? style = null)
    {
        var measured = new Dictionary<string, int>(StringComparer.Ordinal);
        var widths = Enumerable.Repeat(MinimumColumnWidth, columnCount).ToArray();
        using TextFormatter formatter = TextFormatter.Create(ThemeFonts.Formatting);
        for (int rowIndex = 0; rowIndex < Math.Min(rows.Count, MaxTableRows); rowIndex++)
        {
            IReadOnlyList<string> row = rows[rowIndex];
            int cellCount = Math.Min(row.Count, widths.Length);
            for (int columnIndex = 0; columnIndex < cellCount; columnIndex++)
            {
                if (row[columnIndex].Length == 0)
                {
                    continue;
                }

                string value = row[columnIndex];
                FontWeight weight = style?.At(rowIndex, columnIndex).Weight ?? FontWeights.Normal;
                bool regular = weight == FontWeights.Normal;
                if (!regular || !measured.TryGetValue(value, out int preferred))
                {
                    preferred = (int)Math.Ceiling(Math.Min(MaximumColumnWidth,
                        PinTableCellText.Measure(formatter, value, weight) + (TableHorizontalPadding * 2)));
                    if (regular) measured.Add(value, preferred);
                }
                widths[columnIndex] = Math.Max(widths[columnIndex], preferred);
            }
        }

        if (fitColumns) FitColumns(widths, MaxBitmapWidth - (TableMargin * 2));
        return widths;
    }

    private static void FitColumns(int[] widths, int availableWidth)
    {
        int total = widths.Sum();
        if (total <= availableWidth)
        {
            return;
        }

        int minimumTotal = MinimumColumnWidth * widths.Length;
        int availableFlexibleWidth = availableWidth - minimumTotal;
        int totalFlexibleWidth = total - minimumTotal;
        int assignedFlexibleWidth = 0;
        double cumulativeShare = 0;

        for (int index = 0; index < widths.Length; index++)
        {
            cumulativeShare += (widths[index] - MinimumColumnWidth)
                * availableFlexibleWidth
                / (double)totalFlexibleWidth;
            int nextAssigned = (int)Math.Round(
                cumulativeShare,
                MidpointRounding.ToEven);
            widths[index] = MinimumColumnWidth + (nextAssigned - assignedFlexibleWidth);
            assignedFlexibleWidth = nextAssigned;
        }
    }

    private static FormattedText CreateFormattedText(
        string value,
        double fontSize,
        double maxWidth,
        double maxHeight)
    {
        // FormattedText's ideal advances at 96 DPI keep wrapping and ellipsis decisions
        // fixed. DrawText records vector glyphs, which the target re-rasterises at its DPI;
        // no 96-DPI bitmap is scaled and no display-mode reflow is introduced.
        return new FormattedText(
            value,
            TextCulture,
            FlowDirection.LeftToRight,
            TextTypeface,
            fontSize,
            TextForeground,
            pixelsPerDip: 1)
        {
            MaxTextWidth = Math.Max(1, maxWidth),
            MaxTextHeight = Math.Max(1, maxHeight),
            Trimming = TextTrimming.CharacterEllipsis,
        };
    }

    private static string CreatePlainPreview(string sourceText)
    {
        if (sourceText.Length <= MaxPlainPreviewCharacters)
        {
            return sourceText;
        }

        int length = MaxPlainPreviewCharacters;
        if (char.IsHighSurrogate(sourceText[length - 1]))
        {
            length--;
        }

        return string.Concat(sourceText.AsSpan(0, length), "\u2026");
    }

    internal static TablePreview ParseTablePreview(string sourceText)
    {
        var rows = new List<IReadOnlyList<string>>(MaxTableRows);
        var row = new List<string>(MaxTableColumns);
        var cell = new StringBuilder(MaxCellPreviewCharacters);
        bool cellWasTruncated = false, continued = false;
        int logicalColumn = 0;
        int inspectedCharacters = 0;
        int index = 0;

        while (index < sourceText.Length
               && rows.Count < MaxTableRows
               && inspectedCharacters < MaxTableInspectedCharacters)
        {
            char current = sourceText[index];
            if (current == '\t')
            {
                FinishVisibleCell(row, cell, cellWasTruncated, logicalColumn);
                cell.Clear();
                cellWasTruncated = false;
                logicalColumn++;
                continued |= logicalColumn >= MaxTableColumns;
                index++;
                inspectedCharacters++;
                continue;
            }

            if (current is '\r' or '\n')
            {
                FinishVisibleCell(row, cell, cellWasTruncated, logicalColumn);
                rows.Add(row.ToArray());
                row = new List<string>(MaxTableColumns);
                cell.Clear();
                cellWasTruncated = false;
                logicalColumn = 0;

                int delimiterLength = current == '\r'
                    && index + 1 < sourceText.Length
                    && sourceText[index + 1] == '\n'
                        ? 2
                        : 1;
                index += delimiterLength;
                inspectedCharacters += delimiterLength;
                continue;
            }

            if (logicalColumn < MaxTableColumns)
            {
                if (cell.Length < MaxCellPreviewCharacters)
                {
                    cell.Append(current);
                }
                else
                {
                    cellWasTruncated = continued = true;
                }
            }

            index++;
            inspectedCharacters++;
        }

        // A line break that ends the text closes the last row, as a spreadsheet range copy ends
        // with CRLF; it does not start an empty one. PinTableSelection, which the selection view
        // shows, reads the text the same way, so the picture and the view have the same rows.
        bool endsWithLineBreak = index == sourceText.Length && index > 0 && sourceText[index - 1] is '\r' or '\n';
        if (rows.Count < MaxTableRows && !endsWithLineBreak)
        {
            if (index < sourceText.Length && logicalColumn < MaxTableColumns)
            {
                cellWasTruncated = true;
            }

            FinishVisibleCell(row, cell, cellWasTruncated, logicalColumn);
            rows.Add(row.ToArray());
        }

        if (rows.Count == 0)
        {
            rows.Add([string.Empty]);
        }

        int columnCount = Math.Clamp(rows.Max(static currentRow => currentRow.Count), 1, MaxTableColumns);
        return new TablePreview(rows, columnCount, continued || index < sourceText.Length);
    }

    private static void FinishVisibleCell(
        ICollection<string> row,
        StringBuilder cell,
        bool wasTruncated,
        int logicalColumn)
    {
        if (logicalColumn >= MaxTableColumns)
        {
            return;
        }

        int length = cell.Length;
        if (wasTruncated && length > 0 && char.IsHighSurrogate(cell[length - 1]))
        {
            length--;
        }

        string value = length == cell.Length
            ? cell.ToString()
            : cell.ToString(0, length);
        row.Add(wasTruncated ? string.Concat(value, "\u2026") : value);
    }

    /// <summary>
    /// The DIP rectangle that covers every device pixel <see cref="RenderFrozen"/> gives a picture of
    /// <paramref name="width"/> by <paramref name="height"/> DIPs. The pixel size rounds up, so a
    /// background drawn to the DIP size alone left the last column and row half transparent at
    /// fractional scales.
    /// </summary>
    internal static Rect PixelBounds(int width, int height, double scale) =>
        new(0, 0, Math.Ceiling(width * scale) / scale, Math.Ceiling(height * scale) / scale);

    internal static BitmapSource RenderFrozen(DrawingVisual visual, int width, int height, double scale)
    {
        // Integer pixel extents round outward. At fractional scales BitmapSource.Width can
        // differ from the canonical DIP width by less than one device pixel; PinContent
        // retains that canonical layout separately for window sizing.
        var target = new RenderTargetBitmap(
            checked((int)Math.Ceiling(width * scale)),
            checked((int)Math.Ceiling(height * scale)),
            Dpi * scale,
            Dpi * scale,
            PixelFormats.Pbgra32);
        target.Render(visual);
        target.Freeze();
        return target;
    }

    // Bound both rounded pixel dimensions, including the extra row/column at fractional DPI.
    internal static double BoundedScale(double width, double height, double scale)
    {
        if (Math.Ceiling(width * scale) * Math.Ceiling(height * scale) <= MaxPreviewPixels) return scale;
        scale = Math.Sqrt(MaxPreviewPixels / (width * height));
        while (Math.Ceiling(width * scale) * Math.Ceiling(height * scale) > MaxPreviewPixels)
            scale *= .9999;
        return scale;
    }

    internal static void ValidateScale(double scale)
    {
        if (!double.IsFinite(scale) || scale <= 0 || scale > 8)
        {
            throw new ArgumentOutOfRangeException(nameof(scale));
        }
    }

    internal static double SnapLine(double position, double scale) =>
        (Math.Floor(position * scale) + 0.5) / scale;

    internal static Pen DevicePixelPen(Pen source, double scale)
    {
        if (scale == 1) return source;
        var pen = new Pen(source.Brush, 1 / scale);
        pen.Freeze();
        return pen;
    }

    private static SolidColorBrush FrozenBrush(byte alpha, byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen(byte alpha, byte red, byte green, byte blue)
    {
        var pen = new Pen(FrozenBrush(alpha, red, green, blue), 1);
        pen.Freeze();
        return pen;
    }

    internal readonly record struct TablePreview(
        IReadOnlyList<IReadOnlyList<string>> Rows,
        int ColumnCount,
        bool Continued);
}
