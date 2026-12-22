using MyCapture.App.Themes;
using System.Windows;
using System.ComponentModel;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using MyCapture.Core.Settings;

namespace MyCapture.App.Settings;

public sealed class HotkeyRecorder : StackPanel
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string),
        typeof(HotkeyRecorder), new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            (d, _) => { ((HotkeyRecorder)d).Refresh(); ((HotkeyRecorder)d).CheckConflict(); }));
    /// <summary>
    /// The chord "Default" restores. Empty for commands a new installation leaves unassigned,
    /// where "Default" would only repeat "Clear", so that button is hidden.
    /// </summary>
    public static readonly DependencyProperty DefaultTextProperty = DependencyProperty.Register(nameof(DefaultText), typeof(string),
        typeof(HotkeyRecorder), new PropertyMetadata(string.Empty, (d, _) => ((HotkeyRecorder)d).RefreshResetButton()));
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public string DefaultText { get => (string)GetValue(DefaultTextProperty); set => SetValue(DefaultTextProperty, value); }
    internal static HotkeyRecorder? Active { get; private set; }
    internal static Func<Hotkey, bool>? CanRegister { get; set; }
    private const double RecordWidth = 210, NarrowRecordWidth = 150, ButtonHeight = 38, ButtonGap = 6;
    private readonly Button _record = new() { MinWidth = RecordWidth, MinHeight = ButtonHeight, HorizontalContentAlignment = HorizontalAlignment.Left };
    private readonly Button _clear, _reset;
    private double _namedResetWidth, _measuredFontSize;
    // Collapsed while empty: an empty TextBlock still takes a line under every recorder. Normal
    // weight, not the row's: it must not read as the next shortcut's name.
    private readonly TextBlock _conflict = new() { TextWrapping = TextWrapping.Wrap, MaxWidth = 380, Margin = new Thickness(0, 4, 0, 0),
        FontWeight = FontWeights.Normal, Visibility = Visibility.Collapsed };

    public HotkeyRecorder()
    {
        var row = new WrapPanel { Orientation = Orientation.Horizontal };
        _record.SetResourceReference(FrameworkElement.StyleProperty, "Button.InputField");
        _record.ToolTip = UiText.Get("SettingsUx_RecordHotkeyTip");
        row.Children.Add(_record);
        Button Command(string key, Action action)
        {
            var button = new Button { Content = UiText.Get(key), MinHeight = ButtonHeight, Margin = new Thickness(ButtonGap, 0, 0, 0) };
            button.Click += (_, _) => action();
            AutomationProperties.SetName(button, UiText.Get(key));
            row.Children.Add(button);
            return button;
        }
        _clear = Command("Hotkey.Clear", () => { Stop(); SetCurrentValue(TextProperty, string.Empty); });
        _reset = Command("Hotkey.Reset", () => { Stop(); SetCurrentValue(TextProperty, DefaultText); CheckConflict(); });
        Children.Add(row);
        RefreshResetButton();
        _conflict.SetResourceReference(TextBlock.ForegroundProperty, "State.Danger");
        AutomationProperties.SetLiveSetting(_conflict, AutomationLiveSetting.Assertive);
        Children.Add(_conflict);
        _record.Click += (_, _) => { Active?.Stop(); Active = this; Refresh(); _record.Focus(); };
        _record.PreviewKeyDown += (_, e) =>
        {
            if (Active != this) return;
            Key key = NormalizeKey(e);
            e.Handled = HandleRecordedKey(key, Keyboard.Modifiers);
        };
        _record.LostKeyboardFocus += (_, _) => Stop();
        Unloaded += (_, _) => Stop();
        Loaded += (_, _) => { Refresh(); CheckConflict(); };
        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is SettingsDraft oldDraft) oldDraft.ErrorsChanged -= OnErrorsChanged;
            if (e.NewValue is SettingsDraft newDraft) newDraft.ErrorsChanged += OnErrorsChanged;
            CheckConflict();
        };
        Refresh();
    }

    /// <summary>
    /// Keeps the box and its commands on one row in a narrow window: "Default" becomes an icon first, then
    /// the box gives up width. A row without a default gives up as much, so the boxes keep one right edge.
    /// </summary>
    protected override Size MeasureOverride(Size constraint)
    {
        double Wanted(Button button)
        {
            button.Measure(new Size(constraint.Width, double.PositiveInfinity));
            return button.DesiredSize.Width;
        }

        // The lengths above hold text of the normal size. Larger text (TextScale) widens the box, and its keys set the
        // height of the row: the shared button style's fixed height would cut them.
        double growth = Math.Max(1, _record.FontSize / TypeScale.Body), height = ButtonHeight;
        if (_measuredFontSize != _record.FontSize) (_measuredFontSize, _namedResetWidth) = (_record.FontSize, 0);
        _record.Height = growth > 1 ? double.NaN : ButtonHeight;
        if (growth > 1)
        {
            _ = Wanted(_record);
            height = _record.DesiredSize.Height;
        }

        _clear.MinHeight = _reset.MinHeight = height;

        double clear = Wanted(_clear);
        // The icon is as wide as it is high; the last 2 allow for rounding to whole pixels.
        _record.MinWidth = Math.Clamp(Math.Floor(constraint.Width - clear - ButtonGap - height - 2),
            NarrowRecordWidth * growth, RecordWidth * growth);
        double others = Wanted(_record) + clear;
        // The width of the name is known only while it is shown.
        if (others + _namedResetWidth <= constraint.Width)
        {
            ShowResetName(true);
            _namedResetWidth = Wanted(_reset);
        }

        if (others + _namedResetWidth > constraint.Width) ShowResetName(false);
        if (_reset.Content is SymbolIcon) _reset.Width = _reset.MinWidth = height;
        return base.MeasureOverride(constraint);
    }

    private void ShowResetName(bool shown)
    {
        if (shown == _reset.Content is string) return;
        string name = UiText.Get("Hotkey.Reset");
        if (shown)
        {
            _reset.Content = name;
            _reset.ToolTip = null;
            _reset.ClearValue(WidthProperty);
            _reset.ClearValue(MinWidthProperty);
            _reset.ClearValue(Control.PaddingProperty);
            return;
        }

        var icon = new SymbolIcon { Size = SymbolIcon.InlineSize, Fill = Brushes.Transparent };
        icon.SetResourceReference(SymbolIcon.DataProperty, "Icon.Undo");
        _reset.Content = icon;
        _reset.ToolTip = name;
        _reset.Padding = default;
    }

    internal static Hotkey? FromKey(Key key, ModifierKeys modifiers)
    {
        if (key is Key.None or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.System or Key.ImeProcessed or Key.DeadCharProcessed) return null;
        HotkeyModifiers flags = HotkeyModifiers.None;
        if (modifiers.HasFlag(ModifierKeys.Control)) flags |= HotkeyModifiers.Control;
        if (modifiers.HasFlag(ModifierKeys.Alt)) flags |= HotkeyModifiers.Alt;
        if (modifiers.HasFlag(ModifierKeys.Shift)) flags |= HotkeyModifiers.Shift;
        if (modifiers.HasFlag(ModifierKeys.Windows)) flags |= HotkeyModifiers.Windows;
        var chord = new Hotkey(flags, (uint)KeyInterop.VirtualKeyFromKey(key));
        return chord.IsAssigned && chord.IsSafeGlobalShortcut ? chord : null;
    }

    internal static Key NormalizeKey(KeyEventArgs e) => e.Key switch
    {
        Key.System => e.SystemKey,
        Key.ImeProcessed => e.ImeProcessedKey,
        Key.DeadCharProcessed => e.DeadCharProcessedKey,
        _ => e.Key,
    };

    internal bool HandleRecordedKey(Key key, ModifierKeys modifiers)
    {
        if (key == Key.Tab) { Stop(); return false; }
        if (key == Key.Escape) { Stop(); return true; }
        if (modifiers == ModifierKeys.None && key is Key.Back or Key.Delete)
        {
            SetCurrentValue(TextProperty, string.Empty);
            GetBindingExpression(TextProperty)?.UpdateSource();
            Stop();
            return true;
        }
        Hotkey? chord = FromKey(key, modifiers);
        if (chord is not null) Accept(chord);
        else if (key is not (Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin))
            ShowConflict(UiText.Get("Hotkey.ModifierRequired"));
        return true;
    }

    internal void Accept(Hotkey chord)
    {
        if (!chord.IsSafeGlobalShortcut) { ShowConflict(UiText.Get("Hotkey.ModifierRequired")); return; }
        SetCurrentValue(TextProperty, chord.ToString());
        GetBindingExpression(TextProperty)?.UpdateSource();
        Stop();
        CheckConflict();
    }

    private void RefreshResetButton() =>
        _reset.Visibility = string.IsNullOrEmpty(DefaultText) ? Visibility.Collapsed : Visibility.Visible;

    private void Stop() { if (Active == this) Active = null; Refresh(); CheckConflict(); }

    private void OnErrorsChanged(object? sender, DataErrorsChangedEventArgs e) => CheckConflict();

    private void CheckConflict()
    {
        string message = string.Empty;
        if (Hotkey.TryParse(Text, out Hotkey chord) && chord.IsAssigned && CanRegister?.Invoke(chord) == false)
            message = UiText.Get("Hotkey.Unavailable");
        BindingExpression? binding = GetBindingExpression(TextProperty);
        if (DataContext is SettingsDraft draft && binding is not null)
        {
            string? error = draft.GetErrors(binding.ParentBinding.Path.Path).Cast<string>().FirstOrDefault();
            if (error is not null) message = error;
        }
        ShowConflict(message);
    }

    private void ShowConflict(string message)
    {
        KoreanWordWrap.Show(_conflict, message);
        bool problem = message.Length > 0;
        InputFieldBorder.SetIsInvalid(_record, problem);
        _conflict.Visibility = problem ? Visibility.Visible : Visibility.Collapsed;
        // As an invalid number field in the same window does, the recorder's outline turns State.Danger.
        if (problem) _record.SetResourceReference(Control.BorderBrushProperty, "State.Danger");
        else _record.ClearValue(Control.BorderBrushProperty);
    }

    private void Refresh()
    {
        if (_record is null) return;
        if (Active == this) _record.Content = UiText.Get("Hotkey.Waiting");
        else
        {
            var chips = new WrapPanel();
            foreach (string key in string.IsNullOrEmpty(Text) ? new[] { UiText.Get("Hotkey.Unassigned") } : Text.Split('+'))
            {
                var chip = new Border { CornerRadius = new CornerRadius(3), BorderThickness = new Thickness(1),
                    Margin = new Thickness(2), Padding = new Thickness(5, 2, 5, 2), Child = new TextBlock { Text = key } };
                chip.SetResourceReference(Border.BorderBrushProperty, "Border.Subtle");
                chips.Children.Add(chip);
            }
            _record.Content = chips;
        }
        AutomationProperties.SetName(_record, $"{AutomationProperties.GetName(this)} {Text} {UiText.Get("Hotkey.Record")}");
    }
}
