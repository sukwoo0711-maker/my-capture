namespace MyCapture.Core.Pin;

/// <summary>
/// Consecutive Markdown text with one look. A '\n' is a line break inside the block; <see cref="PinRichTextStyle.Monospace"/>
/// is code. A link is its name and, where the name does not say it, its address.
/// </summary>
public readonly record struct PinMarkdownRun(string Text, PinRichTextStyle Style = PinRichTextStyle.None, bool IsLink = false);

/// <summary>A block of a Markdown text, as <see cref="PinMarkdownReader"/> reads it.</summary>
public abstract record PinMarkdownBlock;

/// <param name="Heading">1 to 6 for a heading, 0 for a paragraph.</param>
public sealed record PinMarkdownText(IReadOnlyList<PinMarkdownRun> Runs, int Heading = 0) : PinMarkdownBlock;

/// <param name="Language">The first word after the fence, in lower case.</param>
/// <param name="Text">The lines between the fences as they are written, without the indentation of the list around them.</param>
public sealed record PinMarkdownCode(string Language, string Text) : PinMarkdownBlock;

public sealed record PinMarkdownRule : PinMarkdownBlock;

public sealed record PinMarkdownQuote(IReadOnlyList<PinMarkdownBlock> Blocks) : PinMarkdownBlock;

public sealed record PinMarkdownList(IReadOnlyList<PinMarkdownItem> Items) : PinMarkdownBlock;

/// <param name="Number">The number of the item, or null for a bullet.</param>
/// <param name="IsChecked">Whether the task is done, or null for an item that is no task.</param>
public sealed record PinMarkdownItem(int? Number, bool? IsChecked, IReadOnlyList<PinMarkdownBlock> Blocks);

/// <param name="Columns">The alignment of each column, or null where the source names none.</param>
/// <param name="Rows">The headings and the rows below them, each with a cell for every column.</param>
public sealed record PinMarkdownTable(IReadOnlyList<PinRichAlignment?> Columns, IReadOnlyList<IReadOnlyList<IReadOnlyList<PinMarkdownRun>>> Rows) : PinMarkdownBlock;
