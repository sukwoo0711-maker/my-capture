using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MyCapture.App.Gallery;

internal sealed partial class ImageCombineDialog : Window
{
    private sealed record SourceItem(int Index, BitmapSource Source)
    {
        public string Label => UiText.Format("Combine.Image", Index);
        public string Dimensions => $"{Source.PixelWidth} × {Source.PixelHeight}";
        public string AccessibleName => $"{Label}, {Dimensions}";
    }

    private readonly ObservableCollection<SourceItem> _items = [];
    internal ListRowDrag RowDrag { get; }
    private ImageCombineLayout? _layout;
    private bool _rendering;
    private bool _closed;
    internal ImageCombineResult? Result { get; private set; }
    internal bool IsModeless { get; private set; }

    /// <summary>
    /// Opens it as an ordinary window: pins, the library and the next capture keep working beside it.
    /// <see cref="Result"/> holds the choice once it has closed.
    /// </summary>
    internal void ShowModeless()
    {
        IsModeless = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowInTaskbar = true;
        Show();
    }

    // IsCancel closes only a modal dialog.
    private void OnCancel(object sender, RoutedEventArgs e)
    {
        if (IsModeless) Close();
    }

    internal ImageCombineDialog(string title, IReadOnlyList<BitmapSource> images)
    {
        InitializeComponent();
        RowDrag = new ListRowDrag(Order, MoveRow) { CanDrag = () => !_rendering };
        Closed += (_, _) => RowDrag.Drop();
        Title = title;
        Width = Math.Min(Width, Math.Max(MinWidth, SystemParameters.WorkArea.Width - 32));
        Height = Math.Min(Height, Math.Max(MinHeight, SystemParameters.WorkArea.Height - 32));
        Closed += (_, _) => _closed = true;
        if (images.Count is < 2 or > ImageCombineLayout.MaximumImages
            || !ImageCombineLayout.CanRead(images.Count, images.Sum(i => (long)i.PixelWidth * i.PixelHeight)))
        {
            SettingsPanel.IsEnabled = false;
            ShowIssue(InputLimit);
            return;
        }

        foreach (var source in images)
        {
            BitmapSource image = source;
            if (!image.IsFrozen) { image = source.Clone(); image.Freeze(); }
            _items.Add(new SourceItem(_items.Count + 1, image));
        }
        Columns.Text = ((int)Math.Ceiling(Math.Sqrt(images.Count))).ToString(CultureInfo.InvariantCulture);
        WidthPixels.Text = images.Max(item => item.PixelWidth).ToString(CultureInfo.InvariantCulture);
        HeightPixels.Text = images.Max(item => item.PixelHeight).ToString(CultureInfo.InvariantCulture);
        Order.ItemsSource = _items;
        Order.SelectionChanged += (_, _) =>
        {
            MoveUp.IsEnabled = Order.SelectedIndex > 0;
            MoveDown.IsEnabled = Order.SelectedIndex >= 0 && Order.SelectedIndex < _items.Count - 1;
        };
        Order.SelectedIndex = 0;
        if (_items.Count > 3) GridMode.IsChecked = true;
        foreach (var mode in new[] { VerticalMode, HorizontalMode, GridMode })
            mode.Checked += (_, _) => UpdatePreview();
        MatchWidth.Checked += (_, _) => MatchHeight.IsChecked = false;
        MatchHeight.Checked += (_, _) => MatchWidth.IsChecked = false;
        foreach (var option in new[] { MatchWidth, MatchHeight, Numbered })
        {
            option.Checked += (_, _) => UpdatePreview();
            option.Unchecked += (_, _) => UpdatePreview();
        }
        foreach (var field in new[] { Gap, Columns, WidthPixels, HeightPixels })
            field.TextChanged += (_, _) => UpdatePreview();
        DpiChanged += (_, _) => UpdateZoom();
        UpdatePreview();
    }

    internal static string InputLimit => UiText.Format("Combine.InputLimit", ImageCombineLayout.MaximumImages,
        ImageCombineLayout.MaxSourcePixels / 1_000_000);

    private void OnMove(object sender, RoutedEventArgs e) => Move(ReferenceEquals(sender, MoveUp) ? -1 : 1);

    private void OnOrderKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Alt) return;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is not (Key.Up or Key.Down)) return;
        Move(key == Key.Up ? -1 : 1);
        e.Handled = true;
    }

    private void Move(int delta) => MoveRow(Order.SelectedIndex, Order.SelectedIndex + delta);

    private bool MoveRow(int from, int to)
    {
        if (from < 0 || to < 0 || to >= _items.Count) return false;
        _items.Move(from, to);
        Order.SelectedIndex = to;
        MoveUp.IsEnabled = to > 0;
        MoveDown.IsEnabled = to < _items.Count - 1;
        Order.ScrollIntoView(_items[to]);
        if (Order.IsKeyboardFocusWithin && Order.ItemContainerGenerator.ContainerFromIndex(to) is ListBoxItem row)
            row.Focus();
        UpdatePreview();
        return true;
    }

    private static bool Number(TextBox field, int minimum, int maximum, out int value) =>
        int.TryParse(field.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value)
        && value >= minimum && value <= maximum;

    private void UpdatePreview()
    {
        if (_rendering) return;
        ImageArrangement mode = GridMode.IsChecked == true ? ImageArrangement.Grid
            : HorizontalMode.IsChecked == true ? ImageArrangement.Horizontal : ImageArrangement.Vertical;
        bool horizontal = mode == ImageArrangement.Horizontal;
        HeightRow.Visibility = horizontal ? Visibility.Visible : Visibility.Collapsed;
        // Keep the reordering buttons in view at the default window height.
        Order.Height = horizontal ? 140 : 188;
        int columns = 1, width = 0, height = 0;
        if (!Number(Gap, 0, ImageCombineLayout.MaxGap, out int gap))
        {
            ShowIssue(UiText.Format("Combine.InvalidGap", ImageCombineLayout.MaxGap));
            return;
        }
        if (mode == ImageArrangement.Grid && !Number(Columns, 1, _items.Count, out columns))
        {
            ShowIssue(UiText.Format("Combine.InvalidColumns", _items.Count));
            return;
        }
        if (MatchWidth.IsChecked == true && !Number(WidthPixels, 1, ImageCombineLayout.MaxSide, out width))
        {
            ShowIssue(UiText.Format("Combine.InvalidWidth", ImageCombineLayout.MaxSide));
            return;
        }
        if (mode == ImageArrangement.Horizontal && MatchHeight.IsChecked == true
            && !Number(HeightPixels, 1, ImageCombineLayout.MaxSide, out height))
        {
            ShowIssue(UiText.Format("Combine.InvalidHeight", ImageCombineLayout.MaxSide));
            return;
        }
        var options = new ImageCombineOptions(mode, columns, gap, width > 0 ? width : null,
            Numbered.IsChecked == true, height > 0 ? height : null);
        if (!ImageCombineLayout.TryCreate(_items.Select(item => item.Source).ToArray(), options, out _layout))
        {
            ShowIssue(UiText.Format("Combine.OutputLimit", ImageCombineLayout.MaxSide, ImageCombineLayout.MaxOutputPixels / 1_000_000));
            return;
        }
        Picture.Source = _layout.Preview();
        Dimensions.Text = UiText.Format("Combine.Dimensions", _items.Count, _layout.Document.CanvasWidth, _layout.Document.CanvasHeight);
        Problem.Text = "";
        Save.IsEnabled = Edit.IsEnabled = ActualSize.IsEnabled = true;
        UpdateZoom();
    }

    private void ShowIssue(string message)
    {
        _layout = null;
        Picture.Source = null;
        Dimensions.Text = "";
        Problem.Text = message;
        Save.IsEnabled = Edit.IsEnabled = ActualSize.IsEnabled = false;
    }

    private void OnZoomClick(object sender, RoutedEventArgs e) => UpdateZoom();

    private void UpdateZoom()
    {
        if (_layout is null) return;
        bool actual = ActualSize.IsChecked == true;
        var dpi = VisualTreeHelper.GetDpi(Picture);
        Picture.Width = actual ? _layout.Document.CanvasWidth / dpi.DpiScaleX : double.NaN;
        Picture.Height = actual ? _layout.Document.CanvasHeight / dpi.DpiScaleY : double.NaN;
        PreviewViewport.HorizontalScrollBarVisibility = PreviewViewport.VerticalScrollBarVisibility =
            actual ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (_rendering || _layout is not { } layout) return;
        _rendering = true;
        Save.IsEnabled = Edit.IsEnabled = SettingsPanel.IsEnabled = false;
        Status.Text = UiText.Get("Combine.Rendering");
        try
        {
            ImageCombineResult result = await layout.RenderAsync(ReferenceEquals(sender, Edit));
            if (_closed) return;
            Result = result;
            if (IsModeless) Close();
            else DialogResult = true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (_closed) return;
            Status.Text = UiText.Get("Combine.Failed");
            _rendering = false;
            Save.IsEnabled = Edit.IsEnabled = SettingsPanel.IsEnabled = true;
        }
    }
}
