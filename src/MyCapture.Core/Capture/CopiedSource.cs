namespace MyCapture.Core.Capture;

/// <summary>
/// What copied content itself says about where it came from. A pasted pin names a page or a file only on this evidence:
/// by the time a copy is pinned, the window it came from may show another tab, sheet or document, and a wrong source is
/// worse than none.
/// </summary>
public static class CopiedSource
{
    /// <summary>A text with fewer characters than this, white space aside, can stand in many files and identifies none.</summary>
    public const int MinIdentifyingCharacters = 24;

    private const string SourceUrlField = "SourceURL:";
    private const string FileScheme = "file:";

    /// <summary>
    /// The address in the header of copied HTML (the CF_HTML <c>SourceURL</c> field) as its producer wrote it; empty
    /// without one. A browser names the page there, Office a saved document. The header ends at the first tag: the same
    /// word further on is part of what was copied.
    /// </summary>
    public static string ReadHtmlSourceUrl(string? html)
    {
        if (string.IsNullOrEmpty(html)) return string.Empty;
        int content = html.IndexOf('<');
        foreach (ReadOnlySpan<char> line in html.AsSpan(0, content < 0 ? html.Length : content).EnumerateLines())
        {
            ReadOnlySpan<char> field = line.Trim();
            if (field.StartsWith(SourceUrlField, StringComparison.OrdinalIgnoreCase))
                return field[SourceUrlField.Length..].Trim().ToString();
        }
        return string.Empty;
    }

    /// <summary>
    /// The local files a <c>file:</c> address can stand for; the caller keeps the one that exists. Office writes a path
    /// as it is, so <c>#</c> and <c>%</c> belong to the name, while a browser escapes them. A temporary file is not the
    /// document the user copied from.
    /// </summary>
    public static IReadOnlyList<string> LocalFiles(string? address)
    {
        string text = address?.Trim() ?? string.Empty;
        if (!text.StartsWith(FileScheme, StringComparison.OrdinalIgnoreCase)) return [];
        string path = text[FileScheme.Length..].Replace('/', '\\').TrimStart('\\');
        // A drive follows the slashes of a local file, a server those of a shared one.
        bool drive = path.Length > 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';
        string written = CaptureSourceText.NormalizeLocalPath(drive ? path : @"\\" + path);
        return new[] { written, SourcePageUrl.LocalFilePath(text) }
            .Where(file => file.Length > 0 && !file.Contains(@"\AppData\Local\Temp\", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>
    /// The workbook in the clipboard's <c>Link</c> format, which a spreadsheet writes with a copied range: its name, the
    /// sheet (<c>C:\specs\[report.xlsx]Sheet1</c>) and the range, each ended by a null. Empty for a workbook that was never
    /// saved or is kept online.
    /// </summary>
    public static string ReadLinkedWorkbook(string? link)
    {
        string[] parts = (link ?? string.Empty).Split('\0');
        if (parts.Length < 2) return string.Empty;
        // A folder may have brackets in its name; a workbook and a sheet may not.
        string sheet = parts[1];
        int open = sheet.LastIndexOf('['), close = sheet.LastIndexOf(']');
        return open < 0 || close < open ? string.Empty
            : CaptureSourceText.NormalizeLocalPath(sheet[..open] + sheet[(open + 1)..close]);
    }

    /// <summary>
    /// Whether a text file holds the copied text in one piece. The line endings of the two may differ, and a whole line
    /// is copied with its line break.
    /// </summary>
    public static bool IsInText(string document, string copied)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(copied);
        string piece = LineFeeds(copied).Trim('\n');
        return IsIdentifying(piece) && LineFeeds(document).Contains(piece, StringComparison.Ordinal);
    }

    /// <summary>Whether a copied text is long enough to tell the file it came from (<see cref="MinIdentifyingCharacters"/>).</summary>
    public static bool IsIdentifying(string copied)
    {
        ArgumentNullException.ThrowIfNull(copied);
        int count = 0;
        foreach (char character in copied)
            if (!char.IsWhiteSpace(character) && ++count >= MinIdentifyingCharacters) return true;
        return false;
    }

    internal static string LineFeeds(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
}

/// <summary>One cell of a copied range: its place in the range, from 0, and its shown text.</summary>
public readonly record struct CopiedCell(int Row, int Column, string Text);

/// <summary>The size of a copied cell range and the text of two of its cells: enough to recognise the range in its sheet.</summary>
public sealed record CopiedCells(int Rows, int Columns, CopiedCell First, CopiedCell Last)
{
    /// <summary>
    /// Reads the tab-separated text a spreadsheet copies. <see cref="First"/> and <see cref="Last"/> are the first and
    /// last cells with a text. Null when the rows differ in length, when no cell has a text, or when one short text is
    /// all there is, which many sheets can show.
    /// </summary>
    public static CopiedCells? Read(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        int rows = 0, columns = 0, column = 0, index = 0;
        (int Row, int Column, int Start, int End)? first = null, last = null;
        while (index < text.Length)
        {
            int start = index;
            bool quoted = text[index] == '"';
            if (quoted) index++;
            while (index < text.Length && (quoted || text[index] is not ('\t' or '\r' or '\n')))
            {
                if (quoted && text[index] == '"')
                {
                    if (index + 1 < text.Length && text[index + 1] == '"') index++;
                    else quoted = false;
                }
                index++;
            }
            if (!text.AsSpan(start, index - start).Trim("\" \r\n").IsEmpty)
            {
                last = (rows, column, start, index);
                first ??= last;
            }
            column++;
            if (index < text.Length && text[index] == '\t')
            {
                index++;
                if (index < text.Length) continue;
                column++; // The text ends on an empty cell.
            }
            else if (index < text.Length)
            {
                index += text[index] == '\r' && index + 1 < text.Length && text[index + 1] == '\n' ? 2 : 1;
            }
            if (rows > 0 && column != columns) return null;
            columns = column;
            column = 0;
            rows++;
        }
        if (first is not { } begin || last is not { } end) return null;
        var cells = new CopiedCells(rows, columns, Cell(begin), Cell(end));
        return cells.First != cells.Last || CopiedSource.IsIdentifying(cells.First.Text) ? cells : null;

        CopiedCell Cell((int Row, int Column, int Start, int End) at)
        {
            string raw = text[at.Start..at.End];
            if (raw.Length > 1 && raw[0] == '"' && raw[^1] == '"')
                raw = raw[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal);
            return new(at.Row, at.Column, Shown(raw));
        }
    }

    /// <summary>
    /// Whether a sheet's selection is this range: as many rows and columns, with the same text in the two cells.
    /// </summary>
    /// <param name="cellText">The shown text of a selected cell by its row and column, both from 0.</param>
    public bool Matches(int rows, int columns, Func<int, int, string?> cellText)
    {
        ArgumentNullException.ThrowIfNull(cellText);
        return rows == Rows && columns == Columns && Same(First) && Same(Last);

        bool Same(CopiedCell cell) =>
            string.Equals(Shown(cellText(cell.Row, cell.Column) ?? string.Empty), cell.Text, StringComparison.Ordinal);
    }

    private static string Shown(string text) => CopiedSource.LineFeeds(text).Trim();
}
