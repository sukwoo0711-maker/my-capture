using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Capture;
using MyCapture.App.Editing;
using MyCapture.App.Threading;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Gallery;

internal sealed record ImageCombineResult(BitmapSource Image, BitmapSource Background,
    AnnotationDocument Document, IReadOnlyDictionary<string, BitmapSource> Assets, bool EditAfterSave)
{
    /// <summary>The source the combined images share (<see cref="CaptureSelectionSource.Shared"/>). Never faults.</summary>
    internal Task<CaptureSelectionSource> Source { get; init; } = Task.FromResult(CaptureSelectionSource.Empty);
}

internal enum ImageArrangement { Vertical, Horizontal, Grid }
internal readonly record struct ImageCombineOptions(ImageArrangement Arrangement, int Columns, int Gap,
    int? MatchWidth, bool Numbered, int? MatchHeight = null);

/// <summary>One pixel layout for both the scaled preview and the editable, full-size result.</summary>
internal sealed record ImageCombineLayout(AnnotationDocument Document, IReadOnlyDictionary<string, BitmapSource> Assets)
{
    internal const int MaximumImages = 50;
    internal const int MaxSide = 32_767;
    internal const int MaxGap = 512;
    // Bound decoded inputs separately from the canvas. Saving needs the flattened
    // pixels, a clipboard bitmap and PNG encoding space at the same time.
    internal static int MaxSourcePixels => Environment.Is64BitProcess ? 100_000_000 : 32_000_000;
    internal static int MaxOutputPixels => Environment.Is64BitProcess ? 64_000_000 : 24_000_000;

    internal static bool CanRead(int count, long pixels) =>
        count is >= 2 and <= MaximumImages && pixels > 0 && pixels <= MaxSourcePixels;

    internal static bool TryCreate(IReadOnlyList<BitmapSource> images, ImageCombineOptions options,
        [NotNullWhen(true)] out ImageCombineLayout? layout)
    {
        layout = null;
        int count = images.Count;
        if (count is < 2 or > MaximumImages || options.Gap is < 0 or > MaxGap
            || options.MatchWidth is < 1 or > MaxSide || options.MatchHeight is < 1 or > MaxSide
            || (options.MatchHeight.HasValue && (options.MatchWidth.HasValue || options.Arrangement != ImageArrangement.Horizontal))) return false;
        int columns = options.Arrangement switch
        {
            ImageArrangement.Vertical => 1,
            ImageArrangement.Horizontal => count,
            ImageArrangement.Grid => options.Columns,
            _ => 0,
        };
        if (columns < 1 || columns > count) return false;
        int rows = (count + columns - 1) / columns;
        var widths = new int[columns];
        var heights = new int[rows];
        var sizes = new (int Width, int Height)[count];
        long sourcePixels = 0;
        for (int i = 0; i < count; i++)
        {
            BitmapSource source = images[i];
            sourcePixels += (long)source.PixelWidth * source.PixelHeight;
            if (!CanRead(count, sourcePixels)) return false;
            long targetWidth = options.MatchHeight is int fixedHeight
                ? ((long)fixedHeight * source.PixelWidth + source.PixelHeight / 2) / source.PixelHeight
                : options.MatchWidth ?? source.PixelWidth;
            if (targetWidth > MaxSide) return false;
            int width = Math.Max(1, (int)targetWidth);
            long scaled = options.MatchHeight ?? ((long)width * source.PixelHeight + source.PixelWidth / 2) / source.PixelWidth;
            if (scaled > MaxSide) return false;
            int height = Math.Max(1, (int)scaled);
            sizes[i] = (width, height);
            widths[i % columns] = Math.Max(widths[i % columns], width);
            heights[i / columns] = Math.Max(heights[i / columns], height);
        }

        // Reserve a separate header above each image. No number covers a source pixel.
        int badge = options.Numbered ? Math.Clamp(widths.Min() / 12, 24, 96) : 0;
        int header = badge == 0 ? 0 : badge + Math.Max(4, badge / 6);
        for (int i = 0; i < columns; i++) widths[i] = Math.Max(widths[i], badge);
        int canvasWidth = widths.Sum() + options.Gap * (columns - 1);
        int canvasHeight = heights.Sum() + header * rows + options.Gap * (rows - 1);
        if (canvasWidth > MaxSide || canvasHeight > MaxSide
            || (long)canvasWidth * canvasHeight > MaxOutputPixels) return false;

        var document = new AnnotationDocument { CanvasWidth = canvasWidth, CanvasHeight = canvasHeight };
        var assets = new Dictionary<string, BitmapSource>(count, StringComparer.OrdinalIgnoreCase);
        int x = 0, y = 0;
        for (int i = 0; i < count; i++)
        {
            int column = i % columns;
            int row = i / columns;
            var (width, height) = sizes[i];
            BitmapSource source = images[i];
            string number = (i + 1).ToString(CultureInfo.InvariantCulture);
            string name = $"image-{number.PadLeft(2, '0')}.png";
            assets.Add(name, source);
            int left = x + (widths[column] - width) / 2;
            document.Add(new ImageAnnotation
            {
                AssetFileName = name, SourceWidth = source.PixelWidth, SourceHeight = source.PixelHeight,
                Rect = new RectD(left, y + header, width, height),
            });
            if (badge > 0)
                document.Add(new TextAnnotation
                {
                    IsStepNumber = true, Text = number, Rect = new RectD(Math.Min(left, x + widths[column] - badge), y, badge, badge),
                    FontSize = badge / 2d, Bold = true, HasOutline = false, Foreground = ColorRgba.White,
                    Background = ColorRgba.FromRgb(0x20, 0x38, 0x55),
                });
            x += widths[column] + options.Gap;
            if (column != columns - 1) continue;
            x = 0;
            y += heights[row] + header + options.Gap;
        }
        layout = new(document, assets);
        return true;
    }

    // A drawing references the source images. Changing a gap or moving an item
    // does not allocate another full-size result.
    internal DrawingImage Preview()
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, Document.CanvasWidth, Document.CanvasHeight));
            new AnnotationRenderer(AnnotationImageStore.FromDecoded(Assets)).Render(dc, Document, 1);
        }
        drawing.Freeze();
        var preview = new DrawingImage(drawing);
        preview.Freeze();
        return preview;
    }

    internal Task<ImageCombineResult> RenderAsync(bool editAfterSave) => StaThreadTask.RunAsync(() =>
    {
        // A 1-bit white base leaves every source independently editable, and does
        // not allocate a second 32-bit canvas just for the blank background.
        int width = Document.CanvasWidth, height = Document.CanvasHeight, stride = (width + 7) / 8;
        byte[] white = new byte[checked(stride * height)];
        Array.Fill(white, byte.MaxValue);
        var background = BitmapSource.Create(width, height, 96, 96, PixelFormats.BlackWhite, null, white, stride);
        background.Freeze();
        BitmapSource image = CaptureCommitService.Flatten(background, Document, Assets);
        return new ImageCombineResult(image, background, Document, Assets, editAfterSave);
    }, "MyCapture combine images");
}
