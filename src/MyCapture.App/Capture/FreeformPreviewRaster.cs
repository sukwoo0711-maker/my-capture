using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Runtime.InteropServices;
using MyCapture.App.Themes;
using MyCapture.Core.Settings;

namespace MyCapture.App.Capture;

/// <summary>STA-local selector artwork. Only frozen snapshots leave the rendering thread.</summary>
internal sealed class FreeformPreviewRaster
{
    private readonly Surface _chip = new(), _lens = new();
    private readonly TextBlock _label;
    private readonly NativeSelectorMagnifier _magnifier;
    private readonly Brush _panel;
    private readonly Pen _edge;
    private readonly TranslateTransform _inset = new();
    private uint[] _zoom = [];
    private (string Text, double Width, double Scale, bool Rounded) _lastChip;
    private BitmapSource? _chipPixels;

    internal FreeformPreviewRaster(IReadOnlyDictionary<string, Brush> palette, FontFamily uiFont,
        FontFamily monoFont, Brush reticle, int desktopWidth, int desktopHeight, CaptureGuideArea[] areas, double fallbackScale)
    {
        Brush surface = palette["CaptureGuide.ChipSurface"];
        _panel = NativeSelectorMagnifier.OpaquePanelBrush(surface, palette.GetValueOrDefault("Surface.Floating") ?? surface);
        _edge = new Pen(palette["CaptureGuide.ChipBorder"], 1);
        _label = new TextBlock
        {
            Style = null,
            FontFamily = uiFont,
            FontSize = TypeScale.Caption,
            FontWeight = FontWeights.SemiBold,
            Foreground = palette["CaptureGuide.Text"],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        System.Windows.Documents.Typography.SetNumeralAlignment(_label, FontNumeralAlignment.Tabular);
        _chip.Visual.Children.Add(_label);
        _magnifier = new NativeSelectorMagnifier(new Image { Style = null }, palette, uiFont, monoFont,
            reticle, _panel);
        _magnifier.Bind(desktopWidth, desktopHeight, areas, fallbackScale);
        RenderOptions.SetBitmapScalingMode(_lens.Visual, BitmapScalingMode.NearestNeighbor);
    }

    internal string? ColorReadout => _magnifier.ColorReadoutForTest;
    internal double MagnifierInset => _magnifier.ImageOffsetForTest.X;
    internal double MagnifierImageWidth => _magnifier.ImageSizeForTest.Width;

    internal BitmapSource SizeChip(string text, double dipWidth, double scale, bool rounded)
    {
        var key = (text, dipWidth, scale, rounded);
        if (_chipPixels is not null && key == _lastChip) return _chipPixels;

        Size size = _chip.Prepare(new Size(dipWidth, NativeSelectorChrome.ReadoutHeight), scale);
        using (DrawingContext dc = _chip.Visual.RenderOpen())
            DrawPanel(dc, size, scale, rounded ? NativeSelectorAnchor.Radius : 0);
        _label.Text = text;
        _label.Measure(size);
        _label.Arrange(new Rect(size));
        _label.UpdateLayout();
        _chipPixels = _chip.Snapshot();
        _lastChip = key;
        return _chipPixels;
    }

    internal BitmapSource Magnifier(double scale, bool rounded, int pointerX, int pointerY,
        int cropX, int cropY, int columns, int rows, byte[] sample, ColorFormat? format = null)
    {
        if (format.HasValue) _magnifier.Format = format.Value;
        _magnifier.ColorMode = format.HasValue;
        _magnifier.WindowRounded = rounded;
        _magnifier.Update(scale, pointerX, pointerY, cropX, cropY, columns, rows, sample);
        Size size = _lens.Prepare(_magnifier.LogicalSize, scale);
        _inset.X = _inset.Y = MagnifierInset;
        // RenderTargetBitmap can interpolate a DrawingContext image even with
        // NearestNeighbor set on the visual. Expand to device pixels before WPF
        // composites the reticle, so the displayed pixel matches the colour label.
        int edge = (int)Math.Round(MagnifierImageWidth * scale);
        int length = checked(edge * edge);
        if (_zoom.Length < length) _zoom = new uint[length];
        var pixels = MemoryMarshal.Cast<byte, uint>(sample);
        for (int row = 0; row < rows; row++)
        {
            int y = (row * edge + rows / 2) / rows;
            int nextY = ((row + 1) * edge + rows / 2) / rows;
            Span<uint> line = _zoom.AsSpan(y * edge, edge);
            int start = 0;
            for (int col = 0; col < columns; col++)
            {
                int end = ((col + 1) * edge + columns / 2) / columns;
                line[start..end].Fill(pixels[row * 15 + col] | 0xff000000);
                start = end;
            }
            for (int target = y + 1; target < nextY; target++)
                line.CopyTo(_zoom.AsSpan(target * edge, edge));
        }
        var source = BitmapSource.Create(edge, edge, 96 * scale, 96 * scale,
            PixelFormats.Pbgra32, null, _zoom, edge * 4);
        source.Freeze();
        using (DrawingContext dc = _lens.Visual.RenderOpen())
        {
            // The existing square adorner includes its own outline. A rounded HWND
            // normally gets its outer border and corners from DWM.
            if (rounded) DrawPanel(dc, size, scale, NativeSelectorMagnifier.ImageRadius + 3);
            else dc.DrawRectangle(_panel, null, new Rect(size));
            dc.PushTransform(_inset);
            dc.DrawImage(source, new Rect(_magnifier.ImageSizeForTest));
            _magnifier.DrawOverlay(dc);
            dc.Pop();
        }
        return _lens.Snapshot();
    }

    private void DrawPanel(DrawingContext dc, Size size, double scale, double radius)
    {
        double pixel = 1 / scale;
        _edge.Thickness = pixel;
        double innerRadius = Math.Max(0, radius - pixel / 2);
        dc.DrawRoundedRectangle(_panel, _edge, new Rect(pixel / 2, pixel / 2,
            Math.Max(0, size.Width - pixel), Math.Max(0, size.Height - pixel)), innerRadius, innerRadius);
    }

    // Reuse both the WPF render target and managed staging buffer. BitmapSource.Create
    // copies the pixels, so a pending native paint can still consume the previous frame.
    private sealed class Surface
    {
        internal DrawingVisual Visual { get; } = new();
        private RenderTargetBitmap? _target;
        private byte[] _pixels = [];
        private double _scale;

        internal Size Prepare(Size dip, double scale)
        {
            int width = Math.Max(1, (int)Math.Ceiling(dip.Width * scale - 0.0001));
            int height = Math.Max(1, (int)Math.Ceiling(dip.Height * scale - 0.0001));
            if (_target is null || _target.PixelWidth != width || _target.PixelHeight != height || _scale != scale)
            {
                if (_scale != scale) VisualTreeHelper.SetRootDpi(Visual, new DpiScale(scale, scale));
                _scale = scale;
                _target = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                int length = checked(width * height * 4);
                if (_pixels.Length < length) _pixels = GC.AllocateUninitializedArray<byte>(length);
            }
            else _target.Clear();
            return new Size(width / scale, height / scale);
        }

        internal BitmapSource Snapshot()
        {
            var target = _target!;
            target.Render(Visual);
            int stride = target.PixelWidth * 4;
            target.CopyPixels(_pixels, stride, 0);
            var result = BitmapSource.Create(target.PixelWidth, target.PixelHeight, target.DpiX, target.DpiY,
                PixelFormats.Pbgra32, null, _pixels, stride);
            result.Freeze();
            return result;
        }
    }
}
