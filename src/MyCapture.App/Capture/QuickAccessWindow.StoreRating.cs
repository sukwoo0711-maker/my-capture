using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using MyCapture.App.Themes;

namespace MyCapture.App.Capture;

/// <summary>
/// The Store rating invitation on the capture card (user decision of 2026-11-06): one row at the bottom of
/// the card, with Review and Close, there from the card's first appearance so nothing on the card moves
/// under the pointer. The same row carries the one-time start-at-sign-in question instead when that is due.
/// </summary>
internal sealed partial class QuickAccessWindow
{
    private readonly Grid _ratingInvitation = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _ratingMessage = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private Button _ratingReview = null!;
    private Button _ratingClose = null!;
    private Func<Task?>? _reviewRating;
    private Action? _closeRating;
    private Action? _withdrawRating;
    private bool _ratingOffered;
    private bool _ratingRequestRunning;
    private bool _ratingUnavailable;
    private bool _ratingAnswered;
    private bool _ratingWithdrawn;
    private bool _ratingCaptureFailed;
    private bool _asksStartAtSignIn;

    private Grid BuildRatingInvitation()
    {
        _ratingInvitation.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _ratingInvitation.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _ratingInvitation.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        KoreanWordWrap.Show(_ratingMessage, UiText.Get("StoreRating_InviteMessage"));
        _ratingMessage.SetResourceReference(TextBlock.FontSizeProperty, "FontSize.Caption");
        _ratingMessage.SetResourceReference(TextBlock.ForegroundProperty, "Text.Primary");
        AutomationProperties.SetAutomationId(_ratingMessage, "QuickAccess.RatingMessage");
        AutomationProperties.SetName(_ratingMessage, KoreanWordWrap.Strip(_ratingMessage.Text));
        _ratingInvitation.Children.Add(_ratingMessage);

        _ratingReview = Button("StoreRating_InviteAction", () => _ = ReviewRatingAsync());
        _ratingClose = Button("StoreRating_InviteCloseName", CloseRatingInvitation);
        _ratingReview.Content = UiText.Get("StoreRating_InviteAction");
        _ratingClose.Content = UiText.Get("Dialog.Close");
        AutomationProperties.SetAutomationId(_ratingReview, "QuickAccess.RatingReview");
        AutomationProperties.SetAutomationId(_ratingClose, "QuickAccess.RatingClose");
        foreach (Button button in new[] { _ratingReview, _ratingClose })
        {
            button.SetResourceReference(StyleProperty, "Button.Secondary");
            button.MinWidth = button.MinHeight = 28;
            button.Margin = new Thickness(8, 0, 0, 0);
            button.VerticalAlignment = VerticalAlignment.Center;
            button.ToolTip = AutomationProperties.GetName(button);
            ShortToolTip(button);
            _ratingInvitation.Children.Add(button);
        }
        Grid.SetColumn(_ratingReview, 1);
        Grid.SetColumn(_ratingClose, 2);
        return _ratingInvitation;
    }

    /// <summary>
    /// Puts the invitation on the card. Only before the card is first shown: an invitation never appears
    /// on a card already on screen. <paramref name="review"/> is Review: the Store dialog's request over
    /// this card, or null when it was refused. <paramref name="close"/> ends the invitation.
    /// <paramref name="withdraw"/> gives the showing back when the capture's own save or copy fails before
    /// either button was pressed; a failed action of the card only hides the row.
    /// </summary>
    internal void OfferRatingInvitation(Func<Task?> review, Action close, Action withdraw)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(close);
        ArgumentNullException.ThrowIfNull(withdraw);
        if (_closed || IsVisible || IsLoaded || new WindowInteropHelper(this).Handle != IntPtr.Zero || _ratingOffered)
            throw new InvalidOperationException("A rating invitation can only be offered once, before the card is shown.");
        _ratingOffered = true;
        _reviewRating = review;
        _closeRating = close;
        _withdrawRating = withdraw;
        _ratingInvitation.Visibility = _ratingUnavailable ? Visibility.Hidden : Visibility.Visible;
        if (_ratingUnavailable) HideRatingInvitationForFailure(_ratingCaptureFailed);
    }

    /// <summary>
    /// Puts the start-at-sign-in question in the invitation's row, before the card is first shown.
    /// <paramref name="enable"/> is its button; <paramref name="close"/> and <paramref name="withdraw"/> are
    /// as for the invitation. The sentence takes the card's width, with the buttons under it.
    /// </summary>
    internal void OfferStartAtSignInQuestion(string message, Action enable, Action close, Action withdraw)
    {
        ArgumentNullException.ThrowIfNull(enable);
        OfferRatingInvitation(() => { enable(); return null; }, close, withdraw);
        _asksStartAtSignIn = true;
        KoreanWordWrap.Show(_ratingMessage, message);
        AutomationProperties.SetAutomationId(_ratingMessage, "QuickAccess.StartupMessage");
        AutomationProperties.SetName(_ratingMessage, message);
        Name(_ratingReview, "StartupQuestion.Enable", "StartupQuestion.Enable", "QuickAccess.StartupEnable");
        Name(_ratingClose, "Dialog.Close", "StartupQuestion.CloseName", "QuickAccess.StartupClose");
        _ratingInvitation.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _ratingInvitation.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetColumnSpan(_ratingMessage, 3);
        foreach (Button button in new[] { _ratingReview, _ratingClose })
        {
            Grid.SetRow(button, 1);
            button.Margin = new Thickness(8, 6, 0, 0);
        }

        static void Name(Button button, string label, string name, string automationId)
        {
            button.Content = UiText.Get(label);
            button.ToolTip = UiText.Get(name);
            AutomationProperties.SetName(button, UiText.Get(name));
            AutomationProperties.SetAutomationId(button, automationId);
        }
    }

    /// <summary>Sign-in start is on now; the status line says so.</summary>
    internal void ReportStartAtSignInEnabled()
    {
        if (_closed || IsHeldForFailure) return;
        ShowStatus(UiText.Get("StartupQuestion.Enabled"), FeedbackKind.Confirmation);
        KeepAtLeastTheHoldAfterResult();
    }

    /// <summary>The invitation is on this card's screen now: offered, and neither answered, withdrawn nor hidden by a failure.</summary>
    internal bool ShowsRatingInvitation => _ratingOffered && !_asksStartAtSignIn && _ratingInvitation.Visibility == Visibility.Visible;

    /// <summary>
    /// Review: the card becomes the Store dialog's active owner, then the row leaves, keeping its space. It
    /// also leaves when Review is refused (the app exiting or installing an update, the invitation answered
    /// elsewhere, an attempt that could not be saved), so no button stays that does nothing. An error never
    /// refuses it. While the dialog it owns is open, the card does not close itself.
    /// </summary>
    private async Task ReviewRatingAsync()
    {
        if (_closed || _ratingInvitation.Visibility != Visibility.Visible || _ratingRequestRunning) return;
        _ratingAnswered = true;
        _ratingRequestRunning = true;
        Task? request = null;
        try
        {
            // Only the Store dialog needs the card as its active owner.
            if (!_asksStartAtSignIn) ActivateForKeyboard();
        }
        catch (Exception)
        {
            // A focus failure still leaves the user's Review choice for the coordinator to record.
        }
        try
        {
            request = _reviewRating!();
        }
        catch (Exception)
        {
            // Nothing opened; the coordinator reports its own failures.
        }
        _ratingInvitation.Visibility = Visibility.Hidden;
        if (request is null)
        {
            _ratingRequestRunning = false;
            return;
        }
        try
        {
            await request;
        }
        catch (Exception)
        {
            // The Store requester owns error reporting. A failed dialog must release its owner's hold too.
        }
        finally
        {
            _ratingRequestRunning = false;
            if (!_closed) KeepAtLeastTheHoldAfterResult();
        }
    }

    private void CloseRatingInvitation()
    {
        if (_closed || _ratingInvitation.Visibility != Visibility.Visible || _ratingRequestRunning) return;
        _ratingAnswered = true;
        _ratingInvitation.Visibility = Visibility.Hidden;
        _closeRating!();
    }

    /// <summary>
    /// A failure the card holds (ShowActionResult): the invitation leaves this card for good, keeping its
    /// space. Only the capture's own save or copy failure (<paramref name="captureFailed"/>) gives the
    /// showing back, and only on a card still open; an action's failure (a copy again, text, a pin, a save)
    /// hides the row and leaves the showing counted, as the user has seen it.
    /// </summary>
    private void HideRatingInvitationForFailure(bool captureFailed)
    {
        _ratingUnavailable = true;
        _ratingCaptureFailed |= captureFailed;
        if (captureFailed)
        {
            if (!_closed && WithdrawRatingInvitation()) _withdrawRating!();
        }
        else if (_ratingOffered) _ratingInvitation.Visibility = Visibility.Hidden;
    }

    /// <summary>Withdraws an unanswered row once, keeping its space and leaving bookkeeping to the caller.</summary>
    internal bool WithdrawRatingInvitation()
    {
        if (!_ratingOffered || _ratingAnswered || _ratingWithdrawn) return false;
        _ratingWithdrawn = true;
        _ratingUnavailable = true;
        _ratingInvitation.Visibility = Visibility.Hidden;
        return true;
    }

    internal (Grid Row, Button Review, Button Close, TextBlock Message) RatingInvitationForTest =>
        (_ratingInvitation, _ratingReview, _ratingClose, _ratingMessage);

    internal bool IsRatingRequestRunningForTest => _ratingRequestRunning;
}
