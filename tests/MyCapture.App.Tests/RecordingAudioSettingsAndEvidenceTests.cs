using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Recording;
using MyCapture.App.Settings;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Core.Themes;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class RecordingAudioSettingsAndEvidenceTests
{
    [Fact]
    public Task AudioSettingsSearchSaveImmediatelyAndRetainOtherPendingEdits() => Isolated(
        nameof(AudioSettingsSearchSaveImmediatelyAndRetainOtherPendingEdits), () =>
    {
        Application app = CreateApplication();
        string root = OwnedTestDirectory.Create("mc-r4-audio-settings-");
        var store = new SettingsStore(AppPaths.CreateForRoot(root), NullLogger<SettingsStore>.Instance);
        AppSettings saved = new();
        int saves = 0;
        var window = new SettingsWindow(() => saved, candidate =>
        {
            store.Save(candidate); saved = candidate; saves++;
            return new SettingsApplyResult(true, true, true, false, []);
        }, NullLogger.Instance, settingsStore: () => store, defaultCapturesRoot: () => Path.Combine(root, "captures"))
        { ScheduleDelay = (_, _) => new NoopDelay() };
        try
        {
            window.NavigateToSection(SettingsSection.Recording);
            LayoutSettingsContent(window);
            Pump();
            var draft = Assert.IsType<SettingsDraft>(window.DataContext);
            CheckBox system = Assert.IsType<CheckBox>(window.FindSettingControl(nameof(SettingsDraft.RecordSystemAudio)));
            Assert.False(draft.RecordSystemAudio);
            window.FilterSettings((string)system.Content);
            Assert.Equal(Visibility.Visible, ((TabItem)window.FindName("RecordingTab")).Visibility);
            Assert.NotNull(window.FirstSearchMatch);
            window.FilterSettings(string.Empty);
            draft.RecordingStartDelaySeconds = "7";
            ClickCheckBox(system);
            Pump();
            Assert.Equal(1, saves);
            Assert.True(store.Load().Recording.RecordSystemAudio);
            Assert.Equal(3, store.Load().Recording.StartDelaySeconds);
            saved.Recording.RecordSystemAudio = false;
            window.RefreshRecordingAudio();
            Assert.False(draft.RecordSystemAudio);
            Assert.Equal("7", draft.RecordingStartDelaySeconds);
            Assert.Equal(1, saves);
            var accepted = (Dictionary<string, object?>)typeof(SettingsWindow)
                .GetField("_acceptedValues", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            Assert.Equal(false, accepted[nameof(SettingsDraft.RecordSystemAudio)]);
            Assert.True(window.FlushPendingSettings());
            Assert.Equal(7, saved.Recording.StartDelaySeconds);
            Assert.False(saved.Recording.RecordSystemAudio);
        }
        finally { window.CloseForExit(); app.Shutdown(); FluidMotion.AnimationsEnabledOverrideForTest = null; }
    });

    [Fact]
    public Task RenderControlLabelsAndRecordingSettings() => Isolated(nameof(RenderControlLabelsAndRecordingSettings), () =>
    {
        string directory = OwnedTestDirectory.Create("mc-r4-audio-controls-evidence-");
        Application app = CreateApplication();
        try
        {
            foreach (string culture in new[] { "ko-KR", "en-US" })
            {
                using var language = UiText.UseLanguage(culture);
                // The bar before recording, then silent, with system audio and with a device that cannot be opened.
                foreach (int state in Enumerable.Range(-1, 4))
                {
                    var controls = RecordingAudioControlsTests.Create();
                    try
                    {
                        if (state >= 0) controls.PreviewAudioSessionForTest(state > 0, RecordingAudioControlsTests.Snapshot(state));
                        Border strip = RecordingAudioEvidenceTests.Field<Border>(controls, "_controlStrip");
                        foreach (double scale in new[] { 1d, 1.5d, 2d })
                        {
                            RecordingAudioControlsTests.Layout(strip);
                            foreach (string name in new[] { "_audioStatusText", "_statusText" })
                            {
                                TextBlock words = RecordingAudioEvidenceTests.Field<TextBlock>(controls, name);
                                if (words.Visibility != Visibility.Visible || words.Text.Length == 0) continue;
                                var natural = new TextBlock { Text = words.Text, FontFamily = words.FontFamily, FontSize = words.FontSize, FontWeight = words.FontWeight };
                                natural.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                                double slot = LayoutInformation.GetLayoutSlot(words).Width;
                                Assert.True(slot >= natural.DesiredSize.Width - .5,
                                    $"{culture}/{state}/{scale} {name}: '{words.Text}' needs {natural.DesiredSize.Width} and has {slot}.");
                            }
                            Save(directory, $"{culture}-controls-{(state < 0 ? "ready" : state)}-{scale * 100:0}.png", strip, scale);
                        }
                    }
                    finally { controls.Close(); }
                }
                AppSettings saved = new() { General = { Theme = AppThemeNames.Daylight } };
                var settings = new SettingsWindow(() => saved, candidate =>
                { saved = candidate; return new SettingsApplyResult(true, true, true, false, []); }, NullLogger.Instance,
                    defaultCapturesRoot: () => Path.Combine(directory, "captures"))
                {
                    Width = 1000, Height = 720, WindowStyle = WindowStyle.None, ShowInTaskbar = false,
                    ShowActivated = false, Left = -30000, Top = -30000, WindowStartupLocation = WindowStartupLocation.Manual,
                };
                try
                {
                    settings.NavigateToSection(SettingsSection.Recording);
                    LayoutSettingsContent(settings);
                    Save(directory, $"{culture}-recording-settings-100.png", (FrameworkElement)settings.Content);
                }
                finally { settings.CloseForExit(); }
            }
            Assert.Equal(26, Directory.GetFiles(directory, "*.png").Length);
            TestDiagnosticArtifacts.WriteJson(directory, "rendering.json", new
            {
                Kind = "Synthetic WPF rendering; not a desktop capture",
                Background = "SystemColors.WindowBrush", SettingsContentWidth = 1000, SettingsContentHeight = 720,
            });
            Console.WriteLine($"R4 recording controls/settings evidence: {directory}");
        }
        finally { app.Shutdown(); FluidMotion.AnimationsEnabledOverrideForTest = null; }
    });

    private static Application CreateApplication()
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        foreach (string name in new[] { "Tokens", "Symbols", "Controls" })
            app.Resources.MergedDictionaries.Add(new ResourceDictionary
                { Source = new Uri($"pack://application:,,,/MyCapture;component/Themes/{name}.xaml") });
        ThemeService.Apply(AppTheme.Daylight);
        FluidMotion.AnimationsEnabledOverrideForTest = false;
        return app;
    }
    private static void Save(string directory, string filename, FrameworkElement element, double scale = 1)
    {
        TestDiagnosticArtifacts.SavePng(directory, filename, Render(element, scale));
    }
    private static BitmapSource Render(FrameworkElement element, double scale = 1)
    {
        Assert.True(element.ActualWidth > 0 && element.ActualHeight > 0,
            $"{element.GetType().Name} must have a measured render area: {element.ActualWidth} × {element.ActualHeight}.");
        var image = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth * scale),
            (int)Math.Ceiling(element.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        var backing = new DrawingVisual();
        using (DrawingContext drawing = backing.RenderOpen())
            drawing.DrawRectangle(SystemColors.WindowBrush, null, new Rect(0, 0, element.ActualWidth, element.ActualHeight));
        image.Render(backing);
        image.Render(element);
        return image;
    }
    private static void LayoutSettingsContent(SettingsWindow window)
    {
        var content = (FrameworkElement)window.Content;
        content.Measure(new Size(1000, 720));
        content.Arrange(new Rect(0, 0, 1000, 720)); content.UpdateLayout();
        Pump();
    }
    private static void ClickCheckBox(CheckBox checkbox)
    {
        BindingExpression binding = Assert.IsType<BindingExpression>(checkbox.GetBindingExpression(ToggleButton.IsCheckedProperty));
        Assert.Equal(BindingStatus.Active, binding.Status);
        // Run ToggleButton's actual click: it preserves the binding via SetCurrentValue and
        // raises the product's normal Checked/Click events, without real input or activation.
        typeof(ToggleButton).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(checkbox, null);
        Assert.Same(binding, checkbox.GetBindingExpression(ToggleButton.IsCheckedProperty));
    }
    private static Task Isolated(string name, Action action) => SettingsThemePreviewTests.RunIsolated(name, action,
        typeof(RecordingAudioSettingsAndEvidenceTests));
    private static void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    private sealed class NoopDelay : IDisposable { public void Dispose() { } }
}
