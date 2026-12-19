using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Capture;

/// <summary>Reserve a slot at key-down, capture immediately and serialize only the writes.</summary>
internal sealed class CaptureSeries
{
    private Task _tail = Task.CompletedTask;
    private int _capacity = 3;
    internal int Pending { get; private set; }
    internal int Count { get; private set; }
    internal bool CanTake => Pending < _capacity && Count + Pending < 50;
    internal Task Drained => _tail;

    // A region grab produces one 32-bit bitmap. Keep at most 96 MiB of uncommitted
    // frames, or just one if a single large desktop exceeds that budget. The strip
    // cannot change area until the previous region's writes have drained.
    internal void SetArea(RectD area)
    {
        if (Pending != 0) throw new InvalidOperationException("Cannot change area during a capture.");
        double bytes = Math.Ceiling(area.Width) * Math.Ceiling(area.Height) * 4;
        _capacity = bytes > 0 && double.IsFinite(bytes)
            ? (int)Math.Clamp(96 * 1024 * 1024 / bytes, 1, 12) : 1;
    }

    internal bool TryTake(Func<Task<BitmapSource>> acquire, Func<BitmapSource, Task> persist, Action<Exception?> completed)
    {
        if (!CanTake) return false;
        Pending++;
        var previous = _tail;
        // Yield once before observing even synchronously completed input so tail is
        // installed before a notification can submit a new command.
        Task<BitmapSource> pixels;
        try { pixels = acquire(); }
        catch (Exception ex) { pixels = Task.FromException<BitmapSource>(ex); }
        _tail = DeliverAsync();
        return true;

        async Task DeliverAsync()
        {
            await Task.Yield();
            Exception? failure = null;
            try
            {
                await previous;
                await persist(await pixels);
                Count++;
            }
            catch (Exception ex) { failure = ex; }
            finally { Pending--; }
            completed(failure);
        }
    }
}

internal sealed class ContinuousCaptureWindow : Window
{
    private readonly CaptureSeries _series = new();
    private readonly TextBlock _status = new() { MinWidth = 196, Margin = new Thickness(6, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _next;
    private readonly Button _change;
    private readonly Func<RectD, Task<BitmapSource>> _grab;
    private readonly Func<Task<RectD?>> _select;
    private readonly Func<BitmapSource, uint, Task> _save;
    private readonly Action<Exception> _error;
    private RectD _area;
    private bool _changing;
    private bool _ending;
    private bool _excluded;
    private bool _closed;

    internal ContinuousCaptureWindow(RectD area, string shortcut, Func<RectD, Task<BitmapSource>> grab,
        Func<Task<RectD?>> select, Func<BitmapSource, uint, Task> save, Action<Exception> error)
    {
        _area = area;
        _series.SetArea(area);
        _grab = grab;
        _select = select;
        _save = save;
        _error = error;
        Title = UiText.Get("Batch.Series");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        ShowActivated = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        _status.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");
        _status.Cursor = Cursors.SizeAll;
        _status.MouseLeftButtonDown += (_, e) => { if (e.LeftButton == MouseButtonState.Pressed) DragMove(); };
        panel.Children.Add(_status);
        _next = BatchControls.Add(panel, UiText.Get("Batch.Next"), RequestCapture, true);
        if (!string.IsNullOrWhiteSpace(shortcut)) _next.Content += "  " + shortcut;
        _change = BatchControls.Add(panel, UiText.Get("Batch.Reset"), ChangeArea);
        BatchControls.Add(panel, UiText.Get("Batch.Done"), Close);
        Content = BatchControls.Bar(panel);
        SourceInitialized += (_, _) => _excluded = CaptureWindowExclusion.TryApply(this);
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Closed += (_, _) => _closed = true;
        Refresh();
    }

    internal Task Drained => _series.Drained;

    internal void First(BitmapSource image) => Submit(() => Task.FromResult(image));

    internal void RequestCapture()
    {
        if (SynchronizationContext.Current is not System.Windows.Threading.DispatcherSynchronizationContext)
        {
            _ = Dispatcher.InvokeAsync(RequestCapture);
            return;
        }
        if (!_next.IsEnabled || _changing || _ending || _closed) return;
        var area = _area;
        Submit(async () =>
        {
            // Older Windows versions may not support capture exclusion. Hide until the grab completes.
            if (!_excluded) Hide();
            try
            {
                if (!_excluded) await Task.Delay(110);
                return await _grab(area);
            }
            finally { if (!_excluded && !_closed && !_ending) Show(); }
        });
    }

    private void Submit(Func<Task<BitmapSource>> grab)
    {
        uint version = ClipboardWriter.GetVersion();
        if (!_series.TryTake(grab, image => _save(image, version), exception =>
        {
            if (exception is not null) _error(exception);
            Refresh();
            if (_ending && !_closed && _series.Pending == 0) Close();
        })) return;
        Refresh();
    }

    private void Refresh()
    {
        _change.IsEnabled = !_ending && !_changing && _series.Pending == 0;
        _next.IsEnabled = !_ending && !_changing && _series.CanTake && (_excluded || _series.Pending == 0);
        _status.Text = _series.Pending > 0 ? UiText.Get("Batch.Busy")
            : _series.Count >= 50 ? UiText.Get("Batch.Limit") : UiText.Format("Batch.Status", _series.Count, _area.Width, _area.Height);
    }

    private async void ChangeArea()
    {
        if (!_change.IsEnabled) return;
        _changing = true;
        Refresh();
        Hide();
        try
        {
            await Task.Delay(110);
            if (!_closed && await _select() is { } area)
            {
                _series.SetArea(area);
                _area = area;
            }
        }
        catch (Exception ex) { _error(ex); }
        finally
        {
            _changing = false;
            if (!_closed && !Dispatcher.HasShutdownStarted) { Refresh(); Show(); }
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_series.Pending > 0 && !Dispatcher.HasShutdownStarted)
        {
            _ending = true;
            e.Cancel = true;
            Refresh();
        }
        base.OnClosing(e);
    }
}
