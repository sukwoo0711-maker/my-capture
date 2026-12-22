using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using MyCapture.App.Diagnostics;
using MyCapture.App.Gallery;
using MyCapture.App.Settings;
using MyCapture.App.Store;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Platform;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// The settings window's automatic-deletion choice, Apply/Close, storage folder actions, font list
/// and About sections, and the library's delete-with-Undo, restore menu, retention notice and empty
/// state, all on the real window markup with test hooks in place of dialogs and processes.
/// </summary>
public sealed partial class SettingsThemePreviewTests
{
    [Fact]
    public Task LibrarySettingsUx_RetentionApplyCloseStorageFontsAndAbout() =>
        RunIsolated(nameof(LibrarySettingsUx_RetentionApplyCloseStorageFontsAndAbout), VerifyLibrarySettingsWindow);

    [Fact]
    public Task LibrarySettingsUx_DeleteUndoRestoreMenuNoticeAndEmptyLibrary() =>
        RunIsolated(nameof(LibrarySettingsUx_DeleteUndoRestoreMenuNoticeAndEmptyLibrary), VerifyLibraryUndoWindow);

    private static void VerifyLibrarySettingsWindow()
    {
        using var language = UiText.UseLanguage("ko-KR");
        Application application = CreateThemedApplication();
        AppPackage.IsPackagedOverride = true;
        string never = CaptureRetention.NeverHours.ToString(CultureInfo.InvariantCulture);
        try
        {
            var saved = new AppSettings();
            saved.Queue.ImageRetentionHours = 36;
            saved.Annotation.FontFamily = "Retired Font";
            SettingsUxFixture fixture = CreateSettingsUxWindow(saved);
            SettingsWindow window = fixture.Window;
            string libraryRoot = TestRecycleBin.CreateTempSubdirectory("mc-settings-library-").FullName;
            window.DefaultCapturesRoot = () => libraryRoot;
            var opened = new List<string>();
            window.OpenFolderInShell = opened.Add;
            window.ShowSettings();
            Drain(window);
            var tabs = (TabControl)window.FindName("CategoryTabs");
            Assert.Null(window.FindName("ApplyButton"));
            var cancel = (Button)window.FindName("CancelButton");

            // The one footer action always closes and retains saved changes.
            Assert.Equal(UiText.Get("Dialog.Close"), cancel.Content);
            Assert.Equal(UiText.Get("Dialog.Close"), AutomationProperties.GetName(cancel));
            Assert.Equal(UiText.Get("SettingsUx_CloseTip"), cancel.ToolTip);

            // The saved 36 hours is a custom choice ahead of the presets; nothing changes by opening.
            tabs.SelectedItem = window.FindName("StorageTab");
            Drain(window);
            var retention = (ComboBox)window.FindName("RetentionChoiceBox");
            Assert.Equal(["사용자 지정 (36시간)", "1일", "7일", "30일", "90일", "1년", "삭제 안 함"],
                retention.Items.Cast<RetentionChoice>().Select(choice => choice.Label));
            Assert.Equal("36", retention.SelectedValue);
            Assert.Equal(UiText.Format("SettingsUx_RetentionSummary", SettingsUxText.Duration(36)),
                KoreanWordWrap.Strip(((TextBlock)window.FindName("RetentionSummary")).Text));
            Assert.Equal(UiText.Get("Retention_Label"), AutomationProperties.GetName(retention));
            Assert.True(window.NavigateToSetting(nameof(SettingsDraft.MaxItems)));
            Drain(window);
            Assert.Contains(Descendants(window).OfType<TextBlock>(), text => text.IsVisible
                && MyCapture.App.Themes.KoreanWordWrap.Strip(text.Text) == UiText.Get("Settings_LibraryMaxItems"));
            Assert.True(window.NavigateToSetting(nameof(SettingsDraft.ImageRetentionHours)));
            Drain(window);
            Assert.Same(window.FindName("StorageTab"), tabs.SelectedItem);
            Assert.True(retention.IsVisible);

            // Ctrl+S can flush a choice before its automatic save dispatch.
            retention.SelectedValue = never;
            Assert.Equal(never, Draft(window).ImageRetentionHours);
            Assert.Equal(UiText.Get("Retention_SummaryNever"), KoreanWordWrap.Strip(((TextBlock)window.FindName("RetentionSummary")).Text));
            Assert.Equal(UiText.Get("Dialog.Close"), cancel.Content);
            Assert.Equal(7, retention.Items.Count);
            retention.SelectedValue = "36";
            Assert.Equal(UiText.Get("Dialog.Close"), cancel.Content);

            // Applying "never" stores it; reopening offers only the presets.
            retention.SelectedValue = never;
            SettingsWindow.ApplyCommand.Execute(null, window);
            Assert.Equal(CaptureRetention.NeverHours, fixture.Saved().Queue.ImageRetentionHours);
            SettingsWindow.CloseCommand.Execute(null, window);
            window.ShowSettings();
            Drain(window);
            Assert.Equal(6, retention.Items.Count);
            Assert.Equal(never, retention.SelectedValue);

            // Capture folder: Open folder, and the Store build's note while the default is used.
            var note = (TextBlock)window.FindName("CaptureFolderDefaultNote");
            var openFolder = (Button)window.FindName("OpenCapturesFolderButton");
            // The box names the default folder (here the fixture's stand-in for it).
            Draft(window).CapturesDirectoryOverride = libraryRoot;
            Drain(window);
            Assert.True(note.IsVisible);
            openFolder.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Equal([Path.GetFullPath(libraryRoot)], opened);
            string elsewhere = TestRecycleBin.CreateTempSubdirectory("mc-settings-elsewhere-").FullName;
            Draft(window).CapturesDirectoryOverride = elsewhere;
            Drain(window);
            Assert.False(note.IsVisible);
            Draft(window).CapturesDirectoryOverride = Path.Combine(elsewhere, "missing");
            openFolder.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.Single(opened);
            Assert.Equal(UiText.Get("Storage_OpenFolderFailed"), KoreanWordWrap.Strip(((TextBlock)window.FindName("SettingsStatus")).Text));
            AppPackage.IsPackagedOverride = false;
            Draft(window).CapturesDirectoryOverride = libraryRoot;
            Assert.False(note.IsVisible);
            AppPackage.IsPackagedOverride = true;

            // Fonts: only the saved one until the editing page appears, then the installed list.
            var fonts = (ComboBox)window.FindName("FontFamilyBox");
            Assert.Single(fonts.Items);
            Assert.True(window.NavigateToSection(SettingsSection.Editing));
            Drain(window);
            Assert.True(fonts.Items.Count > 5, "installed fonts listed");
            Assert.Equal("Retired Font", fonts.SelectedValue);
            Assert.Equal("Retired Font", ((FontChoice)fonts.Items[0]).Value);
            var installed = (FontChoice)fonts.Items[1];
            fonts.SelectedItem = installed;
            Assert.Equal(installed.Value, Draft(window).FontFamily);
            Assert.Equal("43", ((TextBox)window.FindName("HighlighterOpacityBox")).Text);

            // About keeps updates, help, support and privacy; backup now belongs to storage.
            tabs.SelectedItem = window.FindName("UpdateTab");
            Drain(window);
            string[] sections = ["AboutUpdatesSection", "AboutGuideSection", "AboutFeedbackSection", "AboutPrivacySection"];
            Assert.Equal([UiText.Get("About_UpdatesHeading"), UiText.Get("About_FeedbackHeading"), UiText.Get("About_PrivacyHeading")],
                sections.Where(name => name != "AboutGuideSection")
                    .Select(name => ((TextBlock)((Panel)window.FindName(name)).Children[0]).Text));
            Assert.NotNull(window.FindName("BackupExpander"));
            DependencyObject? backupAncestor = (DependencyObject)window.FindName("AboutDataSection");
            while (backupAncestor is not null && !ReferenceEquals(backupAncestor, window.FindName("BackupExpander")))
                backupAncestor = LogicalTreeHelper.GetParent(backupAncestor);
            Assert.Same(window.FindName("BackupExpander"), backupAncestor);
            foreach (string name in sections.SkipLast(1)) Assert.Equal(24, ((FrameworkElement)window.FindName(name)).Margin.Bottom);
            string privacy = KoreanWordWrap.Strip(((TextBlock)window.FindName("PrivacyModelText")).Text);
            Assert.Contains("102 MB", privacy, StringComparison.Ordinal);
            Assert.Contains("ModelScope", privacy, StringComparison.Ordinal);
            Assert.DoesNotContain("164", privacy, StringComparison.Ordinal);
            Assert.DoesNotContain("Qualcomm", privacy, StringComparison.Ordinal);
            Assert.Equal(Visibility.Collapsed, ((Button)window.FindName("StorePageAction")).Visibility);
            Assert.True(((Button)window.FindName("StoreRatingButton")).IsVisible);

            // Opening support does not copy or launch; those actions are explicit in its dialog.
            string? copied = null;
            var pages = new List<string>();
            window.CopySupportText = value => copied = value;
            window.OpenSupportPage = pages.Add;
            SupportWindow? support = null;
            window.OpenSupportDialog = dialog => support = dialog;
            var report = (Button)window.FindName("SupportReport");
            report.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            Assert.NotNull(support);
            Assert.Null(copied);
            Assert.Empty(pages);
            support.MessageBox.Text = "fixture support message";
            support.CopyDiagnostics();
            Assert.Contains("Windows", copied, StringComparison.Ordinal);
            Assert.Contains("fixture support message", copied, StringComparison.Ordinal);
            Assert.DoesNotContain("C:\\", copied, StringComparison.OrdinalIgnoreCase);
            support.OpenGitHub();
            Assert.StartsWith(SupportDiagnostics.IssueUri + "?", Assert.Single(pages), StringComparison.Ordinal);
            support.Close();
            window.CopySupportText = _ => throw new InvalidOperationException("clipboard busy");
            report.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            support!.CopyDiagnostics(); // Failure is contained inside the dialog.
            Assert.Single(pages); // Clipboard failure never launches a browser by itself.
            support.Close();
            Assert.Null(window.FindName("DiagnosticsCopy"));

            // A check reports its time; a failed one offers the Store listing.
            SynchronizationContext? previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(window.Dispatcher));
            try
            {
                window.StoreUpdatePackaged = true;
                window.StoreCheckClock = () => new DateTimeOffset(2026, 10, 13, 14, 2, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 10, 13)));
                var store = new ObservableStoreUpdates();
                window.StoreUpdates = store;
                Assert.True(window.RunStoreUpdateActionAsync().IsCompletedSuccessfully);
                Assert.Equal("마지막 확인 14:02 · 최신 버전", KoreanWordWrap.Strip(((TextBlock)window.FindName("UpdateObservedStatus")).Text));
                store.CheckCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                Task check = window.RunStoreUpdateActionAsync();
                store.CheckCompletion.SetException(new IOException("Store unavailable"));
                PumpUntil(window, check);
                Assert.Equal(UiText.Get("StoreUpdate_StateFailed"), KoreanWordWrap.Strip(((TextBlock)window.FindName("UpdateObservedStatus")).Text));
                Assert.Equal(Visibility.Visible, ((Button)window.FindName("StorePageAction")).Visibility);
            }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }

            // The library's "Change" lands on the automatic-deletion choice.
            window.Hide();
            window.ShowRetentionSetting();
            Drain(window);
            Assert.True(window.IsVisible);
            Assert.Same(window.FindName("StorageTab"), tabs.SelectedItem);
            Assert.True(retention.IsKeyboardFocusWithin || ReferenceEquals(FocusManager.GetFocusedElement(window), retention));
            window.CloseForExit();
        }
        finally
        {
            AppPackage.IsPackagedOverride = null;
            application.Shutdown();
        }
    }

    private static void VerifyLibraryUndoWindow()
    {
        using var language = UiText.UseLanguage("ko-KR");
        Application application = CreateLibraryApplication();
        // The keys below start work that finishes later; it has to come back to this thread, as in the app.
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        try
        {
            VerifyDeleteUndoAndRestoreMenu();
            VerifyRetentionNotice();
            VerifyEmptyLibrary();
        }
        finally
        {
            application.Shutdown();
        }
    }

    private static void VerifyDeleteUndoAndRestoreMenu()
    {
        EvidenceLibrary library = CreateEvidenceLibrary(8, "mc-library-undo-window-");
        GalleryWindow window = library.Window;
        try
        {
            window.Show();
            window.ShowGallery();
            SettleLibrary(window);
            var asked = new List<int>();
            window.ConfirmDelete = (count, _) => { asked.Add(count); return true; };
            var status = (TextBlock)window.FindName("LibraryActionStatus");

            // A selection goes to the Recycle Bin without a question and reports on the status line with Undo;
            // the view is rebuilt, no dialog stays up.
            Guid[] three = library.Queue.Records.Take(3).Select(record => record.Id).ToArray();
            PumpUiTask(window, async () => { await window.DeleteCapturesAsync(three); return true; });
            SettleLibrary(window);
            Assert.Empty(asked);
            Assert.Equal(5, library.Queue.Count);
            Assert.Equal(5, library.ViewModel.VisibleCount);
            Assert.Empty(Application.Current.Windows.OfType<ThemedDialog>());
            Assert.Equal("3개를 휴지통으로 옮김", KoreanWordWrap.Strip(status.Text));
            Assert.Equal(UiText.Get("LibraryUndo_Action"), window.StatusActionLabelForTest);
            var action = (Button)window.FindName("LibraryStatusAction");
            Assert.Equal(UiText.Get("LibraryUndo_ActionName"), AutomationProperties.GetName(action));
            Assert.Equal(32, action.ActualHeight);
            // Undo stays until the next result.
            window.AdvanceActionStatusForTest(TimeSpan.FromHours(1));
            Assert.Null(window.ActionStatusRemainingForTest);
            Assert.Equal(UiText.Get("LibraryUndo_Action"), window.StatusActionLabelForTest);

            // Undo brings the whole batch back.
            PumpUiTask(window, async () => { await window.InvokeStatusActionForTest(); return true; });
            SettleLibrary(window);
            Assert.Equal(8, library.Queue.Count);
            Assert.Equal(8, library.ViewModel.VisibleCount);
            Assert.Equal("라이브러리에 3개 복원됨", KoreanWordWrap.Strip(status.Text));
            Assert.Empty(window.StatusActionLabelForTest);
            Assert.NotNull(window.ActionStatusRemainingForTest); // Other results still leave by themselves.

            // Ctrl+Z undoes the session's last delete too.
            Guid[] two = library.Queue.Records.Take(2).Select(record => record.Id).ToArray();
            PumpUiTask(window, async () => { await window.DeleteCapturesAsync(two); return true; });
            KeyBinding undoKey = window.InputBindings.OfType<KeyBinding>().Single(binding => binding.Key == Key.Z && binding.Modifiers == ModifierKeys.Control);
            // Input handlers run with WPF's synchronization context, as a real key press does.
            PumpUiTask(window, () => { undoKey.Command.Execute(null); return Task.FromResult(true); });
            PumpLibraryUntil(window, () => KoreanWordWrap.Strip(status.Text), text => text == "라이브러리에 2개 복원됨", "Ctrl+Z restore");
            Assert.Equal(8, library.Queue.Count);

            // The restore menu: the last delete first, then each capture with its thumbnail and time.
            Guid[] last = library.Queue.Records.Take(2).Select(record => record.Id).ToArray();
            PumpUiTask(window, async () => { await window.DeleteCapturesAsync(last); return true; });
            OpenRestoreMenu(window);
            var restore = (MenuItem)window.FindName("RestoreDeletedMenu");
            var first = (MenuItem)restore.Items[0];
            Assert.Equal("마지막 삭제 되돌리기 (2개)", first.Header);
            Assert.Equal("Ctrl+Z", first.InputGestureText);
            Assert.IsType<Separator>(restore.Items[1]);
            MenuItem[] entries = restore.Items.OfType<MenuItem>().Skip(1).ToArray();
            Assert.Equal(2, entries.Length);
            foreach (MenuItem entry in entries)
            {
                Assert.EndsWith("방금 삭제", AutomationProperties.GetName(entry), StringComparison.Ordinal);
                Image thumbnail = Descendants((DependencyObject)entry.Header).OfType<Image>().Single();
                Assert.NotNull(thumbnail.Source);
                Assert.Equal(32, ((FrameworkElement)VisualTreeHelper.GetParent(thumbnail)).ActualWidth, 1);
            }
            PumpUiTask(window, () => { first.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)); return Task.FromResult(true); });
            CloseRestoreMenu(window);
            PumpLibraryUntil(window, () => KoreanWordWrap.Strip(status.Text), text => text == "라이브러리에 2개 복원됨", "menu undo");
            Assert.Equal(8, library.Queue.Count);

            // With a selection, More (and so restore and the library folder) stays reachable.
            library.ViewModel.Select(library.Queue.Records[0].Id);
            SettleLibrary(window);
            Assert.True(((FrameworkElement)window.FindName("SelectionCommands")).IsVisible);
            Assert.True(((FrameworkElement)window.FindName("MoreCommandsButton")).IsVisible);
            var opened = new List<string>();
            window.OpenFolderInShell = opened.Add;
            ((MenuItem)window.FindName("OpenLibraryFolderMenu")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Equal([Path.GetFullPath(library.Paths.CapturesRoot)], opened);

            // A saved search deleted from its menu comes back in its place from the same line.
            library.ViewModel.ClearSelection();
            PumpUiTask(window, async () =>
            {
                foreach (string name in new[] { "업무", "영수증", "회의" }) await library.Queue.SaveSearchAsync(name, "tag:" + name);
                return true;
            });
            CaptureSavedSearch receipts = library.Queue.SavedSearches[1];
            PumpUiTask(window, () =>
            {
                typeof(GalleryWindow).GetMethod("OnDeleteSavedSearchClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                    .Invoke(window, [new MenuItem { DataContext = receipts }, new RoutedEventArgs()]);
                return Task.FromResult(true);
            });
            PumpLibraryUntil(window, () => window.StatusActionLabelForTest, label => label == UiText.Get("LibraryUndo_Action"),
                "undo beside a deleted search");
            Assert.Equal(["업무", "회의"], library.Queue.SavedSearches.Select(search => search.Name));
            PumpUiTask(window, async () => { await window.InvokeStatusActionForTest(); return true; });
            Assert.Equal(["업무", "영수증", "회의"], library.Queue.SavedSearches.Select(search => search.Name));
            Assert.Equal(receipts, library.Queue.SavedSearches[1]);
            Assert.Equal("저장된 검색 삭제 실행 취소됨", KoreanWordWrap.Strip(status.Text));

            // Emptying the library still asks, and refusing leaves everything.
            Assert.Empty(asked);
            window.ConfirmDelete = (count, entireLibrary) => { asked.Add(entireLibrary ? count : -1); return false; };
            PumpUiTask(window, async () =>
            {
                await window.DeleteCapturesAsync(library.Queue.Records.Select(record => record.Id), entireLibrary: true);
                return true;
            });
            Assert.Equal([8], asked);
            Assert.Equal(8, library.Queue.Count);

            // Undo does not wait on the line of a library that was closed; Ctrl+Z still works after it opens again.
            Guid kept = library.Queue.Records[0].Id;
            PumpUiTask(window, async () => { await window.DeleteCapturesAsync([kept]); return true; });
            Assert.Equal(UiText.Get("LibraryUndo_Action"), window.StatusActionLabelForTest);
            window.Hide();
            window.ShowGallery();
            SettleLibrary(window);
            Assert.Empty(status.Text);
            PumpUiTask(window, () => { undoKey.Command.Execute(null); return Task.FromResult(true); });
            PumpLibraryUntil(window, () => library.Queue.Count, count => count == 8, "Ctrl+Z after reopening");

            // A key held down deletes once: nothing asks any more, so a repeat must not go on to the next card.
            var rows = (ListBox)window.FindName("RowsList");
            SettleLibrary(window);
            FrameworkElement card = RealizedCard(rows, library.Queue.Records[0].Id);
            var held = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(card)!, 0, Key.Delete)
            {
                RoutedEvent = Keyboard.PreviewKeyDownEvent,
            };
            typeof(KeyEventArgs).GetMethod("SetRepeat", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(held, [true]);
            Assert.True(held.IsRepeat);
            card.RaiseEvent(held);
            Assert.True(held.Handled);
            SettleLibrary(window);
            Assert.Equal(8, library.Queue.Count);
            Assert.True(PressLibraryKey(card, Key.Delete).Handled);
            PumpLibraryUntil(window, () => library.Queue.Count, count => count == 7, "one press deletes one card");
        }
        finally
        {
            window.CloseForExit();
        }
    }

    private static void VerifyRetentionNotice()
    {
        EvidenceLibrary library = CreateEvidenceLibrary(3, "mc-library-notice-");
        GalleryWindow window = library.Window;
        int opened = 0;
        window.OpenRetentionSettings = () => opened++;
        try
        {
            // Deleted while the library was closed: kept until the library is on screen.
            library.Recovery.NoteRetentionDeletion(4);
            window.RefreshFromQueue();
            Assert.Equal(4, library.Recovery.PendingRetentionNotice);
            window.Show();
            window.ShowGallery();
            SettleLibrary(window);
            var status = (TextBlock)window.FindName("LibraryActionStatus");
            Assert.Equal("보관 기간이 지난 이미지 4개를 삭제했습니다", KoreanWordWrap.Strip(status.Text));
            Assert.Equal(UiText.Get("Retention_NoticeAction"), window.StatusActionLabelForTest);
            PumpUiTask(window, async () => { await window.InvokeStatusActionForTest(); return true; });
            Assert.Equal(1, opened);

            // Once per installation.
            library.Recovery.NoteRetentionDeletion(2);
            window.RefreshFromQueue();
            Assert.NotEqual("보관 기간이 지난 이미지 2개를 삭제했습니다", KoreanWordWrap.Strip(status.Text));
            Assert.Null(library.Recovery.PendingRetentionNotice);
        }
        finally
        {
            window.CloseForExit();
        }
    }

    private static void VerifyEmptyLibrary()
    {
        EvidenceLibrary library = CreateEvidenceLibrary(0, "mc-library-empty-");
        GalleryWindow window = library.Window;
        try
        {
            window.Show();
            window.ShowGallery();
            SettleLibrary(window);
            Assert.Equal("아직 캡처가 없습니다", library.ViewModel.EmptyStateTitle);
            Assert.Equal("Ctrl+Shift+C로 캡처하면 여기에 표시됩니다.", library.ViewModel.EmptyStateText);
            Assert.Contains(Descendants(window).OfType<TextBlock>(), text => text.IsVisible && KoreanWordWrap.Strip(text.Text) == library.ViewModel.EmptyStateText);
            // The details pane stays beside an empty library and says nothing is selected.
            Assert.True(((FrameworkElement)window.FindName("GalleryDetailsPanel")).IsVisible);
            Assert.False(((FrameworkElement)window.FindName("GalleryDetailsRail")).IsVisible);

            // The shortcut is the one set now; without one the hint names none.
            var hotkeys = new HotkeySettings { Capture = new Hotkey(HotkeyModifiers.Control | HotkeyModifiers.Alt, Hotkey.VkC) };
            window.ReadHotkeys = () => hotkeys;
            window.ShowGallery();
            Assert.Equal("Ctrl+Alt+C로 캡처하면 여기에 표시됩니다.", library.ViewModel.EmptyStateText);
            hotkeys.Capture = Hotkey.None;
            window.ShowGallery();
            Assert.Equal(UiText.Get("Library.Empty.Hint"), library.ViewModel.EmptyStateText);
            using (UiText.UseLanguage("en-US"))
                Assert.Equal("No captures yet", library.ViewModel.EmptyStateTitle);

            // The details pane is already there while the library is empty (it says nothing is selected), so
            // the first capture takes no space from the grid.
            Assert.True(((FrameworkElement)window.FindName("GalleryDetailsPanel")).IsVisible);
            Assert.False(((FrameworkElement)window.FindName("GalleryDetailsRail")).IsVisible);
            var record = new CaptureRecord { Width = 160, Height = 100, CreatedAt = DateTimeOffset.Now, UpdatedAt = DateTimeOffset.Now };
            library.Queue.Add(record);
            Directory.CreateDirectory(library.Queue.GetDirectory(record));
            File.WriteAllBytes(library.Queue.GetFilePath(record, CaptureFileNames.Original), [1]);
            window.RefreshFromQueue();
            SettleLibrary(window);
            Assert.True(((FrameworkElement)window.FindName("GalleryDetailsPanel")).IsVisible);
            Assert.False(((FrameworkElement)window.FindName("GalleryDetailsRail")).IsVisible);
            Assert.True(window.IsDetailsPaneOpen);
        }
        finally
        {
            window.CloseForExit();
        }
    }
}
