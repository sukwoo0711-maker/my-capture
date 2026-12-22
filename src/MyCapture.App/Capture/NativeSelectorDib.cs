using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Diagnostics;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;

namespace MyCapture.App.Capture;

/// <summary>One display DIB, never a WPF visual/image source. Its original pixels remain immutable.</summary>
internal sealed class NativeSelectorDib : IDisposable
{
    private BitmapSource? _source;
    private readonly FrameSection? _section;
    private readonly NativeSelectorPixels _pixels;
    private IntPtr _previous;
    private bool _initialized;
    private IReadOnlyList<NativeSelectorStamp> _stamps = [];
    private NativeSelectorStamp? _anchorStamp;
    // Allocated only after entering freeform. Signed fan-triangle windings let a new point
    // change only its closing triangle, including when a stroke crosses itself.
    private int[]? _freeformWinding;
    private FreeformPixelCache? _freeformSource;
    private bool _freeform;
    private bool _freeformSubtract;
    private uint _freeformEdge;
    internal IntPtr Bitmap { get; private set; }
    internal IntPtr Dc { get; private set; }
    internal IntPtr Bits { get; private set; }
    internal int Width { get; }
    internal int Height { get; }
    internal int Stride { get; }
    internal int ByteLength { get; }
    internal Int32Rect Reveal { get; private set; }
    internal bool IsDisposed { get; private set; }
    internal long PixelsUpdated { get; private set; }
    internal long PixelsDimmedInPlace { get; private set; }
    internal int InitializeCount => _initialized ? 1 : 0;

    /// <param name="section">
    /// The memory the frame was grabbed into, when the grab kept it. It becomes this display and is freed with
    /// it: the pixels are already there, so nothing is allocated or copied before they can be dimmed.
    /// </param>
    internal NativeSelectorDib(BitmapSource source, SolidColorBrush dimmer, bool deferPixels = false, FrameSection? section = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(dimmer);
        _section = section;
        Width = source.PixelWidth;
        Height = source.PixelHeight;
        Stride = checked(Width * 4);
        ByteLength = checked(Stride * Height);
        _source = source.Format == PixelFormats.Bgr32 ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgr32, null, 0);
        if (!_source.IsFrozen) _source.Freeze();
        _pixels = new NativeSelectorPixels(dimmer.Color,
            (int)Math.Round(dimmer.Color.A * Math.Clamp(dimmer.Opacity, 0, 1)));
        try
        {
            Dc = NativeSelectorInterop.CreateCompatibleDC(IntPtr.Zero);
            if (Dc == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (section is not null)
            {
                if (section.IsInvalid || section.IsClosed || section.Width != Width || section.Height != Height)
                    throw new ArgumentException("The grab's memory does not hold this frame.", nameof(section));
                Bitmap = section.DangerousGetHandle();
                Bits = section.Bits;
            }
            else
            {
                var info = new NativeSelectorInterop.BitmapInfo
                {
                    Size = 40, Width = Width, Height = -Height, Planes = 1, BitCount = 32,
                };
                Bitmap = NativeSelectorInterop.CreateDIBSection(Dc, ref info, 0, out IntPtr bits, IntPtr.Zero, 0);
                Bits = bits;
                if (Bitmap == IntPtr.Zero || Bits == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            _previous = NativeSelectorInterop.SelectObject(Dc, Bitmap);
            if (_previous == IntPtr.Zero || _previous == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
            if (!deferPixels) InitializePixels();
        }
        catch { Dispose(); throw; }
    }

    // The owning STA creates all GDI objects. Only the immutable source read and raw pixel fill
    // may run on a worker; its owner joins that task before paint, mutation, or disposal.
    internal void InitializePixels()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_initialized) throw new InvalidOperationException("The DIB pixels are already initialized.");
        var whole = new Int32Rect(0, 0, Width, Height);
        SelectorTimeline.Mark?.Invoke("native-dib-copy-start");
        if (_section is null) _source!.CopyPixels(whole, Bits, ByteLength, Stride);
        SelectorTimeline.Mark?.Invoke("native-dib-copy-complete");
        _ = DimRows(whole);
        SelectorTimeline.Mark?.Invoke("native-dib-dim-complete");
        PixelsUpdated += (long)Width * Height;
        _initialized = true;
    }

    /// <summary>
    /// Moves the revealed rectangle and returns the damaged regions. Runs for every pointer sample of a
    /// drag, so the returned list is reused: it is valid until the next call.
    /// </summary>
    internal IReadOnlyList<Int32Rect> SetReveal(Int32Rect rectangle)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        Int32Rect previous = Reveal;
        Int32Rect next = NativeSelectorDirtyRegions.Clip(rectangle, Width, Height);
        int pixelRegions = NativeSelectorDirtyRegions.Changed(previous, next, Width, Height, _revealDamage);
        Reveal = next;
        // The old and new frame must be invalidated, but only the symmetric difference
        // changes the DIB. The frame itself is drawn on the window after BitBlt.
        if (pixelRegions == 0) return _revealDamage;
        // Finish reads by the previous BitBlt before writing the DIB directly.
        _ = NativeSelectorInterop.GdiFlush();
        for (int index = 0; index < pixelRegions; index++)
        {
            Int32Rect region = _revealDamage[index];
            if (CanDimInPlace(region, previous, next)) DimInPlace(region);
            else
            {
                Update(region);
                CompositeStamps(region);
            }
        }
        return _revealDamage;
    }

    /// <summary>
    /// Shows another picture of the same moment, which differs only inside <paramref name="changed"/>, and
    /// returns the pixels to paint again.
    /// </summary>
    internal Int32Rect ReplaceSource(BitmapSource source, Int32Rect changed)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (source.PixelWidth != Width || source.PixelHeight != Height || source.Format != PixelFormats.Bgr32 || !source.IsFrozen)
            throw new ArgumentException("The picture does not fit this display.", nameof(source));
        _source = source;
        if (_freeformSource is not null) _freeformSource = new FreeformPixelCache(source);
        changed = NativeSelectorDirtyRegions.Clip(changed, Width, Height);
        if (changed.Width == 0 || changed.Height == 0) return Int32Rect.Empty;
        _ = NativeSelectorInterop.GdiFlush();
        Update(changed);
        CompositeStamps(changed);
        return changed;
    }

    private readonly List<Int32Rect> _revealDamage = new(16);

    /// <summary>
    /// Pixels inside the previous reveal are the source made opaque (stamps aside), and the dimmer reads
    /// only their colour channels, so a region that only stops being revealed can be dimmed where it is.
    /// This skips re-reading the frozen frame for it: when a drag starts over a highlighted window, the
    /// whole window (millions of pixels) goes dark in the first pointer sample. Freeform rewrites pixels
    /// by its own winding, so a selector that used it always copies from the source.
    /// </summary>
    private bool CanDimInPlace(Int32Rect region, Int32Rect previous, Int32Rect next) =>
        _initialized && !_freeform && _freeformWinding is null
        && Contains(previous, region) && !Intersects(next, region);

    private void DimInPlace(Int32Rect region)
    {
        long pixels = (long)region.Width * region.Height;
        if (DimRows(region)) PixelsDimmedInParallel += pixels;
        PixelsUpdated += pixels;
        PixelsDimmedInPlace += pixels;
        // Stamp pixels are not the source: refresh just their overlap from the frame and composite again.
        for (int index = 0; index < _stamps.Count; index++) RestoreStampOverlap(region, _stamps[index].Bounds);
        if (_anchorStamp is { } anchor) RestoreStampOverlap(region, anchor.Bounds);
    }

    /// <summary>
    /// The first frame dims the whole desktop, and a drag that starts over a maximized window highlight
    /// dims three to five million pixels in its first pointer sample: twenty megabytes read and written
    /// again, which one core cannot do inside a frame however wide its vectors are, because it never
    /// reaches the memory bandwidth several cores do. Bands of whole rows are independent, so above this
    /// many pixels they run on the pool. Every ordinary pointer sample stays far below it (the moving
    /// border strips are a few thousand pixels), keeping the frequent path on the calling thread with
    /// nothing allocated.
    /// </summary>
    private const long ParallelDimPixels = 1 << 18;

    /// <summary>Pixels a reveal change dimmed across the cores; the first frame is not counted.</summary>
    internal long PixelsDimmedInParallel { get; private set; }

    /// <summary>Dims the pixels of <paramref name="region"/> where they are; true when several cores did it.</summary>
    private bool DimRows(Int32Rect region)
    {
        if ((long)region.Width * region.Height >= ParallelDimPixels && Environment.ProcessorCount > 2)
        {
            DimRowsInParallel(region);
            return true;
        }
        DimBand(Bits, Stride, region.X * 4, region.Width, _pixels, region.Y, region.Y + region.Height);
        return false;
    }

    private void DimRowsInParallel(Int32Rect region)
    {
        // More bands than cores: the loop's own partitioner hands them out as workers free up, so one
        // core taken by something else on this machine delays the pass by a band, not by its share.
        int bands = Math.Min(Environment.ProcessorCount * 4, Math.Max(2, region.Height / 16));
        int rows = (region.Height + bands - 1) / bands;
        IntPtr bits = Bits;
        int stride = Stride, left = region.X * 4, width = region.Width, top = region.Y;
        int bottom = region.Y + region.Height;
        NativeSelectorPixels pixels = _pixels;
        _ = Parallel.For(0, bands, band =>
            DimBand(bits, stride, left, width, pixels, top + band * rows, Math.Min(bottom, top + band * rows + rows)));
    }

    private static unsafe void DimBand(IntPtr bits, int stride, int left, int width,
        NativeSelectorPixels pixels, int first, int last)
    {
        for (int y = first; y < last; y++) pixels.Dim(new Span<uint>((byte*)bits + y * stride + left, width));
    }

    private void RestoreStampOverlap(Int32Rect region, Int32Rect stamp)
    {
        int left = Math.Max(region.X, stamp.X), top = Math.Max(region.Y, stamp.Y);
        int right = Math.Min(region.X + region.Width, stamp.X + stamp.Width);
        int bottom = Math.Min(region.Y + region.Height, stamp.Y + stamp.Height);
        if (right <= left || bottom <= top) return;
        var overlap = new Int32Rect(left, top, right - left, bottom - top);
        Update(overlap);
        CompositeStamps(overlap);
    }

    private static bool Contains(Int32Rect outer, Int32Rect inner) =>
        outer.Width > 0 && outer.Height > 0 && inner.X >= outer.X && inner.Y >= outer.Y
        && inner.X + inner.Width <= outer.X + outer.Width && inner.Y + inner.Height <= outer.Y + outer.Height;

    private static bool Intersects(Int32Rect a, Int32Rect b) =>
        a.Width > 0 && a.Height > 0 && b.Width > 0 && b.Height > 0
        && a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;

    internal void BeginFreeform()
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_freeformWinding is null) _freeformWinding = new int[checked(Width * Height)];
        else Array.Clear(_freeformWinding);
        _freeformSource ??= new FreeformPixelCache(_source!);
        _freeform = true;
        _freeformSubtract = false;
        _freeformEdge = 0;
    }

    internal void SetFreeformDraft(FreeformMask? mask, bool subtract, uint edge, Int32Rect dirty)
    {
        if (mask is null) { EndFreeform(dirty); return; }
        BeginFreeform();
        FreeformWinding.Seed(_freeformWinding!, Width, mask);
        _freeformSubtract = subtract;
        _freeformEdge = 0xff000000u | ((edge & 255) << 16) | (edge & 0xff00) | ((edge >> 16) & 255);
        _ = NativeSelectorInterop.GdiFlush();
        Update(dirty);
        CompositeStamps(dirty);
    }

    internal void EndFreeform(Int32Rect dirty)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        _freeform = false;
        Reveal = Int32Rect.Empty;
        dirty = NativeSelectorDirtyRegions.Clip(dirty, Width, Height);
        if (dirty.Width == 0 || dirty.Height == 0) return;
        _ = NativeSelectorInterop.GdiFlush();
        Update(dirty);
        CompositeStamps(dirty);
    }

    /// <summary>
    /// Append the signed triangle between the first, previous and new point. Only runs whose
    /// nonzero membership changed are recopied. The overlay batches repaint damage by frame.
    /// Half-open centre samples match the winding fill without allocating a geometry or mask.
    /// </summary>
    internal void AppendFreeformTriangle(PointD first, PointD previous, PointD next, bool erase = false)
    {
        if (!_freeform || _freeformWinding is null) return;
        double cross = (previous.X - first.X) * (next.Y - first.Y) - (next.X - first.X) * (previous.Y - first.Y);
        if (cross == 0) return;
        int direction = cross > 0 ? FreeformWinding.Step : -FreeformWinding.Step;
        if (erase) direction = -direction;
        int top = Math.Clamp((int)Math.Ceiling(Math.Min(first.Y, Math.Min(previous.Y, next.Y)) - 0.5), 0, Height);
        int bottom = Math.Clamp((int)Math.Ceiling(Math.Max(first.Y, Math.Max(previous.Y, next.Y)) - 0.5), 0, Height);
        // Plain changed spans contain only source pixels or the dimmer. A
        // seeded mask, a stamp or the anchor may have replaced those pixels.
        bool plain = _freeformEdge == 0 && _stamps.Count == 0;
        Int32Rect stamp = _anchorStamp?.Bounds ?? Int32Rect.Empty;
        // PaintTo flushes the BitBlt before it returns. Between paints only the
        // CPU writes this DIB, including the sequence of triangles on rewind.
        for (int y = top; y < bottom; y++)
        {
            double left = double.PositiveInfinity, right = double.NegativeInfinity;
            TriangleIntersection(first, previous, y + 0.5, ref left, ref right);
            TriangleIntersection(previous, next, y + 0.5, ref left, ref right);
            TriangleIntersection(next, first, y + 0.5, ref left, ref right);
            if (!(left < right)) continue;
            int start = Math.Clamp((int)Math.Ceiling(left - 0.5), 0, Width);
            int end = Math.Clamp((int)Math.Ceiling(right - 0.5), 0, Width);
            if (start >= end) continue;
            if (plain && (y < stamp.Y || y >= stamp.Y + stamp.Height || end <= stamp.X || start >= stamp.X + stamp.Width))
            {
                UpdatePlainFreeformSpan(start, y, end, direction);
                continue;
            }
            int changedStart = -1;
            for (int x = start; x < end; x++)
            {
                int offset = y * Width + x;
                int before = _freeformWinding[offset];
                int after = before + direction;
                _freeformWinding[offset] = after;
                bool changed = FreeformWinding.Inside(before, _freeformSubtract) != FreeformWinding.Inside(after, _freeformSubtract);
                if (changed && changedStart < 0) changedStart = x;
                else if (!changed && changedStart >= 0)
                {
                    UpdateFreeformRun(changedStart, y, x);
                    changedStart = -1;
                }
            }
            if (changedStart >= 0) UpdateFreeformRun(changedStart, y, end);
        }
    }

    private unsafe void UpdatePlainFreeformSpan(int start, int y, int end, int direction)
    {
        // After a winding step, only 0 -> direction and -direction -> 0
        // change membership. Adjacent pixels can cross in opposite directions.
        Span<int> winding = _freeformWinding!.AsSpan(y * Width + start, end - start);
        Span<uint> row = new((byte*)Bits + y * Stride + start * 4, end - start);
        int i = 0;
        while (i < winding.Length)
        {
            int before = winding[i];
            winding[i] += direction;
            int first = i++;
            if (before != 0 && before != -direction) continue;
            while (i < winding.Length && winding[i] == before) winding[i++] += direction;
            Span<uint> run = row[first..i];
            if (before == 0)
            {
                _freeformSource!.CopyRow(start + first, y, run);
                NativeSelectorPixels.MakeOpaque(run);
            }
            else
            {
                // The DIB still holds the undimmed source. No tile lookup or
                // second read of the desktop is necessary on the return sweep.
                _pixels.Dim(run);
                PixelsDimmedInPlace += run.Length;
            }
            PixelsUpdated += run.Length;
        }
    }

    private static void TriangleIntersection(PointD a, PointD b, double y, ref double left, ref double right)
    {
        if (!((a.Y <= y && b.Y > y) || (b.Y <= y && a.Y > y))) return;
        double x = a.X + (y - a.Y) * (b.X - a.X) / (b.Y - a.Y);
        left = Math.Min(left, x);
        right = Math.Max(right, x);
    }

    private unsafe void UpdateFreeformRun(int x, int y, int end)
    {
        var dirty = new Int32Rect(x, y, end - x, 1);
        var row = new Span<uint>((byte*)Bits + y * Stride + x * 4, dirty.Width);
        _freeformSource!.CopyRow(x, y, row);
        PaintFreeformRow(row, _freeformWinding!.AsSpan(y * Width + x, dirty.Width));
        PixelsUpdated += dirty.Width;
        CompositeStamps(dirty);
    }

    private void PaintFreeformRow(Span<uint> row, ReadOnlySpan<int> winding)
    {
        int run = 0;
        while (run < row.Length)
        {
            bool inside = FreeformWinding.Inside(winding[run], _freeformSubtract);
            int end = run + 1;
            while (end < row.Length && FreeformWinding.Inside(winding[end], _freeformSubtract) == inside) end++;
            if (inside)
            {
                NativeSelectorPixels.MakeOpaque(row[run..end]);
                if (_freeformEdge != 0)
                    for (int i = run; i < end; i++)
                        if ((winding[i] & FreeformWinding.Edge) != 0) row[i] = _freeformEdge;
            }
            else _pixels.Dim(row[run..end]);
            run = end;
        }
    }

    internal IReadOnlyList<Int32Rect> SetStamps(IReadOnlyList<NativeSelectorStamp> stamps)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_stamps.SequenceEqual(stamps)) return [];
        foreach (NativeSelectorStamp stamp in stamps) stamp.Validate();
        Int32Rect[] dirty = _stamps.Concat(stamps).Select(stamp => NativeSelectorDirtyRegions.Clip(stamp.Bounds, Width, Height))
            .Where(rect => rect.Width > 0 && rect.Height > 0).Distinct().ToArray();
        _stamps = stamps.ToArray();
        _ = NativeSelectorInterop.GdiFlush();
        foreach (Int32Rect region in dirty) { Update(region); CompositeStamps(region); }
        return dirty;
    }

    private unsafe void CompositeStamps(Int32Rect dirty)
    {
        for (int index = 0; index < _stamps.Count; index++) CompositeStamp(dirty, _stamps[index]);
        if (_anchorStamp is { } anchor) CompositeStamp(dirty, anchor);
    }

    internal IReadOnlyList<Int32Rect> SetAnchorStamp(NativeSelectorStamp? stamp)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (ReferenceEquals(_anchorStamp, stamp)) return [];
        stamp?.Validate();
        Int32Rect previous = _anchorStamp?.Bounds ?? Int32Rect.Empty;
        _anchorStamp = stamp;
        Int32Rect next = stamp?.Bounds ?? Int32Rect.Empty;
        Int32Rect[] dirty = new[] { previous, next }
            .Select(rect => NativeSelectorDirtyRegions.Clip(rect, Width, Height))
            .Where(rect => rect.Width > 0 && rect.Height > 0).Distinct().ToArray();
        _ = NativeSelectorInterop.GdiFlush();
        foreach (Int32Rect region in dirty) { Update(region); CompositeStamps(region); }
        return dirty;
    }

    private unsafe void CompositeStamp(Int32Rect dirty, NativeSelectorStamp stamp)
    {
            Int32Rect box = stamp.Bounds;
            int left = Math.Max(dirty.X, box.X), top = Math.Max(dirty.Y, box.Y);
            int right = Math.Min(dirty.X + dirty.Width, box.X + box.Width);
            int bottom = Math.Min(dirty.Y + dirty.Height, box.Y + box.Height);
            for (int y = top; y < bottom; y++)
            {
                byte* destination = (byte*)Bits + y * Stride;
                for (int x = left; x < right; x++)
                {
                    int sourceOffset = ((y - box.Y) * box.Width + x - box.X) * 4;
                    int alpha = stamp.Pixels[sourceOffset + 3];
                    for (int channel = 0; channel < 3; channel++)
                        destination[x * 4 + channel] = (byte)Math.Min(255, stamp.Pixels[sourceOffset + channel]
                            + (destination[x * 4 + channel] * (255 - alpha) + 127) / 255);
                    destination[x * 4 + 3] = 255;
                }
            }
    }

    private unsafe void Update(Int32Rect region)
    {
        int offset = checked(region.Y * Stride + region.X * 4);
        _source!.CopyPixels(region, Bits + offset, ByteLength - offset, Stride);
        for (int y = region.Y; y < region.Y + region.Height; y++)
        {
            var row = new Span<uint>((byte*)Bits + y * Stride + region.X * 4, region.Width);
            if (_freeform && _freeformWinding is { } winding)
            {
                PaintFreeformRow(row, winding.AsSpan(y * Width + region.X, region.Width));
                continue;
            }
            if (y < Reveal.Y || y >= Reveal.Y + Reveal.Height || Reveal.Width == 0)
            {
                _pixels.Dim(row);
                continue;
            }
            int left = Math.Clamp(Reveal.X - region.X, 0, region.Width);
            int right = Math.Clamp(Reveal.X + Reveal.Width - region.X, 0, region.Width);
            _pixels.Dim(row[..left]);
            NativeSelectorPixels.MakeOpaque(row[left..right]);
            _pixels.Dim(row[right..]);
        }
        PixelsUpdated += (long)region.Width * region.Height;
    }

    public void Dispose()
    {
        if (IsDisposed) return;
        IsDisposed = true;
        _ = NativeSelectorInterop.GdiFlush();
        if (_previous != IntPtr.Zero && _previous != new IntPtr(-1) && Dc != IntPtr.Zero)
            _ = NativeSelectorInterop.SelectObject(Dc, _previous);
        if (_section is { } section) section.Dispose();
        else if (Bitmap != IntPtr.Zero) _ = NativeSelectorInterop.DeleteObject(Bitmap);
        if (Dc != IntPtr.Zero) _ = NativeSelectorInterop.DeleteDC(Dc);
        // GDI can batch object deletion too; close must finish releasing the large backing store.
        _ = NativeSelectorInterop.GdiFlush();
        Bitmap = Dc = Bits = _previous = IntPtr.Zero;
        _source = null;
        _freeformWinding = null;
        _freeformSource = null;
        _stamps = [];
        _anchorStamp = null;
    }
}

/// <summary>A bounded, premultiplied BGRA chrome image, never a desktop-sized WPF bitmap.</summary>
internal sealed record NativeSelectorStamp(Int32Rect Bounds, byte[] Pixels)
{
    internal void Validate()
    {
        if (Bounds.Width < 1 || Bounds.Height < 1 || Pixels.Length != checked(Bounds.Width * Bounds.Height * 4))
            throw new ArgumentException("Invalid chrome stamp dimensions.");
    }
}
