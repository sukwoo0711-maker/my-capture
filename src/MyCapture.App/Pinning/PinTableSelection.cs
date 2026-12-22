using System.Text;

namespace MyCapture.App.Pinning;

internal sealed partial class PinTableSelection
{
    internal const int MaxRows = 200;
    internal const int MaxColumns = 32;
    internal const int MaxCellPreviewCharacters = 1024;

    private readonly string _original;
    // Source spans retain complete cell values without duplicating the table for its preview.
    private readonly IReadOnlyList<CellRange[]> _cells;
    private CellSelection? _selection;
    private bool _wholeRows, _wholeColumns;
    private bool _selectAll;

    internal PinTableSelection(string original)
    {
        ArgumentNullException.ThrowIfNull(original);
        _original = original;
        var rows = new List<IReadOnlyList<string>>();
        var cells = new List<CellRange[]>();
        int index = 0;
        bool complete = false;
        bool truncated = false;

        while (!complete && rows.Count < MaxRows)
        {
            var row = new List<string>();
            var cellRow = new List<CellRange>();
            while (true)
            {
                CellRange cell = ReadCellRange(_original, ref index);
                if (row.Count < MaxColumns)
                {
                    row.Add(ReadCell(_original, cell, MaxCellPreviewCharacters, out bool cellTruncated));
                    cellRow.Add(cell);
                    truncated |= cellTruncated;
                }
                else
                {
                    truncated = true;
                }

                if (index == _original.Length)
                {
                    complete = true;
                    break;
                }

                char separator = _original[index++];
                if (separator == '\t')
                {
                    continue;
                }

                if (separator == '\r' && index < _original.Length && _original[index] == '\n')
                {
                    index++;
                }

                complete = index == _original.Length;
                break;
            }

            rows.Add(row.ToArray());
            cells.Add(cellRow.ToArray());
        }

        Rows = rows;
        _cells = cells;
        ColumnCount = rows.Max(static row => row.Count);
        IsTruncated = truncated || !complete;
    }

    internal IReadOnlyList<IReadOnlyList<string>> Rows { get; }
    internal int RowCount => Rows.Count;
    internal int ColumnCount { get; }
    internal bool IsTruncated { get; }

    internal string? SelectedText
    {
        get
        {
            if (_selectAll)
            {
                return _original;
            }

            if (_selection is not { } selection)
            {
                return null;
            }

            if (selection.FirstRow == selection.LastRow && selection.FirstColumn == selection.LastColumn)
            {
                return GetCellValue(selection.FirstRow, selection.FirstColumn);
            }

            if (IsTruncated && (_wholeRows || _wholeColumns))
            {
                return ReadWhole(selection);
            }

            var text = new StringBuilder();
            for (int row = selection.FirstRow; row <= selection.LastRow; row++)
            {
                if (row > selection.FirstRow)
                {
                    text.Append("\r\n");
                }

                for (int column = selection.FirstColumn; column <= selection.LastColumn; column++)
                {
                    if (column > selection.FirstColumn)
                    {
                        text.Append('\t');
                    }

                    AppendTsvCell(text, GetCellValue(row, column));
                }
            }

            return text.ToString();
        }
    }

    /// <param name="wholeRows">Takes the rows to their end, also past the columns shown.</param>
    /// <param name="wholeColumns">Takes the columns to their end, also past the rows shown; with both, everything.</param>
    internal void Select(int row, int column, int endRow, int endColumn, bool wholeRows = false, bool wholeColumns = false)
    {
        if (wholeRows && wholeColumns)
        {
            SelectAll();
            return;
        }

        row = Math.Clamp(row, 0, RowCount - 1);
        endRow = Math.Clamp(endRow, 0, RowCount - 1);
        column = Math.Clamp(column, 0, ColumnCount - 1);
        endColumn = Math.Clamp(endColumn, 0, ColumnCount - 1);
        _selection = new(
            wholeColumns ? 0 : Math.Min(row, endRow),
            wholeRows ? 0 : Math.Min(column, endColumn),
            wholeColumns ? RowCount - 1 : Math.Max(row, endRow),
            wholeRows ? ColumnCount - 1 : Math.Max(column, endColumn));
        (_wholeRows, _wholeColumns) = (wholeRows, wholeColumns);
        _selectAll = false;
    }

    internal void SelectAll()
    {
        _selectAll = true;
        _selection = null;
    }

    internal void ClearSelection()
    {
        _selectAll = false;
        _selection = null;
    }

    private static CellRange ReadCellRange(string source, ref int index)
    {
        int start = index;
        bool quoted = index < source.Length && source[index] == '"';
        bool inQuotes = quoted;
        if (quoted)
        {
            index++;
        }

        while (index < source.Length)
        {
            char current = source[index];
            if (inQuotes && current == '"')
            {
                if (index + 1 < source.Length && source[index + 1] == '"')
                {
                    index += 2;
                    continue;
                }

                inQuotes = false;
            }
            else if (!inQuotes && current is '\t' or '\r' or '\n')
            {
                break;
            }

            index++;
        }

        return new(start, index - start, quoted);
    }

    private static string ReadCell(string source, CellRange cell, int maxCharacters, out bool truncated)
    {
        int end = cell.Start + cell.Length;
        int index = cell.Start + (cell.Quoted ? 1 : 0);
        bool inQuotes = cell.Quoted;
        var value = new StringBuilder(Math.Min(cell.Length, Math.Min(maxCharacters, 4096)));
        truncated = false;

        while (index < end)
        {
            char current = source[index++];
            if (inQuotes && current == '"')
            {
                if (index < end && source[index] == '"')
                {
                    index++;
                }
                else
                {
                    inQuotes = false;
                    continue;
                }
            }

            if (value.Length == maxCharacters)
            {
                truncated = true;
                break;
            }

            value.Append(current);
        }

        if (truncated)
        {
            if (value.Length > 0 && char.IsHighSurrogate(value[^1]))
            {
                value.Length--;
            }

            value.Append('\u2026');
        }

        return value.ToString();
    }

    /// <summary>
    /// The name of what a copy takes: the cell's text, or the first text of one whole row or column. Null for everything
    /// and for an ordinary range.
    /// </summary>
    internal (CopiedKind Kind, int Count, string Name)? Copied
    {
        get
        {
            if (_selectAll || _selection is not { } selection) return null;
            int rows = selection.LastRow - selection.FirstRow + 1, columns = selection.LastColumn - selection.FirstColumn + 1;
            if (_wholeRows) return (CopiedKind.Rows, rows, rows == 1 ? NameOf(selection) : string.Empty);
            if (_wholeColumns) return (CopiedKind.Columns, columns, columns == 1 ? NameOf(selection) : string.Empty);
            return rows == 1 && columns == 1 ? (CopiedKind.Cell, 1, NameOf(selection)) : null;
        }
    }

    private string NameOf(CellSelection selection)
    {
        for (int row = selection.FirstRow; row <= selection.LastRow; row++)
        {
            for (int column = selection.FirstColumn; column <= selection.LastColumn && column < Rows[row].Count; column++)
            {
                string[] words = Rows[row][column].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (words.Length > 0) return string.Join(' ', words);
            }
        }

        return string.Empty;
    }

    // Rows and columns taken to their end go past the cells kept for the preview, so the source is read again.
    private string ReadWhole(CellSelection selection)
    {
        int lastRow = _wholeColumns ? int.MaxValue : selection.LastRow;
        int lastColumn = _wholeRows ? int.MaxValue : selection.LastColumn;
        int index = _cells[selection.FirstRow][0].Start;
        var text = new StringBuilder();
        for (int row = selection.FirstRow; row <= lastRow; row++)
        {
            if (row > selection.FirstRow) text.Append("\r\n");
            int column = 0;
            char separator;
            do
            {
                CellRange cell = ReadCellRange(_original, ref index);
                separator = index < _original.Length ? _original[index++] : '\0';
                if (column >= selection.FirstColumn && column <= lastColumn)
                {
                    if (column > selection.FirstColumn) text.Append('\t');
                    AppendTsvCell(text, ReadCell(_original, cell, int.MaxValue, out _));
                }

                column++;
            }
            while (separator == '\t');

            // A short row keeps its missing cells, as in a range.
            text.Append('\t', Math.Max(0, selection.LastColumn - Math.Max(column - 1, selection.FirstColumn)));
            if (separator == '\r' && index < _original.Length && _original[index] == '\n') index++;
            if (index == _original.Length) break;
        }

        return text.ToString();
    }

    private string GetCellValue(int row, int column) =>
        column < _cells[row].Length
            ? ReadCell(_original, _cells[row][column], int.MaxValue, out _)
            : string.Empty;

    private static void AppendTsvCell(StringBuilder text, string value)
    {
        if (value.IndexOfAny(['\t', '\r', '\n', '"']) < 0)
        {
            text.Append(value);
            return;
        }

        text.Append('"');
        text.Append(value.Replace("\"", "\"\"", StringComparison.Ordinal));
        text.Append('"');
    }

    /// <summary>What a copy takes, for the notice that names it.</summary>
    internal enum CopiedKind { Cell, Rows, Columns }

    private readonly record struct CellRange(int Start, int Length, bool Quoted);
    private readonly record struct CellSelection(int FirstRow, int FirstColumn, int LastRow, int LastColumn);
}
