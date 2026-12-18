using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using MyCapture.App.Themes;
using MyCapture.Core.Primitives;

namespace MyCapture.App.Editing;

internal sealed partial class AnnotationEditorControl
{
    // The key contains resource identities as well as geometry and typography. Bound the
    // cache so replaced themes and unusual window sizes cannot accumulate forever. Resource
    // keys can contain dispatcher-owned Styles, including during hashing for eviction: keep
    // each UI thread's entries together and release them when its dispatcher is collected.
    private static readonly ConditionalWeakTable<Dispatcher, InspectorMeasurementCache> InspectorMeasurementCaches = new();
    private sealed class InspectorMeasurementCache
    {
        internal readonly Dictionary<object, Size[]> Exact = [];
        internal readonly Dictionary<object, Size[]> Unconstrained = [];
    }
    private const int InspectorMeasurementCapacity = 32;
    private static readonly (object Key, DependencyProperty Property)[] InspectorMeasureResources =
        new object[] { typeof(TextBox), typeof(TextBlock), typeof(ComboBox), typeof(ToggleButton), typeof(Button),
            "Font.Ui", "FontSize.Body", "FontSize.Control", "FontSize.Caption", "Inspector.SectionLabel",
            "Button.GhostCompact", "Button.Ghost", "ToggleButton.Tool", "Surface.Raised" }
        .Select((key, index) => (key, DependencyProperty.Register("InspectorMeasureResource" + index,
            typeof(object), typeof(AnnotationEditorControl),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure))))
        .ToArray();
    private PropertyGroupsPanel _propertyGroups = null!;
    private object? _inspectorMeasureKey;
    private object? _inspectorIntrinsicEnvironment;
    private Size[]? _inspectorIntrinsicSizes;
    private (bool crop, bool selection, bool color, bool thickness, bool shape, bool font,
        bool text, bool blur, bool mosaic, bool step)? _inspectorGroupState;
    private double _desiredInspectorHeight = 48;
    private double _stableInspectorHeight = 48;
    private RectD? _lastNotifiedCropRegion;
    private int _inspectorUpdateDepth;
    private bool _inspectorUpdatePending;
    internal int InspectorSynchronizationCount { get; private set; }
    internal int InspectorBudgetMeasureCount { get; private set; }
    internal int InspectorBudgetCacheHitCount { get; private set; }

    private void TrackInspectorMeasureResources()
    {
        // A lookup in MeasureOverride does not itself subscribe to resource changes. Hidden
        // groups may have no live typography consumer, but their reserved budget still must refresh.
        foreach (var (key, property) in InspectorMeasureResources) SetResourceReference(property, key);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (_propertyGroups is not null && double.IsFinite(constraint.Width) && constraint.Width > ToolRailWidth + 8)
        {
            double width = constraint.Width - ToolRailWidth - 8;
            DpiScale dpi = VisualTreeHelper.GetDpi(this);
            object environment = (dpi.DpiScaleX, dpi.DpiScaleY, Language.IetfLanguageTag,
                UiText.Culture.Name, TextElement.GetFontSize(this), TextElement.GetFontFamily(this),
                TextElement.GetFontWeight(this), TextElement.GetFontStyle(this), TextElement.GetFontStretch(this),
                TextOptions.GetTextFormattingMode(this), FlowDirection, UseLayoutRounding, SnapsToDevicePixels,
                (TryFindResource(typeof(TextBox)), TryFindResource(typeof(TextBlock)), TryFindResource(typeof(ComboBox)),
                    TryFindResource(typeof(ToggleButton)), TryFindResource(typeof(Button))),
                (TryFindResource("Font.Ui"), TryFindResource("FontSize.Body"), TryFindResource("FontSize.Control"),
                    TryFindResource("FontSize.Caption"), TryFindResource("Inspector.SectionLabel")),
                (TryFindResource("Button.GhostCompact"), TryFindResource("Button.Ghost"),
                    TryFindResource("ToggleButton.Tool"), TryFindResource("Surface.Raised")));
            object key = (width, environment);
            if (!Equals(_inspectorMeasureKey, key))
            {
                // Only geometry/typography changes invalidate this measurement. Selection and
                // typed values keep the same budget and never reveal hidden groups on screen.
                _inspectorMeasureKey = key;
                InspectorBudgetMeasureCount++;
                // Constructor sizing can visit several widths before the first visible
                // layout. Retain intrinsic group sizes already obtained by this editor;
                // only their wrapping budget changes while each group still fits.
                Size[]? sizes = Equals(_inspectorIntrinsicEnvironment, environment)
                    && _inspectorIntrinsicSizes is { } local && local.All(size => size.Width < width)
                    ? local : null;
                if (sizes is null)
                {
                    InspectorMeasurementCache cache = InspectorMeasurementCaches.GetValue(Dispatcher, static _ => new());
                    cache.Exact.TryGetValue(key, out sizes);
                    // A group that fit strictly inside its measured constraint was not clipped
                    // or wrapped by that constraint. Its intrinsic size is also valid at any
                    // other width that fits it. Keep narrow constrained measurements exact.
                    if (sizes is null && cache.Unconstrained.TryGetValue(environment, out Size[]? intrinsic)
                        && intrinsic.All(size => size.Width < width))
                        sizes = intrinsic;
                    if (sizes is not null) InspectorBudgetCacheHitCount++;
                    else if (!CanUseStandardInspectorRow(dpi))
                    {
                        // Prewarm (or the first editor with these resources) pays this once. Later
                        // editors can reserve the exact same space without building hidden groups.
                        EnsureAllInspectorSections();
                        sizes = MeasureInspectorGroups(width);
                        if (cache.Exact.Count >= InspectorMeasurementCapacity)
                            cache.Exact.Remove(cache.Exact.Keys.First());
                        cache.Exact[key] = sizes;
                        if (sizes.All(size => size.Width < width))
                        {
                            if (cache.Unconstrained.Count >= InspectorMeasurementCapacity)
                                cache.Unconstrained.Remove(cache.Unconstrained.Keys.First());
                            cache.Unconstrained[environment] = sizes;
                        }
                    }
                    _inspectorIntrinsicEnvironment = environment;
                    _inspectorIntrinsicSizes = sizes?.All(size => size.Width < width) == true ? sizes : null;
                }
                _desiredInspectorHeight = sizes is null ? 48 : MeasureInspectorRow(sizes) + 8;
            }
            double cap = double.IsFinite(constraint.Height) ? Math.Max(48, constraint.Height * 0.36) : _inspectorPanel.MaxHeight;
            _stableInspectorHeight = Math.Max(48, Math.Min(cap, _desiredInspectorHeight));
            _inspectorPanel.MaxHeight = cap;
            if (!_inspectorHeightBeforeGesture.HasValue) _inspectorPanel.Height = _stableInspectorHeight;
        }
        return base.MeasureOverride(constraint);
    }

    // In the shipped styles all groups (including the crop validation labels) fit the
    // 48-DIP minimum row. Don't construct the other tools just to rediscover that minimum
    // on cold open. A real measurement always wins and idle prewarm still fills the cache.
    // Keep nonstandard hosts, typography, resource overrides and other DPIs on the full path.
    private bool CanUseStandardInspectorRow(DpiScale dpi)
    {
        if (_prewarm || !UseLayoutRounding || Window.GetWindow(this) is not AnnotationEditorWindow
            || Application.Current is not { } app || !app.CheckAccess()
            || dpi.DpiScaleX != dpi.DpiScaleY || dpi.DpiScaleX is not (1 or 1.25 or 1.5 or 1.75 or 2)
            || TextOptions.GetTextFormattingMode(this) != ThemeFonts.Formatting
            || TextElement.GetFontSize(this) != TypeScale.Body || TextElement.GetFontWeight(this) != FontWeights.Normal
            || TextElement.GetFontStyle(this) != FontStyles.Normal || TextElement.GetFontStretch(this) != FontStretches.Normal
            || !Equals(TextElement.GetFontFamily(this), ThemeFonts.Ui) || FlowDirection != FlowDirection.LeftToRight)
            return false;

        ResourceDictionary? controls = app.Resources.MergedDictionaries.FirstOrDefault(dictionary =>
            dictionary.Source?.OriginalString.EndsWith("Themes/Controls.xaml", StringComparison.OrdinalIgnoreCase) == true);
        if (controls is null) return false;
        foreach (var (key, _) in InspectorMeasureResources)
        {
            if (key is string name && name.StartsWith("Surface.", StringComparison.Ordinal)) continue;
            // The shipped dictionary has no implicit TextBlock style. The lookup can
            // resolve a WPF theme style even when no application override exists.
            if (Equals(key, typeof(TextBlock)))
            {
                if (app.Resources.Contains(key) || !ReferenceEquals(TryFindResource(key), app.TryFindResource(key)))
                    return false;
                continue;
            }
            object? expected = key switch
            {
                "Font.Ui" => ThemeFonts.Ui,
                "FontSize.Body" => TypeScale.Body,
                "FontSize.Control" => TypeScale.Control,
                "FontSize.Caption" => TypeScale.Caption,
                _ => controls[key],
            };
            if (expected is null || !Equals(TryFindResource(key), expected)) return false;
        }
        return true;
    }

    private Size[] MeasureInspectorGroups(double width)
    {
        FrameworkElement[] groups = [_colorSection, _thicknessSection, _shapeStyleSection, _fillSection,
            _stepSection, _fontFamilySection, _fontSizeSection, _textStyleSection, _blurSection,
            _mosaicSection, _cropSection, _deleteButton, _arrowHeadSection];
        var sizes = new Size[groups.Length];
        // A validation message is part of the crop configuration even before a value is invalid.
        var errors = _cropInputErrors.Values.Select(error => (error.Message, error.Message.Visibility)).ToArray();
        foreach (var (message, _) in errors) message.Visibility = Visibility.Hidden;
        try
        {
            for (int index = 0; index < groups.Length; index++)
            {
                FrameworkElement group = groups[index];
                Visibility visibility = group.Visibility;
                if (visibility == Visibility.Collapsed) group.Visibility = Visibility.Hidden;
                try
                {
                    group.Measure(new Size(width, double.PositiveInfinity));
                    sizes[index] = group.DesiredSize;
                }
                finally { group.Visibility = visibility; }
            }
        }
        finally
        {
            foreach (var (message, visibility) in errors) message.Visibility = visibility;
        }
        return sizes;
    }

    private static double MeasureInspectorRow(Size[] sizes)
    {
        // Reserve one intrinsic row for every tool, including crop validation. At narrow
        // widths or with a mixed selection, further rows remain reachable inside the same
        // scroll viewer. Their count never pushes the source down when tools change.
        // Measuring the row keeps larger inherited typography and DPI changes accessible.
        return sizes.Max(size => size.Height);
    }

    private IDisposable BatchInspectorUpdate()
    {
        _inspectorUpdateDepth++;
        return new InspectorUpdateScope(this);
    }

    private sealed class InspectorUpdateScope(AnnotationEditorControl owner) : IDisposable
    {
        public void Dispose()
        {
            if (--owner._inspectorUpdateDepth == 0 && owner._inspectorUpdatePending)
            {
                owner._inspectorUpdatePending = false;
                owner.UpdateInspector();
            }
        }
    }
}
