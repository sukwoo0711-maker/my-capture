using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using MyCapture.App.Editing;
using MyCapture.Core.Annotations;
using MyCapture.Core.Localization;
using MyCapture.Core.Primitives;
using Xunit;
using static MyCapture.App.Tests.EditorKeysTests;

namespace MyCapture.App.Tests;

/// <summary>
/// The image editor's flow: Esc steps back then closes, closing asks before dropping edits,
/// rotation is available in both command bar modes, the tool rail is
/// grouped, and the editor confirms a capture that is already saved and copied.
/// </summary>
public sealed class EditorFlowTests
{
    // ---- Esc ---------------------------------------------------------------------------

    [Fact]
    public void EscapeFinishesTypingThenClearsTheSelectionThenReturnsToSelectAndAsksToClose() => StaTestHost.Run(() =>
    {
        using EditorWindowHost host = EditorWindowHost.Create();
        AnnotationEditorControl editor = host.Editor;
        AnnotationEditorController controller = Controller(editor);

        // 1. Typing: Esc commits the new caption as a single undo step.
        Invoke(editor, "PlaceTextBox", new PointD(40, 40));
        Field<TextBox>(editor, "_activeTextBox").Text = "메모";
        Assert.True(Press(Field<TextBox>(editor, "_activeTextBox"), Key.Escape, ime: false));
        Assert.Null(Field<TextBox?>(editor, "_activeTextBox"));
        Assert.Equal("메모", Assert.IsType<TextAnnotation>(Assert.Single(controller.Document.Items)).Text);
        Assert.True(controller.PerformUndo());
        Assert.Empty(controller.Document.Items);
        Assert.Same(editor, Keyboard.FocusedElement);
        Assert.True(host.Window.IsVisible);

        // Commit a separate caption for the remaining selection and tool checks.
        Invoke(editor, "PlaceTextBox", new PointD(40, 40));
        Field<TextBox>(editor, "_activeTextBox").Text = "메모";
        Invoke(editor, "CommitActiveText");
        Assert.Equal("메모", Assert.IsType<TextAnnotation>(Assert.Single(controller.Document.Items)).Text);

        // 2. A selection: Esc clears it and keeps the tool.
        controller.SetSelected(controller.Document.Items[0]);
        Assert.True(Press(editor, Key.R, ime: false));
        controller.SetSelected(controller.Document.Items[0]);
        Assert.True(Press(editor, Key.Escape, ime: false));
        Assert.Null(controller.Selected);
        Assert.Equal(EditorTool.Rectangle, controller.Tool);
        Assert.Equal(UiText.Get("EditorFlow_SelectionCleared"), editor.StatusText);

        // 3. A drawing tool: Esc returns to the select tool.
        Assert.True(Press(editor, Key.Escape, ime: false));
        Assert.Equal(EditorTool.Select, controller.Tool);

        // 4. Nothing left to step back from: Esc uses the existing unsaved-edit prompt.
        int asked = 0;
        host.Window.ConfirmClose = () => { asked++; return EditorCloseChoice.DontSave; };
        Assert.True(Press(editor, Key.Escape, ime: false));
        Assert.Equal(EditorTool.Select, controller.Tool);
        Assert.Single(controller.Document.Items);
        Assert.False(host.Window.IsVisible);
        Assert.Equal(1, asked);
        Assert.False(host.Window.WasCommitted);
    });

    [Fact]
    public void EscapeInCropModeCancelsTheFrameAndKeepsTheEditorOpen() => StaTestHost.Run(() =>
    {
        using EditorWindowHost host = EditorWindowHost.Create();
        Assert.True(Press(host.Editor, Key.X, ime: false));
        host.Editor.PendingCrop!.SetWidth(200);
        Assert.True(Press(host.Editor, Key.Escape, ime: false));
        Assert.Null(host.Editor.PendingCrop);
        Assert.False(host.Editor.IsCropCommandBarVisible);
        Assert.Equal(640, host.Editor.DisplayedBitmap.PixelWidth);
        Assert.True(host.Window.IsVisible);
    });

    // ---- Unsaved edits and closing ---------------------------------------------------

    [Fact]
    public void UnsavedChangesFollowTheUndoStackTypingAndAnOpenCropFrame() => StaTestHost.Run(() =>
    {
        using EditorWindowHost host = EditorWindowHost.Create();
        AnnotationEditorControl editor = host.Editor;
        AnnotationEditorController controller = Controller(editor);
        Assert.False(editor.HasUnsavedChanges);

        // An empty caption being typed is not an edit; one with text is.
        Invoke(editor, "PlaceTextBox", new PointD(40, 40));
        Assert.False(editor.HasUnsavedChanges);
        Field<TextBox>(editor, "_activeTextBox").Text = "a";
        Assert.True(editor.HasUnsavedChanges);
        Field<TextBox>(editor, "_activeTextBox").Text = string.Empty;
        Invoke(editor, "CommitActiveText");
        Assert.False(editor.HasUnsavedChanges);

        // A drawn shape is; undoing back to the opened state is not.
        AddRectangle(controller);
        Assert.True(editor.HasUnsavedChanges);
        Assert.True(controller.PerformUndo());
        Assert.False(editor.HasUnsavedChanges);

        // An open crop frame counts only once it differs from the whole image.
        Assert.True(Press(editor, Key.X, ime: false));
        Assert.False(editor.HasUnsavedChanges);
        editor.PendingCrop!.SetWidth(200);
        Assert.True(editor.HasUnsavedChanges);
        editor.CancelPendingCrop();

        // A rotation is an edit.
        Assert.True(Press(editor, Key.Q, ime: false));
        Assert.True(editor.HasUnsavedChanges);
    });

    [Fact]
    public void ClosingWithoutChangesNeverAsks() => StaTestHost.Run(() =>
    {
        foreach (bool titleBar in new[] { false, true })
        {
            using EditorWindowHost host = EditorWindowHost.Create();
            int asked = 0, cancelled = 0;
            host.Window.ConfirmClose = () => { asked++; return EditorCloseChoice.Cancel; };
            host.Window.Cancelled += (_, _) => cancelled++;
            if (titleBar) SendCloseCommand(host.Window); else host.Window.RequestClose();
            Assert.False(host.Window.IsVisible);
            Assert.Equal(0, asked);
            Assert.Equal(1, cancelled);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosingWithChangesAsksAndCancelKeepsEverything(bool titleBar) => StaTestHost.Run(() =>
    {
        using EditorWindowHost host = EditorWindowHost.Create();
        AddRectangle(Controller(host.Editor));
        int asked = 0;
        host.Window.ConfirmClose = () => { asked++; return EditorCloseChoice.Cancel; };
        if (titleBar) SendCloseCommand(host.Window); else host.Window.RequestClose();
        Drain(host.Editor);
        Assert.Equal(1, asked);
        Assert.True(host.Window.IsVisible);
        Assert.Single(Controller(host.Editor).Document.Items);
        Assert.True(host.Editor.HasUnsavedChanges);
    });

    [Fact]
    public void DontSaveClosesWithoutCommitting() => StaTestHost.Run(() =>
    {
        using EditorWindowHost host = EditorWindowHost.Create();
        AddRectangle(Controller(host.Editor));
        int commits = 0, cancelled = 0;
        host.Window.CommitRequested = _ => { commits++; return Task.FromResult(true); };
        host.Window.Cancelled += (_, _) => cancelled++;
        host.Window.ConfirmClose = () => EditorCloseChoice.DontSave;
        SendCloseCommand(host.Window);
        Assert.False(host.Window.IsVisible);
        Assert.Equal(0, commits);
        Assert.Equal(1, cancelled);
        Assert.False(host.Window.WasCommitted);
    });

    [Fact]
    public void SaveAndCloseRunsTheDoneCommitAndClosesOnlyWhenItSucceeds() => StaTestHost.Run(() =>
    {
        using EditorWindowHost host = EditorWindowHost.Create();
        AddRectangle(Controller(host.Editor));
        var actions = new List<EditorCommitAction>();
        bool succeed = false;
        host.Window.CommitRequested = result => { actions.Add(result.Action); return Task.FromResult(succeed); };
        host.Window.ConfirmClose = () => EditorCloseChoice.SaveAndClose;

        // A failed save keeps the editor and the edit, and says so.
        host.Window.RequestClose();
        Drain(host.Editor);
        Assert.Equal(new[] { EditorCommitAction.Done }, actions);
        Assert.True(host.Window.IsVisible);
        Assert.Equal(UiText.Get("Text_06F58809C083"), host.Editor.StatusText);

        succeed = true;
        int committed = 0;
        host.Window.Committed += (_, _) => committed++;
        SendCloseCommand(host.Window);
        Drain(host.Editor);
        Assert.Equal(new[] { EditorCommitAction.Done, EditorCommitAction.Done }, actions);
        Assert.False(host.Window.IsVisible);
        Assert.True(host.Window.WasCommitted);
        Assert.Equal(1, committed);
    });

    [Fact]
    public void ClosingFromCodeDoesNotAsk() => StaTestHost.Run(() =>
    {
        // Retake, the owner closing and application exit close from code; WPF ignores a
        // cancelled close during exit, so only user closes are confirmed.
        using EditorWindowHost host = EditorWindowHost.Create();
        AddRectangle(Controller(host.Editor));
        int asked = 0;
        host.Window.ConfirmClose = () => { asked++; return EditorCloseChoice.Cancel; };
        host.Window.Close();
        Assert.False(host.Window.IsVisible);
        Assert.Equal(0, asked);
    });

    [Fact]
    public void CloseDialogOffersSaveDontSaveAndCancelInWinUiOrder() => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        foreach ((string id, EditorCloseChoice expected) in new[] { ("save", EditorCloseChoice.SaveAndClose), ("dont", EditorCloseChoice.DontSave), ("cancel", EditorCloseChoice.Cancel) })
        {
            var dialog = new EditorCloseDialog
            {
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -4000, Top = -4000, ShowActivated = false,
            };
            dialog.Show();
            Button[] buttons = Descendants(dialog).OfType<Button>().ToArray();
            Assert.Equal(new[] { "저장하고 닫기", "저장 안 함", "취소" }, buttons.Select(button =>
                SurfaceShortcutHintTests.PrimaryContent(button) is TextBlock label ? label.Text : (string)button.Content));
            Assert.True(dialog.SaveButton.IsDefault);
            Assert.True(dialog.CancelButton.IsCancel);
            Assert.False(dialog.DontSaveButton.IsDefault || dialog.DontSaveButton.IsCancel);
            // The heading and message keep Korean words whole when they wrap; the words are the same.
            Assert.Contains(Descendants(dialog).OfType<TextBlock>(), text => MyCapture.App.Themes.KoreanWordWrap.Strip(text.Text) == "편집한 내용을 저장하시겠습니까?");
            Assert.Contains(Descendants(dialog).OfType<TextBlock>(), text => MyCapture.App.Themes.KoreanWordWrap.Strip(text.Text) == "저장하지 않으면 이번에 편집한 내용이 사라집니다.");
            Assert.Equal("편집한 내용을 저장하시겠습니까?", System.Windows.Automation.AutomationProperties.GetName(dialog.Heading));
            Button pressed = id switch { "save" => dialog.SaveButton, "dont" => dialog.DontSaveButton, _ => dialog.CancelButton };
            pressed.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal(expected, dialog.Choice);
            Assert.False(dialog.IsVisible);
        }
    });

    // ---- Copy and Done -----------------------------------------------------------------

    // The owner decided in real-device testing (2026-10-12) that Copy and Ctrl+C finish the edit:
    // save, copy and close like Done. 4.6.0 split them into a copy-only command by mistake; this
    // was restored on 2026-10-25. Do not change it without asking the owner.
    [Fact]
    public void CopyAndCtrlCFinishTheEditLikeDone_OwnerDecision() => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        using EditorWindowHost host = EditorWindowHost.Create();
        AddRectangle(Controller(host.Editor));
        var results = new Queue<bool>([false, true]);
        var actions = new List<EditorCommitAction>();
        host.Window.CommitRequested = result => { actions.Add(result.Action); return Task.FromResult(results.Dequeue()); };
        int completed = 0;
        host.Window.Committed += (_, _) => completed++;
        Assert.Equal("클립보드에 복사하고 라이브러리에 저장한 뒤 닫기 (Ctrl+C / Ctrl+Enter)", Command(host.Editor, "EditorFlowDone").ToolTip);

        // A failed save keeps the editor open for a retry, as Done does.
        ClickCommand(host.Editor, "EditorFlowDone");
        Assert.Equal(UiText.Get("Text_06F58809C083"), host.Editor.StatusText);
        Assert.True(host.Window.IsVisible);
        Assert.True(host.Editor.IsHitTestVisible);

        Assert.True(host.Editor.HandleShortcut(Key.C, ModifierKeys.Control));
        Assert.Equal(new[] { EditorCommitAction.Done, EditorCommitAction.Done }, actions);
        Assert.Equal(1, completed);
    });

    [Fact]
    public void FinishingCommandsSayWhatTheyDoAndFollowWinUiOrder() => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        using EditorWindowHost host = EditorWindowHost.Create();
        Button save = Command(host.Editor, "EditorFlowSaveToFile");
        Assert.Equal("파일로 저장", AutomationProperties.GetName(save));
        Assert.Contains(Descendants(save).OfType<TextBlock>(), text => text.Text == "파일로 저장");
        Assert.Equal("이미지를 파일로 저장", save.ToolTip);
        // The menu command that opens the export dialog ends with an ellipsis; the dialog's title does not.
        Button more = Command(host.Editor, "EditorFlowMore");
        Assert.Equal(new[] { UiText.Get("Text_DFC084A111D0"), UiText.Get("Text_A81F975C401F") },
            save.ContextMenu!.Items.OfType<MenuItem>().Select(item => item.Header));
        MenuItem export = more.ContextMenu!.Items.OfType<MenuItem>().First();
        Assert.Equal("이미지 내보내기…", export.Header);
        Assert.Equal("이미지 내보내기…", AutomationProperties.GetName(export));
        Assert.Equal("이미지 내보내기", UiText.Get("ExportReduction_Title"));
        Assert.Equal("클립보드에 복사하고 라이브러리에 저장한 뒤 닫기 (Ctrl+C / Ctrl+Enter)", Command(host.Editor, "EditorFlowDone").ToolTip);
        Assert.Equal("복사하고 닫기", AutomationProperties.GetName(Command(host.Editor, "EditorFlowDone")));

        // The result group exposes saving, finishing, pinning and subordinate results in that order.
        string[] order = Descendants(host.Editor).OfType<Button>()
            .Select(AutomationProperties.GetAutomationId)
            .Where(id => id is "EditorFlowSaveToFile" or "EditorFlowCopy" or "EditorFlowDone" or "EditorFlowCancel" or "EditorFlowPin" or "EditorFlowMore").ToArray();
        Assert.Equal(new[] { "EditorFlowSaveToFile", "EditorFlowDone", "EditorFlowPin", "EditorFlowMore" }, order);
    });

    [Theory]
    [InlineData("ko-KR")]
    [InlineData("en-US")]
    public void KeyboardOpensMoreAndAutomationExportKeepsItsReductionRoute(string language) => StaTestHost.Run(() =>
    {
        using var culture = UiText.UseLanguage(language);
        using EditorWindowHost host = EditorWindowHost.Create();
        var requests = new List<AnnotationEditingResult>();
        // Observe the real editor handoff without opening a file dialog or touching the clipboard.
        host.Window.CommitRequested = result => { requests.Add(result); return Task.FromResult(false); };
        Button pin = Command(host.Editor, "EditorFlowPin");
        Button more = Command(host.Editor, "EditorFlowMore");
        ContextMenu menu = more.ContextMenu!;
        int opened = 0, moreClicks = 0, exportClicks = 0;
        menu.Opened += (_, _) => opened++;
        more.Click += (_, _) => moreClicks++;
        try
        {
            Drain(host.Editor);
            Assert.True(pin.Focus());
            Assert.True(pin.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
            Assert.Same(more, Keyboard.FocusedElement);
            Assert.True(Press(more, Key.Enter, ime: false));
            Drain(host.Editor);
            Assert.True(menu.IsOpen);
            Assert.Same(more, menu.PlacementTarget);
            Assert.Equal(PlacementMode.Bottom, menu.Placement);
            MenuItem export = Assert.IsType<MenuItem>(menu.Items[0]);
            Assert.Equal(UiText.Get("Library.ExportImage"), export.Header);
            export.Click += (_, _) => exportClicks++;
            // Invoke the shown item's accessibility command: keyboard disclosure above
            // is real, while this offscreen popup does not require native HWND focus.
            var peer = Assert.IsType<MenuItemAutomationPeer>(UIElementAutomationPeer.CreatePeerForElement(export));
            Assert.IsAssignableFrom<IInvokeProvider>(peer.GetPattern(PatternInterface.Invoke)).Invoke();
            Drain(host.Editor);
            AnnotationEditingResult reduced = Assert.Single(requests);
            Assert.Equal(EditorCommitAction.SaveAs, reduced.Action);
            Assert.True(reduced.ReduceExport);
            Assert.Equal(640, reduced.SelectedBitmap.PixelWidth);
            Assert.Equal(360, reduced.SelectedBitmap.PixelHeight);
            Assert.True(host.Window.IsVisible);
            Assert.False(host.Window.WasCommitted);
            // Native popup focus, automatic dismissal and Escape dismissal require
            // desktop verification; this offscreen fixture proves disclosure and routing.
            Assert.Equal(1, opened);
            Assert.Equal(1, moreClicks);
            Assert.Equal(1, exportClicks);

            // The neighbouring ordinary Save as command retains its distinct, unreduced route.
            MenuItem saveAs = Command(host.Editor, "EditorFlowSaveToFile").ContextMenu!.Items
                .OfType<MenuItem>().Single(item => Equals(item.Header, UiText.Get("Text_A81F975C401F")));
            saveAs.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Drain(host.Editor);
            Assert.Equal(2, requests.Count);
            Assert.Equal(EditorCommitAction.SaveAs, requests[1].Action);
            Assert.False(requests[1].ReduceExport);
            Assert.True(host.Window.IsVisible);
        }
        finally { menu.IsOpen = false; }
    });

    // ---- Crop mode --------------------------------------------------------------------

    [Fact]
    public void CropModeSwapsTheCommandBarAndKeepsTheSharedRotationCommands() => StaTestHost.Run(() =>
    {
        using EditorWindowHost host = EditorWindowHost.Create();
        AnnotationEditorControl editor = host.Editor;
        AnnotationEditorController controller = Controller(editor);
        Button rotateLeft = Field<Button>(editor, "_rotateLeftButton");
        Button crop = Command(editor, "Capture410Crop");
        Assert.True(crop.IsVisible);
        Assert.False(rotateLeft.IsVisible);
        Assert.True(Command(editor, "EditorRotateLeft").IsVisible);
        Assert.True(Command(editor, "EditorRotateRight").IsVisible);
        Assert.False(editor.IsCropCommandBarVisible);

        // Q and W rotate from anywhere, crop mode or not.
        Assert.True(Press(editor, Key.W, ime: false));
        Assert.Equal(1, controller.RotationTurns);

        crop.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        host.Window.UpdateLayout();
        Assert.True(editor.IsCropCommandBarVisible);
        Assert.NotNull(editor.PendingCrop);
        Assert.False(crop.IsVisible);
        Assert.False(Command(editor, "EditorRotateLeft").IsVisible);
        Assert.False(Command(editor, "EditorRotateRight").IsVisible);
        Assert.True(rotateLeft.IsVisible);
        Assert.True(Command(editor, "EditorFlowCropApply").IsVisible);
        Assert.True(Command(editor, "EditorFlowCropCancel").IsVisible);
        Assert.True(Command(editor, "Capture410AutoTrim").IsVisible);
        Assert.True(Field<ComboBox>(editor, "_cropRatio").IsVisible);
        // The finishing commands and the panel's former Apply/Cancel are gone in crop mode.
        Assert.False(Command(editor, "EditorFlowDone").IsVisible);
        Assert.DoesNotContain(Descendants(Field<Border>(editor, "_inspectorPanel")).OfType<Button>(), button => button.IsVisible);

        // Rotating inside crop mode starts the frame over on the turned image, keeping the ratio.
        Field<ComboBox>(editor, "_cropRatio").SelectedIndex = 2; // 1:1
        rotateLeft.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(0, controller.RotationTurns);
        Assert.NotNull(editor.PendingCrop);
        Assert.Equal(editor.PendingCrop!.Region.Width, editor.PendingCrop.Region.Height, 3);
        Assert.True(Press(editor, Key.Q, ime: false));
        Assert.Equal(3, controller.RotationTurns);
        Assert.True(editor.IsCropCommandBarVisible);

        Command(editor, "EditorFlowCropApply").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Null(editor.PendingCrop);
        Assert.False(editor.IsCropCommandBarVisible);
        Assert.Equal(editor.DisplayedBitmap.PixelWidth, editor.DisplayedBitmap.PixelHeight);
        Assert.Equal(EditorTool.Select, controller.Tool);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CommandBarRotationRunsWithoutCropAndUndoKeepsTheSelectedTool(bool pen) => StaTestHost.Run(() =>
    {
        using EditorWindowHost host = EditorWindowHost.Create();
        AnnotationEditorControl editor = host.Editor;
        AnnotationEditorController controller = Controller(editor);
        EditorTool tool = pen ? EditorTool.Pen : EditorTool.Select;
        Invoke(editor, "SelectTool", tool);
        host.Window.UpdateLayout();
        int width = editor.DisplayedBitmap.PixelWidth, height = editor.DisplayedBitmap.PixelHeight;
        Button left = Command(editor, "EditorRotateLeft");
        Button right = Command(editor, "EditorRotateRight");
        Assert.False(editor.IsCropCommandBarVisible);
        left.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(3, controller.RotationTurns);
        Assert.Equal(tool, controller.Tool);
        Assert.Null(editor.PendingCrop);
        Assert.Equal(height, editor.DisplayedBitmap.PixelWidth);
        Assert.Equal(width, editor.DisplayedBitmap.PixelHeight);

        Field<Button>(editor, "_undoButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(0, controller.RotationTurns);
        Assert.Equal(tool, controller.Tool);
        Assert.Equal(width, editor.DisplayedBitmap.PixelWidth);
        Assert.Equal(height, editor.DisplayedBitmap.PixelHeight);
        Field<Button>(editor, "_redoButton").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(3, controller.RotationTurns);
        Assert.Equal(tool, controller.Tool);
        right.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(0, controller.RotationTurns);
        Assert.Equal(tool, controller.Tool);
        Assert.Null(editor.PendingCrop);
    });

    [Fact]
    public void CropRotationHasOneTabOrderAndReturnsFocusWhenItsBarCloses() => StaTestHost.Run(() =>
    {
        using EditorWindowHost host = EditorWindowHost.Create();
        AnnotationEditorControl editor = host.Editor;
        Button left = Field<Button>(editor, "_rotateLeftButton");
        Button right = Field<Button>(editor, "_rotateRightButton");
        Assert.False(left.IsVisible || right.IsVisible);
        Assert.True(Command(editor, "EditorRotateLeft").Focus());
        Assert.True(editor.HandleShortcut(Key.X, ModifierKeys.None));
        host.Window.UpdateLayout();
        Assert.True(editor.IsCropCommandBarVisible);
        Assert.Same(editor, Keyboard.FocusedElement);
        Assert.True(left.IsVisible && right.IsVisible);
        Assert.Single(Descendants(editor).OfType<Button>(), button => ReferenceEquals(button, left));
        Assert.Single(Descendants(editor).OfType<Button>(), button => ReferenceEquals(button, right));
        Assert.True(left.Focus());
        Assert.True(left.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
        Assert.Same(right, Keyboard.FocusedElement);
        editor.CancelPendingCrop();
        host.Window.UpdateLayout();
        Assert.False(editor.IsCropCommandBarVisible);
        Assert.Same(editor, Keyboard.FocusedElement);
        Assert.False(left.IsVisible || right.IsVisible);
        Assert.True(Command(editor, "EditorRotateLeft").IsVisible);
        Assert.True(Command(editor, "EditorRotateRight").IsVisible);
        Assert.Single(Descendants(editor).OfType<Button>(), button => ReferenceEquals(button, left));
        Assert.Single(Descendants(editor).OfType<Button>(), button => ReferenceEquals(button, right));
    });

    [Theory]
    [InlineData("ko-KR")]
    [InlineData("en-US")]
    public void EditRotationCommandsFollowCropAndKeepTheirNamesAndKeysWithoutOverflow(string language) => StaTestHost.Run(() =>
    {
        using var culture = UiText.UseLanguage(language);
        using EditorWindowHost host = EditorWindowHost.Create();
        Button crop = Command(host.Editor, "Capture410Crop");
        Button[] rotations = [Command(host.Editor, "EditorRotateLeft"), Command(host.Editor, "EditorRotateRight")];
        var group = Assert.IsType<StackPanel>(crop.Parent);
        int cropIndex = group.Children.IndexOf(crop);
        Assert.Same(rotations[0], group.Children[cropIndex + 1]);
        Assert.Same(rotations[1], group.Children[cropIndex + 2]);
        Assert.DoesNotContain(Descendants(host.Editor).OfType<Button>(),
            button => AutomationProperties.GetAutomationId(button) == "EditorMore");
        Assert.Equal(new[] { UiText.Get("EditorUx_RotateLeftHint"), UiText.Get("EditorUx_RotateRightHint") },
            rotations.Select(AutomationProperties.GetName));
        Assert.Equal(new[] { "Q", "W" }, rotations.Select(AutomationProperties.GetAcceleratorKey));
        foreach (Button rotation in rotations)
        {
            Assert.True(rotation.IsVisible);
            Assert.True((bool)rotation.GetValue(CommandButtonPresentation.AlwaysIconProperty));
            Assert.Null(rotation.ContextMenu);
            string tooltip = Assert.IsType<string>(rotation.ToolTip);
            Assert.Contains(AutomationProperties.GetName(rotation), tooltip);
            Assert.Contains(AutomationProperties.GetAcceleratorKey(rotation), tooltip);
            var face = Assert.IsType<Grid>(rotation.Content);
            Assert.All(Descendants(face.Children[0]).OfType<TextBlock>(),
                label => Assert.Equal(Visibility.Collapsed, label.Visibility));
        }

        Assert.True(Press(host.Editor, Key.Q, ime: false));
        Assert.Equal(3, Controller(host.Editor).RotationTurns);
        Assert.True(Press(host.Editor, Key.W, ime: false));
        Assert.Equal(0, Controller(host.Editor).RotationTurns);
        Assert.Null(host.Editor.PendingCrop);
    });

    // ---- Tool rail ----------------------------------------------------------------------

    [Fact]
    public void ToolRailIsGroupedByIntentWithRulesBetweenGroupsAndNoCrop() => StaTestHost.Run(() =>
    {
        using EditorWindowHost host = EditorWindowHost.Create();
        IReadOnlyList<IReadOnlyList<EditorTool>> groups = host.Editor.ToolGroups;
        Assert.Equal(
            new[]
            {
                new[] { EditorTool.Select },
                new[] { EditorTool.Rectangle, EditorTool.Ellipse, EditorTool.Arrow },
                new[] { EditorTool.Pen, EditorTool.Highlighter, EditorTool.Eraser },
                new[] { EditorTool.Text, EditorTool.StepNumber },
                new[] { EditorTool.Mosaic },
                new[] { EditorTool.Image },
            },
            groups.Select(group => group.ToArray()).ToArray());
        Assert.DoesNotContain(EditorTool.Crop, groups.SelectMany(group => group));
        Assert.DoesNotContain(EditorTool.Crop, Field<Dictionary<EditorTool, ToggleButton>>(host.Editor, "_toolButtons").Keys);

        var rail = Descendants(host.Editor).OfType<StackPanel>().Single(panel => panel.Name == "AnnotationToolGroups");
        UIElement[] children = rail.Children.Cast<UIElement>().ToArray();
        // group, rule, group, rule, … group: each group in its own two-column grid.
        Assert.Equal(groups.Count * 2 - 1, children.Length);
        for (int index = 0; index < children.Length; index++)
        {
            if (index % 2 == 0)
            {
                var grid = Assert.IsType<UniformGrid>(children[index]);
                Assert.Equal(2, grid.Columns);
                // The stamp command takes the free cell beside the image tool; it is not a tool.
                int commands = groups[index / 2].Contains(EditorTool.Image) ? 1 : 0;
                Assert.Equal(groups[index / 2].Count + commands, grid.Children.Count);
            }
            else
            {
                var rule = Assert.IsType<Border>(children[index]);
                Assert.Equal("AnnotationToolGroupSeparator", rule.Tag);
                Assert.Equal(1, rule.Height);
            }
        }
    });

    // ---- Statuses -----------------------------------------------------------------------

    [Fact]
    public void OpeningAfterACaptureSaysItIsAlreadySavedAndCopied() => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        using EditorWindowHost host = EditorWindowHost.Create();
        Assert.Equal(string.Empty, host.Editor.StatusText);
        host.Editor.ShowCaptureReceipt(CaptureCopyResult.Copied);
        Assert.Equal("클립보드에 복사됨 · 라이브러리에 저장됨", host.Editor.StatusText);
        host.Editor.ShowCaptureReceipt(CaptureCopyResult.Failed);
        Assert.Equal("라이브러리에 저장됨", host.Editor.StatusText);
        host.Editor.ShowCaptureReceipt(CaptureCopyResult.KeptNewer);
        Assert.Equal("라이브러리에 저장됨 · 새로 복사한 내용 유지", host.Editor.StatusText);
    });

    [Fact]
    public void StatusLineReportsResultsInNounFormWithoutParticlePairs() => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        using EditorWindowHost host = EditorWindowHost.Create();
        AnnotationEditorController controller = Controller(host.Editor);
        Assert.True(Press(host.Editor, Key.R, ime: false));
        // Choosing a tool is not a result.
        Assert.Equal(string.Empty, host.Editor.StatusText);
        RectangleAnnotation rectangle = AddRectangle(controller);
        controller.SetSelected(rectangle);
        Assert.Equal($"선택: {rectangle.DisplayName}", host.Editor.StatusText);
        Assert.DoesNotContain("(를)", host.Editor.StatusText, StringComparison.Ordinal);
        Assert.Equal("사각형 추가 · Ctrl+Z로 취소", UiText.Format("EditorFlow_Added", "사각형"));
        Assert.Equal("3번 추가 · Ctrl+Z로 취소", UiText.Format("EditorFlow_StepNumberAdded", 3));
    });

    // ---- Helpers ------------------------------------------------------------------------

    private static RectangleAnnotation AddRectangle(AnnotationEditorController controller)
    {
        controller.Tool = EditorTool.Rectangle;
        controller.PointerDown(new PointD(20, 20));
        controller.PointerMove(new PointD(120, 80));
        controller.PointerUp(new PointD(120, 80));
        return Assert.IsType<RectangleAnnotation>(controller.Document.Items[^1]);
    }

    private static Button Command(AnnotationEditorControl editor, string automationId) =>
        Descendants(editor).OfType<Button>().Single(button => AutomationProperties.GetAutomationId(button) == automationId);

    private static void ClickCommand(AnnotationEditorControl editor, string automationId) =>
        Command(editor, automationId).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static void Drain(UIElement element) =>
        element.Dispatcher.Invoke(DispatcherPriority.ApplicationIdle, new Action(() => { }));

    /// <summary>What the caption close button, Alt+F4 and the taskbar send: WM_SYSCOMMAND / SC_CLOSE.</summary>
    private static void SendCloseCommand(Window window) =>
        SendMessage(new WindowInteropHelper(window).Handle, 0x0112, (IntPtr)0xF060, IntPtr.Zero);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
}
