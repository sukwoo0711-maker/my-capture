using MyCapture.Core.Queue;

namespace MyCapture.Core.Settings;

/// <summary>
/// The settings a new installation starts with. Region capture, screen recording, the library and
/// pin commands own global shortcuts, the theme follows Windows, key captions appear while Alt is held, and
/// library images have no time limit within a 1,000-item cap.
/// </summary>
/// <remarks>
/// <para>
/// The property initialisers on <see cref="AppSettings"/> keep the values earlier versions
/// shipped with. They are what a settings file written before a property existed reads back, so
/// an existing user keeps every chord (F3, Shift+F3, F9, Ctrl+Shift+Z). The settings store
/// separately migrates the former hidden-caption default and gives the unassigned reopen command
/// its chord once.
/// </para>
/// <para>
/// Only a launch with no settings file at all, and the "reset to defaults" command, use these
/// values. The four core shortcuts take priority over other programs, and the first launch
/// explains the assignments; a reset keeps the user's own answer about that priority instead.
/// Ctrl+Shift+Z opens the library, F3 pins content, Shift+F3 hides or
/// shows the pins, Ctrl+Shift+F3 reopens a closed pin, and the upload shortcut stays unassigned.
/// Shortcut keys stay visible in every button tooltip, a double-click closes a pin,
/// pins left open at exit reopen at the next launch, and the highlighter covers a line of text.
/// </para>
/// </remarks>
public static class NewInstallDefaults
{
    /// <summary>The chord that reopens a closed pin; the settings store also gives it to existing users once.</summary>
    internal static Hotkey RestoreClosedPin { get; } = new(HotkeyModifiers.Control | HotkeyModifiers.Shift, Hotkey.VkF3);

    /// <summary>
    /// A line of text at its usual size fits under it. Existing users keep the former 12, which is only
    /// just as high as the letters.
    /// </summary>
    internal const double HighlighterThickness = 20;

    /// <summary>Creates the settings a launch without a settings file starts from.</summary>
    public static AppSettings Create()
    {
        var settings = new AppSettings();
        Apply(settings);
        return settings;
    }

    /// <summary>Overwrites the values that differ from the legacy property defaults.</summary>
    public static void Apply(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Hotkeys.PasteToScreen = new Hotkey(HotkeyModifiers.None, Hotkey.VkF3);
        settings.Hotkeys.HideAllPins = new Hotkey(HotkeyModifiers.Shift, Hotkey.VkF3);
        settings.Hotkeys.RestoreClosedPin = RestoreClosedPin;
        settings.Hotkeys.RestoreClosedPinRevision = 1;
        settings.Hotkeys.UploadGitHubImage = Hotkey.None;
        settings.Pin.CloseOnDoubleClick = true;
        settings.Pin.RestoreOpenPinsOnLaunch = true;
        settings.Pin.RestoreOpenPinsRevision = 1;
        settings.General.AfterCapture = AfterCaptureAction.QuickAccess;
        settings.General.Theme = MyCapture.Core.Themes.AppThemeNames.ToSetting(MyCapture.Core.Themes.AppTheme.System);
        settings.General.ShowShortcutHints = false;
        settings.General.AlwaysShowShortcutHints = false;
        settings.General.ShortcutHintsRevision = 1;
        settings.Annotation.HighlighterThickness = HighlighterThickness;
        settings.Annotation.SizesRevision = AnnotationSizes.Revision;
        ApplyLibraryRetention(settings.Queue);
        CoreShortcuts.Accept(settings.Hotkeys);
    }

    /// <summary>
    /// The library limits of a new installation: images never expire and the library keeps 1,000 items. Settings that
    /// cannot be read take these too, with the highest item limit, so they never send captures to the Recycle Bin.
    /// </summary>
    /// <remarks>
    /// The 5 GiB byte value is saved only for earlier versions, which still evict by bytes after a rollback; this
    /// version ignores it (see <see cref="QueueSettings.MaxBytes"/>).
    /// </remarks>
    public static void ApplyLibraryRetention(QueueSettings queue)
    {
        ArgumentNullException.ThrowIfNull(queue);
        queue.ImageRetentionHours = CaptureRetention.NeverHours;
        queue.MaxBytes = 5L * 1024 * 1024 * 1024;
        queue.MaxItems = 1000;
    }
}
