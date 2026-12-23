using System.Windows;
using System.Windows.Media;
using MyCapture.App.Themes;
using MyCapture.Core.Pin;
using MyCapture.Core.Themes;

namespace MyCapture.App.Pinning;

/// <summary>
/// How a table pin shows its cells, shared by its picture and the selectable table. A column of numbers ends at
/// the right; the rest is the look the source gave the table, or a plain grid with striped rows.
/// </summary>
internal sealed class PinTableStyle
{
    internal readonly record struct Cell(TextAlignment Alignment, FontWeight Weight, Brush Ink, Brush? Background);

    private readonly Cell[] _columns;
    private readonly Dictionary<(int Row, int Column), Cell> _cells = [];

    /// <param name="rows">The table's rows; the first ones, which the picture shows, decide about its columns.</param>
    internal PinTableStyle(IReadOnlyList<IReadOnlyList<string>> rows, int columnCount, PinTableLook? look)
    {
        ArgumentNullException.ThrowIfNull(rows);
        Brush? headerFill = null;
        var looks = new Dictionary<(int Row, int Column), PinTableCellLook>();
        if (look is null) Stripe = ClipboardTextRenderer.AlternateRowBackground;
        else
        {
            foreach (PinTableCellLook cell in look.Cells) looks[(cell.Row, cell.Column)] = cell;
            var page = new PinDocumentStyle(ThemeFonts.Ui, ClipboardTextRenderer.TableFontSize,
                PinRichDocument.TryColor(look.Background) ?? ThemeColor.Rgb(255, 255, 255), PinRichDocument.TryColor(look.Foreground) ?? ThemeColor.Rgb(0, 0, 0));
            headerFill = page.Shade;
            if (look.Background is not null)
            {
                Paper = Background = page.Background;
                (Ink, Note) = (page.Foreground, page.Faint);
                Line = Border = FrozenPen(page.Line);
            }
        }

        bool headed = looks.Values.Any(static cell => cell.IsHeader);
        _columns = new Cell[columnCount];
        for (int column = 0; column < columnCount; column++)
        {
            var body = rows.Take(ClipboardTextRenderer.MaxTableRows)
                .Select((row, index) => (Value: column < row.Count ? row[column] : string.Empty, Look: looks.GetValueOrDefault((index, column))))
                .Where(static cell => cell.Look?.IsHeader != true).ToList();
            // The rows after the picture's go on with an alignment the source gave the whole column.
            TextAlignment alignment = body.Where(static cell => cell.Value.Length > 0).Select(static cell => cell.Look?.Alignment).Distinct().ToArray() is [{ } own]
                ? AlignmentOf(own)
                : NumberColumns.IsNumeric(body.Select(static cell => cell.Value), headingFirst: !headed) ? TextAlignment.Right : TextAlignment.Left;
            _columns[column] = new Cell(alignment, FontWeights.Normal, Ink, null);
        }
        var brushes = new Dictionary<string, Brush>();
        foreach (PinTableCellLook cell in looks.Values)
        {
            if (cell.Column >= columnCount) continue;
            _cells[(cell.Row, cell.Column)] = new Cell(
                cell.Alignment is { } own ? AlignmentOf(own) : _columns[cell.Column].Alignment,
                cell.IsHeader ? FontWeights.SemiBold : cell.IsBold ? FontWeights.Bold : FontWeights.Normal,
                BrushOf(cell.Color) ?? Ink,
                BrushOf(cell.Background) ?? (cell.IsHeader ? headerFill : null));
        }

        Brush? BrushOf(string? color)
        {
            if (color is null) return null;
            if (!brushes.TryGetValue(color, out Brush? brush))
                brushes[color] = brush = PinRichDocument.TryColor(color) is { } value ? PinDocumentStyle.Frozen(value) : Ink;
            return brush;
        }
    }

    /// <summary>Around the grid.</summary>
    internal Brush Paper { get; } = ClipboardTextRenderer.CardBackground;

    /// <summary>Behind the cells.</summary>
    internal Brush Background { get; } = ClipboardTextRenderer.TableBackground;

    /// <summary>Behind every other row of a plain grid. A table with a look of its own has its own stripes, or none.</summary>
    internal Brush? Stripe { get; }

    internal Brush Ink { get; } = ClipboardTextRenderer.TextForeground;

    /// <summary>The pin's own note below the grid.</summary>
    internal Brush Note { get; } = Brushes.DimGray;

    internal Pen Line { get; } = ClipboardTextRenderer.GridLine;

    internal Pen Border { get; } = ClipboardTextRenderer.GridBorder;

    internal Cell At(int row, int column) => _cells.TryGetValue((row, column), out Cell cell) ? cell : _columns[column];

    private static TextAlignment AlignmentOf(PinRichAlignment alignment) => alignment switch
    {
        PinRichAlignment.Center => TextAlignment.Center,
        PinRichAlignment.Right => TextAlignment.Right,
        _ => TextAlignment.Left,
    };

    private static Pen FrozenPen(Brush brush)
    {
        var pen = new Pen(brush, 1);
        pen.Freeze();
        return pen;
    }
}
