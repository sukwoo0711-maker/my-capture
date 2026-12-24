using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyCapture.Core.Pin;

/// <summary>What a source showed in one cell besides its text. A cell without one looks like the others.</summary>
public sealed record PinTableCellLook(int Row, int Column)
{
    public bool IsHeader { get; init; }

    public bool IsBold { get; init; }

    /// <summary>The source's own alignment, or null when it named none.</summary>
    public PinRichAlignment? Alignment { get; init; }

    /// <summary>"#RRGGBB", or null for the table's text colour.</summary>
    public string? Color { get; init; }

    public string? Background { get; init; }
}

/// <summary>
/// The look of a copied table, for the cells a table pin's picture shows. The pin draws its grid from the
/// tab-separated text of the same copy, which names no headings, colours or alignment.
/// </summary>
[JsonConverter(typeof(PinTableLookJsonConverter))]
public sealed record PinTableLook(IReadOnlyList<PinTableCellLook> Cells)
{
    public const int MaxRows = 24;
    public const int MaxColumns = 12;

    private IReadOnlyList<PinTableCellLook> _cells = PinRichDocument.Copy(Cells);

    public IReadOnlyList<PinTableCellLook> Cells
    {
        get => _cells;
        init => _cells = PinRichDocument.Copy(value);
    }

    /// <summary>The colour of a dark page and of its text, or null for the light card a table usually gets.</summary>
    public string? Background { get; init; }

    public string? Foreground { get; init; }

    public bool IsEmpty => Cells.Count == 0 && Background is null;

    public long EstimatedBytes => 64 + (Cells.Count * 96L);

    /// <summary>
    /// The look of a document that is one table, or null when a grid cannot show it: <paramref name="rows"/>, the first rows
    /// of the plain text, are not its rows, as with line breaks inside its cells, or it has merged cells.
    /// </summary>
    /// <param name="continued">The plain text has more rows, columns or characters than <paramref name="rows"/>.</param>
    public static PinTableLook? Of(PinRichDocument document, IReadOnlyList<IReadOnlyList<string>> rows, bool continued)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(rows);
        if (document.OnlyTable is not { } table || (continued ? table.Rows.Count < rows.Count : table.Rows.Count != rows.Count)) return null;
        var cells = new List<PinTableCellLook>();
        var filled = new HashSet<(int, int)>();
        foreach ((PinRichCell cell, int row, int column) in table.PlacedCells())
        {
            if (row >= rows.Count) break;
            if (column >= MaxColumns) continue;
            if (cell.RowSpan > 1 || cell.ColumnSpan > 1) return null;
            if (!IsSame(column < rows[row].Count ? rows[row][column] : string.Empty, cell)) return null;
            filled.Add((row, column));
            if (LookOf(cell, row, column) is { } look) cells.Add(look);
        }
        // Text where the table has no cell of its own belongs to a cell a merged one has moved.
        for (int row = 0; row < rows.Count; row++)
            for (int column = 0; column < Math.Min(rows[row].Count, MaxColumns); column++)
                if (!filled.Contains((row, column)) && !string.IsNullOrWhiteSpace(rows[row][column])) return null;
        return new(cells) { Background = document.IsDark ? document.Background : null, Foreground = document.IsDark ? document.Foreground : null };
    }

    private static PinTableCellLook? LookOf(PinRichCell cell, int row, int column)
    {
        PinRichRun[] shown = cell.Runs.Where(static run => !string.IsNullOrWhiteSpace(run.Text)).ToArray();
        var look = new PinTableCellLook(row, column)
        {
            IsHeader = cell.IsHeader,
            IsBold = shown.Length > 0 && shown.All(static run => (run.Style & PinRichTextStyle.Bold) != 0),
            Alignment = cell.Alignment,
            Color = shown.Length > 0 && shown.All(run => run.Color == shown[0].Color) ? shown[0].Color : null,
            Background = cell.Background,
        };
        return look == new PinTableCellLook(row, column) ? null : look;
    }

    /// <summary>A value the plain text's reader cut off ends with an ellipsis.</summary>
    private static bool IsSame(string value, PinRichCell cell)
    {
        string shown = string.Concat(cell.Runs.Select(static run => run.Text));
        int position = 0;
        foreach (char character in value)
        {
            if (PinRichText.IsIgnored(character)) continue;
            while (position < shown.Length && PinRichText.IsIgnored(shown[position])) position++;
            if (position == shown.Length) return false;
            if (shown[position] != character && PinRichText.Symbol(character) != shown[position]) return character == '\u2026' && value[^1] == character;
            position++;
        }
        return shown.AsSpan(position).IndexOfAnyExcept(' ', '\n', '\u00A0') < 0;
    }

    public bool IsValid()
    {
        if (Cells is null || Cells.Count > MaxRows * MaxColumns || !IsColor(Background) || !IsColor(Foreground)
            || (Background is null) != (Foreground is null)) return false;
        return Cells.All(static cell => cell is { Row: >= 0 and < MaxRows, Column: >= 0 and < MaxColumns }
            && (cell.Alignment is not { } alignment || Enum.IsDefined(alignment)) && IsColor(cell.Color) && IsColor(cell.Background));
    }

    private static bool IsColor(string? value) => value is null || PinRichDocument.TryColor(value) is not null;
}

/// <summary>Turns an unreadable or invalid look into none: its pin still opens with a plain grid.</summary>
internal sealed class PinTableLookJsonConverter : JsonConverter<PinTableLook>
{
    // The look names this converter, so its own properties go through a twin without it.
    private sealed record Saved(IReadOnlyList<PinTableCellLook>? Cells, string? Background, string? Foreground);

    public override PinTableLook? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using JsonDocument json = JsonDocument.ParseValue(ref reader);
        try
        {
            if (json.RootElement.Deserialize<Saved>(PinRichDocumentJsonConverter.Options) is not { Cells: { } cells } saved) return null;
            var look = new PinTableLook(cells) { Background = saved.Background, Foreground = saved.Foreground };
            return look.IsValid() ? look : null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, PinTableLook value, JsonSerializerOptions options) =>
        writer.WriteRawValue(JsonSerializer.SerializeToUtf8Bytes(new Saved(value.Cells, value.Background, value.Foreground),
            PinRichDocumentJsonConverter.Options), skipInputValidation: true);
}
