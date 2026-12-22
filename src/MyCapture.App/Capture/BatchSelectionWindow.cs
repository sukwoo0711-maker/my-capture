using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using MyCapture.App.Themes;
using MyCapture.Core.Primitives;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Display;

namespace MyCapture.App.Capture;

internal static class BatchControls
{
    internal static Button Add(Panel panel, string label, Action pressed, bool primary = false)
    {
        var button = new Button
        {
            Content = label, Margin = new Thickness(3, 0, 3, 0),
            MinHeight = 34, Padding = new Thickness(12, 4, 12, 4)
        };
        button.SetResourceReference(FrameworkElement.StyleProperty, primary ? "Button.Primary" : "Button.Compact");
        button.Click += (_, _) => pressed();
        panel.Children.Add(button);
        return button;
    }

    internal static Border Bar(Panel panel)
    {
        var bar = new Border { Child = panel, CornerRadius = new CornerRadius(9), Padding = new Thickness(8),
            BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Left };
        bar.SetResourceReference(Border.BackgroundProperty, "Surface.Floating");
        bar.SetResourceReference(Border.BorderBrushProperty, "Border.Subtle");
        return bar;
    }
}

/// <summary>Reuses the selector's frozen frame. No second desktop read or per-area screen grab.</summary>
internal sealed class BatchSelectionWindow : Window
{
    private readonly FrozenFrame _frame;
    private readonly BatchRegions _regions;
    private readonly Canvas _ink = new() { Background = Brushes.Transparent, Cursor = Cursors.Cross };
    private readonly Border _bar;
    private readonly TextBlock _count = new() { Margin = new Thickness(7, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _accept;
    private readonly Button? _combine;
    private readonly TextBlock _hint = new()
        { Margin = new Thickness(7, 6, 5, 2), FontSize = TypeScale.Caption, TextWrapping = TextWrapping.Wrap };
    private readonly string _guide;
    private readonly RectD _monitor;
    private bool _bottom;
    private bool _leaving;
    internal IReadOnlyList<RectD> Areas => _regions.Areas;
    internal bool Combine { get; private set; }
    internal BatchRegions Regions => _regions;

    internal BatchSelectionWindow(FrozenFrame frame, bool single, bool abortOnFocusLoss = true)
    {
        _frame = frame;
        var bounds = frame.ScreenBounds;
        _regions = new BatchRegions(bounds, single);
        _monitor = MonitorEnumerator.GetFromCursor().WorkArea.ClampTo(bounds);
        if (_monitor.IsEmpty) _monitor = bounds;
        var scale = MonitorEnumerator.GetFromPoint(bounds.TopLeft).ScaleFactor;
        Title = UiText.Get(single ? "Batch.Series" : "Batch.Many");
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Topmost = true;
        ShowInTaskbar = false;
        StandardWindowTheme.ApplyFloatingText(this);
        Left = bounds.Left / scale;
        Top = bounds.Top / scale;
        Width = bounds.Width / scale;
        Height = bounds.Height / scale;
        SourceInitialized += (_, _) => PhysicalWindowPositioner.PlaceTopmost(new WindowInteropHelper(this).Handle, bounds);
        var focus = new SelectorFocus();
        Deactivated += (_, _) =>
        {
            if (_ink.IsMouseCaptured) _ink.ReleaseMouseCapture();
            if (abortOnFocusLoss && IsVisible)
                focus.CheckLater(Dispatcher, () => IsVisible, NativeSelectorInterop.GetForegroundWindow,
                    new WindowInteropHelper(this).Handle, null, Close);
        };
        var root = new Grid { ClipToBounds = true };
        var background = new Image { Source = frame.Bitmap, Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(background, BitmapScalingMode.NearestNeighbor);
        root.Children.Add(background);
        root.Children.Add(_ink);

        var info = new StackPanel { Orientation = Orientation.Horizontal };
        KeyboardNavigation.SetTabNavigation(info, KeyboardNavigationMode.Cycle);
        _count.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");
        info.Children.Add(_count);
        BatchControls.Add(info, UiText.Get("Batch.Undo"), () => { _regions.Undo(); Redraw(); });
        if (!single) _combine = BatchControls.Add(info, UiText.Get("Batch.Combine"), () => Confirm(true));
        _accept = BatchControls.Add(info, single ? UiText.Get("Batch.Start") : UiText.Get("Batch.Separate"), () => Confirm(false), true);
        BatchControls.Add(info, UiText.Get("Batch.Cancel"), Close);
        _guide = UiText.Get(single ? "Batch.SingleHint" : "Batch.Hint");
        KoreanWordWrap.Show(_hint, _guide);
        _hint.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");
        AutomationProperties.SetLiveSetting(_hint, AutomationLiveSetting.Polite);
        var stack = new StackPanel();
        stack.Children.Add(info);
        stack.Children.Add(_hint);
        _bar = BatchControls.Bar(stack);
        var box = new Viewbox { Child = _bar, StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        root.Children.Add(box);
        Content = root;
        _bar.SizeChanged += (_, _) => PositionBar();
        _ink.SizeChanged += (_, _) => { Redraw(); PositionBar(); };
        _ink.MouseLeftButtonDown += (_, e) =>
        {
            if (!_ink.CaptureMouse()) return;
            _regions.Begin(Pixel(e.GetPosition(_ink)), 9 / ScaleX, Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
            Redraw();
        };
        _ink.MouseMove += (_, e) =>
        {
            if (!_ink.IsMouseCaptured) return;
            UpdateDrag(Pixel(e.GetPosition(_ink)));
        };
        _ink.MouseLeftButtonUp += (_, e) =>
        {
            if (!_ink.IsMouseCaptured) return;
            _regions.Update(Pixel(e.GetPosition(_ink)));
            _regions.End();
            _ink.ReleaseMouseCapture();
            Redraw();
        };
        _ink.LostMouseCapture += (_, _) =>
        {
            if (_regions.Preview is null) return;
            _regions.End(true);
            Redraw();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) { if (!e.IsRepeat) Leave(); }
            else if (e.Key == Key.F6 && Keyboard.Modifiers == ModifierKeys.None)
            {
                if (!e.IsRepeat) { _bottom = !_bottom; PositionBar(); }
            }
            else if (_ink.IsMouseCaptured) return;
            else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None &&
                     Keyboard.FocusedElement is Button { IsEnabled: true } button)
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            else if (e.Key == Key.Enter) Confirm(!single && Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
            else if (e.Key == Key.Delete) { _regions.Delete(); Redraw(); }
            else if (e.Key == Key.Back || e.Key == Key.Z && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            { _regions.Undo(); Redraw(); }
            else return;
            e.Handled = true;
        };
        Redraw();
    }

    /// <summary>
    /// Placing several regions is work that closing cannot bring back. The first Esc therefore only lets go
    /// of the selected one, and the guide says that the next Esc leaves.
    /// </summary>
    private void Leave()
    {
        if (_leaving || Areas.Count < 2) { Close(); return; }
        if (_ink.IsMouseCaptured) _ink.ReleaseMouseCapture();
        _regions.Deselect();
        Redraw();
        _leaving = true;
        // The shorter text must not move or shrink the bar under the pointer.
        _hint.MinWidth = _hint.ActualWidth;
        _hint.MinHeight = _hint.ActualHeight;
        KoreanWordWrap.Show(_hint, UiText.Get("Batch.EscapeHint"));
        (UIElementAutomationPeer.FromElement(_hint) ?? UIElementAutomationPeer.CreatePeerForElement(_hint))
            ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    internal void Confirm(bool combine)
    {
        if (!_accept.IsEnabled || combine && _combine?.IsEnabled != true) return;
        Combine = combine;
        DialogResult = true;
    }

    private double ScaleX => _ink.ActualWidth / _frame.ScreenBounds.Width;
    private double ScaleY => _ink.ActualHeight / _frame.ScreenBounds.Height;
    private PointD Pixel(Point p) => new(_frame.ScreenBounds.X + Math.Round(p.X / ScaleX),
        _frame.ScreenBounds.Y + Math.Round(p.Y / ScaleY));

    private void PositionBar()
    {
        if (ScaleX <= 0 || _bar.Parent is not Viewbox box) return;
        box.MaxWidth = Math.Max(1, _monitor.Width * ScaleX - 8);
        box.Margin = new Thickness((_monitor.Left - _frame.ScreenBounds.Left) * ScaleX
                + Math.Max(4, (_monitor.Width * ScaleX - _bar.ActualWidth) / 2),
            (_monitor.Top - _frame.ScreenBounds.Top) * ScaleY
                + (_bottom ? Math.Max(0, _monitor.Height * ScaleY - _bar.ActualHeight - 18) : 18), 0, 0);
    }

    // Each region has four visuals in drawing order. Pointer movement only
    // changes the bounds of the active one, even with 49 other regions.
    private readonly List<(Border Shadow, Border Outline, Border Label, Border Grip)> _visuals = [];

    internal void UpdateDrag(PointD point)
    {
        if (_regions.Preview is not { } previous) return;
        _regions.Update(point);
        if (_regions.Preview is { } next && next != previous)
            PositionRegion(next, _regions.DragIndex < 0 ? Areas.Count : _regions.DragIndex);
    }

    internal void Redraw()
    {
        if (_leaving)
        {
            // Going on with the regions takes the pending cancel back.
            _leaving = false;
            KoreanWordWrap.Show(_hint, _guide);
        }
        _ink.Children.Clear();
        _visuals.Clear();
        _accept.IsEnabled = Areas.Count > 0;
        if (_combine is not null) _combine.IsEnabled = Areas.Count > 1;
        _count.Text = UiText.Format("Batch.Count", Title, Areas.Count);
        for (int i = 0; i < Areas.Count; i++)
            Draw(_regions.DragIndex == i && _regions.Preview is { } moving ? moving : Areas[i], i);
        if (_regions.DragIndex < 0 && _regions.Preview is { } next) Draw(next, Areas.Count);
    }

    private void Draw(RectD area, int i)
    {
        var selection = TryFindResource("Text.SelectionBackground") as Brush ?? SystemColors.HighlightBrush;
        var selected = i == _regions.Selected || i == Areas.Count;
        Border Add(Border item)
        {
            item.IsHitTestVisible = false;
            _ink.Children.Add(item);
            return item;
        }
        var shadow = Add(new Border { BorderBrush = Brushes.Black,
            BorderThickness = new Thickness(1), Opacity = 0.65 });
        var outline = Add(new Border { BorderBrush = selected ? selection : Brushes.White,
            BorderThickness = new Thickness(selected ? 3 : 1) });
        var label = Add(new Border { Background = selection, Padding = new Thickness(6, 2, 6, 2),
            Child = new TextBlock { Text = (i + 1).ToString(System.Globalization.CultureInfo.CurrentCulture),
                Foreground = TryFindResource("Text.SelectionForeground") as Brush ?? SystemColors.HighlightTextBrush,
                FontWeight = FontWeights.SemiBold }
        });
        var grip = Add(new Border { Width = 11, Height = 11, Background = selection, BorderBrush = Brushes.White,
            BorderThickness = new Thickness(1) });
        _visuals.Add((shadow, outline, label, grip));
        PositionRegion(area, i);
    }

    private void PositionRegion(RectD area, int i)
    {
        var (shadow, outline, label, grip) = _visuals[i];
        double left = (area.Left - _frame.ScreenBounds.Left) * ScaleX;
        double top = (area.Top - _frame.ScreenBounds.Top) * ScaleY;
        double w = area.Width * ScaleX, h = area.Height * ScaleY;
        shadow.Width = w + 2;
        shadow.Height = h + 2;
        outline.Width = w;
        outline.Height = h;
        Place(shadow, left - 1, top - 1);
        Place(outline, left, top);
        Place(label, left + 1, top + 1);
        Place(grip, left + w - 5, top + h - 5);

        static void Place(Border item, double x, double y)
        {
            Canvas.SetLeft(item, x);
            Canvas.SetTop(item, y);
        }
    }
}
