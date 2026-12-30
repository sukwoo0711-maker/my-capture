using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using MyCapture.App.Capture;
using MyCapture.Core.Capture;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// A window whose page the wheel scrolls smoothly, on a clock of its own. What it shows is known to the
/// pixel at every moment, and so is the picture that a scrolling capture has to make of it.
/// </summary>
/// <param name="pageRows">How long the page is.</param>
/// <param name="layers">What the window shows.</param>
internal sealed class ScrolledWindow(int pageRows, params ScrollLayer[] layers)
    : IAdvancedCaptureEnvironment, ILiveScrollSurface, IScrollInputSink
{
    private const int Width = ScrollPainter.Width;
    private const int Height = ScrollPainter.Height;
    private const int Stride = Width * ScrollFrame.BytesPerPixel;
    private static readonly IntPtr Handle = new(1);
    private static readonly RectD Region = new(-2100, 25, Width, Height);

    private readonly List<(int At, int Rows)> _seen = [];
    private ScrollFrame? _painted;

    public Dispatcher ScrollDispatcher { get; } = Dispatcher.CurrentDispatcher;

    // The window.

    internal Scroller Page { get; } = new(pageRows, Height);

    /// <summary>Parts of the window that take the wheel for themselves while they can scroll.</summary>
    internal Box[] Boxes { get; init; } = [];

    internal int RowsPerNotch { get; init; } = 100;

    /// <summary>Milliseconds from a turn of the wheel to the first movement.</summary>
    internal int Answer { get; init; } = 20;

    /// <summary>Milliseconds that a movement takes.</summary>
    internal int Glide { get; init; } = 100;

    /// <summary>Milliseconds that a movement halts for halfway.</summary>
    internal int Halt { get; init; }

    /// <summary>Before this time the window answers nothing.</summary>
    internal int WakesAt { get; set; }

    /// <summary>The window answers only to the real wheel.</summary>
    internal bool TakesNoMessages { get; init; }

    /// <summary>Milliseconds until the window has drawn again. After one notch it drops all others until then.</summary>
    internal int Redraw { get; init; }

    /// <summary>Milliseconds until the window has noticed that the pointer is back. It drops the real wheel until then.</summary>
    internal int Notices { get; init; } = 20;

    /// <summary>Milliseconds that what lit up under the pointer needs to go out again.</summary>
    internal int Dim { get; init; } = 80;

    /// <summary>Milliseconds until <see cref="Painted"/> has what came into view.</summary>
    internal int PaintsLate { get; init; }

    /// <summary>The first row that a slow computer has not painted yet.</summary>
    internal int Painted => _seen.Where(seen => seen.At <= Now - PaintsLate).Select(seen => seen.Rows).DefaultIfEmpty(Height).Max();

    /// <summary>Runs every five milliseconds.</summary>
    internal Action? OnTick { get; set; }

    // The desktop around it.

    /// <summary>Where the user pointed.</summary>
    internal (int X, int Y) Pointer { get; init; } = (Width / 2, Height / 2);

    /// <summary>Where another window lies over this one.</summary>
    internal Func<int, int, bool> IsCovered { get; init; } = (_, _) => false;

    public int WheelLines { get; init; } = 3;

    /// <summary>The scale of the display.</summary>
    internal double Scale { get; init; } = 1;

    internal bool CannotLook { get; init; }

    /// <summary>Where something takes the wheel and does nothing with it.</summary>
    internal Func<int, int, bool> Swallows { get; init; } = (_, _) => false;

    /// <summary>When the user holds a key with which the wheel zooms.</summary>
    internal Func<int, bool> HoldsKey { get; init; } = _ => false;

    /// <summary>When the user moves the mouse over the window.</summary>
    internal Func<int, bool> MovesMouse { get; init; } = _ => false;

    /// <summary>The turn of the wheel that the window no longer takes.</summary>
    internal int RefusedTurn { get; init; }

    internal Action? OnLook { get; set; }
    internal Action? OnRead { get; set; }

    // What the capture did.

    /// <summary>Milliseconds since the capture began.</summary>
    internal int Now { get; private set; }

    /// <summary>Where the wheel turned and how far; up is negative.</summary>
    internal List<(int X, int Y, int Notches)> Turns { get; } = [];

    /// <summary>When the wheel turned last.</summary>
    internal int TurnedAt { get; private set; }

    /// <summary>Whether the capture turns the real wheel, with the pointer over the window.</summary>
    public bool HasPointer { get; private set; }

    /// <summary>How often the capture gave the pointer back.</summary>
    internal int PointerReturns { get; private set; }
    internal int PointerUncovers { get; private set; }

    // When the window last saw the pointer, and when it came back.
    private int _pointedAt;
    private int _pointedFrom = int.MinValue / 2;
    private bool _isPointerHidden;

    internal int Looks { get; private set; }
    internal int SampleMilliseconds { get; init; }

    private sealed class WindowClock(ScrolledWindow window) : TimeProvider
    {
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => window.Now;
    }

    /// <summary>When the whole view was read, and where the page was.</summary>
    internal List<(int At, int Top)> Reads { get; } = [];

    internal AdvancedSelection? Opened { get; private set; }

    /// <summary>What the log keeps of the end of the capture.</summary>
    internal Dictionary<string, object?> Ended { get; } = [];

    internal CaptureOutcome Run(ScrollStitchOptions? options = null, int maxFrames = 120,
        CancellationToken cancellation = default, CancellationToken finish = default)
    {
        var service = new AdvancedCaptureService(this, new LastRegionStore(() => 10), this, new EndLog(Ended), Delay, new WindowClock(this));
        var target = new ScrollCaptureTarget(Handle, 0, Region, new PointD(Region.Left + Pointer.X, Region.Top + Pointer.Y));
        Task<CaptureOutcome> capture = service.CaptureScrollingAsync(Handle, Region, options ?? ScrollStitchOptions.Default,
            maxFrames, cancellation, target, finish);
        var pump = new DispatcherFrame();
        var timeout = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Send, (_, _) => pump.Continue = false, ScrollDispatcher);
        _ = capture.ContinueWith(_ => pump.Continue = false, TaskScheduler.Default);
        Dispatcher.PushFrame(pump);
        timeout.Stop();
        Assert.True(capture.IsCompleted, "The capture did not end.");
        return capture.GetAwaiter().GetResult();
    }

    /// <summary>The opened picture is the one that this window would show if it were this tall.</summary>
    internal void AssertPicture(int rows, params ScrollLayer[] shown) => AssertPart(rows, 0, Width, shown);

    /// <summary>The same for the columns from <paramref name="left"/> to before <paramref name="right"/>.</summary>
    internal void AssertPart(int rows, int left, int right, params ScrollLayer[] shown)
    {
        BitmapSource bitmap = Assert.IsType<AdvancedSelection>(Opened).Frame.Bitmap;
        Assert.Equal((Width, rows), (bitmap.PixelWidth, bitmap.PixelHeight));
        Assert.Equal(PixelFormats.Bgra32, bitmap.Format);
        Assert.True(bitmap.IsFrozen);
        byte[] actual = new byte[Stride * rows];
        bitmap.CopyPixels(actual, Stride, 0);
        byte[] expected = ScrollPainter.Paint(0, rows, shown.Length > 0 ? shown : layers).Pixels;
        int first = left * ScrollFrame.BytesPerPixel, length = (right - left) * ScrollFrame.BytesPerPixel;
        for (int row = 0; row < rows; row++)
        {
            int same = expected.AsSpan(row * Stride + first, length).CommonPrefixLength(actual.AsSpan(row * Stride + first, length));
            Assert.True(same == length, $"The picture differs at column {left + same / ScrollFrame.BytesPerPixel} of row {row}.");
        }
    }

    private Task Delay(TimeSpan delay, CancellationToken token)
    {
        ScrollDispatcher.VerifyAccess();
        token.ThrowIfCancellationRequested();
        for (int end = Now + (int)delay.TotalMilliseconds; Now < end;)
        {
            Now += 5;
            Page.Advance(Now, Glide);
            foreach (Box box in Boxes) box.Content.Advance(Now, Glide);
            _seen.Add((Now, Page.Top + Height));
            OnTick?.Invoke();
            if (MovesMouse(Now)) MovePointer();
            if (!_isPointerHidden) _pointedAt = Now;
        }

        _painted = null;
        return Task.CompletedTask;
    }

    private byte[] Paint() => (_painted ??= ScrollPainter.Paint(Page.Top, Height, layers)).Pixels;

    // The input.

    public bool TargetMatches(IntPtr targetWindow, PointD screenPoint) => targetWindow == Handle
        && !IsCovered((int)(screenPoint.X - Region.Left), (int)(screenPoint.Y - Region.Top));

    public bool ScrollDown(IntPtr targetWindow, PointD screenPoint, int notches)
    {
        ScrollDispatcher.VerifyAccess();
        Assert.False(IsModifierDown || IsPointerInUse);
        Assert.True(Region.Contains(screenPoint) && TargetMatches(targetWindow, screenPoint));
        int x = (int)(screenPoint.X - Region.Left), y = (int)(screenPoint.Y - Region.Top);
        bool isDropped = Turns.Count > 0 && Now - TurnedAt < Redraw;
        Turns.Add((x, y, notches));
        if (Turns.Count == RefusedTurn) return false;
        TurnedAt = Now;
        // The real wheel turns what is under the pointer.
        if (HasPointer) MovePointer();
        isDropped |= HasPointer && Now - _pointedFrom < Notices;
        if (isDropped || Swallows(x, y) || (TakesNoMessages && !HasPointer)) return true;
        if (Redraw > 0) notches = Math.Sign(notches);
        Scroller content = Boxes.FirstOrDefault(box => box.Contains(x, y, Page.Top) && box.Content.HasRoom(notches))?.Content ?? Page;
        int at = Math.Max(Now + Answer, WakesAt), rows = notches * RowsPerNotch, half = Halt > 0 ? rows / 2 : 0;
        if (half != 0) content.Turn(at, half);
        content.Turn(half != 0 ? at + Glide + Halt : at, rows - half);
        return true;
    }

    public bool TurnsOneByOne => Redraw > 0;

    public bool IsModifierDown => HoldsKey(Now);

    public bool IsPointerInUse => HasPointer && MovesMouse(Now);

    public bool TakePointer(IntPtr targetWindow)
    {
        ScrollDispatcher.VerifyAccess();
        Assert.Equal(Handle, targetWindow);
        return !HasPointer && (HasPointer = true);
    }

    public bool ShowPointer(IntPtr targetWindow, PointD screenPoint)
    {
        ScrollDispatcher.VerifyAccess();
        Assert.True(TargetMatches(targetWindow, screenPoint));
        if (!HasPointer || !_isPointerHidden) return false;
        MovePointer();
        return true;
    }

    public bool HidePointer(IntPtr targetWindow)
    {
        ScrollDispatcher.VerifyAccess();
        Assert.Equal(Handle, targetWindow);
        return MovesMouse(Now) || (!_isPointerHidden && (_isPointerHidden = true));
    }

    /// <summary>The user moves the pointer a little, and the window sees it again.</summary>
    internal void MovePointer()
    {
        if (_isPointerHidden) _pointedFrom = Now;
        (_isPointerHidden, _pointedAt) = (false, Now);
    }

    internal bool IsLitUp => Now - _pointedAt < Dim;

    /// <summary>The row of the page that the pointer is over is in another colour.</summary>
    internal void LightUp(ScrollPainter window, int top)
    {
        if (window.Rows == Height && IsLitUp) window.Fill(0, (Pointer.Y + top) / 24 * 24 - top, Width, 24, 0xFFC8DCF0);
    }

    public void UncoverPointer()
    {
        PointerUncovers++;
        MovePointer();
    }

    public void ReturnPointer()
    {
        PointerReturns++;
        MovePointer();
    }

    // The screen.

    public void CaptureScrollSample(RectD bounds, byte[] pixels, int stride)
    {
        ScrollDispatcher.VerifyAccess();
        Looks++;
        OnLook?.Invoke();
        if (SampleMilliseconds > 0) _ = Delay(TimeSpan.FromMilliseconds(SampleMilliseconds), CancellationToken.None);
        if (CannotLook) throw new InvalidOperationException("The screen cannot be read.");
        Assert.Equal((Region.Left, Region.Width, Stride), (bounds.Left, bounds.Width, stride));
        Assert.True(bounds.Top >= Region.Top && bounds.Bottom <= Region.Bottom);
        Paint().AsSpan((int)(bounds.Top - Region.Top) * Stride, (int)bounds.Height * Stride).CopyTo(pixels);
    }

    public BitmapSource CaptureRegion(RectD screenBounds)
    {
        ScrollDispatcher.VerifyAccess();
        Assert.Equal(Region, screenBounds);
        OnRead?.Invoke();
        Reads.Add((Now, Page.Top));
        byte[] pixels = (byte[])Paint().Clone();
        // As in a picture of the desktop, the high byte has no meaning.
        for (int index = 3; index < pixels.Length; index += 4) pixels[index] = 0;
        var bitmap = BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgr32, null, pixels, Stride);
        bitmap.Freeze();
        return bitmap;
    }

    public WindowUnderCursor? WindowAt(PointD point) => new(Handle, Region, "A window");
    public PointD CursorPosition => Region.Center;
    public double? ScaleAt(RectD screenBounds) => screenBounds == Region ? Scale : null;
    public bool CanOpenEditor => true;

    public bool OpenEditor(AdvancedSelection selection)
    {
        ScrollDispatcher.VerifyAccess();
        Assert.Null(Opened);
        Opened = selection;
        return true;
    }

    public RectD? ResolveRepeatRegion(RegionHistoryEntry entry) => null;
    public FrozenFrame CaptureMonitorUnderCursor() => throw new NotSupportedException();
    public FrozenFrame CaptureScreenRegion(RectD bounds) => throw new NotSupportedException();

    /// <summary>Content that the wheel moves: the page, or what is in a box.</summary>
    internal sealed class Scroller(int rows, int view)
    {
        private readonly Queue<(int At, int Rows)> _turns = new();
        private int _from;
        private int _to;
        private int _began;

        /// <summary>How long the content is. More of it may load.</summary>
        internal int Rows { get; set; } = rows;

        /// <summary>The row that is at the top now.</summary>
        internal int Top { get; private set; }

        internal int End => Math.Max(0, Rows - view);

        internal bool HasRoom(int notches) => notches > 0 ? _to < End : _to > 0;

        internal void Turn(int at, int rows) => _turns.Enqueue((at, rows));

        internal void Advance(int now, int glide)
        {
            while (_turns.TryPeek(out var turn) && turn.At <= now)
            {
                (_from, _to, _began) = (Top, Math.Clamp(_to + turn.Rows, 0, End), turn.At);
                _turns.Dequeue();
            }

            // Slower towards its end, as in browsers.
            double left = Math.Clamp(1 - (now - _began) / Math.Max(1.0, glide), 0, 1);
            Top = _to - (int)Math.Round((_to - _from) * left * left);
        }
    }

    /// <summary>A box that scrolls by itself. It goes with the page, or keeps its place in the window.</summary>
    internal sealed class Box(int left, int row, int width, int height, int rows, bool stays = false)
    {
        internal Scroller Content { get; } = new(rows, height);

        internal bool Contains(int x, int y, int top) =>
            x >= left && x < left + width && y >= Place(top) && y < Place(top) + height;

        /// <summary>Every row of its content is different.</summary>
        internal void Paint(ScrollPainter window, int top)
        {
            window.Fill(left - 2, Place(top) - 2, width + 4, height + 4, 0xFF808890);
            for (int line = 0; line < height; line++) window.Picture(left, Place(top) + line, width, 1, Content.Top + line);
        }

        /// <summary>Lines of text, most of which end well before the box does.</summary>
        internal void PaintText(ScrollPainter window, int top)
        {
            window.Fill(left - 2, Place(top) - 2, width + 4, height + 4, 0xFFB0B4BC);
            window.Fill(left, Place(top), width, height, 0xFFFFFFFF);
            for (int line = 0; line * 20 < rows; line++)
            {
                int at = line * 20 + 5 - Content.Top;
                if (at >= 0 && at + 10 <= height && line % 7 != 5)
                    window.Text(left + 12, Place(top) + at, 64000 + line, (width - 40) / 8 * (3 + line * 5 % 6) / 8);
            }
        }

        private int Place(int top) => stays ? row : row - top;
    }

    private sealed class EndLog(Dictionary<string, object?> ended) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Assert.Null(exception);
            if (state is not IReadOnlyList<KeyValuePair<string, object?>> values || values.All(value => value.Key != "End")) return;
            Assert.Empty(ended);
            foreach (var (name, value) in values)
                if (name != "{OriginalFormat}") ended.Add(name, value);
        }
    }
}
