using MyCapture.Core.Settings;
using MyCapture.Platform.Interop;

namespace MyCapture.Platform.Shell;

internal readonly record struct LowLevelHotkeyClaim(int Id, Hotkey Hotkey);

internal readonly record struct LowLevelHotkeyMatch(bool Swallow, int? CommandId, bool ReleaseKey);

/// <summary>Pressed state belongs to the hook thread, including the release of withdrawn claims.</summary>
internal sealed class LowLevelHotkeyState
{
    private readonly HashSet<uint> _held = [];
    private readonly HashSet<uint> _swallowed = [];
    private int _reset;

    // Session changes arrive on the shell window. Only the hook may edit the sets.
    internal void ResetOnNextInput() => Volatile.Write(ref _reset, 1);

    internal LowLevelHotkeyMatch Process(uint key, uint message, ReadOnlySpan<LowLevelHotkeyClaim> claims,
        Func<HotkeyModifiers> readModifiers, out HotkeyModifiers modifiers)
    {
        modifiers = HotkeyModifiers.None;
        if (Volatile.Read(ref _reset) != 0 && Interlocked.Exchange(ref _reset, 0) != 0)
        {
            _held.Clear();
            _swallowed.Clear();
        }
        if (message is NativeMethods.WM_KEYUP or NativeMethods.WM_SYSKEYUP)
        {
            _held.Remove(key);
            return _swallowed.Remove(key) ? new(true, null, true) : default;
        }
        if (message is not (NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN)) return default;
        if (_swallowed.Contains(key)) return new(true, null, false);
        foreach (var claim in claims)
        {
            if (claim.Hotkey.VirtualKey != key) continue;
            modifiers = readModifiers();
            var match = LowLevelHotkeyMatcher.Match(key, message, modifiers, claims, _held, _swallowed);
            _held.Add(key);
            if (match.Swallow) _swallowed.Add(key);
            return match;
        }
        return default;
    }
}

/// <summary>Decides which keyboard messages belong to a claimed chord without calling Windows.</summary>
internal static class LowLevelHotkeyMatcher
{
    internal static LowLevelHotkeyMatch Match(
        uint virtualKey,
        uint message,
        HotkeyModifiers modifiers,
        ReadOnlySpan<LowLevelHotkeyClaim> claims,
        IReadOnlySet<uint> heldKeys,
        IReadOnlySet<uint> swallowedKeys)
    {
        if (message is NativeMethods.WM_KEYUP or NativeMethods.WM_SYSKEYUP)
        {
            return swallowedKeys.Contains(virtualKey)
                ? new LowLevelHotkeyMatch(true, null, true)
                : default;
        }

        if (message is not (NativeMethods.WM_KEYDOWN or NativeMethods.WM_SYSKEYDOWN))
        {
            return default;
        }

        // Once swallowed, repeats and the eventual key-up belong to us even if
        // modifiers or the claim snapshot have changed in the meantime.
        if (swallowedKeys.Contains(virtualKey))
        {
            return new LowLevelHotkeyMatch(true, null, false);
        }

        foreach (LowLevelHotkeyClaim claim in claims)
        {
            if (claim.Hotkey.VirtualKey == virtualKey && claim.Hotkey.Modifiers == modifiers)
            {
                return new LowLevelHotkeyMatch(true, heldKeys.Contains(virtualKey) ? null : claim.Id, false);
            }
        }

        return default;
    }
}
