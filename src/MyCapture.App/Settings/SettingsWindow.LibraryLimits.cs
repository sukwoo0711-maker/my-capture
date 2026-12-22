using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MyCapture.App.Themes;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;

namespace MyCapture.App.Settings;

/// <summary>
/// Keeps a setting from removing captures by accident. A number is saved when the user leaves its
/// box, presses Enter or closes the window, never while it is half typed: 1500 passes through 15.
/// A closed list ignores the mouse wheel. Whatever route a lower library limit takes, the save
/// first asks when captures would move to the Recycle Bin.
/// </summary>
internal sealed partial class SettingsWindow
{
    private enum RemovalAnswer { Save, Discard, Later }

    private static readonly TimeSpan MouseReleaseDelay = TimeSpan.FromMilliseconds(50);

    /// <summary>Edits that only a finished box, or a flush, may save.</summary>
    private readonly HashSet<string> _unfinished = [];
    private string? _focusedNumber;
    private bool _askingAboutRemoval;
    private bool _exitAsked;
    private bool? _saveAfterAnswer;

    /// <summary>
    /// Counts the captures cleanup would move under other library limits. Without a library
    /// (some tests) nothing can be removed and nothing is asked.
    /// </summary>
    internal Func<QueueSettings, CaptureRemovalPreview>? PreviewLibraryRemoval { get; set; }

    /// <summary>Shows the question and returns whether to apply the lower limit. Tests answer it themselves.</summary>
    internal Func<string, bool> ConfirmLibraryRemoval { get; set; }

    /// <summary>
    /// False while Windows signs out or the app is already closing, when nobody can answer. The
    /// saved limits then stay, and the user's other edits are still saved.
    /// </summary>
    internal Func<bool> CanAskQuestions { get; set; } = static () => true;

    /// <summary>Whether the user is working in this window; a number left by switching apps is not finished.</summary>
    internal Func<bool> IsInFront { get; set; }

    private void InitializeLibraryLimits()
    {
        AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnFocusMoved), handledEventsToo: true);
        AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnFocusMoved), handledEventsToo: true);
        AddHandler(Keyboard.KeyDownEvent, new KeyEventHandler(OnNumberKeyDown));
        AddHandler(Mouse.PreviewMouseWheelEvent, new MouseWheelEventHandler(OnListMouseWheel));
    }

    private bool AskLibraryRemoval(string question) =>
        ThemedDialog.Present(this, CreateLibraryRemovalQuestion(question), MessageBoxImage.Warning) == MessageBoxResult.OK;

    /// <summary>The question before it is placed or shown; Enter keeps the saved limit.</summary>
    internal static ThemedDialog CreateLibraryRemovalQuestion(string question) =>
        new(question, UiText.Get("Settings_LibraryRemovalTitle"), MessageBoxButton.OKCancel, MessageBoxResult.Cancel,
            okLabel: UiText.Get("Text_6A1C963D5BC5"), destructive: true);

    // ---- Numbers are saved when the user is done with them ---------------------------------

    /// <summary>The draft property a number box edits, or null for any other element.</summary>
    private string? NumberProperty(object? element) =>
        element is TextBox box && ReferenceEquals(box.Style, TryFindResource("Settings.NumberBox"))
            ? BindingOperations.GetBinding(box, TextBox.TextProperty)?.Path.Path
            : null;

    private void OnFocusMoved(object sender, KeyboardFocusChangedEventArgs e)
    {
        // The right-click menu of a box borrows its focus: a paste from it is still typing.
        for (var at = e.NewFocus as DependencyObject; at is not null;
             at = LogicalTreeHelper.GetParent(at) ?? ItemsControl.ItemsControlFromItemContainer(at))
            if (at is ContextMenu) return;
        string? left = _focusedNumber;
        _focusedNumber = NumberProperty(e.NewFocus);
        // Not from inside the focus change: a question must not interrupt it.
        if (left is not null && left != _focusedNumber && _unfinished.Contains(left))
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() => FinishNumber(left)));
    }

    private void FinishNumber(string name)
    {
        if (_focusedNumber == name || !_unfinished.Contains(name)) return;
        // The press that left the box still belongs to the control under it, such as a check box.
        if (Mouse.LeftButton == MouseButtonState.Pressed) { ScheduleDelay(MouseReleaseDelay, () => FinishNumber(name)); return; }
        SaveNumber(name, mayAsk: IsInFront());
    }

    private void OnNumberKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || NumberProperty(e.OriginalSource) is not { } name) return;
        e.Handled = true;
        if (_unfinished.Contains(name)) SaveNumber(name, mayAsk: true);
    }

    private void SaveNumber(string name, bool mayAsk)
    {
        // Someone here to answer also settles what an earlier save had to leave.
        _unfinished.RemoveWhere(item => item == name || mayAsk && item != _focusedNumber);
        SavePending(includeText: true, mayAsk: mayAsk);
    }

    // ---- The wheel scrolls the page, not a closed list --------------------------------------

    private static void OnListMouseWheel(object sender, MouseWheelEventArgs e)
    {
        for (var at = e.OriginalSource as DependencyObject; at is not null;
             at = (at is Visual ? VisualTreeHelper.GetParent(at) : null) ?? LogicalTreeHelper.GetParent(at))
        {
            if (at is not ComboBox list) continue;
            if (list.IsDropDownOpen) return;
            e.Handled = true;
            if (VisualTreeHelper.GetParent(list) is UIElement page)
                page.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = Mouse.MouseWheelEvent, Source = list });
            return;
        }
    }

    // ---- The question ------------------------------------------------------------------------

    /// <summary>
    /// The last stop before <paramref name="next"/> is applied. Anything but Save leaves its lower
    /// limits out of the save: Discard puts the saved limits back in the fields, Later keeps the
    /// edits for the next save that can ask.
    /// </summary>
    private RemovalAnswer AskBeforeRemoval(QueueSettings next, bool mayAsk)
    {
        if (PreviewLibraryRemoval is not { } preview) return RemovalAnswer.Save;
        QueueSettings saved = _currentSettings().Queue;
        bool fewerItems = next.MaxItems < saved.MaxItems;
        bool shorterRetention = CaptureRetention.TimeToLive(next) < CaptureRetention.TimeToLive(saved);
        if (!fewerItems && !shorterRetention) return RemovalAnswer.Save;

        CaptureRemovalPreview removal = preview(next);
        fewerItems &= removal.OverItemLimit > 0;
        shorterRetention &= removal.PastRetention > 0;
        if (!fewerItems && !shorterRetention) return RemovalAnswer.Save;

        var limits = new List<string>(2);
        if (fewerItems) limits.Add(nameof(SettingsDraft.MaxItems));
        if (shorterRetention) limits.Add(nameof(SettingsDraft.ImageRetentionHours));
        if (!mayAsk || !_exitAsked && !CanAskQuestions())
        {
            _pendingText.UnionWith(limits);
            _unfinished.UnionWith(limits);
            return RemovalAnswer.Later;
        }

        _askingAboutRemoval = true;
        try
        {
            if (ConfirmLibraryRemoval(SettingsUxText.LibraryRemovalQuestion(next, removal, fewerItems, shorterRetention)))
                return RemovalAnswer.Save;
        }
        finally
        {
            _askingAboutRemoval = false;
            // A save that arrived while the question was open runs once it is answered.
            if (_saveAfterAnswer is { } includeText)
            {
                _saveAfterAnswer = null;
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => SavePending(includeText)));
            }
        }

        RestoreSavedLimits(limits);
        return RemovalAnswer.Discard;
    }

    private void RestoreSavedLimits(IReadOnlyList<string> limits)
    {
        var saved = new SettingsDraft(_currentSettings());
        _draft.PropertyChanged -= OnDraftPropertyChanged;
        try
        {
            foreach (var property in EditableProperties.Where(property => limits.Contains(property.Name)))
            {
                property.SetValue(_draft, property.GetValue(saved));
                _acceptedValues[property.Name] = property.GetValue(saved);
            }
        }
        finally { _draft.PropertyChanged += OnDraftPropertyChanged; }
        _pendingText.ExceptWith(limits);
        _unfinished.ExceptWith(limits);
        RefreshRetention();
        RefreshErrorSummary();
    }
}
