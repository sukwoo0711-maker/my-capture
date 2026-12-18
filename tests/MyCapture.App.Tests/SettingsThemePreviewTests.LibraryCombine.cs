using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyCapture.App.Diagnostics;
using MyCapture.App.Gallery;
using MyCapture.App.Themes;
using MyCapture.Core.Annotations;
using MyCapture.Core.Localization;
using MyCapture.Core.Themes;
using MyCapture.Platform.Imaging;
using Xunit;

namespace MyCapture.App.Tests;

public sealed partial class SettingsThemePreviewTests
{
    [Fact]
    public Task LibraryCombine_SelectionOrder_ChangedSourceAndCancellation() =>
        RunIsolated(nameof(LibraryCombine_SelectionOrder_ChangedSourceAndCancellation), () =>
        {
            Application application = CreateLibraryMotionApplication();
            var fixture = CreateLibraryUxFixture("mc-combine-order-");
            GalleryWindow window = fixture.Window;
            var vm = fixture.ViewModel;
            try
            {
                window.Show();
                SettleGalleryLayout(window);
                var first = fixture.Records[0];
                var second = fixture.Records[1];
                vm.Select(second.Id);
                Assert.False(GalleryWindow.CombineCommand.CanExecute(null, window));
                vm.Select(first.Id, control: true);
                Assert.True(GalleryWindow.CombineCommand.CanExecute(null, window));
                Assert.False(GalleryWindow.CombineCommand.CanExecute(vm.FindTile(fixture.Records[2].Id), window));
                var tile = vm.FindTile(first.Id)!;
                window.PrepareTileMenu(window.TileMenu, tile);
                var command = window.TileMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, "Combine"));
                Assert.Same(GalleryWindow.CombineCommand, command.Command);
                Assert.Equal(Visibility.Visible, command.Visibility);
                Assert.Same(command.Command, ((MenuItem)window.FindName("CombineSelectedMenu")).Command);
                var saved = new List<ImageCombineResult>();
                window.ImagesCombined += saved.Add;
                int initial = fixture.Queue.Count;
                int opens = 0;
                void Combine(bool cancel = false, bool changed = false)
                {
                    var operation = window.Dispatcher.InvokeAsync(() => window.CombineSelectedAsync(images =>
                    {
                        opens++;
                        if (cancel) return null;
                        if (changed) first.ContentRevision++;
                        if (!ImageCombineLayout.TryCreate(images, new(ImageArrangement.Horizontal, 2, 2, null, false), out var layout))
                            throw new InvalidOperationException();
                        return layout.RenderAsync(editAfterSave: true).GetAwaiter().GetResult();
                    })).Task.Unwrap();
                    PumpLibraryUntil(window, () => operation.IsCompletedSuccessfully, "combine action");
                }
                Combine(cancel: true);
                Combine(changed: true);
                Assert.Empty(saved);
                Combine();
                Assert.Equal(3, opens);
                var result = Assert.Single(saved);
                Assert.True(result.EditAfterSave);
                Assert.Equal(2, result.Document.Items.OfType<ImageAnnotation>().Count());
                Assert.Equal(initial, fixture.Queue.Count);
                Assert.Equal([first.Id, second.Id], vm.Selection.SelectedIds);
                var expected = vm.SelectedTiles.Select(item => ImageCodec.TryLoad(fixture.Queue.GetFilePath(
                    item.Record, Core.Queue.CaptureFileNames.Rendered))!).ToArray();
                Assert.Equal(ImageCodec.EncodePng(expected[0]), ImageCodec.EncodePng(result.Assets["image-01.png"]));
                Assert.Equal(ImageCodec.EncodePng(expected[1]), ImageCodec.EncodePng(result.Assets["image-02.png"]));
                second.MediaKind = Core.Queue.CaptureMediaKind.Video;
                vm.Refresh();
                Assert.False(GalleryWindow.CombineCommand.CanExecute(null, window));
            }
            finally { window.CloseForExit(); application.Shutdown(); }
        });

    [Fact]
    public Task LibraryCombine_LivePreview_FollowsOptionsAndOrder() =>
        RunIsolated(nameof(LibraryCombine_LivePreview_FollowsOptionsAndOrder), () =>
        {
            var application = CreateLibraryMotionApplication();
            FluidMotion.AnimationsEnabledOverrideForTest = false;
            try
            {
                foreach (var (culture, theme, code) in new[]
                    { ("ko-KR", AppTheme.GlassLight, "ko"), ("en-US", AppTheme.Glass, "en") })
                {
                    using var language = UiText.UseLanguage(culture);
                    ThemeService.Apply(theme);
                    var inputs = new[] { "capture-region", "capture-window", "capture-scroll", "capture-delay" }.Select(name =>
                        ImageCodec.TryLoad(Path.Combine(AppContext.BaseDirectory, "Assets", "Tutorials", $"{name}.{code}.jpg"))
                            ?? throw new FileNotFoundException(name)).ToArray();
                    var dialog = new ImageCombineDialog(UiText.Get("Combine.Action"), inputs)
                    {
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = -10000, Top = -10000, ShowInTaskbar = false, ShowActivated = false,
                    };
                    try
                    {
                        dialog.Show();
                        SettleGalleryLayout(dialog);
                        Assert.True(dialog.GridMode.IsChecked);
                        Assert.Equal(4, dialog.Order.Items.Count);
                        Assert.NotNull(dialog.Picture.Source);
                        Assert.True(dialog.Save.IsEnabled);
                        var source = dialog.Order.SelectedItem;
                        dialog.MoveDown.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Assert.Same(source, dialog.Order.Items[1]);
                        Assert.True(dialog.MoveUp.IsEnabled);
                        dialog.VerticalMode.IsChecked = true;
                        Assert.False(dialog.Columns.IsEnabled);
                        dialog.HorizontalMode.IsChecked = true;
                        dialog.MatchWidth.IsChecked = true;
                        dialog.WidthPixels.Text = "480";
                        dialog.Gap.Text = "0";
                        Assert.Equal(1920, dialog.Picture.Source.Width);
                        dialog.WidthPixels.Text = "32767";
                        Assert.False(dialog.Edit.IsEnabled);
                        Assert.False(dialog.Save.IsEnabled);
                        Assert.NotEmpty(dialog.Problem.Text);
                        dialog.WidthPixels.Text = "480";
                        dialog.Gap.Text = "18";
                        dialog.GridMode.IsChecked = true;
                        dialog.Numbered.IsChecked = true;
                        dialog.Columns.Text = "2";
                        Assert.True(dialog.Edit.IsEnabled);
                        Assert.Equal(978, dialog.Picture.Source.Width);
                        Assert.Equal(string.Empty, dialog.Problem.Text);
                        if (Environment.GetEnvironmentVariable("MYCAPTURE_COMBINE_EVIDENCE") is { Length: > 0 } path)
                            SaveOverhaulEvidence(dialog, DiagnosticOutputPaths.Create(path), $"combine-{code}.png");
                    }
                    finally { dialog.Close(); }
                }
            }
            finally { FluidMotion.AnimationsEnabledOverrideForTest = null; application.Shutdown(); }
        });
}
