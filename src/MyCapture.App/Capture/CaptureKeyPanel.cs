using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using MyCapture.App.Themes;
using MyCapture.Core.Settings;

namespace MyCapture.App.Capture;

internal readonly record struct CaptureKeyPanelContext(bool Expanded, bool CanDrag, bool WindowDetection,
    bool HasSelection, bool Ratio, bool Color, bool Text, bool TextMode, bool PinAvailable, Hotkey PinKey,
    bool Freeform = false, bool FreeformMode = false, bool Scroll = false, bool ScrollMode = false, bool Delay = false,
    bool ColorMode = false, bool Recent = false, bool Pointer = false);

/// <summary>Input-transparent key rows. A collapsed panel retains only the F1 discovery chip.</summary>
internal sealed class CaptureKeyPanel : Border
{
    private readonly StackPanel _rows = new();
    private readonly FontFamily _mono;
    private CaptureKeyPanelContext? _context;
    internal IReadOnlyList<string> RowTexts { get; private set; } = [];
    internal int ContentBuildCount { get; private set; }
    internal int MeasureCount { get; private set; }
    internal int ArrangeCount { get; private set; }

    protected override Size MeasureOverride(Size constraint)
    {
        MeasureCount++;
        return base.MeasureOverride(constraint);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        ArrangeCount++;
        return base.ArrangeOverride(arrangeSize);
    }

    internal CaptureKeyPanel(FontFamily ui, FontFamily mono)
    {
        _mono = mono;
        TextElement.SetFontFamily(this, ui);
        IsHitTestVisible = false;
        Focusable = false;
        SnapsToDevicePixels = true;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(8);
        Padding = new Thickness(12, 8, 12, 8);
        SetResourceReference(BackgroundProperty, CaptureModeBar.SurfaceKey);
        SetResourceReference(BorderBrushProperty, CaptureModeBar.BorderKey);
        AutomationProperties.SetName(this, UiText.Get("CaptureKeyPanel.Title"));
        Child = _rows;
    }

    internal bool Configure(CaptureKeyPanelContext context)
    {
        if (_context == context) return false;
        _context = context;
        ContentBuildCount++;
        _rows.Children.Clear();
        var texts = new List<string>();
        var keyColumns = new List<(ColumnDefinition Column, Border Cap)>();
        if (context.Expanded)
        {
            if (context.Freeform) Add("F", "CaptureFreeform_KeyHelp");
            if (context.FreeformMode)
            {
                Add("E · P", "CaptureFreeform_EditKeys");
                Add("X · G", "CaptureFreeform_StrokeKeys");
                Add("Backspace", "CaptureFreeform_Rewind");
                Add("Ctrl+Z · ← ↑ → ↓", "CaptureFreeform_UndoMoveKeys");
            }
            if (context.ScrollMode || (context.CanDrag && !context.FreeformMode))
                Add(UiText.Get("CaptureKeyPanel.Drag"), context.ScrollMode ? "CaptureScroll_Pane" : "CaptureKeyPanel.Region");
            if (context.WindowDetection) Add(UiText.Get("CaptureKeyPanel.Click"), "CaptureKeyPanel.Window");
            if (context.ScrollMode)
                Add(UiText.Get("CaptureKeyPanel.Click") + " · " + UiText.Get("CaptureKeyPanel.ElementKeys") + " · Enter", "CaptureKeyPanel.ScrollWindow");
            if (context.ColorMode)
            {
                Add(UiText.Get("CaptureKeyPanel.Click") + " · Enter", "CaptureKeyPanel.ColorCopy");
                Add("← ↑ → ↓", "CaptureKeyPanel.Move");
            }
            if (context.WindowDetection && !context.HasSelection)
                Add(UiText.Get("CaptureKeyPanel.ElementKeys"), "CaptureKeyPanel.ElementDepth");
            bool rectangle = !context.FreeformMode && !context.ColorMode && !context.ScrollMode;
            if (rectangle && context.HasSelection)
            {
                Add("← ↑ → ↓", "CaptureKeyPanel.Move");
                Add("Shift + ← ↑ → ↓", "CaptureKeyPanel.Resize");
                Add("[ · ]", "CaptureKeyPanel.Inflate");
            }
            else if (rectangle) Add(UiText.Get("CaptureKeyPanel.ArrowKeys"), "CaptureKeyPanel.PointerMove");
            if (rectangle) Add("Ctrl + A", "CaptureKeyPanel.All");
            if (context.Recent) Add(", · .", "CaptureKeyPanel.Recent");
            if (context.Ratio && !context.ScrollMode) Add("R", "CaptureKeyPanel.Ratio");
            // One row for two commands, like "Enter · Esc", so the panel still fits short work areas.
            bool colorAndText = context.Color && context.Text && !context.ColorMode && !context.TextMode;
            if (colorAndText) Add("C · T", "CaptureKeyPanel.ColorText");
            else if (context.Color) Add("C", context.ColorMode ? "CaptureKeyPanel.Image" : "CaptureKeyPanel.Color");
            if (context.Scroll && context.Delay) Add("S · D", "CaptureKeyPanel.ScrollDelay");
            else if (context.Scroll) Add("S", context.ScrollMode ? "CaptureKeyPanel.Image" : "CaptureKeyPanel.Scroll");
            else if (context.Delay) Add("D", "CaptureKeyPanel.Delay");
            if (context.Text && !colorAndText) Add("T", context.TextMode ? "CaptureKeyPanel.Image" : "CaptureKeyPanel.Text");
            if (context.Pointer) Add("M", "CaptureKeyPanel.Pointer");
            // The pin key takes what Enter takes, except in the text mode, which has no picture to pin.
            if ((context.HasSelection || context.WindowDetection) && !context.ScrollMode && !context.TextMode
                && context.PinAvailable && context.PinKey.IsAssigned)
                Add(context.PinKey.ToString(), context.HasSelection ? "CaptureKeyPanel.Pin" : "CaptureKeyPanel.PinWindow");
            if (context.FreeformMode && context.HasSelection) Add("Enter · Esc", "CaptureFreeform_ConfirmDiscard");
            else Add(context.HasSelection ? "Enter · Esc" : "Esc",
                context.HasSelection ? "CaptureKeyPanel.ConfirmCancel" : "CaptureKeyPanel.Cancel");
        }
        Add("F1", context.Expanded ? "CaptureKeyPanel.Hide" : "CaptureKeyPanel.Show");
        // Each prebuilt row set owns its column width; the hidden selection variant must not
        // widen the ready panel. This work runs only when the available rows change.
        double keyWidth = 0;
        foreach (var (_, cap) in keyColumns)
        {
            cap.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            keyWidth = Math.Max(keyWidth, cap.DesiredSize.Width);
        }
        foreach (var (column, _) in keyColumns) column.Width = new GridLength(keyWidth);
        RowTexts = texts;
        return true;

        void Add(string keys, string resource)
        {
            string label = UiText.Get(resource);
            string name = $"{keys} — {label}";
            texts.Add(name);
            var row = new KeyRow(name) { Margin = new Thickness(0, 3, 0, 3) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bool localizedText = keys.Any(character => char.IsLetter(character) && !char.IsAsciiLetter(character));
            var key = new TextBlock { Text = keys, FontFamily = _mono,
                FontSize = localizedText ? TypeScale.Caption : TypeScale.Micro, VerticalAlignment = VerticalAlignment.Center };
            key.SetResourceReference(TextBlock.ForegroundProperty, CaptureModeBar.TextKey);
            var cap = new Border { Child = key, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3),
                Padding = new Thickness(5, 2, 5, 2), VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right };
            cap.SetResourceReference(BorderBrushProperty, CaptureModeBar.BorderKey);
            var text = new TextBlock { Text = label, FontSize = TypeScale.Caption, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            text.SetResourceReference(TextBlock.ForegroundProperty, keys == "F1" ? CaptureModeBar.MutedKey : CaptureModeBar.TextKey);
            Grid.SetColumn(text, 1);
            row.Children.Add(cap);
            row.Children.Add(text);
            _rows.Children.Add(row);
            keyColumns.Add((row.ColumnDefinitions[0], cap));
        }
    }

    internal void ApplyPalette(IReadOnlyDictionary<string, Brush> palette)
    {
        Resources[CaptureModeBar.SurfaceKey] = palette["CaptureGuide.ChipSurface"];
        Resources[CaptureModeBar.BorderKey] = palette["CaptureGuide.ChipBorder"];
        Resources[CaptureModeBar.TextKey] = palette["CaptureGuide.Text"];
        Resources[CaptureModeBar.MutedKey] = palette["CaptureGuide.MutedText"];
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new PanelPeer(this);

    internal void ReleaseResources()
    {
        Visibility = Visibility.Collapsed;
        _context = null;
        RowTexts = [];
        _rows.Children.Clear();
        Child = null;
        Resources.Clear();
        ClearValue(BackgroundProperty);
        ClearValue(BorderBrushProperty);
        ClearValue(TextElement.FontFamilyProperty);
        ClearValue(RenderTransformProperty);
        // Do not create an automation peer during teardown. If one exists, discard its rows.
        if (UIElementAutomationPeer.FromElement(this) is { } peer)
            peer.ResetChildrenCache();
    }

    private sealed class PanelPeer(CaptureKeyPanel owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetClassNameCore() => nameof(CaptureKeyPanel);
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Group;
        protected override bool IsControlElementCore() => owner.Visibility == Visibility.Visible;
        protected override bool IsContentElementCore() => owner.Visibility == Visibility.Visible;
        protected override List<AutomationPeer>? GetChildrenCore() =>
            owner.Visibility == Visibility.Visible ? base.GetChildrenCore() : null;
    }
    private sealed class KeyRow(string name) : Grid
    {
        protected override AutomationPeer OnCreateAutomationPeer() => new RowPeer(this, name);
    }
    private sealed class RowPeer(FrameworkElement owner, string name) : FrameworkElementAutomationPeer(owner)
    {
        protected override string GetNameCore() => name;
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;
        protected override List<AutomationPeer>? GetChildrenCore() => null;
    }
}
