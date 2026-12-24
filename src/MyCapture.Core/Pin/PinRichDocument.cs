using System.Text.Json;
using System.Text.Json.Serialization;
using MyCapture.Core.Themes;

namespace MyCapture.Core.Pin;

public enum PinRichBlockKind { Paragraph, Heading, Code, Rule, Table }

public enum PinRichAlignment { Left, Center, Right }

/// <summary><see cref="Label"/> draws the block's own marker text, for markers a list style does not name ("가.", "1.1.").</summary>
public enum PinRichMarker { None, Bullet, Number, LowerLetter, UpperLetter, LowerRoman, UpperRoman, Label, Checked, Unchecked }

[Flags]
public enum PinRichTextStyle
{
    None = 0,
    Bold = 1,
    Italic = 2,
    Underline = 4,
    Strikethrough = 8,
    Monospace = 16,
    Superscript = 32,
    Subscript = 64,
}

/// <summary>Consecutive text with one look. A '\n' is a line break inside the block.</summary>
public sealed record PinRichRun(string Text)
{
    public PinRichTextStyle Style { get; init; }

    /// <summary>"#RRGGBB", or null for the document's text colour (a link's own colour in a link).</summary>
    public string? Color { get; init; }

    /// <summary>The colour behind this text, or null for the block's.</summary>
    public string? Background { get; init; }

    /// <summary>An http or https address.</summary>
    public string? Link { get; init; }

    /// <summary>The font size as a multiple of the document's, or null for the block's usual size.</summary>
    public double? Size { get; init; }

    /// <summary>The marker of a line of a list in a table cell. The plain text may have it in another form, or lack it.</summary>
    public bool IsMarker { get; init; }
}

/// <summary>One block of a rich pin. Nesting is a depth rather than a tree, so a document stays a bounded, flat list.</summary>
public sealed record PinRichBlock(PinRichBlockKind Kind, IReadOnlyList<PinRichRun> Runs)
{
    private IReadOnlyList<PinRichRun> _runs = PinRichDocument.Copy(Runs);

    public IReadOnlyList<PinRichRun> Runs
    {
        get => _runs;
        init => _runs = PinRichDocument.Copy(value);
    }

    /// <summary>1 to 6 for a heading.</summary>
    public int Level { get; init; }

    /// <summary>How many quotations enclose the block.</summary>
    public int Quote { get; init; }

    /// <summary>How many lists enclose the block; 0 outside a list.</summary>
    public int Indent { get; init; }

    /// <summary>Starts a list item. A later block of the same item keeps the depth and has no marker.</summary>
    public PinRichMarker Marker { get; init; }

    public int Number { get; init; }

    /// <summary>The marker as the source wrote it, for <see cref="PinRichMarker.Label"/>.</summary>
    public string? Label { get; init; }

    public PinRichAlignment Alignment { get; init; }

    public string? Background { get; init; }

    public PinRichTable? Table { get; init; }
}

public sealed record PinRichTable(IReadOnlyList<PinRichRow> Rows)
{
    private IReadOnlyList<PinRichRow> _rows = PinRichDocument.Copy(Rows);

    public IReadOnlyList<PinRichRow> Rows
    {
        get => _rows;
        init => _rows = PinRichDocument.Copy(value);
    }

    /// <summary>
    /// The cells with their row and the column each one starts in, past the cells that reach down from
    /// the rows above. The ones beyond <see cref="PinRichDocument.MaxTableColumns"/> are left out.
    /// </summary>
    public IEnumerable<(PinRichCell Cell, int Row, int Column)> PlacedCells()
    {
        var covered = new int[PinRichDocument.MaxTableColumns];
        for (int row = 0; row < Rows.Count; row++)
        {
            int column = 0;
            foreach (PinRichCell cell in Rows[row].Cells)
            {
                while (column < covered.Length && covered[column] > 0) covered[column++]--;
                if (column >= covered.Length) break;
                yield return (cell, row, column);
                for (int end = Math.Min(covered.Length, column + (cell.ColumnSpan ?? 1)); column < end; column++) covered[column] = (cell.RowSpan ?? 1) - 1;
            }
            for (; column < covered.Length; column++) if (covered[column] > 0) covered[column]--;
        }
    }
}

public sealed record PinRichRow(IReadOnlyList<PinRichCell> Cells)
{
    private IReadOnlyList<PinRichCell> _cells = PinRichDocument.Copy(Cells);

    public IReadOnlyList<PinRichCell> Cells
    {
        get => _cells;
        init => _cells = PinRichDocument.Copy(value);
    }
}

public sealed record PinRichCell(IReadOnlyList<PinRichRun> Runs)
{
    private IReadOnlyList<PinRichRun> _runs = PinRichDocument.Copy(Runs);

    public IReadOnlyList<PinRichRun> Runs
    {
        get => _runs;
        init => _runs = PinRichDocument.Copy(value);
    }

    public bool IsHeader { get; init; }

    /// <summary>The source's own alignment, or null when it named none.</summary>
    public PinRichAlignment? Alignment { get; init; }

    public string? Background { get; init; }

    /// <summary>Columns covered, or null for one.</summary>
    public int? ColumnSpan { get; init; }

    /// <summary>Rows covered, or null for one.</summary>
    public int? RowSpan { get; init; }
}

/// <summary>
/// Formatted text detached from clipboard HTML: a bounded, immutable model with the source's
/// structure and looks, and nothing that can load, run or navigate by itself.
/// </summary>
[JsonConverter(typeof(PinRichDocumentJsonConverter))]
public sealed record PinRichDocument(IReadOnlyList<PinRichBlock> Blocks)
{
    public const int MaxHtmlLength = 1_048_576;
    public const int MaxTextLength = 262_144;
    public const int MaxRunCount = 4096;
    public const int MaxBlockCount = 4096;
    public const int MaxTableColumns = 24;
    public const int MaxDepth = 12;
    public const int MaxLabelLength = 16;
    public const int MaxLinkLength = 2048;
    public const double MinFontSizeDip = 11;
    public const double MaxFontSizeDip = 22;
    public const double DefaultFontSizeDip = 16;
    public const double MinRunSize = 0.6;
    public const double MaxRunSize = 2.5;
    public const string LightBackground = "#FFFFFF";
    public const string LightForeground = "#000000";
    public const string DarkBackground = "#1E1E1E";
    public const string DarkForeground = "#DCDCDC";

    private IReadOnlyList<PinRichBlock> _blocks = Copy(Blocks);

    public IReadOnlyList<PinRichBlock> Blocks
    {
        get => _blocks;
        init => _blocks = Copy(value);
    }

    public string Background { get; init; } = LightBackground;

    public string Foreground { get; init; } = LightForeground;

    /// <summary>The source's usual font size in DIP (CSS px), kept readable by the pin's limits.</summary>
    public double FontSizeDip { get; init; } = DefaultFontSizeDip;

    /// <summary>The installed font the source was shown in, or null for the pin's own reading font.</summary>
    public string? FontFamily { get; init; }

    public bool IsDark => TryColor(Background) is { } color && ThemeContrast.RelativeLuminance(color) < 0.18;

    /// <summary>The document's only table when it holds nothing else, which a grid pin shows better.</summary>
    public PinRichTable? OnlyTable => Blocks is [{ Kind: PinRichBlockKind.Table, Table: { } table }] ? table : null;

    public bool HasTable => Blocks.Any(static block => block.Table is not null);

    /// <summary>
    /// The look carries something a plain text pin would lose. Paragraphs alone do not, unless
    /// they came from a dark page or in another size than a plain pin's.
    /// </summary>
    public bool HasFormatting => !IsCodeOnly && (IsDark || Math.Abs(FontSizeDip - DefaultFontSizeDip) >= 0.5
        || HasFormattedParts || AllRuns().Any(static run => run.Link is not null));

    /// <summary>
    /// Somebody made parts of the text look unlike the rest: a heading, a list, a table, bold words, a colour. An
    /// address that a messenger turned into a link says nothing about the text around it.
    /// </summary>
    public bool HasFormattedParts => Blocks.Any(static block => block.Kind != PinRichBlockKind.Paragraph || block.Quote > 0
        || block.Marker != PinRichMarker.None || block.Alignment != PinRichAlignment.Left || block.Background is not null
        || block.Runs.Any(static run => run.Link?.Contains(run.Text.Trim().TrimEnd('\u2026'), StringComparison.OrdinalIgnoreCase) != true
            && (run.Style != PinRichTextStyle.None || run.Color is not null || run.Background is not null || run.Link is not null || run.Size is not null)));

    /// <summary>Nothing but code or text in a typewriter font, which a code pin or a plain text pin aligns better.</summary>
    public bool IsCodeOnly
    {
        get
        {
            int all = 0, monospace = 0;
            foreach (PinRichBlock block in Blocks)
            {
                // The number before a block of code is that of its first line.
                if (block.Kind != PinRichBlockKind.Code && (block.Kind != PinRichBlockKind.Paragraph || block.Marker != PinRichMarker.None)) return false;
                foreach (PinRichRun run in block.Runs)
                {
                    int length = run.Text.Count(static character => !char.IsWhiteSpace(character));
                    all += length;
                    if (block.Kind == PinRichBlockKind.Code || run.Style.HasFlag(PinRichTextStyle.Monospace)) monospace += length;
                }
            }
            return monospace * 10 >= all * 9;
        }
    }

    /// <summary>Every run in reading order, including those in table cells.</summary>
    public IEnumerable<PinRichRun> AllRuns()
    {
        foreach (PinRichBlock block in Blocks)
        {
            foreach (PinRichRun run in block.Runs) yield return run;
            if (block.Table is null) continue;
            foreach (PinRichRow row in block.Table.Rows)
            foreach (PinRichCell cell in row.Cells)
            foreach (PinRichRun run in cell.Runs) yield return run;
        }
    }

    /// <summary>An estimate of the managed memory the model keeps, for the closed-pin budget.</summary>
    public long EstimatedBytes
    {
        get
        {
            long bytes = Blocks.Count * 120L;
            foreach (PinRichRun run in AllRuns()) bytes += 96 + ((run.Text.Length + (run.Link?.Length ?? 0)) * 2L);
            return bytes;
        }
    }

    public bool MatchesOriginalText(string? originalText) =>
        originalText is not null && PinRichText.Align(originalText, PinRichText.PiecesOf(this), dropped: null);

    public bool IsValid()
    {
        if (Blocks is null || Blocks.Count is 0 or > MaxBlockCount || TryColor(Background) is null || TryColor(Foreground) is null
            || !(FontSizeDip >= MinFontSizeDip && FontSizeDip <= MaxFontSizeDip)
            || FontFamily is not null && (FontFamily.Contains(',') || !PinCodeDocument.IsFontFamilyList(FontFamily)))
            return false;
        int runs = 0, characters = 0, cells = 0;
        foreach (PinRichBlock block in Blocks)
        {
            if (block is null || !Enum.IsDefined(block.Kind) || !Enum.IsDefined(block.Marker) || !Enum.IsDefined(block.Alignment)
                || block.Quote is < 0 or > MaxDepth || block.Indent is < 0 or > MaxDepth || block.Number < 0
                || block.Marker != PinRichMarker.None && block.Indent == 0
                || (block.Marker == PinRichMarker.Label) != (block.Label is not null)
                || block.Label is { } label && (label.Length is 0 or > MaxLabelLength || label.Any(char.IsControl))
                || (block.Kind == PinRichBlockKind.Heading ? block.Level is < 1 or > 6 : block.Level != 0)
                || block.Background is not null && TryColor(block.Background) is null
                || (block.Kind == PinRichBlockKind.Table) != (block.Table is not null)
                || block.Kind is PinRichBlockKind.Rule or PinRichBlockKind.Table && block.Runs is not { Count: 0 }
                || !AreValid(block.Runs, ref runs, ref characters)) return false;
            if (block.Table is null) continue;
            if (block.Table.Rows is not { Count: > 0 and <= MaxBlockCount }) return false;
            int others = cells;
            foreach (PinRichRow row in block.Table.Rows)
            {
                if (row?.Cells is null || row.Cells.Count > MaxTableColumns) return false;
                // A sheet can have far more empty cells than text, and each one takes a place too.
                if ((cells += row.Cells.Count) > MaxRunCount) return false;
                foreach (PinRichCell cell in row.Cells)
                    if (cell is null || cell.Alignment is { } alignment && !Enum.IsDefined(alignment)
                        || cell.Background is not null && TryColor(cell.Background) is null
                        || cell.ColumnSpan is < 1 or > MaxTableColumns || cell.RowSpan is < 1 or > MaxBlockCount
                        || !AreValid(cell.Runs, ref runs, ref characters)) return false;
            }
            if (cells == others || block.Table.PlacedCells().Count() != cells - others) return false;
        }
        return characters > 0;
    }

    private static bool AreValid(IReadOnlyList<PinRichRun>? items, ref int runs, ref int characters)
    {
        if (items is null || (runs += items.Count) > MaxRunCount) return false;
        foreach (PinRichRun run in items)
        {
            if (run is null || string.IsNullOrEmpty(run.Text) || (characters += run.Text.Length) > MaxTextLength
                || ((int)run.Style & ~127) != 0
                || run.Color is not null && TryColor(run.Color) is null
                || run.Background is not null && TryColor(run.Background) is null
                || run.Size is { } size && !(size >= MinRunSize && size <= MaxRunSize)
                || run.IsMarker && run.Text.Length > MaxLabelLength + 1
                || run.Link is not null && !IsLink(run.Link)) return false;
        }
        return true;
    }

    /// <summary>An address a pin may show and copy. Other schemes could name a file or run a script.</summary>
    internal static bool IsLink(string value) => value.Length <= MaxLinkLength
        && Uri.TryCreate(value, UriKind.Absolute, out Uri? address)
        && (address.Scheme == Uri.UriSchemeHttp || address.Scheme == Uri.UriSchemeHttps);

    /// <summary>The colour a "#RRGGBB" value of a document names, or null.</summary>
    public static ThemeColor? TryColor(string? value) => value is { Length: 7 } && value[0] == '#'
        && uint.TryParse(value.AsSpan(1), System.Globalization.NumberStyles.AllowHexSpecifier,
            System.Globalization.CultureInfo.InvariantCulture, out uint rgb)
        ? ThemeColor.Rgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb) : null;

    internal static IReadOnlyList<T> Copy<T>(IReadOnlyList<T>? items) =>
        items is null ? null! : Array.AsReadOnly(items.ToArray());
}

/// <summary>
/// Keeps saved documents compact, and turns an unreadable or invalid one into none, so its pin
/// still opens with the plain text that is saved beside it.
/// </summary>
internal sealed class PinRichDocumentJsonConverter : JsonConverter<PinRichDocument>
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        IgnoreReadOnlyProperties = true,
        // Korean and markup characters stay readable and short; the file is not a web page.
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // The document names this converter, so its own properties go through a twin without it.
    private sealed record Saved(IReadOnlyList<PinRichBlock>? Blocks, string? Background, string? Foreground,
        double FontSizeDip, string? FontFamily);

    public override PinRichDocument? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using JsonDocument json = JsonDocument.ParseValue(ref reader);
        try
        {
            if (json.RootElement.Deserialize<Saved>(Options) is not { Blocks: { } blocks, Background: { } background, Foreground: { } foreground } saved)
                return null;
            var document = new PinRichDocument(blocks)
            {
                Background = background,
                Foreground = foreground,
                FontSizeDip = saved.FontSizeDip,
                FontFamily = saved.FontFamily,
            };
            return document.IsValid() ? document : null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, PinRichDocument value, JsonSerializerOptions options)
    {
        var saved = new Saved(value.Blocks, value.Background, value.Foreground, value.FontSizeDip, value.FontFamily);
        writer.WriteRawValue(JsonSerializer.SerializeToUtf8Bytes(saved, Options), skipInputValidation: true);
    }
}
