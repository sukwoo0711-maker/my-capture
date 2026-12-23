using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Themes;

namespace MyCapture.App.Pinning;

/// <summary>Draws the picture of a document pin.</summary>
internal static class PinDocumentPicture
{
    private const int MaxHeightDip = 8_192;
    private const int ContinuationHeightDip = 32;
    private const int BottomPaddingDip = 20;

    /// <param name="document">Laid out for <paramref name="width"/> by <see cref="PinDocumentLayout"/>.</param>
    /// <param name="continued">Whether the text goes on after the document.</param>
    /// <remarks>Call on an STA thread. The returned bitmap can be used across threads.</remarks>
    internal static BitmapSource Render(FlowDocument document, PinDocumentStyle style, double width, int minimumHeight, bool continued, double scale)
    {
        // The picture's own background reaches its last device pixels.
        document.Background = null;
        using DocumentPage page = FirstPage(document, width, ref continued);
        int natural = NaturalHeight(page, minimumHeight);
        continued |= natural > MaxHeightDip;
        int contentHeight = Math.Min(natural, MaxHeightDip - (continued ? ContinuationHeightDip : 0));
        int height = contentHeight + (continued ? ContinuationHeightDip : 0);
        FormattedText? note = null;
        int pictureWidth = (int)Math.Ceiling(width);
        if (continued)
        {
            note = ContinuationNote(style.Faint);
            pictureWidth = Math.Max(pictureWidth, (int)Math.Ceiling(note.Width + (2 * PinDocumentLayout.SidePadding)));
        }
        scale = ClipboardTextRenderer.BoundedScale(pictureWidth, height, scale);

        var picture = new ThemeTextVisual();
        using (DrawingContext drawing = picture.RenderOpen())
        {
            drawing.DrawRectangle(style.Background, null, ClipboardTextRenderer.PixelBounds(pictureWidth, height, scale));
            if (note is not null) drawing.DrawText(note, new Point(PinDocumentLayout.SidePadding, contentHeight + 8));
        }
        var content = new ContainerVisual { Clip = new RectangleGeometry(new Rect(0, 0, pictureWidth, contentHeight)) };
        content.Children.Add(page.Visual);
        picture.Children.Add(content);
        BitmapSource bitmap = ClipboardTextRenderer.RenderFrozen(picture, pictureWidth, height, scale);
        content.Children.Clear();
        return bitmap;
    }

    /// <summary>The height of the picture of <paramref name="document"/>, which is laid out for <paramref name="width"/>.</summary>
    /// <remarks>Call on an STA thread.</remarks>
    internal static double Height(FlowDocument document, double width, int minimumHeight)
    {
        bool continued = false;
        using DocumentPage page = FirstPage(document, width, ref continued);
        return NaturalHeight(page, minimumHeight);
    }

    private static DocumentPage FirstPage(FlowDocument document, double width, ref bool continued)
    {
        // An empty background makes the last line count in full in the height, not only the ink on it.
        foreach (Block last in PinDocumentStyle.Ends(document.Blocks)) last.Background ??= Brushes.Transparent;
        // A paginator has no text-input host or TSF attachment. Rendering happens on a
        // short-lived STA; the selectable RichTextBox belongs only to the UI-lived F2 view.
        DocumentPaginator paginator = ((IDocumentPaginatorSource)document).DocumentPaginator;
        // One tall page: a diagram or a table that does not fit the rest of a short page jumps to the
        // next one and leaves a gap.
        paginator.PageSize = new Size(width, MaxHeightDip);
        DocumentPage page = paginator.GetPage(0);
        continued |= !paginator.IsPageCountValid || paginator.PageCount > 1;
        return page;
    }

    private static int NaturalHeight(DocumentPage page, int minimumHeight) =>
        Math.Max(minimumHeight, (int)Math.Ceiling(PaintedBottom(page.Visual)) + BottomPaddingDip);

    /// <summary>Says below the part a picture shows that the copied text goes on.</summary>
    internal static FormattedText ContinuationNote(Brush ink) => new(UiText.Get("Pin_MarkdownContinued"), UiText.Culture, FlowDirection.LeftToRight,
        new Typeface(ThemeFonts.Ui, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), TypeScale.Content.MarkdownFallback, ink, 1);

    /// <summary>The lower edge of what the page draws. The page itself fills its whole height, so it is left out.</summary>
    private static double PaintedBottom(Visual page)
    {
        double bottom = 0;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(page); index++)
        {
            if (VisualTreeHelper.GetChild(page, index) is not Visual child) continue;
            Rect painted = VisualTreeHelper.GetDescendantBounds(child);
            if (!painted.IsEmpty) bottom = Math.Max(bottom, child.TransformToAncestor(page).TransformBounds(painted).Bottom);
        }
        return bottom;
    }
}
