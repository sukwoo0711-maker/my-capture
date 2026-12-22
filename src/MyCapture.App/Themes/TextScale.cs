using System.IO;
using System.Security;
using System.Windows;
using Microsoft.Win32;
using MyCapture.Platform.Display;

namespace MyCapture.App.Themes;

/// <summary>
/// The Windows "Text size" setting (Settings, Accessibility) for the windows that hold text to read. A window that
/// follows it holds the larger type sizes in its own resources, so every <c>{DynamicResource FontSize.*}</c> in it grows.
/// </summary>
/// <remarks>
/// At 100 % nothing is written, so a window is drawn exactly as without this class. Windows that do not ask to follow
/// (the editors, the selection screen, the recording bar, the cards) keep the sizes their fixed geometry was drawn for.
/// </remarks>
internal static class TextScale
{
    /// <summary>The largest scale the shared controls hold: 21-DIP body text is 25 DIPs tall in a 36-DIP control.</summary>
    internal const double Maximum = 1.5;

    private static readonly (string Key, double Size)[] Tokens =
    [
        ("FontSize.Micro", TypeScale.Micro), ("FontSize.Caption", TypeScale.Caption),
        ("FontSize.Control", TypeScale.Control), ("FontSize.Body", TypeScale.Body),
        ("FontSize.BodyLarge", TypeScale.BodyLarge), ("FontSize.Subtitle", TypeScale.Subtitle),
        ("FontSize.Title", TypeScale.Title), ("FontSize.Display", TypeScale.Display),
        ("CommandButton.FontSize", TypeScale.Body),
    ];

    private static readonly DependencyProperty FollowerProperty = DependencyProperty.RegisterAttached(
        "Follower", typeof(Follower), typeof(TextScale));

    [ThreadStatic]
    private static Func<object?>? s_readerForTest;

    // Zero until this thread has read the setting once.
    [ThreadStatic]
    private static double s_current;

    /// <summary>Supplies the stored percentage on the current test thread only, without writing the registry.</summary>
    internal static Func<object?>? ReaderForTest
    {
        get => s_readerForTest;
        set
        {
            s_readerForTest = value;
            s_current = 0;
        }
    }

    /// <summary>What the following windows use: the Windows setting up to <see cref="Maximum"/>.</summary>
    internal static double Current => s_current > 0 ? s_current : Reload();

    /// <summary>
    /// A type size at the current scale. Reading text takes the whole scale; a heading grows by as many DIPs as body
    /// text does, so it stays larger than the text without filling the window.
    /// </summary>
    internal static double Of(double size) => Of(size, Current);

    private static double Of(double size, double scale) =>
        size <= TypeScale.Body ? size * scale : size + TypeScale.Body * (scale - 1);

    /// <summary>Makes a window follow the setting, now and when it changes.</summary>
    /// <param name="window">A window whose own size is already set and whose content may still be missing.</param>
    /// <param name="grow">Whether the window opens larger too, up to what every monitor can show.</param>
    /// <param name="changed">Runs after the sizes changed, for a layout measured in code.</param>
    /// <param name="lengths">Keys of the window's own lengths that hold text, such as a label column.</param>
    internal static void Follow(Window window, bool grow = true, Action? changed = null, params string[] lengths)
    {
        ArgumentNullException.ThrowIfNull(window);
        var follower = new Follower(
            grow ? new OwnSize(window.MinWidth, window.Width, window.Height, window.MaxHeight) : null, changed,
            [.. lengths.Select(key => (key, window.Resources[key]))]);
        window.SetValue(FollowerProperty, follower);
        Apply(window, follower, Reload());
    }

    /// <summary>Reads the setting again and updates every open window that follows it.</summary>
    internal static void Refresh()
    {
        if (Application.Current is not { } app) return;
        double scale = Reload();
        foreach (Window window in app.Windows)
            if (window.GetValue(FollowerProperty) is Follower follower) Apply(window, follower, scale);
    }

    /// <summary>A missing, unreadable or foreign value means 100 %; Windows itself stores 100 to 225.</summary>
    internal static double Read(Func<object?> readPercentage)
    {
        ArgumentNullException.ThrowIfNull(readPercentage);
        try
        {
            return readPercentage() is int percentage ? Math.Clamp(percentage, 100, 225) / 100d : 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return 1;
        }
    }

    private static double Reload() => s_current = Math.Min(Read(s_readerForTest ?? ReadStoredPercentage), Maximum);

    private static object? ReadStoredPercentage()
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Accessibility", writable: false);
        return key?.GetValue("TextScaleFactor");
    }

    private static void Apply(Window window, Follower follower, double scale)
    {
        if (follower.Applied == scale) return;
        follower.Applied = scale;
        foreach ((string key, double size) in Tokens)
        {
            if (scale == 1) window.Resources.Remove(key);
            else window.Resources[key] = Of(size, scale);
        }
        foreach ((string key, object length) in follower.TextLengths)
        {
            window.Resources[key] = length switch
            {
                double value => value * scale,
                GridLength value => new GridLength(value.Value * scale, value.GridUnitType),
                _ => length,
            };
        }
        if (follower.Size is { } own) Grow(window, own, scale);
        follower.Changed?.Invoke();
    }

    private static void Grow(Window window, OwnSize own, double scale)
    {
        // A window can open on any monitor, so it grows only as far as the smallest one shows it whole.
        double width = double.PositiveInfinity, height = double.PositiveInfinity;
        foreach (MonitorInfo monitor in MonitorEnumerator.GetAll())
        {
            width = Math.Min(width, monitor.WorkArea.Width / monitor.ScaleFactor);
            height = Math.Min(height, monitor.WorkArea.Height / monitor.ScaleFactor);
        }

        double Larger(double length, double room) =>
            double.IsFinite(length) ? Math.Max(length, Math.Min(length * scale, room)) : length;

        window.MinWidth = Larger(own.MinWidth, width);
        // Once shown, the size is the user's; only the least width still follows the text.
        if (window.IsLoaded) return;
        window.MaxHeight = Larger(own.MaxHeight, height);
        window.Width = Larger(own.Width, width);
        window.Height = Larger(own.Height, height);
    }

    /// <summary>A window's own size at 100 %. A length it does not set is not a number and stays unset.</summary>
    private sealed record OwnSize(double MinWidth, double Width, double Height, double MaxHeight);

    private sealed class Follower(OwnSize? size, Action? changed, (string Key, object Length)[] textLengths)
    {
        internal double Applied { get; set; } = 1;
        internal OwnSize? Size { get; } = size;
        internal Action? Changed { get; } = changed;
        internal (string Key, object Length)[] TextLengths { get; } = textLengths;
    }
}
