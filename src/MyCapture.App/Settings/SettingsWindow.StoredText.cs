using System.IO;
using System.Windows;
using Microsoft.Extensions.Logging;
using MyCapture.App.Themes;

namespace MyCapture.App.Settings;

/// <summary>
/// The text recognised in captures. Turning it off asks once about the text that is kept already;
/// while some is left, a row below says in how many captures and deletes it.
/// </summary>
internal sealed partial class SettingsWindow
{
    private Func<int>? _storedTextCount;
    private CancellationTokenSource? _storedTextDeletion;

    /// <summary>How many captures keep recognised text. Set by the app.</summary>
    internal Func<int>? StoredTextCount
    {
        get => _storedTextCount;
        set
        {
            _storedTextCount = value;
            RefreshStoredText();
        }
    }

    /// <summary>The app is deleting the text, perhaps on its own: an exit had interrupted it. Set by the app.</summary>
    internal Func<bool>? IsDeletingStoredText { get; set; }

    /// <summary>Deletes the text kept with every capture. Set by the app.</summary>
    internal Func<CancellationToken, Task>? DeleteStoredText { get; set; }

    /// <summary>Asks whether to delete the text of this many captures; tests answer without a dialog.</summary>
    internal Func<int, bool> ConfirmDeleteStoredText { get; set; }

    private void InitializeStoredText()
    {
        // Captures come and go while this window is behind the library.
        Activated += (_, _) => RefreshStoredText();
        RefreshStoredText();
    }

    private bool AskToDeleteStoredText(int captures) =>
        ThemedDialog.Present(this, CreateStoredTextQuestion(captures), MessageBoxImage.Warning) == MessageBoxResult.OK;

    /// <summary>The question before it is placed or shown; Enter and Esc keep the text.</summary>
    internal static ThemedDialog CreateStoredTextQuestion(int captures) =>
        new(UiText.Format("Settings_StoredTextDeleteConfirm", captures), UiText.Get("Settings_StoredText"),
            MessageBoxButton.OKCancel, MessageBoxResult.Cancel, okLabel: UiText.Get("Settings_StoredTextDelete"),
            destructive: true, cancelLabel: UiText.Get("Settings_StoredTextKeep"));

    internal void RefreshStoredText()
    {
        bool stores = _currentSettings().Ocr.CacheResults;
        // Text recognised from now on belongs to the new choice, not to the deletion.
        if (stores) _storedTextDeletion?.Cancel();
        int captures = stores ? 0 : StoredTextCount?.Invoke() ?? 0;
        StoredTextField.Visibility = captures > 0 ? Visibility.Visible : Visibility.Collapsed;
        bool deleting = _storedTextDeletion is not null || IsDeletingStoredText?.Invoke() == true;
        KoreanWordWrap.Show(StoredTextStatus, deleting
            ? UiText.Get("Settings_StoredTextDeleting") : UiText.Format("Settings_StoredTextCount", captures));
        StoredTextDelete.IsEnabled = !deleting && DeleteStoredText is not null;
    }

    /// <summary>Runs after a save that turned the setting off.</summary>
    private void OnStoredTextTurnedOff()
    {
        RefreshStoredText();
        if (_exitAsked || CanAskQuestions()) OfferToDeleteStoredText();
    }

    private void OnDeleteStoredText(object sender, RoutedEventArgs e) => OfferToDeleteStoredText();

    private void OfferToDeleteStoredText()
    {
        if (_storedTextDeletion is not null || DeleteStoredText is not { } delete
            || StoredTextCount?.Invoke() is not (> 0 and var captures)) return;
        if (ConfirmDeleteStoredText(captures)) _ = DeleteStoredTextAsync(delete);
    }

    private async Task DeleteStoredTextAsync(Func<CancellationToken, Task> delete)
    {
        using var deletion = _storedTextDeletion = new CancellationTokenSource();
        RefreshStoredText();
        string notice;
        try
        {
            await delete(deletion.Token);
            notice = UiText.Get(StoredTextCount?.Invoke() > 0 ? "Settings_StoredTextDeleteFailed" : "Settings_StoredTextDeleted");
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "Could not delete the recognised text");
            notice = UiText.Get("Settings_StoredTextDeleteFailed");
        }
        finally
        {
            _storedTextDeletion = null;
            RefreshStoredText();
        }
        CancelSavedNotice();
        SetStatusMessage(notice);
    }
}
