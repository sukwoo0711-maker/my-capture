using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using MyCapture.App.Themes;
using MyCapture.Core.Themes;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// Windows announces a preference change for wallpaper, locale, power and policy updates as well as for
/// colors. Only a change the palette is made from may swap the shared resources of every open window.
/// </summary>
public sealed class SystemThemeRefreshTests
{
    [Fact]
    public void NotificationsThatChangeNoColorLeaveTheThemeAlone() => Simulate((resources, state) =>
    {
        object surface = resources["Surface.Base"];
        int version = ThemeService.ResourceVersion;
        int guides = 0;
        void OnGuideChanged() => guides++;
        ThemeService.CaptureGuideChanged += OnGuideChanged;
        try
        {
            for (int notification = 0; notification < 10; notification++) Notify(resources, state);
        }
        finally { ThemeService.CaptureGuideChanged -= OnGuideChanged; }

        Assert.Equal(version, ThemeService.ResourceVersion);
        Assert.Same(surface, resources["Surface.Base"]);
        Assert.Equal(0, guides);
    });

    [Fact]
    public void EveryRealChangeStillReachesTheThemeOnce() => Simulate((resources, state) =>
    {
        Assert.Equal(Palette(AppTheme.Glass), Base(resources));
        ChangesOnce(() => state.Light = true, Palette(AppTheme.GlassLight));
        ChangesOnce(() => state.Light = false, Palette(AppTheme.Glass));
        ChangesOnce(() => state.Contrast = true, SystemHighContrastThemeTests.NightSky[SystemColorRole.Window]);
        // Another contrast theme keeps the switch on and only replaces the system colors.
        ChangesOnce(() => state.Colors = SystemHighContrastThemeTests.Desert,
            SystemHighContrastThemeTests.Desert[SystemColorRole.Window]);
        ChangesOnce(() => state.Contrast = false, Palette(AppTheme.Glass));

        void ChangesOnce(Action change, Color expected)
        {
            change();
            int version = ThemeService.ResourceVersion;
            Notify(resources, state);
            Assert.Equal(expected, Base(resources));
            Assert.Equal(version + 1, ThemeService.ResourceVersion);
            Notify(resources, state);
            Assert.Equal(version + 1, ThemeService.ResourceVersion);
        }
    });

    /// <summary>The app's own high-contrast palette draws its capture guides in the system colors.</summary>
    [Fact]
    public void TheAppHighContrastPaletteFollowsNewSystemColors() => Simulate((resources, state) =>
    {
        ThemeService.Apply(AppTheme.HighContrast);
        Notify(resources, state);
        int version = ThemeService.ResourceVersion;
        Notify(resources, state);
        Assert.Equal(version, ThemeService.ResourceVersion);
        state.Colors = SystemHighContrastThemeTests.Desert;
        Notify(resources, state);
        Assert.Equal(version + 1, ThemeService.ResourceVersion);
    });

    private sealed class WindowsState
    {
        internal bool Light { get; set; }
        internal bool Contrast { get; set; }
        internal IReadOnlyDictionary<SystemColorRole, Color> Colors { get; set; } = SystemHighContrastThemeTests.NightSky;
    }

    private static void Simulate(Action<ResourceDictionary, WindowsState> body) => StaTestHost.Run(() =>
    {
        AppTheme previous = ThemeService.Current;
        Func<bool>? previousReader = ThemeService.SystemLightThemeReaderForTest;
        var state = new WindowsState();
        ThemeService.SystemLightThemeReaderForTest = () => state.Light;
        ThemeService.SystemHighContrastOverrideForTest = false;
        ThemeService.SystemColorsOverrideForTest = role => state.Colors[role];
        try
        {
            ThemeService.Apply(AppTheme.System);
            ResourceDictionary resources = SystemHighContrastThemeTests.LoadTheme();
            ThemeService.ApplyResources(AppTheme.System, resources, ThemeService.CaptureGuideColor,
                systemHighContrast: false, ThemeService.CurrentAccent);
            body(resources, state);
        }
        finally
        {
            ThemeService.SystemColorsOverrideForTest = null;
            ThemeService.SystemHighContrastOverrideForTest = null;
            ThemeService.SystemLightThemeReaderForTest = previousReader;
            ThemeService.Apply(previous);
        }
    });

    private static void Notify(ResourceDictionary resources, WindowsState state)
    {
        Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
        DispatcherOperation refresh = ThemeService.ScheduleSystemThemeRefresh(dispatcher, resources, () => state.Contrast);
        dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(static () => { }));
        Assert.Equal(DispatcherOperationStatus.Completed, refresh.Status);
    }

    private static Color Base(ResourceDictionary resources) => ((SolidColorBrush)resources["Surface.Base"]).Color;

    private static Color Palette(AppTheme theme)
    {
        ThemeColor color = ThemeCatalog.ColorsFor(theme)["Surface.Base"];
        return Color.FromArgb(color.A, color.R, color.G, color.B);
    }
}
