namespace MyCapture.App.Pinning;

/// <summary>
/// Runs the pin key one press at a time. A press while the last pin is still opening is remembered, once, and runs when
/// that pin is open. A key that is held down sends a single press (<c>MOD_NOREPEAT</c>, and the same rule for a chord
/// claimed by the keyboard hook), so it never fills the screen with pins.
/// </summary>
/// <param name="paste">Pins the clipboard; told whether the press came while another pin was opening. Never throws.</param>
internal sealed class PinPasteQueue(Func<bool, Task> paste)
{
    private bool _pressedAgain;

    /// <summary>Whether a pin is being read or opened.</summary>
    internal bool IsRunning { get; private set; }

    /// <summary>Completes when no press is left, at once for a press that is only remembered.</summary>
    internal async Task PressAsync()
    {
        if (IsRunning)
        {
            _pressedAgain = true;
            return;
        }

        IsRunning = true;
        try
        {
            await paste(false);
            while (_pressedAgain)
            {
                _pressedAgain = false;
                await paste(true);
            }
        }
        finally
        {
            IsRunning = _pressedAgain = false;
        }
    }
}
