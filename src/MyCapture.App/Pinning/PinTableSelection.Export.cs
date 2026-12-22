using System.Text;
using System.Text.Json;
using MyCapture.Ocr;

namespace MyCapture.App.Pinning;

internal enum PinTableFormat { Markdown, Csv, Json }

internal sealed partial class PinTableSelection
{
    // Snapshot the selection on the window thread. The ordinary single-cell copy deliberately
    // omits TSV quoting. For conversion keep its embedded tabs, quotes and line breaks together.
    internal bool IncludesHeader => _selection is null or { FirstRow: 0 };

    internal string ExportSource()
    {
        if (_selection is not { } range) return _original;
        if (range.FirstRow != range.LastRow || range.FirstColumn != range.LastColumn)
            return SelectedText!;
        var cell = new StringBuilder();
        AppendTsvCell(cell, GetCellValue(range.FirstRow, range.FirstColumn));
        return cell.ToString();
    }

    // The preview is deliberately bounded. Re-read the complete payload for explicit exports.
    // Decline pathological sparse rectangles or repeated JSON keys before allocating their expansion.
    internal static string? Export(string source, PinTableFormat format, bool includesHeader = true)
    {
        const int maxCells = 262_144;
        const int maxCharacters = 4_194_304;
        if (source.Length > maxCharacters) return null;
        var rows = new List<OcrTableRow>();
        int index = 0, width = 0;
        do
        {
            var cells = new List<OcrTableCell>();
            while (true)
            {
                if ((long)(cells.Count + 1) * (rows.Count + 1) > maxCells) return null;
                CellRange range = ReadCellRange(source, ref index);
                cells.Add(new OcrTableCell(ReadCell(source, range, int.MaxValue, out _), default, default));
                if (index == source.Length) break;
                char separator = source[index++];
                if (separator == '\t') continue;
                if (separator == '\r' && index < source.Length && source[index] == '\n') index++;
                break;
            }
            width = Math.Max(width, cells.Count);
            if ((long)width * (rows.Count + 1) > maxCells) return null;
            rows.Add(new OcrTableRow(cells));
        } while (index < source.Length);

        bool hasHeader = rows.Count > 1 && includesHeader;
        var columns = Enumerable.Repeat(new OcrTableColumn(false), width).ToArray();
        if (format == PinTableFormat.Csv)
            return OcrTableExport.PinCsv(new OcrTable(rows, columns, hasHeader));

        // Markdown keys off the width of the first row. Keep cells past a short header.
        if (format == PinTableFormat.Markdown)
        {
            if (hasHeader && rows[0].Cells.Count < width)
                rows[0] = new OcrTableRow([.. rows[0].Cells, .. Enumerable.Repeat(
                    new OcrTableCell("", default, default), width - rows[0].Cells.Count)]);
            return OcrTableExport.Markdown(new OcrTable(rows, columns, hasHeader));
        }

        string[] names = new string[width];
        for (int i = 0; i < width; i++)
            names[i] = hasHeader && i < rows[0].Cells.Count ? rows[0].Cells[i].Text : "";
        // Reserve user-supplied keys first, including names such as A_2 and Column3.
        var reserved = names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var suffixes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long keyCharacters = 0;
        for (int i = 0; i < width; i++)
        {
            bool blank = string.IsNullOrWhiteSpace(names[i]);
            string stem = blank ? $"Column{i + 1}" : names[i];
            string name = stem;
            if (blank && reserved.Contains(name) || !used.Add(name))
            {
                int suffix = suffixes.GetValueOrDefault(stem, 1);
                do name = $"{stem}_{++suffix}"; while (reserved.Contains(name) || !used.Add(name));
                suffixes[stem] = suffix;
            }
            keyCharacters += name.Length;
            names[i] = name;
        }
        if (keyCharacters * (rows.Count - 1) > maxCharacters) return null;
        using var output = new System.IO.MemoryStream();
        using (var json = new Utf8JsonWriter(output))
        {
            json.WriteStartArray();
            foreach (OcrTableRow row in rows.Skip(hasHeader ? 1 : 0))
            {
                json.WriteStartObject();
                for (int i = 0; i < width; i++)
                    json.WriteString(names[i], i < row.Cells.Count ? row.Cells[i].Text : "");
                json.WriteEndObject();
            }
            json.WriteEndArray();
        }
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
    }
}
