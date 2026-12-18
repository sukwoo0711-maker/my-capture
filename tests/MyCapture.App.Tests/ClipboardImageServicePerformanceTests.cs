using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Editing;
using MyCapture.App.Pinning;
using MyCapture.Platform.Imaging;
using Xunit;
using Xunit.Abstractions;
using OleTypes = System.Runtime.InteropServices.ComTypes;

namespace MyCapture.App.Tests;

/// <summary>Skips unless <c>MYCAPTURE_CLIPBOARD_PERF</c> is set; each case renders and encodes large pictures many times.</summary>
internal sealed class ClipboardPerfTheoryAttribute : TheoryAttribute
{
    public ClipboardPerfTheoryAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("MYCAPTURE_CLIPBOARD_PERF")))
            Skip = "Opt-in clipboard copy measurement: set MYCAPTURE_CLIPBOARD_PERF=1.";
    }
}

public sealed class ClipboardImageServicePerformanceTests(ITestOutputHelper output)
{
    [ClipboardPerfTheory]
    [InlineData(1920, 1080)]
    [InlineData(3840, 2160)]
    public void ReportsFirstRegionPngAndLegacyMaterialization(int width, int height) => StaTestHost.Run(() =>
    {
        const string url = "https://example.com/capture";
        var pixels = new byte[width * height * 4];
        var desk = new FormatConvertedBitmap(CreateFixture(width, height, true), PixelFormats.Bgr32, null, 0);
        desk.CopyPixels(pixels, width * 4, 0);
        var pngTimes = new List<double>();
        var dibTimes = new List<double>();
        var bitmapTimes = new List<double>();
        var sizes = new List<int>();
        for (int i = 0; i < 8; i++)
        {
            pixels[0] = (byte)i;
            var frame = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr32, null, pixels, width * 4);
            frame.Freeze();
            var start = Stopwatch.GetTimestamp();
            byte[] png = new CapturePng(frame, url).Encode(frame, url);
            var pngTime = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            double dibTime = MaterializeFormats(frame, png, useDib: true);
            double bitmapTime = MaterializeFormats(frame, png, useDib: false);
            if (i != 0)
            {
                pngTimes.Add(pngTime);
                dibTimes.Add(dibTime);
                bitmapTimes.Add(bitmapTime);
                sizes.Add(png.Length);
            }
            var decoded = ImageCodec.TryDecodePng(png)!;
            Assert.Equal(url, PngSourceUrlMetadata.TryReadSourceUrl(png));
            Assert.Equal((width, height), (decoded.PixelWidth, decoded.PixelHeight));
            // Bgr32's fourth byte is padding. Compare all three colour channels of every pixel.
            var actual = new byte[width * height * 3];
            var expected = new byte[actual.Length];
            new FormatConvertedBitmap(decoded, PixelFormats.Bgr24, null, 0).CopyPixels(actual, width * 3, 0);
            new FormatConvertedBitmap(frame, PixelFormats.Bgr24, null, 0).CopyPixels(expected, width * 3, 0);
            Assert.True(actual.AsSpan().SequenceEqual(expected));
        }
        output.WriteLine($"{width}x{height} median encode={pngTimes.Order().ElementAt(3):F2}ms " +
            $"bitmap={bitmapTimes.Order().ElementAt(3):F2}ms dib={dibTimes.Order().ElementAt(3):F2}ms size={sizes.Order().ElementAt(3)}");
    });

    // Force the WPF formats into the native representations used by OleFlushClipboard,
    // without touching the Windows clipboard or measuring other applications' retries.
    private static double MaterializeFormats(BitmapSource frame, byte[] png, bool useDib)
    {
        long start = Stopwatch.GetTimestamp();
        var data = new DataObject();
        using var stream = new MemoryStream(png, writable: false);
        data.SetData("PNG", stream);
        using var dib = useDib ? ClipboardImageService.CreateCaptureDib(frame) : null;
        if (dib is null) data.SetImage(frame);
        else data.SetData(DataFormats.Dib, dib, autoConvert: false);
        data.SetData(ClipboardProvenance.Format, Guid.NewGuid().ToString("N"), autoConvert: false);
        foreach (string format in data.GetFormats(false))
        {
            var request = new OleTypes.FORMATETC
            {
                cfFormat = unchecked((short)DataFormats.GetDataFormat(format).Id),
                dwAspect = OleTypes.DVASPECT.DVASPECT_CONTENT,
                lindex = -1,
                tymed = format == DataFormats.Bitmap ? OleTypes.TYMED.TYMED_GDI : OleTypes.TYMED.TYMED_HGLOBAL,
            };
            ((OleTypes.IDataObject)data).GetData(ref request, out var payload);
            try
            {
                Assert.NotEqual(IntPtr.Zero, payload.unionmember);
                Assert.Equal(request.tymed, payload.tymed);
            }
            finally { ReleaseStgMedium(ref payload); }
        }
        return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    [System.Runtime.InteropServices.DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref OleTypes.STGMEDIUM medium);

    [ClipboardPerfTheory]
    [InlineData(800, 400, false, false)]
    [InlineData(1600, 3000, false, false)]
    [InlineData(2400, 4000, true, false)]
    [InlineData(800, 400, false, true)]
    [InlineData(1600, 3000, false, true)]
    [InlineData(2400, 4000, true, true)]
    public void ReportsEncodingAndTimeToSingleInjectedWrite(int width, int height, bool table, bool cached) => StaTestHost.Run(() =>
    {
        const string sourceUrl = "https://example.com/specification";
        const string original = "exact\ttext\r\n";
        var first = new List<(double Encode, double Write, int Bytes)>();
        var repeat = new List<(double Encode, double Write, int Bytes)>();
        // Validate outside the measured interval. Some WPF glyphs have partial alpha
        // even over an opaque fill. The legacy bitmap deliberately uses a white matte.
        BitmapSource? expectedLegacy = null;
        byte[]? expectedPng = null;
        for (int sample = 0; sample < 7; sample++)
        {
            BitmapSource bitmap = CreateFixture(width, height, table);
            expectedLegacy = ImageCodec.FlattenOnto(bitmap, Colors.White);
            expectedPng = ImageCodec.EncodePng(bitmap, sourceUrl);
            using var cache = new ClipboardImageService.PngCache();
            first.Add(Copy(bitmap, cached ? cache : null));
            repeat.Add(Copy(bitmap, cached ? cache : null));
        }
        Report("first", first);
        Report("repeat", repeat);

        (double Encode, double Write, int Bytes) Copy(BitmapSource bitmap, ClipboardImageService.PngCache? cache)
        {
            double encodeMs = 0;
            double writeMs = 0;
            int bytes = 0;
            int writes = 0;
            long started = Stopwatch.GetTimestamp();
            Assert.True(ClipboardImageService.CopyImageWithTextAsync(bitmap, sourceUrl, original, data =>
            {
                writeMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                writes++;
                Assert.Equal(original, data.GetData(DataFormats.UnicodeText, autoConvert: false));
                var actual = Assert.IsAssignableFrom<BitmapSource>(data.GetData(DataFormats.Bitmap, autoConvert: false));
                Assert.True(actual.IsFrozen);
                Assert.Equal((width, height), (actual.PixelWidth, actual.PixelHeight));
                Assert.Equal(expectedLegacy!.Format, actual.Format);
                var block = new Int32Rect(0, 0, width, 1);
                byte[] actualRow = new byte[width * 4], expectedRow = new byte[width * 4];
                for (int row = 0; row < height; row++)
                {
                    block.Y = row;
                    expectedLegacy.CopyPixels(block, expectedRow, expectedRow.Length, 0);
                    actual.CopyPixels(block, actualRow, actualRow.Length, 0);
                    Assert.True(actualRow.AsSpan().SequenceEqual(expectedRow), $"Wrong white matte on row {row}");
                }
                var stream = Assert.IsAssignableFrom<Stream>(data.GetData("PNG", autoConvert: false));
                bytes = checked((int)stream.Length);
                using var encoded = new MemoryStream();
                stream.CopyTo(encoded);
                Assert.True(encoded.GetBuffer().AsSpan(0, bytes).SequenceEqual(expectedPng));
            }, encodePng: (image, url) =>
            {
                long encodeStarted = Stopwatch.GetTimestamp();
                byte[] png = ImageCodec.EncodePng(image, url);
                encodeMs = Stopwatch.GetElapsedTime(encodeStarted).TotalMilliseconds;
                bytes = png.Length;
                return png;
            }, pngCache: cache).GetAwaiter().GetResult());
            Assert.Equal(1, writes);
            return (encodeMs, writeMs, bytes);
        }

        void Report(string phase, List<(double Encode, double Write, int Bytes)> samples)
        {
            output.WriteLine(FormattableString.Invariant(
                $"{width}x{height} {(table ? "table" : "code")} cached={cached} {phase}: n={samples.Count}; encode_ms={samples.Select(s => s.Encode).Order().ElementAt(3):F3}; write_ms={samples.Select(s => s.Write).Order().ElementAt(3):F3}; png_bytes={samples.Select(s => s.Bytes).Order().ElementAt(3)}"));
        }
    });

    private static BitmapSource CreateFixture(int width, int height, bool table)
    {
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawRectangle(table ? Brushes.White : new SolidColorBrush(Color.FromRgb(30, 30, 30)), null,
                new Rect(0, 0, width, height));
            var font = new Typeface(table ? "Segoe UI" : "Consolas");
            var gridPen = new Pen(Brushes.LightGray, 1);
            for (int row = 0, y = 16; y < height; row++, y += table ? 32 : 24)
            {
                if (table)
                {
                    if (row % 2 == 0) dc.DrawRectangle(Brushes.AliceBlue, null, new Rect(0, y - 8, width, 32));
                    dc.DrawLine(gridPen, new Point(0, y - 8), new Point(width, y - 8));
                    for (int x = 8; x < width; x += 180)
                    {
                        DrawText($"R{row:D3} C{x / 180:D2} = {row * 17 + x}", x, y, Brushes.Black);
                        dc.DrawLine(gridPen, new Point(x - 8, 0), new Point(x - 8, height));
                    }
                }
                else
                {
                    DrawText($"{row + 1,4}   public int Value{row} => items[{row % 13}].Count + {row * 7}; // specification", 16, y,
                        row % 3 == 0 ? Brushes.LightSkyBlue : row % 3 == 1 ? Brushes.LightGreen : Brushes.Gainsboro);
                }
            }
            void DrawText(string text, int x, int y, Brush brush) => dc.DrawText(new FormattedText(text,
                CultureInfo.InvariantCulture, FlowDirection.LeftToRight, font, 15, brush, 1), new Point(x, y));
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }
}
