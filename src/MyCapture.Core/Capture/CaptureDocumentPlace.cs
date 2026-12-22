using System.Text.RegularExpressions;

namespace MyCapture.Core.Capture;

/// <summary>
/// The sheet and cells an Excel window showed, kept as one Excel reference such as <c>단가표!B4:H30</c>.
/// </summary>
/// <remarks>
/// It belongs to the document path of the same source and shares its rule: it stays in the local library
/// record and is never written to logs, exported pictures, clipboard text or archives.
/// </remarks>
public static partial class CaptureDocumentPlace
{
    /// <summary>Excel's own limit for a sheet name.</summary>
    private const int MaxSheetLength = 31;

    [GeneratedRegex(@"\A[A-Z]{1,3}[1-9][0-9]{0,6}(?::[A-Z]{1,3}[1-9][0-9]{0,6})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex CellsPattern();

    /// <summary>The stored form, or empty when either part is not one Excel could have reported.</summary>
    public static string Create(string? sheet, string? cells) => Normalize(sheet + "!" + cells);

    /// <summary>Accepts only a possible sheet name and one block of cells; anything else becomes empty.</summary>
    public static string Normalize(string? value) => TryRead(value, out _, out _) ? value! : string.Empty;

    /// <summary>Takes a stored place apart. The cells never hold an exclamation mark; a sheet name can.</summary>
    public static bool TryRead(string? value, out string sheet, out string cells)
    {
        sheet = cells = string.Empty;
        int mark = value?.LastIndexOf('!') ?? -1;
        if (mark is < 1 or > MaxSheetLength) return false;
        string name = value![..mark], block = value[(mark + 1)..];
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny([':', '\\', '/', '?', '*', '[', ']']) >= 0
            || name.Any(char.IsControl) || !CellsPattern().IsMatch(block)) return false;
        (sheet, cells) = (name, block);
        return true;
    }

    /// <summary>As people say it: the sheet, then the cells. Empty without a place.</summary>
    public static string DisplayText(string? value) =>
        TryRead(value, out string sheet, out string cells) ? sheet + " " + cells : string.Empty;
}
