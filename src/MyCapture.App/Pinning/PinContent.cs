using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Editing;
using MyCapture.Core.Capture;
using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;

namespace MyCapture.App.Pinning;

// A draft may be cropped again between pinning it and requesting its editor.
internal sealed class PinDraftSource(AnnotationEditorControl editor)
{
    private readonly WeakReference<AnnotationEditorControl> _editor = new(editor);
    internal (PointD CropOrigin, int RotationTurns, int BaseWidth, int BaseHeight) Geometry { get; } = editor.PinSourceGeometry;

    internal bool Matches(AnnotationEditorControl candidate) =>
        _editor.TryGetTarget(out var original) && ReferenceEquals(original, candidate);
}

/// <summary>The library generation the picture came from. A live draft can only be resumed in its editor.</summary>
internal readonly record struct PinCaptureLink(Guid Id, long Revision, PinDraftSource? Draft = null)
{
    internal static PinCaptureLink From(CaptureRecord record, AnnotationEditorControl? editor = null) =>
        new(record.Id, record.ContentRevision, editor is { HasUnsavedChanges: true } ? new(editor) : null);

    internal Action<uint>? OnClipboardCopy => Draft is null ? new ClipboardCapture(Id, Revision).Publish : null;

    internal bool CanResume(AnnotationEditorControl editor) => Draft is null || Draft.Matches(editor);
}

/// <summary>The semantic kind retained behind a visually rendered pinned bitmap.</summary>
internal enum PinContentKind
{
    Image,
    Text,
    Table,
}

/// <summary>
/// A pin's immutable visual and, for clipboard text, the exact source string that produced it.
/// </summary>
/// <remarks>
/// Text and spreadsheet selections are shown as a bitmap so they behave like every other pin,
/// but the original Unicode payload stays attached to the pin. This keeps source copying
/// independent of whatever replaces the system clipboard after the pin opens. A table's bitmap
/// is the picture its source application published with the same copy when there is one (Excel
/// draws the cells with their real formatting); otherwise MyCapture renders the cell grid.
/// </remarks>
internal sealed record PinContent
{
    private PinContent(
        BitmapSource image,
        PinContentKind kind,
        string? originalText,
        string sourcePageUrl,
        bool usesDeviceIndependentPixels,
        PinTextStyle? textStyle = null,
        PinCodeDocument? codeDocument = null,
        double? layoutWidthDip = null,
        double? layoutHeightDip = null,
        CaptureProvenance? provenance = null)
        : this(new PinPicture(image ?? throw new ArgumentNullException(nameof(image))), kind, originalText, sourcePageUrl,
            usesDeviceIndependentPixels, textStyle, codeDocument, layoutWidthDip, layoutHeightDip, provenance)
    {
    }

    private PinContent(
        PinPicture image,
        PinContentKind kind,
        string? originalText,
        string sourcePageUrl,
        bool usesDeviceIndependentPixels,
        PinTextStyle? textStyle = null,
        PinCodeDocument? codeDocument = null,
        double? layoutWidthDip = null,
        double? layoutHeightDip = null,
        CaptureProvenance? provenance = null)
    {
        _image = image;
        RasterDpiX = image.DpiX;
        RasterDpiY = image.DpiY;
        Kind = kind;
        OriginalText = originalText;
        SourcePageUrl = sourcePageUrl;
        Provenance = provenance ?? CaptureProvenance.Create(url: sourcePageUrl);
        UsesDeviceIndependentPixels = usesDeviceIndependentPixels;
        TextStyle = textStyle;
        CodeDocument = codeDocument;
        LayoutWidthDip = layoutWidthDip ?? image.Width;
        LayoutHeightDip = layoutHeightDip ?? image.Height;
    }

    // Shared by this content's with-copies (a source lookup that resolves keeps the pin's picture).
    private readonly PinPicture _image;

    /// <summary>
    /// The picture as a bitmap. A picture translation flattens its layer onto the source only here, when
    /// something needs the pixels (copy, the text selection's background). A lightweight pin that keeps
    /// only its native source builds the bitmap here; the caller's use is then the only reference to it.
    /// </summary>
    internal BitmapSource Image => Overlay?.Image ?? _image.Bitmap;

    /// <summary>
    /// <see cref="Image"/> when a bitmap exists now, without building one: null only while a lightweight pin
    /// keeps its native source alone and nothing else references a bitmap built from it.
    /// </summary>
    internal BitmapSource? ImageIfPresent => Overlay is not null ? Overlay.Image : _image.Peek;

    /// <summary>The picture for a menu row: <see cref="Image"/>, or a lightweight pin's small copy kept for it.</summary>
    internal BitmapSource Preview => Overlay?.Image ?? _image.Preview;

    /// <summary>The pixels behind <see cref="Image"/> (without a translation's layer), and whether a bitmap holds them.</summary>
    internal PinPicture Picture => _image;

    internal int PixelWidth => _image.PixelWidth;

    internal int PixelHeight => _image.PixelHeight;

    /// <summary>What a pin window shows: the bitmap, or a picture translation's layers without a flattened copy.</summary>
    internal ImageSource Display => Overlay?.Display ?? _image.Bitmap;

    internal void ReleaseDisplayCache() => Overlay?.ReleaseFlattenedImage();

    /// <summary>
    /// What a pin window shows at <paramref name="device"/> pixels. A picture translation's layers are exact only
    /// while each source pixel lands on one device pixel; scaled, the source under them is interpolated past the
    /// erased ink, so a zoomed pin, or one on a monitor of another scale, shows the flattened picture. An element
    /// not yet measured shows the layers.
    /// </summary>
    internal ImageSource DisplayAt(System.Windows.Size device) => Overlay is null || device.Width <= 0 || device.Height <= 0
        || Math.Abs(device.Width - _image.PixelWidth) <= .5 && Math.Abs(device.Height - _image.PixelHeight) <= .5
            ? Display : Overlay.Image;

    /// <summary>A picture translation drawn over <c>_image</c>, its untouched source.</summary>
    private PinOverlayComposition? Overlay { get; init; }

    /// <summary>Whether a picture translation is drawn over the source (<see cref="PinHostPolicy"/>).</summary>
    internal bool HasOverlay => Overlay is not null;

    /// <summary>The exact PNG used to decode this image, when already available.</summary>
    internal byte[]? EncodedPng { get; init; }

    internal PinCaptureLink? CaptureLink { get; init; }

    // A clipboard pin can re-copy the same library image. It stays independent
    // for editing: only CaptureLink grants the ability to update a library entry.
    internal ClipboardCapture? CopiedFrom { get; init; }

    internal Action<uint>? OnClipboardCopy => HasOverlay ? null :
        CaptureLink is { } link ? link.OnClipboardCopy :
        CopiedFrom is { } source ? source.Publish : null;

    // PNG's integer pixels-per-meter resolution rounds the original DPI. Keep the precise
    // raster scale so a same-monitor reopen does not mistake that rounding for a DPI change.
    internal double RasterDpiX { get; init; }
    internal double RasterDpiY { get; init; }

    internal PinContentKind Kind { get; }

    internal string? OriginalText { get; }

    /// <summary>
    /// Source page URL carried by the clipboard PNG's <c>SourceURL</c> chunk, or empty when
    /// the copied image did not come from a MyCapture export. An F9 upload reads this to keep
    /// the origin link with the image.
    /// </summary>
    internal string SourcePageUrl { get; }

    internal CaptureProvenance Provenance { get; }

    /// <summary>The source lookup detached from this pin's clipboard token, if still pending.</summary>
    internal Task<CaptureProvenance>? PendingProvenance { get; init; }

    // Translation fills the existing pin frame, whose chrome already supplies its border.
    internal bool BorderlessText { get; init; }

    /// <summary>The page width a translation's lines were made for, to fit its source's frame; null for the text's own.</summary>
    internal double? PageWidth { get; init; }

    /// <summary>The paper of a text, for the part of its pin's frame the picture does not cover.</summary>
    internal Brush Paper => PinRichDocument.TryColor(CodeDocument?.Background ?? RichDocument?.Background ?? TableLook?.Background) is { } own
        ? PinDocumentStyle.Frozen(own) : TextStyle == PinTextStyle.Grid ? ClipboardTextRenderer.CardBackground : Brushes.White;

    internal IReadOnlyDictionary<int, MermaidRenderResult>? MermaidResults { get; init; }

    /// <summary>
    /// The look the source gave <see cref="OriginalText"/>, read from the HTML of the same copy. A version that
    /// does not know it shows the pin as plain text, which is what <see cref="TextStyle"/> says.
    /// </summary>
    internal PinRichDocument? RichDocument { get; init; }

    /// <summary>The headings, colours and alignment the source gave the cells of a table pin.</summary>
    internal PinTableLook? TableLook { get; init; }

    /// <summary>
    /// How this version places the characters of a pin's text. A picture saved by a version with other fonts or line
    /// breaks belongs to another size, so its pin is drawn again before it opens (<see cref="WithCurrentLayout"/>).
    /// </summary>
    internal const int CurrentTextLayout = 1;

    internal int TextLayout { get; init; } = CurrentTextLayout;

    /// <summary>The same content once its source lookup has resolved: no lookup is pending any more.</summary>
    internal PinContent WithProvenance(CaptureProvenance provenance) =>
        new(_image, Kind, OriginalText, SourcePageUrl, UsesDeviceIndependentPixels,
            TextStyle, CodeDocument, LayoutWidthDip, LayoutHeightDip, provenance)
        {
            BorderlessText = BorderlessText,
            PageWidth = PageWidth,
            MermaidResults = MermaidResults,
            RichDocument = RichDocument,
            TableLook = TableLook,
            TextLayout = TextLayout,
            EncodedPng = EncodedPng,
            CaptureLink = CaptureLink,
            CopiedFrom = CopiedFrom,
            RasterDpiX = RasterDpiX,
            RasterDpiY = RasterDpiY,
            Overlay = Overlay,
        };

    /// <summary>
    /// Another view of the same pin (the original beside its translation) showing the pin's current source.
    /// A lookup still pending for the pin stays pending, so closing the pin before it ends loses nothing.
    /// </summary>
    internal PinContent WithCurrentProvenance(CaptureProvenance provenance) =>
        WithProvenance(provenance) with { PendingProvenance = PendingProvenance };

    internal bool HasOriginalText => OriginalText is not null;

    internal PinTextStyle? TextStyle { get; }

    internal bool IsMarkdown => TextStyle == PinTextStyle.Markdown;

    /// <summary>Paragraphs with looks of their own, which the text selection shows as a document.</summary>
    internal bool IsDocument => IsMarkdown || RichDocument is not null;

    internal PinCodeDocument? CodeDocument { get; }

    /// <summary>Exact layout size, independent of outward rounding to integer render pixels.</summary>
    internal double LayoutWidthDip { get; }

    internal double LayoutHeightDip { get; }

    internal bool CanRerender => UsesDeviceIndependentPixels && OriginalText is not null
        && (TextStyle is PinTextStyle.PlainText or PinTextStyle.Grid or PinTextStyle.Markdown
            || (TextStyle == PinTextStyle.Code && CodeDocument is not null));

    /// <summary>
    /// Text and tables MyCapture renders itself retain a fixed DIP layout, independently of
    /// the render target's pixel density. Screen captures and pictures published by another application,
    /// including a spreadsheet's picture of its cells, represent display pixels and use the
    /// target monitor's scale factor when their initial window size is calculated.
    /// </summary>
    internal bool UsesDeviceIndependentPixels { get; }

    /// <summary>
    /// Estimated bytes this content keeps alive: the decoded bitmap plus retained strings.
    /// The closed-pin restore history budgets against this value.
    /// </summary>
    internal long EstimatedRetainedBytes =>
        SourcePixelBytes
        + ClosedPinMemory.EstimateTextBytes(OriginalText)
        + ClosedPinMemory.EstimateTextBytes(SourcePageUrl)
        + ClosedPinMemory.EstimateTextBytes(Provenance.Url)
        + ClosedPinMemory.EstimateTextBytes(Provenance.DocumentPath)
        + ClosedPinMemory.EstimateTextBytes(Provenance.AppName)
        + ClosedPinMemory.EstimateTextBytes(Provenance.AppExecutablePath)
        + ClosedPinMemory.EstimateTextBytes(Provenance.WindowTitle)
        + ClosedPinMemory.EstimateTextBytes(Provenance.DisplayText)
        + ClosedPinMemory.EstimateTextBytes(Provenance.BadgeText)
        + ClosedPinMemory.EstimateTextBytes(Provenance.Tooltip)
        + ClosedPinMemory.EstimateTextBytes(Provenance.SearchQuery)
        + MermaidPixelBytes
        + (RichDocument?.EstimatedBytes ?? 0)
        + (TableLook?.EstimatedBytes ?? 0)
        + (CodeDocument is null ? 0
            : ClosedPinMemory.EstimateTextBytes(CodeDocument.DisplayText)
                + ClosedPinMemory.EstimateTextBytes(CodeDocument.Background)
                + ClosedPinMemory.EstimateTextBytes(CodeDocument.Foreground)
                + CodeDocument.Runs.Sum(static run => 32L + ClosedPinMemory.EstimateTextBytes(run.Color))
                + (CodeDocument.Marks?.Sum(static mark => 40L + ClosedPinMemory.EstimateTextBytes(mark.Color)) ?? 0));

    private long SourcePixelBytes => ClosedPinMemory.EstimatePixelBytes(_image.PixelWidth, _image.PixelHeight, _image.Format.BitsPerPixel);

    /// <summary>The estimate for <see cref="Image"/>'s pixels, from the picture's size without building a bitmap.</summary>
    internal long ImagePixelBytes => Overlay?.Image is { } flattened
        ? ClosedPinMemory.EstimatePixelBytes(flattened.PixelWidth, flattened.PixelHeight, flattened.Format.BitsPerPixel)
        : SourcePixelBytes;

    /// <summary>Bytes of the rendered diagram bitmaps; a closed pin drops them and renders the diagrams again.</summary>
    internal long MermaidPixelBytes =>
        MermaidResults?.Values.Sum(static result => result.Image is { } image
            ? ClosedPinMemory.EstimatePixelBytes(image.PixelWidth, image.PixelHeight, image.Format.BitsPerPixel) : 0) ?? 0;

    internal static PinContent FromImage(BitmapSource image, string? sourcePageUrl = null, CaptureProvenance? provenance = null) =>
        new(image, PinContentKind.Image, originalText: null, sourcePageUrl ?? string.Empty,
            usesDeviceIndependentPixels: false, provenance: provenance);

    /// <summary>An unsaved picture translation with the complete translated text for copying.</summary>
    internal static PinContent FromTranslationOverlay(PinOverlayComposition composed, string text, PinContent source) =>
        new(composed.Source, PinContentKind.Image, text, source.SourcePageUrl, usesDeviceIndependentPixels: false,
            layoutWidthDip: source.LayoutWidthDip, layoutHeightDip: source.LayoutHeightDip, provenance: source.Provenance)
        { PendingProvenance = source.PendingProvenance, Overlay = composed.Overlay is null ? null : composed };

    /// <summary>Rebuilds the immutable content retained in an opt-in saved pin session.</summary>
    internal static PinContent FromSession(
        BitmapSource image,
        PinContentKind kind,
        string? originalText,
        string sourcePageUrl,
        bool usesDeviceIndependentPixels,
        PinTextStyle? textStyle = null,
        PinCodeDocument? codeDocument = null,
        CaptureProvenance? provenance = null,
        double? layoutWidthDip = null,
        double? layoutHeightDip = null) =>
        new(image, kind, originalText, sourcePageUrl, usesDeviceIndependentPixels, textStyle, codeDocument,
            layoutWidthDip, layoutHeightDip, provenance);

    /// <summary>Text or a table that MyCapture rendered itself from the retained source string.</summary>
    internal static PinContent FromText(BitmapSource image, string originalText, bool isTable, CaptureProvenance? provenance = null)
    {
        ArgumentNullException.ThrowIfNull(originalText);
        return new(
            image,
            isTable ? PinContentKind.Table : PinContentKind.Text,
            originalText,
            sourcePageUrl: string.Empty,
            usesDeviceIndependentPixels: true,
            textStyle: isTable ? PinTextStyle.Grid : PinTextStyle.PlainText,
            provenance: provenance);
    }

    internal static PinContent FromCode(BitmapSource image, string originalText, PinCodeDocument document, CaptureProvenance? provenance = null)
    {
        ArgumentNullException.ThrowIfNull(originalText);
        ArgumentNullException.ThrowIfNull(document);
        if (!document.IsValid() || !document.MatchesOriginalText(originalText))
        {
            throw new ArgumentException("The code document must describe the source text.", nameof(document));
        }
        return new(image, PinContentKind.Text, originalText, sourcePageUrl: string.Empty,
            usesDeviceIndependentPixels: true, textStyle: PinTextStyle.Code, codeDocument: document, provenance: provenance);
    }

    internal static PinContent FromMarkdown(BitmapSource image, string originalText, CaptureProvenance? provenance = null)
    {
        ArgumentNullException.ThrowIfNull(originalText);
        return new(image, PinContentKind.Text, originalText, sourcePageUrl: string.Empty,
            usesDeviceIndependentPixels: true, textStyle: PinTextStyle.Markdown, provenance: provenance);
    }

    /// <param name="document">Describes <paramref name="originalText"/>; see <see cref="PinHtmlReader"/>.</param>
    internal static PinContent FromRichText(BitmapSource image, string originalText, PinRichDocument document, CaptureProvenance? provenance = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        return FromText(image, originalText, isTable: false, provenance) with { RichDocument = document };
    }

    // PNG stores whole pixels per metre: a picture read from one can have .0254 DPI less than it was drawn with.
    private const double SavedDpiTolerance = .026;

    /// <summary>Re-rasterises only locally authored text, retaining no reference to the old bitmap.</summary>
    internal PinContent RenderedAt(double scale)
    {
        if (!CanRerender) return this;
        ClipboardTextRenderer.ValidateScale(scale);
        double dpi = 96 * ClipboardTextRenderer.BoundedScale(LayoutWidthDip, LayoutHeightDip, scale);
        if (Math.Abs(RasterDpiX - dpi) < SavedDpiTolerance && Math.Abs(RasterDpiY - dpi) < SavedDpiTolerance)
        {
            return this;
        }

        BitmapSource image = Draw(scale);
        // The window has the size of the first picture. Text with other lines than that one had, as in a pin of an
        // earlier version or while its diagrams are being drawn, would be cut off or leave a gap in it.
        double tolerance = 1 + (96 / image.DpiX);
        if (Math.Abs(image.Width - LayoutWidthDip) > tolerance || Math.Abs(image.Height - LayoutHeightDip) > tolerance) return this;
        return Drawn(image, LayoutWidthDip, LayoutHeightDip);
    }

    /// <summary>
    /// Whether an earlier version placed this text. The font and lines of code are its editor's in every version, and
    /// a page with diagrams is drawn again with them after it opens.
    /// </summary>
    internal bool HasEarlierLayout => CanRerender && TextLayout != CurrentTextLayout && TextStyle != PinTextStyle.Code
        && !(IsMarkdown && ClipboardMarkdownRenderer.ExtractMermaidBlocks(OriginalText!).Count > 0);

    /// <summary>A pin of an earlier version as this version pins the same text, at the density of the saved picture.</summary>
    internal PinContent WithCurrentLayout()
    {
        if (!HasEarlierLayout) return this;
        // The DPI of a monitor is a whole number.
        double dpi = Math.Round(RasterDpiX);
        return Drawn(Draw(1), null, null).RenderedAt((Math.Abs(dpi - RasterDpiX) < SavedDpiTolerance ? dpi : RasterDpiX) / 96);
    }

    private BitmapSource Draw(double scale) => TextStyle switch
    {
        PinTextStyle.Code => ClipboardCodeRenderer.Render(CodeDocument!, scale),
        PinTextStyle.Markdown => ClipboardMarkdownRenderer.Render(OriginalText!, scale, MermaidResults, PageWidth),
        PinTextStyle.PlainText when BorderlessText => ClipboardTextRenderer.RenderTranslation(OriginalText!, scale, PageWidth),
        PinTextStyle.PlainText when RichDocument is { } document => ClipboardRichTextRenderer.Render(document, scale, PageWidth),
        _ => ClipboardTextRenderer.Render(OriginalText!, TextStyle == PinTextStyle.Grid, scale, TableLook),
    };

    private PinContent Drawn(BitmapSource image, double? layoutWidthDip, double? layoutHeightDip) =>
        new(image, Kind, OriginalText, SourcePageUrl, UsesDeviceIndependentPixels,
            TextStyle, CodeDocument, layoutWidthDip, layoutHeightDip, Provenance)
        {
            PendingProvenance = PendingProvenance,
            BorderlessText = BorderlessText,
            PageWidth = PageWidth,
            MermaidResults = MermaidResults,
            RichDocument = RichDocument,
            TableLook = TableLook,
        };

    internal PinContent WithMermaidResults(IReadOnlyDictionary<int, MermaidRenderResult> results, double scale)
    {
        if (!IsMarkdown || OriginalText is null) return this;
        // Snapshot the dictionary: later diagram completions must not mutate a saved frame.
        var snapshot = new Dictionary<int, MermaidRenderResult>(results);
        BitmapSource image = ClipboardMarkdownRenderer.Render(OriginalText, scale, snapshot);
        return new(image, Kind, OriginalText, SourcePageUrl, UsesDeviceIndependentPixels,
            TextStyle, CodeDocument, provenance: Provenance)
        {
            PendingProvenance = PendingProvenance,
            BorderlessText = BorderlessText,
            MermaidResults = snapshot,
        };
    }

    /// <summary>
    /// A table shown with the picture its source application published for the same copy. The
    /// cell text stays attached, so the pin copies the original table rather than offering OCR.
    /// </summary>
    internal static PinContent FromTablePicture(BitmapSource picture, string originalText, CaptureProvenance? provenance = null)
    {
        ArgumentNullException.ThrowIfNull(originalText);
        return new(
            picture,
            PinContentKind.Table,
            originalText,
            sourcePageUrl: string.Empty,
            usesDeviceIndependentPixels: false,
            provenance: provenance);
    }
}
