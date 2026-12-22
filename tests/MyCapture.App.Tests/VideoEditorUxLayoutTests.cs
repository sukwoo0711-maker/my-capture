using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MyCapture.App.Recording;
using MyCapture.Core.Localization;
using MyCapture.Core.Recording;
using Xunit;
using static MyCapture.App.Tests.VideoEditorUxTrimTests;

namespace MyCapture.App.Tests;

/// <summary>
/// The recording editor says what it is and groups its commands by purpose: identity,
/// history, editing tools, then save/export; narrow windows compact instead of clipping.
/// </summary>
public sealed class VideoEditorUxLayoutTests
{
    [Fact]
    public void TitleAndHeaderNameTheRecordedVideoEditor() => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        string root = OwnedTestDirectory.Create("mc-video-ux-title-");
        VideoEditorWindow? editor = null;
        try
        {
            editor = OpenReadyEditor(root, 10_000, show: true, 1400, 820);
            FitWide(editor);
            // WindowIdentity puts the product first, as in every MyCapture window.
            Assert.Equal("MyCapture — 동영상 편집", editor.Title);
            Assert.Equal("동영상 편집 창", AutomationProperties.GetName(editor));
            var bar = Assert.Single(Descendants((DependencyObject)editor.Content).OfType<Grid>(), grid => grid.Name == "VideoEditorCommandBar");
            TextBlock[] texts = Descendants(bar).OfType<TextBlock>().Where(text => text.IsVisible).ToArray();
            Assert.DoesNotContain(texts, text => text.Text == "동영상 편집");
            TextBlock details = Assert.Single(texts, text => text.Name == "VideoHeaderDetails");
            Assert.StartsWith("동영상 0:10.000 · 640 × 360 · 30fps", details.Text);
            Assert.True(details.ActualHeight > 0);
            var commands = Assert.Single(Descendants(bar).OfType<MyCapture.App.Editing.CommandGroupsPanel>());
            Assert.True(details.TranslatePoint(default, bar).Y >= commands.TranslatePoint(default, bar).Y + commands.ActualHeight);
            Assert.True(details.TranslatePoint(default, bar).Y + details.ActualHeight <= bar.ActualHeight + .5);
        }
        finally
        {
            editor?.Close();
            OwnedTestDirectory.Delete(root);
        }
    });

    /// <summary>
    /// Fits the bar to a 1400 DIP window even where the runner screen is smaller and clamps the
    /// real window; the fitting rule, not the screen, is under test.
    /// </summary>
    private static void FitWide(VideoEditorWindow editor)
    {
        editor.Width = 1400;
        editor.UpdateLayout();
    }

    [Fact]
    public void CommandBarGroupsHistoryToolsAndOutputInOrder() => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        string root = OwnedTestDirectory.Create("mc-video-ux-groups-");
        VideoEditorWindow? editor = null;
        try
        {
            editor = OpenReadyEditor(root, 10_000, show: true, 1400, 820);
            FitWide(editor);
            var bar = Assert.Single(Descendants((DependencyObject)editor.Content).OfType<Grid>(), grid => grid.Name == "VideoEditorCommandBar");
            Assert.Equal(UiText.Get("VideoEditorUx_CommandBarName"), AutomationProperties.GetName(bar));
            double X(string name)
            {
                Button button = Assert.Single(Descendants(bar).OfType<Button>(), b => AutomationProperties.GetName(b) == name);
                Assert.True(button.IsVisible, name);
                return button.TranslatePoint(new Point(), bar).X;
            }

            // History stays first; export and save make the right-hand group.
            double[] order =
            [
                X(UiText.Get("Text_CE706412FA75")), X(UiText.Get("Text_078C44D5A66E")),
                X(UiText.Get("VideoEditorUx_Trim")), X(UiText.Get("VideoEditorUx_AddText")),
                X(UiText.Get("MediaExport_ExportFormats")), X(UiText.Get("MediaExport_SaveEdits")),
            ];
            Assert.Equal(order.Order().ToArray(), order);
            var groups = Assert.Single(Descendants(bar).OfType<MyCapture.App.Editing.CommandGroupsPanel>());
            var editing = Assert.IsType<StackPanel>(groups.Children[0]);
            Assert.Same(Field<Button>(editor, "_undoButton"), editing.Children[0]);
            Assert.Same(Field<Button>(editor, "_redoButton"), editing.Children[1]);
            var output = Assert.IsType<StackPanel>(groups.Children[1]);
            Assert.Equal("VideoExport", Assert.IsType<Button>(output.Children[0]).Name);
            Assert.Equal("VideoSave", Assert.IsType<Button>(output.Children[1]).Name);
            Assert.DoesNotContain(Descendants(bar).OfType<Button>(), b => b.Name is "NewCapture" or "CaptureOptions");

            // New capture is the compact split at the right end of the status bar, as in the image editor.
            var status = Assert.Single(Descendants((DependencyObject)editor.Content).OfType<DockPanel>(),
                panel => panel.Name == "VideoEditorStatusBar");
            var split = Assert.IsType<StackPanel>(status.Children[0]);
            Assert.Equal("NewCaptureSplit", split.Name);
            Assert.Equal(Dock.Right, DockPanel.GetDock(split));
            Button capture = Assert.Single(Descendants(split).OfType<Button>(), b => b.Name == "NewCapture");
            Button options = Assert.Single(Descendants(split).OfType<Button>(), b => b.Name == "CaptureOptions");
            Assert.True(capture.IsVisible && options.IsVisible);
            Assert.Equal(36, capture.ActualHeight);
            Assert.Equal(36, options.ActualHeight);
            double statusRight = status.TranslatePoint(new Point(status.ActualWidth, 0), (UIElement)editor.Content).X;
            double splitRight = split.TranslatePoint(new Point(split.ActualWidth + split.Margin.Right, 0), (UIElement)editor.Content).X;
            Assert.Equal(statusRight, splitRight, 1);
            Assert.True(options.TranslatePoint(new Point(), split).X > capture.TranslatePoint(new Point(), split).X);
            // Saving into the library finishes the edit, so it carries the emphasis, as Done does.
            Button saveEdits = Assert.Single(Descendants(bar).OfType<Button>(), b => AutomationProperties.GetName(b) == UiText.Get("MediaExport_SaveEdits"));
            Button exportFile = Assert.Single(Descendants(bar).OfType<Button>(), b => AutomationProperties.GetName(b) == UiText.Get("MediaExport_ExportFormats"));
            Assert.Same(saveEdits.FindResource("Button.Primary"), saveEdits.Style);
            Assert.Same(exportFile.FindResource("Button.Secondary"), exportFile.Style);
            foreach (var (name, gesture) in new[]
            {
                ("VideoEditorUx_Trim", "X"), ("VideoEditorUx_AddText", "Ctrl+T"),
            })
            {
                Button tool = Assert.Single(Descendants(bar).OfType<Button>(), b => AutomationProperties.GetName(b) == UiText.Get(name));
                Assert.Equal(gesture, AutomationProperties.GetAcceleratorKey(tool));
                Assert.False(string.IsNullOrWhiteSpace(AutomationProperties.GetHelpText(tool)), name);
                Assert.Contains(Descendants(tool).OfType<TextBlock>(), text => text.IsVisible && !string.IsNullOrWhiteSpace(text.Text));
            }
        }
        finally
        {
            editor?.Close();
            OwnedTestDirectory.Delete(root);
        }
    });

    [Theory]
    [InlineData("ko-KR")]
    [InlineData("en-US")]
    public void RemovedSegmentEnablesRestoreInMoreWithoutHidingOtherTools(string language) => StaTestHost.Run(() =>
    {
        using var culture = UiText.UseLanguage(language);
        string root = OwnedTestDirectory.Create("mc-video-ux-cut-tools-");
        VideoEditorWindow? editor = null;
        try
        {
            editor = OpenReadyEditor(root, 10_000, show: true, 760, 555);
            var layout = (Grid)editor.Content;
            Grid bar = Assert.Single(Descendants(layout).OfType<Grid>(), grid => grid.Name == "VideoEditorCommandBar");
            ContextMenu menu = Field<Button>(editor, "_moreToolsButton").ContextMenu!;
            MenuItem split = Assert.Single(menu.Items.OfType<MenuItem>(), item => item.InputGestureText == "Ctrl+K");
            Button restoreButton = Field<Button>(editor, "_restoreSegmentButton");
            MenuItem restore = Assert.Single(menu.Items.OfType<MenuItem>(), item => Equals(item.Header, AutomationProperties.GetName(restoreButton)));
            Assert.Equal(Visibility.Visible, split.Visibility);
            Assert.Equal(Visibility.Visible, restore.Visibility);
            Assert.False(restore.IsEnabled);
            foreach (double position in new[] { 2000d, 4000d })
            {
                editor.TimelineForTest.SetPlayhead(position);
                Assert.True(editor.HandleShortcut(Key.K, ModifierKeys.Control));
            }
            editor.TimelineForTest.SelectSegmentAt(3000);
            Assert.True(editor.HandleShortcut(Key.Delete, ModifierKeys.None));
            editor.TimelineForTest.SelectSegmentAt(3000);
            editor.UpdateLayout();
            Assert.Equal(Visibility.Visible, split.Visibility);
            Assert.Equal(Visibility.Visible, restore.Visibility);
            Assert.True(restore.IsEnabled);
            AssertToolsFit();

            restore.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            editor.UpdateLayout();
            Assert.Empty(Field<VideoEditDocument>(editor, "_editDocument").RemovedRanges);
            Assert.Equal(Visibility.Visible, split.Visibility);
            Assert.Equal(Visibility.Visible, restore.Visibility);
            Assert.False(restore.IsEnabled);
            AssertToolsFit();

            void AssertToolsFit()
            {
                Assert.True(Field<Button>(editor, "_trimToolButton").IsVisible);
                Button addText = Field<Button>(editor, "_addTextToolButton");
                Assert.True(addText.IsVisible || Field<Button>(editor, "_moreToolsButton").ContextMenu!.Items.OfType<MenuItem>().Any(
                    item => item.Visibility == Visibility.Visible && (string)item.Header == UiText.Get("VideoEditorUx_AddText")));
                foreach (Button button in Descendants(bar).OfType<Button>().Where(button => button.IsVisible))
                {
                    AssertInside(button, layout, layout.ActualHeight);
                    foreach (TextBlock text in Descendants(button).OfType<TextBlock>().Where(text => text.IsVisible))
                        Assert.True(text.ActualWidth + 0.5 >= text.DesiredSize.Width - text.Margin.Left - text.Margin.Right,
                            $"{language}: clipped '{text.Text}'");
                }
            }
        }
        finally
        {
            editor?.Close();
            OwnedTestDirectory.Delete(root);
        }
    });

    [Theory]
    [InlineData(760, 555)]
    [InlineData(960, 516)]
    [InlineData(1180, 760)]
    public void NarrowWindowsCompactTheCommandBarInsteadOfClippingIt(int width, int height) => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        string root = OwnedTestDirectory.Create("mc-video-ux-compact-");
        VideoEditorWindow? editor = null;
        try
        {
            editor = OpenReadyEditor(root, 10_000, show: true, width, height);
            var layout = (Grid)editor.Content;
            var bar = Assert.Single(Descendants(layout).OfType<Grid>(), grid => grid.Name == "VideoEditorCommandBar");
            foreach (Button button in Descendants(bar).OfType<Button>().Where(b => b.IsVisible))
            {
                AssertInside(button, layout, layout.ActualHeight);
                foreach (TextBlock text in Descendants(button).OfType<TextBlock>().Where(t => t.IsVisible))
                    Assert.True(text.ActualWidth + 0.5 >= text.DesiredSize.Width - text.Margin.Left - text.Margin.Right,
                        $"clipped '{text.Text}' at {width}x{height}");
            }

            // Primary edit tools and the finishing action keep full labels and hit targets.
            // Secondary actions remain reachable from More when space is tight.
            foreach (string key in new[] { "VideoEditorUx_Trim", "VideoEditorUx_AddText", "MediaExport_ExportFormats", "MediaExport_SaveEdits" })
                Assert.True(Assert.Single(Descendants(bar).OfType<Button>(), b => AutomationProperties.GetName(b) == UiText.Get(key)).IsVisible, key);
            foreach (string key in new[] { "VideoMulticut_Split", "VideoEditorUx_FrameImageEdit" })
            {
                Assert.True(Field<Button>(editor, "_moreToolsButton").ContextMenu!.Items.OfType<MenuItem>().Any(
                    item => item.Visibility == Visibility.Visible && (string)item.Header == UiText.Get(key)), key);
            }
        }
        finally
        {
            editor?.Close();
            OwnedTestDirectory.Delete(root);
        }
    });

    [Fact]
    public void ResizingRefitsTheCommandBarBothWays() => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        string root = OwnedTestDirectory.Create("mc-video-ux-resize-");
        VideoEditorWindow? editor = null;
        try
        {
            editor = OpenReadyEditor(root, 10_000, show: true, 1400, 820);
            var layout = (Grid)editor.Content;
            var bar = Assert.Single(Descendants(layout).OfType<Grid>(), grid => grid.Name == "VideoEditorCommandBar");
            // A runner screen smaller than 1400x820 clamps the window, so the widest level is
            // whatever that screen allows; the bar must compact when narrowed and return to it.
            int wide = Descendants(bar).OfType<Button>().Count(button => button.IsVisible);
            if (editor.ActualWidth >= 1399)
            {
                // At the full width the editing tools stay inline; only a clamped window may need More.
                // New capture and its options are in the status bar, not in this bar.
                Assert.Equal(7, wide);
            }

            int narrowest = wide;
            foreach (var (width, height) in new[] { (760, 555), (960, 516), (1180, 760), (760, 555), (1400, 820) })
            {
                editor.MinHeight = Math.Min(editor.MinHeight, height);
                editor.Width = width;
                editor.Height = height;
                editor.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(editor.UpdateLayout));
                Button save = Assert.Single(Descendants(bar).OfType<Button>(), b => AutomationProperties.GetName(b) == UiText.Get("MediaExport_SaveEdits"));
                AssertInside(save, layout, layout.ActualHeight);
                if (width == 760) narrowest = Descendants(bar).OfType<Button>().Count(button => button.IsVisible);
            }

            Assert.Equal(wide, narrowest);
            Assert.Equal(wide, Descendants(bar).OfType<Button>().Count(button => button.IsVisible));
        }
        finally
        {
            editor?.Close();
            OwnedTestDirectory.Delete(root);
        }
    });

    [Fact]
    public void LayerPanelKeepsTheUsersDetailsChoiceWhenLayersChange() => StaTestHost.Run(() =>
    {
        string root = OwnedTestDirectory.Create("mc-video-ux-panel-");
        VideoEditorWindow? editor = null;
        try
        {
            editor = OpenReadyEditor(root, 10_000, show: true);
            var layout = (Grid)editor.Content;
            Border panel = Field<Border>(editor, "_layerPanel");
            Grid viewport = Assert.Single(Descendants(layout).OfType<Grid>(), grid => grid.Name == "VideoPreviewViewport");
            void Settle() => editor.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(editor.UpdateLayout));
            void AddShape() => typeof(VideoEditorWindow).GetMethod("AddShapeLayer", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, [false]);
            void Undo() => typeof(VideoEditorWindow).GetMethod("RestoreEdit", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, [false]);
            double wide = viewport.ActualWidth;
            Assert.False(panel.IsVisible);
            AddShape(); Settle();
            Assert.False(panel.IsVisible);
            Assert.Equal(wide, viewport.ActualWidth, precision: 0);
            editor.SetDetailsExpandedForTest(true); Settle();
            Assert.True(panel.IsVisible);
            Assert.True(editor.IsLayerPanelVisibleForTest);
            Undo(); Settle();
            Assert.True(panel.IsVisible);
            Assert.True(editor.AreDetailsExpandedForTest);
            Assert.True(viewport.ActualWidth > 0 && viewport.ActualWidth < wide);
            Border details = Assert.Single(Descendants(layout).OfType<Border>(), border => border.Name == "VideoDetailsPanel");
            Assert.False(new Rect(viewport.TranslatePoint(new Point(), layout), viewport.RenderSize)
                .IntersectsWith(new Rect(details.TranslatePoint(new Point(), layout), details.RenderSize)));
            editor.SetDetailsExpandedForTest(false); Settle();
            Assert.False(panel.IsVisible);
            Assert.False(editor.IsLayerPanelVisibleForTest);
            Assert.Equal(wide, viewport.ActualWidth, precision: 0);
        }
        finally { editor?.Close(); OwnedTestDirectory.Delete(root); }
    });

    [Fact]
    public void DetailsToggleSitsAtTheRightOfTheSingleTransportRow() => StaTestHost.Run(() =>
    {
        string root = OwnedTestDirectory.Create("mc-video-ux-transport-");
        VideoEditorWindow? editor = null;
        try
        {
            editor = OpenReadyEditor(root, 10_000, show: true);
            var layout = (Grid)editor.Content;
            Grid transport = Assert.Single(Descendants(layout).OfType<Grid>(), panel => panel.Name == "VideoTransport");
            var details = Assert.Single(Descendants(layout).OfType<System.Windows.Controls.Primitives.ToggleButton>(), item => item.Name == "VideoDetailsToggle");
            Border time = Assert.Single(Descendants(transport).OfType<Border>(), border => border.Name == "VideoPositionChip");
            double transportRight = time.TranslatePoint(new Point(time.ActualWidth, 0), layout).X;
            double detailsLeft = details.TranslatePoint(new Point(), layout).X;
            Assert.True(detailsLeft > transportRight, $"details at {detailsLeft}, transport ends at {transportRight}");
            // This clip has no audio track, so the mute button stays collapsed and the row shows what it did.
            Assert.Equal(Visibility.Collapsed, editor.MuteButtonForTest.Visibility);
            Button[] actions = Descendants(transport).OfType<Button>().Where(button => button.Visibility == Visibility.Visible).ToArray();
            Assert.Equal(2, actions.Length); // Play and Save frame share the transport row.
            Assert.Single(actions, button => AutomationProperties.GetName(button) == UiText.Get("VideoFrame_Save"));
            Assert.Contains(Descendants(transport).OfType<Border>(), border => border.Name == "VideoPositionChip");
            Assert.Equal(2, editor.ControlRowCountForTest); // The second row is the collapsed save progress.
        }
        finally { editor?.Close(); OwnedTestDirectory.Delete(root); }
    });

    /// <summary>
    /// The save progress row's cancel button keeps the row's 12 DIP gap after the remaining
    /// time, as in the export dialog. Attaching its Esc hint reset it to the command bar's 3 DIP.
    /// </summary>
    [Fact]
    public void SaveProgressCancelKeepsTheProgressRowGap() => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        string root = OwnedTestDirectory.Create("mc-video-ux-progress-gap-");
        VideoEditorWindow? editor = null;
        try
        {
            editor = OpenReadyEditor(root, 10_000, show: true);
            MediaExportProgressRow progress = Field<MediaExportProgressRow>(editor, "_saveProgress");
            Assert.Equal(new MediaExportProgressRow().CancelButton.Margin, progress.CancelButton.Margin);
            Assert.Equal(12, progress.CancelButton.Margin.Left);
        }
        finally { editor?.Close(); OwnedTestDirectory.Delete(root); }
    });

    /// <summary>
    /// The details panel's text lines start where its buttons' chromes start. The heading and
    /// the frame position sat 3 DIP in, the start and end labels 2 DIP, and the kept and
    /// removed lengths and the layers heading at 0, so the column read as three ragged edges.
    /// </summary>
    [Theory]
    [InlineData("ko-KR")]
    [InlineData("en-US")]
    public void DetailsPanelTextAndButtonsShareOneLeftEdge(string language) => StaTestHost.Run(() =>
    {
        using var culture = UiText.UseLanguage(language);
        string root = OwnedTestDirectory.Create("mc-video-ux-details-edge-");
        VideoEditorWindow? editor = null;
        try
        {
            editor = OpenReadyEditor(root, 10_000, show: true, 1400, 820);
            editor.SetDetailsExpandedForTest(true);
            editor.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(editor.UpdateLayout));
            var layout = (Grid)editor.Content;
            ScrollViewer scroll = Assert.Single(Descendants(layout).OfType<ScrollViewer>(), viewer => viewer.Name == "VideoDetailsScroll");
            var content = (StackPanel)scroll.Content;
            StackPanel precise = Assert.Single(Descendants(content).OfType<StackPanel>(), panel => panel.Name == "VideoPreciseTransport");
            StackPanel range = Assert.Single(Descendants(content).OfType<StackPanel>(), panel => panel.Name == "VideoTrimRange");
            WrapPanel[] rows = precise.Children.OfType<WrapPanel>().ToArray();
            var edges = new (string Name, FrameworkElement Element)[]
            {
                ("heading", Assert.Single(Descendants(content).OfType<TextBlock>(), text => text.Name == "VideoDetailsHeading")),
                ("navigation", (Button)rows[0].Children[0]),
                ("frame step", (Button)rows[1].Children[0]),
                ("frame position", Field<TextBlock>(editor, "_positionFrameLabel")),
                ("start label", Assert.Single(range.Children.OfType<StackPanel>().SelectMany(row => row.Children.OfType<TextBlock>()), text => text.Text == UiText.Get("Video.TrimIn"))),
                ("end label", Assert.Single(range.Children.OfType<StackPanel>().SelectMany(row => row.Children.OfType<TextBlock>()), text => text.Text == UiText.Get("Video.TrimOut"))),
                ("reset", Field<Button>(editor, "_resetTrimButton")),
                ("kept length", Field<TextBlock>(editor, "_keptLengthLabel")),
                ("removed length", Field<TextBlock>(editor, "_removedLengthLabel")),
                ("layers heading", Assert.Single(Descendants(content).OfType<TextBlock>(), text => text.Name == "VideoLayersHeading")),
                ("edit layer", Field<Button>(editor, "_editTextButton")),
            };
            Assert.All(edges, edge =>
            {
                Assert.True(edge.Element.IsVisible, $"{edge.Name} is hidden");
                double left = edge.Element.TranslatePoint(new Point(), content).X;
                Assert.True(Math.Abs(left - VideoEditorWindow.DetailsTextInset) < 0.01, $"{edge.Name} starts at {left} DIP");
            });
        }
        finally { editor?.Close(); OwnedTestDirectory.Delete(root); }
    });

    [Fact]
    public void IdleStatusDoesNotRepeatInstructionsAlreadyAvailableInTooltips() => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        string root = OwnedTestDirectory.Create("mc-video-ux-status-");
        VideoEditorWindow? editor = null;
        try
        {
            editor = OpenReadyEditor(root, 10_000, show: true);
            TextBlock status = Field<TextBlock>(editor, "_statusLabel");
            // The layout-only clip reports a media failure after opening; the idle status is
            // what every later refresh writes.
            // The lengths live in the trim bar's summary right above, and the layer count on the
            // layer switch, so the status line no longer repeats them.
            typeof(VideoEditorWindow).GetMethod("UpdateStatusForMode", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, null);
            Assert.True(string.IsNullOrEmpty(status.Text));
            Assert.DoesNotContain("녹화 드롭", status.Text);
            Assert.True(editor.TimelineForTest.SetTrimRange(2_000, 8_000));
            typeof(VideoEditorWindow).GetMethod("UpdateStatusForMode", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, null);
            Assert.True(string.IsNullOrEmpty(status.Text));
            typeof(VideoEditorWindow).GetMethod("AddShapeLayer", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, [false]);
            typeof(VideoEditorWindow).GetMethod("UpdateStatusForMode", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, null);
            Assert.True(string.IsNullOrEmpty(status.Text));
            // Recording health moved to the clip facts in the command bar.
            TextBlock details = Field<TextBlock>(editor, "_identityDetails");
            Assert.Equal(UiText.Get("Text_C1BE53C8ADAF"), details.ToolTip);
        }
        finally
        {
            editor?.Close();
            OwnedTestDirectory.Delete(root);
        }
    });

    [Fact]
    public void LayerTracksStayVisibleBeforeAndAfterTheLastLayer() => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        string root = OwnedTestDirectory.Create("mc-video-ux-tracks-");
        VideoEditorWindow? editor = null;
        try
        {
            editor = OpenReadyEditor(root, 10_000, show: true);
            ScrollViewer tracks = Field<ScrollViewer>(editor, "_layerTracksScroll");
            Assert.Equal(Visibility.Visible, tracks.Visibility);
            typeof(VideoEditorWindow).GetMethod("AddShapeLayer", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, [false]);
            Assert.Equal(Visibility.Visible, tracks.Visibility);
            typeof(VideoEditorWindow).GetMethod("RestoreEdit", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, [false]);
            Assert.Empty(Field<VideoEditDocument>(editor, "_editDocument").FrameEditLayers);
            Assert.Equal(Visibility.Visible, tracks.Visibility);
        }
        finally
        {
            editor?.Close();
            OwnedTestDirectory.Delete(root);
        }
    });

    /// <summary>
    /// An empty layer list said nothing between its heading and the edit commands, while the
    /// tracks said 텍스트 레이어 없음. It now says so in one muted caption in its first row,
    /// starting where a row's icon starts, and gives the row back once a layer exists.
    /// </summary>
    [Theory]
    [InlineData("ko-KR", "레이어 없음")]
    [InlineData("en-US", "No layers")]
    public void EmptyLayerListSaysSoInItsFirstRow(string language, string expected) => StaTestHost.Run(() =>
    {
        using var culture = UiText.UseLanguage(language);
        string root = OwnedTestDirectory.Create("mc-video-ux-empty-layers-");
        VideoEditorWindow? editor = null;
        try
        {
            editor = OpenReadyEditor(root, 10_000, show: true, 1400, 820);
            editor.SetDetailsExpandedForTest(true);
            void Settle() => editor.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(editor.UpdateLayout));
            Settle();
            ListBox list = Field<ListBox>(editor, "_overlayList");
            Border empty = Field<Border>(editor, "_layerListEmpty");
            TextBlock text = Assert.IsType<TextBlock>(empty.Child);
            Assert.Empty(list.Items);
            Assert.True(empty.IsVisible);
            Assert.False(empty.IsHitTestVisible);
            Assert.Equal(expected, text.Text);
            // The tracks draw their empty text in Text.Secondary at caption size on one line.
            Assert.Equal(MyCapture.App.Themes.TypeScale.Caption, text.FontSize);
            Assert.Equal(((SolidColorBrush)editor.FindResource("Text.Secondary")).Color, ((SolidColorBrush)text.Foreground).Color);
            Assert.Equal(TextWrapping.NoWrap, text.TextWrapping);
            Assert.Equal(TextTrimming.CharacterEllipsis, text.TextTrimming);
            Point textAt = text.TranslatePoint(new Point(), list);
            Assert.True(textAt.Y >= 0 && textAt.Y + text.ActualHeight <= list.ActualHeight + 0.5,
                $"the empty text {textAt.Y}..{textAt.Y + text.ActualHeight} is outside the {list.ActualHeight} DIP list");

            typeof(VideoEditorWindow).GetMethod("AddShapeLayer", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, [false]);
            Settle();
            Assert.False(empty.IsVisible);
            var row = Assert.IsType<ListBoxItem>(Assert.Single(list.Items));
            MyCapture.App.Themes.SymbolIcon icon = Assert.Single(Descendants(row).OfType<MyCapture.App.Themes.SymbolIcon>());
            Point iconAt = icon.TranslatePoint(new Point(), list);
            Point rowAt = row.TranslatePoint(new Point(), list);
            Assert.True(Math.Abs(iconAt.X - textAt.X) < 0.5, $"the empty text starts at {textAt.X} DIP and a row's icon at {iconAt.X} DIP");
            double middle = textAt.Y + (text.ActualHeight / 2);
            Assert.True(middle > rowAt.Y && middle < rowAt.Y + row.ActualHeight,
                $"the empty text's middle {middle} DIP is outside the first row {rowAt.Y}..{rowAt.Y + row.ActualHeight}");

            typeof(VideoEditorWindow).GetMethod("RestoreEdit", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(editor, [false]);
            Settle();
            Assert.Empty(list.Items);
            Assert.True(empty.IsVisible);
        }
        finally
        {
            editor?.Close();
            OwnedTestDirectory.Delete(root);
        }
    });

    /// <summary>
    /// The on 자세히 toggle uses the neutral disclosure fill and a one-DIP selection edge,
    /// and its chevron turns from down to up and back. The Alt reveal scales the box the
    /// chevron sits in, so the reveal and the turn never replace each other's transform.
    /// </summary>
    [Fact]
    public void DetailsToggleFillsAndTurnsItsChevronWhileOn() => StaTestHost.Run(() =>
    {
        string root = OwnedTestDirectory.Create("mc-video-ux-details-chevron-");
        VideoEditorWindow? editor = null;
        bool? previousMotion = MyCapture.App.Themes.FluidMotion.AnimationsEnabledOverrideForTest;
        try
        {
            MyCapture.App.Themes.FluidMotion.AnimationsEnabledOverrideForTest = false;
            editor = OpenReadyEditor(root, 10_000, show: true, 1400, 820);
            void Settle() => editor.Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(editor.UpdateLayout));
            var toggle = Assert.Single(Descendants((DependencyObject)editor.Content).OfType<System.Windows.Controls.Primitives.ToggleButton>(),
                item => item.Name == "VideoDetailsToggle");
            var chevron = Assert.Single(Descendants(toggle).OfType<MyCapture.App.Themes.SymbolIcon>());
            var box = Assert.IsType<Border>(chevron.Parent);
            double Angle() => chevron.RenderTransform is RotateTransform rotate ? rotate.Angle : 0;
            Assert.Equal(0, Angle());

            editor.SetDetailsExpandedForTest(true);
            Settle();
            Assert.Equal(180, Angle());
            Assert.Equal(new Point(0.5, 0.5), chevron.RenderTransformOrigin);
            Assert.False(ReferenceEquals(box.RenderTransform, chevron.RenderTransform));
            var layer = Assert.IsType<Border>(toggle.Template.FindName("CheckedLayer", toggle));
            Assert.Equal(1, layer.Opacity);
            Assert.Equal(new Thickness(1), layer.BorderThickness);
            Assert.Equal(((SolidColorBrush)editor.FindResource("Surface.Selected")).Color, ((SolidColorBrush)layer.Background).Color);
            Assert.Equal(((SolidColorBrush)editor.FindResource("Selection.Stroke")).Color, ((SolidColorBrush)layer.BorderBrush).Color);
            // The disclosure keeps primary ink on its neutral selected surface.
            Color ink = ((SolidColorBrush)editor.FindResource("Text.Primary")).Color;
            Assert.Equal(ink, ((SolidColorBrush)toggle.Foreground).Color);
            Assert.Equal(ink, Assert.IsType<SolidColorBrush>(chevron.Stroke).Color);
            Assert.All(Descendants(toggle).OfType<TextBlock>().Where(text => !string.IsNullOrEmpty(text.Text)),
                text => Assert.Equal(ink, ((SolidColorBrush)text.Foreground).Color));

            editor.SetDetailsExpandedForTest(false);
            Settle();
            Assert.Equal(0, Angle());
        }
        finally
        {
            editor?.Close();
            MyCapture.App.Themes.FluidMotion.AnimationsEnabledOverrideForTest = previousMotion;
            OwnedTestDirectory.Delete(root);
        }
    });
}
