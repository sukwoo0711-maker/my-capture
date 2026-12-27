using MyCapture.App.Themes;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyCapture.Core.Localization;
using MyCapture.Core.Pin;
using MyCapture.Core.Primitives;
using MyCapture.Core.Themes;
using MyCapture.Ocr;

namespace MyCapture.App.Pinning;

/// <summary>A selectable projection of a pin's retained text; copying stays with the pin.</summary>
internal sealed class PinTextSelectionView : Grid
{
    private readonly string _original;
    private readonly bool _isCode;
    private readonly bool _isProse;
    private readonly PinCodeDocument? _code;
    private readonly int[] _characterStarts = [];
    private readonly int[] _characterEnds = [];
    private readonly PinTableSelection? _table;
    private readonly ClipboardRichTextRenderer.Selection? _richSelection;
    private readonly PinTableCellLayout? _tableLayout;
    private (Point Origin, double DpiX, double DpiY, double Horizontal, double Vertical, double Zoom)? _tableSnapKey;
    private readonly TextBlock? _tableLimit;
    private readonly Color _background;
    private (AppTheme Palette, Style Basis)? _scrollBarPalette;
    // Every theme application replaces the palette brushes, Surface.Base among them, and a Windows
    // contrast theme turning on or off re-applies the palette; the view then decides again whether
    // its scroll bars need the light palette.
    private static readonly DependencyProperty PaletteProperty = DependencyProperty.Register(
        "Palette", typeof(object), typeof(PinTextSelectionView),
        new PropertyMetadata(null, static (owner, _) => ((PinTextSelectionView)owner).ConfigureScrollBars()));
    private static readonly DependencyProperty FocusRingWidthProperty = DependencyProperty.Register(
        "FocusRingWidth", typeof(object), typeof(PinTextSelectionView),
        new PropertyMetadata(null, static (owner, e) => ((PinTextSelectionView)owner).OnFocusRingWidthChanged(e.NewValue)));
    // Taken from the empty margins at the right and below the text, which otherwise fills the pin exactly: a pin
    // whose size is rounded down to whole pixels must not get a scroll bar.
    internal const double ScrollSlackDip = 4;
    private readonly DispatcherTimer? _dragScrollTimer;
    private bool _allSelected;
    private int _anchorRow;
    private int _anchorColumn;
    private int _activeRow;
    private int _activeColumn;
    private bool _hasCellSelection;
    private bool _wholeRows, _wholeColumns;
    private bool _dragSelecting;
    private Point _dragPoint;
    private double _zoom = 1;
    private long _wheelDelta;

    internal PinTextSelectionView(OcrResult recognized, int pixelWidth, int pixelHeight)
    {
        _original = recognized.Text;
        Background = Brushes.Transparent;
        ClipToBounds = true;
        AutomationProperties.SetName(this, UiText.Get("Pin_SelectText"));
        CommandManager.AddPreviewCanExecuteHandler(this, OnPreviewCanExecute);
        CommandManager.AddPreviewExecutedHandler(this, OnPreviewExecuted);
        ImageSelection = new PinImageTextSelectionView(recognized, pixelWidth, pixelHeight);
        BindPinContextMenu(ImageSelection);
        Children.Add(ImageSelection);
    }

    internal PinImageTextSelectionView? ImageSelection { get; }

    internal PinTextSelectionView(PinContent content)
    {
        _original = content.OriginalText ?? throw new ArgumentException("The pin has no original text.", nameof(content));
        _isCode = content.TextStyle == PinTextStyle.Code;
        _code = _isCode ? content.CodeDocument : null;
        Color background = SampleBackground(content.Image);
        // Keep the rendered card's exact border colour. A spreadsheet's dark header pixel
        // does not describe the white grid behind the F2 scroll bars.
        if (content.Kind == PinContentKind.Table && content.TableLook?.Background is null && Luminance(background) <= 0.179) background = Colors.White;
        _background = background;
        var backgroundBrush = new SolidColorBrush(background);
        backgroundBrush.Freeze();
        Brush foreground = Luminance(background) > 0.179 ? Brushes.Black : Brushes.White;
        Background = backgroundBrush;
        ConfigureScrollBars();
        // Loaded also covers a parent whose implicit scroll bar style differs from the application's.
        Loaded += (_, _) => ConfigureScrollBars();
        SetResourceReference(PaletteProperty, "Surface.Base");
        ClipToBounds = true;
        AutomationProperties.SetName(this, UiText.Get("Pin_SelectText"));
        CommandManager.AddPreviewCanExecuteHandler(this, OnPreviewCanExecute);
        CommandManager.AddPreviewExecutedHandler(this, OnPreviewExecuted);

        if (content.Kind == PinContentKind.Table)
        {
            _table = new PinTableSelection(_original);
            _tableLayout = new PinTableCellLayout(_original, _table, content.TableLook);
            TableGrid = new DataGrid
            {
                Style = null,
                Background = backgroundBrush,
                Foreground = _tableLayout.Style.Ink,
                RowBackground = Brushes.Transparent,
                AlternatingRowBackground = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                GridLinesVisibility = DataGridGridLinesVisibility.None,
                CellStyle = PinTableCell.CreateCellStyle(_tableLayout.Style.Ink),
                RowStyle = PinTableCell.CreateRowStyle(),
                UseLayoutRounding = false,
                SnapsToDevicePixels = false,
                AutoGenerateColumns = false,
                IsReadOnly = true,
                CanUserAddRows = false,
                CanUserDeleteRows = false,
                CanUserReorderColumns = false,
                CanUserResizeRows = false,
                CanUserResizeColumns = false,
                CanUserSortColumns = false,
                HeadersVisibility = DataGridHeadersVisibility.None,
                SelectionUnit = DataGridSelectionUnit.Cell,
                SelectionMode = DataGridSelectionMode.Extended,
                ClipboardCopyMode = DataGridClipboardCopyMode.None,
                EnableRowVirtualization = true,
                EnableColumnVirtualization = true,
                FontFamily = ThemeFonts.Ui,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };
            ThemeFonts.ApplyText(TableGrid);
            VirtualizingPanel.SetVirtualizationMode(TableGrid, VirtualizationMode.Recycling);
            // The unthemed WPF template otherwise uses the OS's 17-DIP bars. The shared
            // app style uses 16 DIP; keep isolated hosts and the template's corner equal.
            TableGrid.Resources[SystemParameters.VerticalScrollBarWidthKey] = (double)ClipboardTextRenderer.TableMargin;
            TableGrid.Resources[SystemParameters.HorizontalScrollBarHeightKey] = (double)ClipboardTextRenderer.TableMargin;
            AutomationProperties.SetName(TableGrid, UiText.Get("Pin_SelectText"));
            BindPinContextMenu(TableGrid);
            var rows = _table.Rows.Select(row => Enumerable.Range(0, _table.ColumnCount)
                .Select(column => column < row.Count ? row[column] : string.Empty).ToArray()).ToArray();
            for (int column = 0; column < _table.ColumnCount; column++)
            {
                TableGrid.Columns.Add(new PinTableColumn(_tableLayout, column)
                {
                    DisplayIndex = column,
                    Width = _tableLayout.Widths[column],
                    IsReadOnly = true,
                });
            }
            TableGrid.ItemsSource = rows;
            TableGrid.PreviewMouseLeftButtonDown += OnTableMouseDown;
            TableGrid.PreviewMouseMove += OnTableMouseMove;
            TableGrid.PreviewMouseLeftButtonUp += OnTableMouseUp;
            TableGrid.LostMouseCapture += (_, _) => StopDragSelection();
            TableGrid.PreviewKeyDown += (_, e) =>
            {
                if (HandleTableNavigationKey(e.Key, Keyboard.Modifiers)) e.Handled = true;
            };
            _dragScrollTimer = new DispatcherTimer(DispatcherPriority.Input)
            {
                Interval = TimeSpan.FromMilliseconds(80),
            };
            _dragScrollTimer.Tick += (_, _) => ExtendSelectionTo(_dragPoint);
            Unloaded += (_, _) => StopDragSelection();
            SetResourceReference(FocusRingWidthProperty, "Focus.RingWidth");
            // The view places the cells, whose one-device-pixel lines depend on their pixel phase,
            // after a pass that moved them or drew unplaced ones: the first open, scrolling, zoom
            // and newly realised or recycled rows and columns.
            LayoutUpdated += OnTableLayoutUpdated;
            Loaded += (_, _) =>
            {
                LayoutUpdated -= OnTableLayoutUpdated;
                LayoutUpdated += OnTableLayoutUpdated;
            };
            Unloaded += (_, _) => LayoutUpdated -= OnTableLayoutUpdated;
            Children.Add(TableGrid);
            if (_table.IsTruncated)
            {
                RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                _tableLimit = new TextBlock
                {
                    Text = UiText.Format("Pin_SelectTextTableLimit", PinTableSelection.MaxRows, PinTableSelection.MaxColumns),
                    Foreground = foreground,
                    TextWrapping = TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                // The notice is interface text over the table, not part of the copied content.
                _tableLimit.SetResourceReference(TextBlock.FontFamilyProperty, "Font.Ui");
                ThemeFonts.ApplyText(_tableLimit);
                _tableLimit.ToolTip = _tableLimit.Text;
                AutomationProperties.SetHelpText(_tableLimit, _tableLimit.Text);
                SetRow(_tableLimit, 1);
                Children.Add(_tableLimit);
            }
        }
        else if (content.IsDocument)
        {
            if (content.RichDocument is { } source)
                _richSelection = ClipboardRichTextRenderer.Selection.Start(source, content.LayoutWidthDip);
            FlowDocument document = _richSelection?.Document ?? (content.RichDocument is { } formatted
                ? ClipboardRichTextRenderer.CreateDocument(formatted)
                : ClipboardMarkdownRenderer.CreateDocument(_original, content.MermaidResults));
            // The picture's own width and lines, also while a scroll bar covers part of the right margin.
            if (_richSelection is null) PinDocumentLayout.Fit(document, content.LayoutWidthDip);
            document.PageWidth = content.LayoutWidthDip;
            MarkdownBox = new RichTextBox(document)
            {
                Style = null,
                IsReadOnly = true,
                IsReadOnlyCaretVisible = true,
                IsDocumentEnabled = false,
                Background = document.Background,
                Foreground = document.Foreground,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                // WPF draws a document's selection over the text: opaque, it hides the selected words.
                SelectionOpacity = 0.4,
                IsUndoEnabled = false,
                // Rounded inside its zoom, the box was a little smaller than its place and stood in the middle of it,
                // one device pixel to the right of the picture.
                UseLayoutRounding = false,
            };
            _richSelection?.Attach(MarkdownBox);
            FollowSystemSelectionColors(MarkdownBox);
            ThemeFonts.ApplyText(MarkdownBox);
            AutomationProperties.SetName(MarkdownBox, UiText.Get("Pin_SelectText"));
            BindPinContextMenu(MarkdownBox);
            Children.Add(MarkdownBox);
            // The template gives the document room for the caret in place of its margins; the picture keeps them.
            Thickness margins = document.PagePadding;
            MarkdownBox.ApplyTemplate();
            document.PagePadding = margins with { Bottom = margins.Bottom - ScrollSlackDip };
        }
        else
        {
            _isProse = !_isCode && !PlainTextFont.NeedsFixedWidth(_original);
            (string display, _characterStarts, _characterEnds) = CreateDisplayText(_original);
            if (!_isCode)
            {
                (display, _characterStarts, _characterEnds) = BreakLines(display, _characterStarts, _characterEnds,
                    _isProse ? PlainTextLayout.ProseLines(display, pageWidth: content.PageWidth) : PlainTextLayout.FixedWidthLines(display));
            }
            (display, _characterStarts, _characterEnds) = CircleKeys(display, _characterStarts, _characterEnds);
            TextBox = new TextBox
            {
                Style = null,
                Text = display,
                IsReadOnly = true,
                IsReadOnlyCaretVisible = true,
                AcceptsReturn = true,
                AcceptsTab = true,
                TextWrapping = TextWrapping.NoWrap,
                Background = backgroundBrush,
                // On the card's own paper the text keeps the picture's colour.
                Foreground = !_isCode && ClipboardTextRenderer.IsCardBackground(background) ? ClipboardTextRenderer.TextForeground : foreground,
                BorderThickness = new Thickness(0),
                FontFamily = _isCode ? ClipboardCodeRenderer.FontFamilyFor(_code)
                    : _isProse ? ThemeFonts.Ui : PlainTextFont.FixedWidth,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                SelectionOpacity = 1,
                IsUndoEnabled = false,
                // Rounding makes each line of a zoomed text a little taller than the picture's.
                UseLayoutRounding = false,
            };
            FollowSystemSelectionColors(TextBox);
            TextBox.SelectionChanged += (_, _) => _allSelected = false;
            if (_isProse)
            {
                ThemeFonts.ApplyText(TextBox);
                // The picture's language picks the fonts of the characters Pretendard lacks.
                TextBox.Language = XmlLanguage.GetLanguage(PlainTextLayout.Prose.CultureInfo.IetfLanguageTag);
            }
            // The picture's lines are exactly LineHeight tall, with the baseline placed in
            // proportion; a TextBox otherwise stacks a line from the font's own ascent and its
            // text sat 2 DIP (4 DIP at zoom 2) above the picture's glyphs.
            TextBlock.SetLineStackingStrategy(TextBox, LineStackingStrategy.BlockLineHeight);
            AutomationProperties.SetName(TextBox, UiText.Get("Pin_SelectText"));
            BindPinContextMenu(TextBox);
            Children.Add(TextBox);
        }
        SetZoom(1);
    }

    internal TextBox? TextBox { get; }
    internal RichTextBox? MarkdownBox { get; }
    internal DataGrid? TableGrid { get; }
    internal (string Text, bool IncludesHeader)? TableExportSource() =>
        _table is { } table ? (table.ExportSource(), table.IncludesHeader) : null;

    /// <summary>The modifiers that count for a press on a cell; the pin's own rule (<see cref="PinPressControl"/>).</summary>
    internal Func<MouseButtonEventArgs, ModifierKeys>? PressModifiers { get; set; }

    /// <summary>Raised by a double-click with Ctrl on a cell, which is then the selection.</summary>
    internal event Action? CellCopyRequested;

    /// <summary>Says which cell, rows or columns a copy took; null for everything and for an ordinary range.</summary>
    internal string? CopiedNotice
    {
        get
        {
            const int maxCharacters = 24;
            if (_table?.Copied is not { } copied) return null;
            string name = copied.Name;
            if (name.Length > maxCharacters)
                name = name[..(char.IsHighSurrogate(name[maxCharacters - 1]) ? maxCharacters - 1 : maxCharacters)].TrimEnd() + "…";
            return copied.Kind switch
            {
                PinTableSelection.CopiedKind.Rows => name.Length > 0 ? UiText.Format("Pin_CopyRowDone", name) : UiText.Format("Pin_CopyRowsDone", copied.Count),
                PinTableSelection.CopiedKind.Columns => name.Length > 0 ? UiText.Format("Pin_CopyColumnDone", name) : UiText.Format("Pin_CopyColumnsDone", copied.Count),
                _ => name.Length > 0 ? UiText.Format("Pin_CopyCellDone", name) : UiText.Get("Pin_CopyEmptyCellDone"),
            };
        }
    }

    internal string? SelectedOriginalText
    {
        get
        {
            if (ImageSelection is not null) return ImageSelection.Selection.SelectedText;
            if (_table is not null) return _table.SelectedText;
            if (MarkdownBox is { } markdown)
            {
                if (markdown.Selection.IsEmpty) return null;
                // RichTextBox.SelectAll normalizes its endpoints to text insertion positions,
                // inside the first/last Paragraph rather than the outer document boundaries.
                var first = markdown.Document.ContentStart.GetInsertionPosition(LogicalDirection.Forward);
                var last = markdown.Document.ContentEnd.GetInsertionPosition(LogicalDirection.Backward);
                if (_richSelection is not { Complete: false } && markdown.Selection.Start.CompareTo(first) <= 0
                    && markdown.Selection.End.CompareTo(last) >= 0) return _original;
                return PinDocumentLayout.TextOf(markdown.Selection);
            }
            if (TextBox is not { SelectionLength: > 0 } textBox) return null;
            int start = Math.Min(textBox.SelectionStart, _characterStarts.Length);
            int end = Math.Min(textBox.SelectionStart + textBox.SelectionLength, _characterEnds.Length);
            if (start >= end) return null;
            // The blank lines around the text and its last line break are not shown. Selecting all takes them too;
            // a selection made by hand is copied as it looks, so a pasted command does not run by itself.
            if (_allSelected) return _original;
            string selected = _original[_characterStarts[start].._characterEnds[end - 1]];
            return selected.Length > 0 ? selected : null;
        }
    }

    internal void FocusSelection()
    {
        if (ImageSelection is not null) ImageSelection.Focus();
        else if (TextBox is not null) TextBox.Focus();
        else if (MarkdownBox is not null) MarkdownBox.Focus();
        else TableGrid?.Focus();
    }

    internal void SetZoom(double zoom)
    {
        _zoom = double.IsFinite(zoom) && zoom > 0 ? zoom : 1;
        if (MarkdownBox is not null) MarkdownBox.LayoutTransform = new ScaleTransform(_zoom, _zoom);
        if (TextBox is not null)
        {
            double paddingX = _isCode ? ClipboardCodeRenderer.HorizontalPaddingDip : 24;
            (double top, double bottom) = _isCode ? (ClipboardCodeRenderer.VerticalPaddingDip, ClipboardCodeRenderer.VerticalPaddingDip)
                : _isProse ? (PlainTextLayout.TopPaddingDip, PlainTextLayout.BottomPaddingDip) : (20d, 20d);
            TextBox.FontSize = (_isCode ? ClipboardCodeRenderer.FontSizeFor(_code) : TypeScale.Content.PlainText) * _zoom;
            // The text padding gives back the TextBox's own inset, so the selectable text lands on
            // the picture's glyphs and a line that fits the picture does not scroll.
            double horizontal = Math.Max(0, (paddingX * _zoom) - TextBoxLayout.ContentInsetDip);
            TextBox.Padding = new Thickness(horizontal, top * _zoom,
                Math.Max(0, horizontal - ScrollSlackDip), Math.Max(0, (bottom * _zoom) - ScrollSlackDip));
            TextBlock.SetLineHeight(TextBox, (_isCode ? ClipboardCodeRenderer.LineHeightFor(_code) : PlainTextLayout.LineHeightDip) * _zoom);
        }
        if (TableGrid is not null)
        {
            TableGrid.FontSize = TypeScale.Content.TableText * _zoom;
            TableGrid.Margin = new Thickness(ClipboardTextRenderer.TableMargin * _zoom, ClipboardTextRenderer.TableMargin * _zoom, 0, 0);
            TableGrid.RowHeight = ClipboardTextRenderer.TableRowHeight * _zoom;
            TableGrid.MinColumnWidth = 0;
            TableGrid.MaxColumnWidth = ClipboardTextRenderer.MaximumColumnWidth * _zoom;
            _tableLayout!.Zoom = _zoom;
            foreach (PinTableColumn column in TableGrid.Columns)
                column.Width = _tableLayout.Widths[column.DisplayIndex] * _zoom;
        }
        if (_tableLimit is not null)
        {
            _tableLimit.FontSize = TypeScale.Caption * _zoom;
            _tableLimit.Margin = new Thickness(4 * _zoom, 0, 4 * _zoom, 4 * _zoom);
        }
    }

    // LayoutUpdated follows every layout pass on the dispatcher, so the check costs no allocation:
    // the grid's position is summed from visual offsets and the cells are walked only after the
    // grid moved, scrolled or zoomed, or a cell rendered without a position.
    private void OnTableLayoutUpdated(object? sender, EventArgs e)
    {
        if (TableGrid is null || _tableLayout is null) return;
        var scroll = TableGrid.Template?.FindName("DG_ScrollViewer", TableGrid) as ScrollViewer;
        Point origin = PinTableCell.RootOrigin(TableGrid, out DpiScale dpi);
        (Point Origin, double DpiX, double DpiY, double Horizontal, double Vertical, double Zoom) key =
            (origin, dpi.DpiScaleX, dpi.DpiScaleY, scroll?.HorizontalOffset ?? 0, scroll?.VerticalOffset ?? 0, _zoom);
        // Without the template's scroll viewer a scroll cannot be told apart, so place every cell.
        if (scroll is not null && key == _tableSnapKey && !_tableLayout.Pending) return;
        _tableSnapKey = key;
        _tableLayout.Place(TableGrid, origin);
    }

    private void OnFocusRingWidthChanged(object? value)
    {
        if (_tableLayout is null) return;
        _tableLayout.FocusWidth = value is double width && double.IsFinite(width) && width > 0 ? width : 2;
        if (TableGrid?.IsKeyboardFocusWithin == true && Keyboard.FocusedElement is DataGridCell { Content: PinTableCell cell })
            cell.InvalidateVisual();
    }

    // A light pin in a dark app theme keeps light scroll bars: the shared style's palette brushes
    // are replaced, inside the bars' style only, by the matching light theme's. Changing the app
    // theme or a Windows contrast theme decides again and adds or removes the replacement.
    private void ConfigureScrollBars()
    {
        AppTheme theme = ThemeService.EffectiveTheme;
        bool light = !ThemeService.IsSystemHighContrast && theme != AppTheme.HighContrast
            && !AppThemeNames.IsLight(theme) && Luminance(_background) > 0.179;
        // Resolve outside our own resources, which hold the replacement.
        Style? basis = light
            ? (Parent as FrameworkElement)?.TryFindResource(typeof(ScrollBar)) as Style
                ?? Application.Current?.TryFindResource(typeof(ScrollBar)) as Style
            : null;
        if (basis is null)
        {
            if (_scrollBarPalette is null) return;
            _scrollBarPalette = null;
            Resources.Remove(typeof(ScrollBar));
            return;
        }
        AppTheme palette = AppThemeNames.UsesBackdrop(theme) ? AppTheme.GlassLight : AppTheme.Daylight;
        if (_scrollBarPalette is { } current && current.Palette == palette && ReferenceEquals(current.Basis, basis)) return;
        var style = new Style(typeof(ScrollBar), basis);
        var colors = ThemeCatalog.ColorsFor(palette);
        foreach (string key in new[] { "Surface.Base", "Border.Strong", "Text.Muted", "Text.Primary",
            "Fill.ScrollThumb", "Fill.ScrollThumbHover", "Fill.ScrollThumbPressed" })
        {
            ThemeColor color = colors[key];
            var brush = new SolidColorBrush(Color.FromArgb(color.A, color.R, color.G, color.B));
            brush.Freeze();
            style.Resources[key] = brush;
        }
        _scrollBarPalette = (palette, basis);
        Resources[typeof(ScrollBar)] = style;
    }

    // Resource references follow Windows colour and contrast theme changes while the view is open.
    private static void FollowSystemSelectionColors(TextBoxBase box)
    {
        box.SetResourceReference(TextBoxBase.SelectionBrushProperty, SystemColors.HighlightBrushKey);
        box.SetResourceReference(TextBoxBase.SelectionTextBrushProperty, SystemColors.HighlightTextBrushKey);
    }

    internal bool TryScroll(int delta)
    {
        if (delta == 0) return false;
        _wheelDelta += delta;
        long notches = _wheelDelta / 120;
        _wheelDelta %= 120;
        if (notches == 0) return false;
        ScrollViewer? scroll = FindDescendant<ScrollViewer>(TextBox as DependencyObject ?? (DependencyObject?)MarkdownBox ?? TableGrid);
        if (scroll is null) return false;
        double direction = -notches;
        if ((direction < 0 && scroll.VerticalOffset > 0)
            || (direction > 0 && scroll.VerticalOffset < scroll.ScrollableHeight))
        {
            double distance = scroll.CanContentScroll ? 3 : 72 * _zoom;
            scroll.ScrollToVerticalOffset(Math.Clamp(scroll.VerticalOffset + direction * distance, 0, scroll.ScrollableHeight));
            return true;
        }
        if ((direction < 0 && scroll.HorizontalOffset > 0)
            || (direction > 0 && scroll.HorizontalOffset < scroll.ScrollableWidth))
        {
            scroll.ScrollToHorizontalOffset(Math.Clamp(scroll.HorizontalOffset + direction * 72 * _zoom, 0, scroll.ScrollableWidth));
            return true;
        }
        return false;
    }

    internal void SelectAll()
    {
        if (ImageSelection is not null) ImageSelection.SelectAll();
        else if (_table is not null && TableGrid is not null)
        {
            SelectCells(0, 0, _table.Rows.Count - 1, _table.ColumnCount - 1);
            _table.SelectAll();
        }
        else if (MarkdownBox is not null)
        {
            _richSelection?.Finish(MarkdownBox);
            MarkdownBox.SelectAll();
        }
        else if (TextBox is not null)
        {
            TextBox.SelectAll();
            _allSelected = true;
        }
    }

    /// <param name="wholeRows">Takes the rows of the range to their end; the view stays at the cell the keys are on.</param>
    /// <param name="wholeColumns">Takes the columns of the range to their end; with both, the whole table.</param>
    internal void SelectCells(int row, int column, int endRow, int endColumn, bool wholeRows = false, bool wholeColumns = false)
    {
        if (_table is null || TableGrid is null || _table.Rows.Count == 0 || _table.ColumnCount == 0) return;
        _anchorRow = Math.Clamp(row, 0, _table.Rows.Count - 1);
        _anchorColumn = Math.Clamp(column, 0, _table.ColumnCount - 1);
        _activeRow = Math.Clamp(endRow, 0, _table.Rows.Count - 1);
        _activeColumn = Math.Clamp(endColumn, 0, _table.ColumnCount - 1);
        _hasCellSelection = true;
        (_wholeRows, _wholeColumns) = (wholeRows, wholeColumns);
        _table.Select(_anchorRow, _anchorColumn, _activeRow, _activeColumn, wholeRows, wholeColumns);
        TableGrid.CurrentCell = new DataGridCellInfo(TableGrid.Items[_activeRow], TableGrid.Columns[_activeColumn]);
        TableGrid.SelectedCells.Clear();
        int firstRow = wholeColumns ? 0 : Math.Min(_anchorRow, _activeRow);
        int lastRow = wholeColumns ? _table.Rows.Count - 1 : Math.Max(_anchorRow, _activeRow);
        int firstColumn = wholeRows ? 0 : Math.Min(_anchorColumn, _activeColumn);
        int lastColumn = wholeRows ? _table.ColumnCount - 1 : Math.Max(_anchorColumn, _activeColumn);
        for (int selectedRow = firstRow; selectedRow <= lastRow; selectedRow++)
        {
            for (int selectedColumn = firstColumn; selectedColumn <= lastColumn; selectedColumn++)
            {
                TableGrid.SelectedCells.Add(new DataGridCellInfo(TableGrid.Items[selectedRow], TableGrid.Columns[selectedColumn]));
            }
        }
        TableGrid.ScrollIntoView(TableGrid.Items[_activeRow], TableGrid.Columns[_activeColumn]);
    }

    internal void MoveCell(Key key, bool extend)
    {
        if (_table is null) return;
        int row = _activeRow;
        int column = _activeColumn;
        if (_hasCellSelection)
        {
            switch (key)
            {
                case Key.Left: column--; break;
                case Key.Right: column++; break;
                case Key.Up: row--; break;
                case Key.Down: row++; break;
                default: return;
            }
        }
        if (extend && _hasCellSelection) SelectCells(_anchorRow, _anchorColumn, row, column, _wholeRows, _wholeColumns);
        else SelectCells(row, column, row, column);
    }

    internal bool HandleTableNavigationKey(Key key, ModifierKeys modifiers)
    {
        if (_table is null || TableGrid is null) return false;
        bool shift = (modifiers & ModifierKeys.Shift) != 0;
        bool control = (modifiers & ModifierKeys.Control) != 0;
        int row = _activeRow;
        int column = _activeColumn;
        switch (key)
        {
            case Key.Home:
                column = 0;
                if (control) row = 0;
                break;
            case Key.End:
                column = _table.ColumnCount - 1;
                if (control) row = _table.Rows.Count - 1;
                break;
            case Key.PageUp:
            case Key.PageDown:
                int page = Math.Max(1, (int)((TableGrid.ActualHeight - ClipboardTextRenderer.TableMargin * _zoom) / TableGrid.RowHeight) - 1);
                row += key == Key.PageUp ? -page : page;
                break;
            case Key.Tab:
                int index = Math.Clamp((row * _table.ColumnCount) + column + (shift ? -1 : 1),
                    0, (_table.Rows.Count * _table.ColumnCount) - 1);
                row = index / _table.ColumnCount;
                column = index % _table.ColumnCount;
                shift = false;
                break;
            case Key.Enter:
                row += shift ? -1 : 1;
                shift = false;
                break;
            case Key.Space when shift || control:
                // As in a spreadsheet: Shift takes the rows of the selection, Ctrl its columns, one after the other everything.
                SelectCells(_anchorRow, _anchorColumn, row, column, shift || _wholeRows, control || _wholeColumns);
                return true;
            case Key.Space:
                break;
            default:
                return false;
        }
        if (shift && _hasCellSelection) SelectCells(_anchorRow, _anchorColumn, row, column, _wholeRows, _wholeColumns);
        else SelectCells(row, column, row, column);
        return true;
    }

    private void OnTableMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (PressCellAt(e.GetPosition(TableGrid!), e)) e.Handled = true;
    }

    /// <summary>A press on the table: selects the cell, or copies it when it completes a double-click with Ctrl.</summary>
    internal bool PressCellAt(Point point, MouseButtonEventArgs e)
    {
        ModifierKeys modifiers = PressModifiers?.Invoke(e) ?? Keyboard.Modifiers;
        // Ctrl copies a cell for the window that is active, which focusing this one would change (PinPointerRules).
        if ((modifiers & ModifierKeys.Control) == 0 || Window.GetWindow(this) is { IsActive: true }) TableGrid!.Focus();
        _dragPoint = point;
        if (!SelectCellAt(point, (modifiers & ModifierKeys.Shift) != 0)) return false;
        if (e.ClickCount == 2 && (modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == ModifierKeys.Control)
        {
            CellCopyRequested?.Invoke();
            return true;
        }
        _dragSelecting = TableGrid!.CaptureMouse();
        if (_dragSelecting) _dragScrollTimer!.Start();
        return true;
    }

    private void OnTableMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragSelecting || e.LeftButton != MouseButtonState.Pressed) return;
        _dragPoint = e.GetPosition(TableGrid!);
        ExtendSelectionTo(_dragPoint);
        e.Handled = true;
    }

    private void OnTableMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragSelecting) return;
        StopDragSelection();
        e.Handled = true;
    }

    private void StopDragSelection()
    {
        _dragSelecting = false;
        _dragScrollTimer?.Stop();
        if (TableGrid?.IsMouseCaptured == true) TableGrid.ReleaseMouseCapture();
    }

    internal bool SelectCellAt(Point point, bool extend)
    {
        if (TableGrid is null || !TryGetCell(point, out int row, out int column)) return false;
        if (extend && _hasCellSelection) SelectCells(_anchorRow, _anchorColumn, row, column);
        else SelectCells(row, column, row, column);
        return true;
    }

    internal bool ExtendSelectionTo(Point point)
    {
        if (!_hasCellSelection || TableGrid is null) return false;
        ScrollViewer? scroll = FindDescendant<ScrollViewer>(TableGrid);
        ScrollContentPresenter? viewport = FindDescendant<ScrollContentPresenter>(scroll);
        if (scroll is not null && viewport is { ActualWidth: > 2, ActualHeight: > 2 })
        {
            Rect bounds = viewport.TransformToAncestor(TableGrid)
                .TransformBounds(new Rect(0, 0, viewport.ActualWidth, viewport.ActualHeight));
            bool scrolled = false;
            if (point.Y < bounds.Top) { scroll.LineUp(); scrolled = true; }
            else if (point.Y >= bounds.Bottom) { scroll.LineDown(); scrolled = true; }
            if (point.X < bounds.Left) { scroll.LineLeft(); scrolled = true; }
            else if (point.X >= bounds.Right) { scroll.LineRight(); scrolled = true; }
            if (scrolled) TableGrid.UpdateLayout();
            point = new Point(Math.Clamp(point.X, bounds.Left + 1, bounds.Right - 1),
                Math.Clamp(point.Y, bounds.Top + 1, bounds.Bottom - 1));
        }
        if (!TryGetCell(point, out int row, out int column)) return false;
        if (row != _activeRow || column != _activeColumn)
            SelectCells(_anchorRow, _anchorColumn, row, column);
        return true;
    }

    private bool TryGetCell(Point point, out int row, out int column)
    {
        DependencyObject? source = TableGrid!.InputHitTest(point) as DependencyObject;
        while (source is not null && source is not DataGridCell)
            source = VisualTreeHelper.GetParent(source);
        if (source is DataGridCell cell)
        {
            row = TableGrid.Items.IndexOf(cell.DataContext);
            column = cell.Column.DisplayIndex;
            return row >= 0;
        }
        row = column = 0;
        return false;
    }

    private static void BindPinContextMenu(FrameworkElement control) =>
        control.SetBinding(ContextMenuProperty, new Binding(nameof(ContextMenu))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(PinTextSelectionView), 1),
        });

    private static bool IsClipboardCommand(ICommand command) =>
        command == ApplicationCommands.Copy || command == ApplicationCommands.Cut || command == ApplicationCommands.Paste;

    private static void OnPreviewCanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        if (!IsClipboardCommand(e.Command)) return;
        e.CanExecute = false;
        e.Handled = true;
    }

    private static void OnPreviewExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (IsClipboardCommand(e.Command)) e.Handled = true;
    }

    private static (string Display, int[] Starts, int[] Ends) CreateDisplayText(string original)
    {
        var display = new StringBuilder(original.Length);
        var starts = new List<int>(original.Length);
        var ends = new List<int>(original.Length);
        for (int index = 0; index < original.Length; index++)
        {
            char character = original[index];
            if (character == '\t')
            {
                for (int space = 0; space < 4; space++) Append(' ', index, index + 1);
            }
            else if (character == '\r' && index + 1 < original.Length && original[index + 1] == '\n')
            {
                Append('\r', index, index + 1);
                index++;
                Append('\n', index, index + 1);
            }
            else if (character is '\r' or '\n')
            {
                Append('\r', index, index + 1);
                Append('\n', index, index + 1);
            }
            else if (HangulText.SyllableAt(original, index, out char syllable) is > 0 and var letters)
            {
                Append(syllable, index, index + letters);
                index += letters - 1;
            }
            else Append(character, index, index + 1);
        }
        // No picture has a line for them, and a line below its last one would bring a scroll bar over the text.
        while (display.Length > 0 && display[^1] is '\r' or '\n') display.Length--;
        return (display.ToString(), starts.Slice(0, display.Length).ToArray(), ends.Slice(0, display.Length).ToArray());

        void Append(char character, int start, int end)
        {
            display.Append(character);
            starts.Add(start);
            ends.Add(end);
        }
    }

    /// <summary>
    /// The display text with a digit in a circle for each keycap emoji, whose box is not in the one font of the text box.
    /// After the lines are broken, so they are those of the picture.
    /// </summary>
    private static (string Display, int[] Starts, int[] Ends) CircleKeys(string text, int[] starts, int[] ends)
    {
        (int Start, int Length)[] keys = [.. Keycaps.In(text)];
        if (keys.Length == 0) return (text, starts, ends);
        var display = new StringBuilder(text.Length);
        List<int> first = [], last = [];
        int from = 0;
        foreach ((int start, int length) in keys)
        {
            Append(start);
            display.Append(Keycaps.Circled(text[start]));
            first.Add(starts[start]);
            last.Add(ends[start + length - 1]);
            from = start + length;
        }
        Append(text.Length);
        return (display.ToString(), [.. first], [.. last]);

        void Append(int end)
        {
            display.Append(text, from, end - from);
            first.AddRange(starts.AsSpan(from, end - from));
            last.AddRange(ends.AsSpan(from, end - from));
        }
    }

    /// <summary>
    /// The display text with a line break where the picture ends each line. The spaces a wrap hides belong to
    /// its break, so a copy across it still has them, and a break inside a long word adds nothing to a copy.
    /// </summary>
    private static (string Display, int[] Starts, int[] Ends) BreakLines(string text, int[] starts, int[] ends, List<PlainTextLayout.Line> lines)
    {
        var display = new StringBuilder(text.Length + (2 * lines.Count));
        var first = new List<int>(text.Length + (2 * lines.Count));
        var last = new List<int>(text.Length + (2 * lines.Count));
        for (int index = 0; index < lines.Count; index++)
        {
            (int start, int end, int next) = lines[index];
            display.Append(text, start, end - start);
            first.AddRange(starts.AsSpan(start, end - start));
            last.AddRange(ends.AsSpan(start, end - start));
            if (index == lines.Count - 1) break;
            display.Append("\r\n");
            int from = end < starts.Length ? starts[end] : ends[^1], to = next > end ? ends[next - 1] : from;
            first.Add(from);
            last.Add(to);
            first.Add(to);
            last.Add(to);
        }
        return (display.ToString(), first.ToArray(), last.ToArray());
    }

    private static Color SampleBackground(BitmapSource image)
    {
        BitmapSource source = image.Format == PixelFormats.Bgra32
            ? image : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        byte[] pixel = new byte[4];
        source.CopyPixels(new Int32Rect(0, 0, 1, 1), pixel, 4, 0);
        // Rounded text cards have a transparent corner; sample inside the empty top padding.
        if (pixel[3] < 255)
            source.CopyPixels(new Int32Rect(Math.Min(12, source.PixelWidth - 1), Math.Min(12, source.PixelHeight - 1), 1, 1), pixel, 4, 0);
        return pixel[3] == 0 ? Colors.White : Color.FromRgb(pixel[2], pixel[1], pixel[0]);
    }

    private static double Luminance(Color color)
    {
        static double Linear(byte value)
        {
            double normalized = value / 255.0;
            return normalized <= 0.04045 ? normalized / 12.92 : Math.Pow((normalized + 0.055) / 1.055, 2.4);
        }
        return (0.2126 * Linear(color.R)) + (0.7152 * Linear(color.G)) + (0.0722 * Linear(color.B));
    }

    private static T? FindDescendant<T>(DependencyObject? parent) where T : DependencyObject
    {
        if (parent is null) return null;
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, index);
            if (child is T found) return found;
            if (FindDescendant<T>(child) is { } descendant) return descendant;
        }
        return null;
    }
}
