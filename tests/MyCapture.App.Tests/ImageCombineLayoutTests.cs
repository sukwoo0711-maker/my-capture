using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class ImageCombineLayoutTests
{
    [Fact]
    public void MatchHeightRescalesProportionallyAndPreservesTheOriginals() => StaTestHost.Run(() =>
    {
        BitmapSource[] sources = [Solid(12, 8, Colors.Red), Solid(8, 10, Colors.Blue)];
        var options = new ImageCombineOptions(ImageArrangement.Horizontal, 2, 3, null, false, 20);
        Assert.True(ImageCombineLayout.TryCreate(sources, options, out var layout));
        Assert.Equal((49, 20), (layout.Document.CanvasWidth, layout.Document.CanvasHeight));
        Assert.Equal([new RectD(0, 0, 30, 20), new RectD(33, 0, 16, 20)],
            layout.Document.Items.OfType<ImageAnnotation>().Select(image => image.Rect));
        Assert.False(ImageCombineLayout.TryCreate(sources, options with { MatchWidth = 8 }, out _));
        Assert.False(ImageCombineLayout.TryCreate(sources, options with { MatchHeight = 32767 }, out _));
        Assert.Equal(8, sources[0].PixelHeight);
    });

    [Fact]
    public void EachLayout_KeepsSourceDimensionsAndOrder_WithOnlyInnerGaps() => StaTestHost.Run(() =>
    {
        BitmapSource[] sources = [Solid(12, 8, Colors.Red), Solid(8, 10, Colors.Blue), Solid(10, 4, Colors.Lime)];
        var options = new ImageCombineOptions(ImageArrangement.Vertical, 2, 3, null, false);
        Assert.True(ImageCombineLayout.TryCreate(sources, options, out var vertical));
        Assert.Equal((12, 28), (vertical.Document.CanvasWidth, vertical.Document.CanvasHeight));
        Assert.Equal([new RectD(0, 0, 12, 8), new RectD(2, 11, 8, 10), new RectD(1, 24, 10, 4)],
            vertical.Document.Items.OfType<ImageAnnotation>().Select(image => image.Rect));
        Assert.True(ImageCombineLayout.TryCreate(sources, options with { Arrangement = ImageArrangement.Horizontal }, out var horizontal));
        Assert.Equal((36, 10), (horizontal.Document.CanvasWidth, horizontal.Document.CanvasHeight));
        Assert.Equal([0d, 15d, 26d], horizontal.Document.Items.OfType<ImageAnnotation>().Select(item => item.Rect.X));
        Assert.True(ImageCombineLayout.TryCreate(sources, options with { Arrangement = ImageArrangement.Grid }, out var grid));
        Assert.Equal((23, 17), (grid.Document.CanvasWidth, grid.Document.CanvasHeight));
        Assert.Equal(new RectD(1, 13, 10, 4), ((ImageAnnotation)grid.Document.Items[2]).Rect);
        Assert.Equal(3, grid.Assets.Count);
        Assert.Equal(grid.Document.CanvasWidth, grid.Preview().Width);
        var result = grid.RenderAsync(editAfterSave: true).GetAwaiter().GetResult();
        Assert.True(result.EditAfterSave);
        Assert.True(result.Image.IsFrozen);
        Assert.True(result.Background.IsFrozen);
        Assert.Equal(Colors.Red, Pixel(result.Image, 4, 3));
        Assert.Equal(Colors.White, Pixel(result.Image, 13, 3));
        Assert.Equal(Colors.Blue, Pixel(result.Image, 20, 5));
        Assert.Equal(Colors.Lime, Pixel(result.Image, 4, 15));
        Assert.Equal(Colors.White, Pixel(result.Image, 20, 15));
        Assert.Equal(Colors.White, Pixel(result.Background, 4, 3));
        result.Document.Items.RemoveAt(0);
        var edited = CaptureCommitService.Flatten(result.Background, result.Document, result.Assets);
        Assert.Equal(Colors.White, Pixel(edited, 4, 3));
        Assert.Equal(Colors.Red, Pixel(sources[0], 4, 3));
        Assert.Equal(Colors.Blue, Pixel(edited, 20, 5));
    });

    [Fact]
    public void MatchWidth_ReordersAssets_AndStepNumbersNeverObscurePixels() => StaTestHost.Run(() =>
    {
        var first = Solid(60, 100, Colors.Red);
        var second = Solid(120, 60, Colors.Blue);
        var options = new ImageCombineOptions(ImageArrangement.Vertical, 1, 0, 90, true);
        Assert.True(ImageCombineLayout.TryCreate([second, first], options, out var layout));
        var layers = layout.Document.Items.OfType<ImageAnnotation>().ToArray();
        Assert.Same(second, layout.Assets[layers[0].AssetFileName]);
        Assert.Same(first, layout.Assets[layers[1].AssetFileName]);
        Assert.Equal((120, 60), (layers[0].SourceWidth, layers[0].SourceHeight));
        Assert.Equal(45, layers[0].Rect.Height);
        Assert.Equal(150, layers[1].Rect.Height);
        var labels = layout.Document.Items.OfType<TextAnnotation>().ToArray();
        Assert.Equal(["1", "2"], labels.Select(label => label.Text));
        Assert.All(labels, label => Assert.True(label.IsStepNumber));
        Assert.True(labels[0].Rect.Bottom <= layers[0].Rect.Top);
        Assert.True(labels[1].Rect.Top >= layers[0].Rect.Bottom && labels[1].Rect.Bottom <= layers[1].Rect.Top);
        var result = layout.RenderAsync(editAfterSave: false).GetAwaiter().GetResult();
        Assert.False(result.EditAfterSave);
        Assert.Equal(Colors.Blue, Pixel(result.Image, 42, (int)layers[0].Rect.Top + 3));
        Assert.Equal(Colors.Red, Pixel(result.Image, 42, (int)layers[1].Rect.Top + 3));
    });

    [Fact]
    public void OversizeOrInvalidLayoutsAreRejectedBeforeCreatingACanvas() => StaTestHost.Run(() =>
    {
        var source = Solid(2, 2, Colors.Red);
        var options = new ImageCombineOptions(ImageArrangement.Grid, 2, 0, null, false);
        Assert.False(ImageCombineLayout.TryCreate([source], options, out _));
        Assert.False(ImageCombineLayout.TryCreate([source, source], options with { Gap = -1 }, out _));
        Assert.False(ImageCombineLayout.TryCreate([source, source], options with { Columns = 3 }, out _));
        Assert.False(ImageCombineLayout.TryCreate([source, source], options with { MatchWidth = 9000 }, out _));
        Assert.False(ImageCombineLayout.TryCreate([source, source], options with { MatchWidth = 0 }, out _));
        Assert.False(ImageCombineLayout.TryCreate(Enumerable.Repeat(source, 51).ToArray(), options, out _));
        Assert.True(ImageCombineLayout.CanRead(50, ImageCombineLayout.MaxSourcePixels));
        Assert.False(ImageCombineLayout.CanRead(50, (long)ImageCombineLayout.MaxSourcePixels + 1));
    });

    private static BitmapSource Solid(int width, int height, Color color)
    {
        var packed = BitConverter.ToInt32(new byte[] { color.B, color.G, color.R, 255 });
        var source = BitmapSource.Create(width, height, 144, 144, PixelFormats.Bgra32, null,
            Enumerable.Repeat(packed, width * height).ToArray(), width * 4);
        source.Freeze();
        return source;
    }

    private static Color Pixel(BitmapSource source, int x, int y)
    {
        var bgra = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var bytes = new byte[4];
        bgra.CopyPixels(new Int32Rect(x, y, 1, 1), bytes, 4, 0);
        return Color.FromArgb(bytes[3], bytes[2], bytes[1], bytes[0]);
    }
}
