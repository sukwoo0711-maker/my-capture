using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using MyCapture.App.Editing;
using MyCapture.App.Recording;
using MyCapture.Core.Settings;

namespace MyCapture.App;

internal static class EditorHotkey
{
    // Only resolve the shared default chord. A customized library binding is authoritative.
    // Even an empty redo stack belongs to this editor and must not steal focus.
    internal static bool TryRedo(Hotkey? assigned, Window? active, IInputElement? focused)
    {
        if (assigned != CoreShortcuts.OpenLibrary || active is null) return false;
        if (focused is TextBoxBase { IsReadOnly: false } text && Window.GetWindow(text) == active)
        {
            if (text.CanRedo) text.Redo();
            return true;
        }
        if (active is not (AnnotationEditorWindow or VideoEditorWindow)) return false;
        const ModifierKeys modifiers = ModifierKeys.Control | ModifierKeys.Shift;
        if (focused is not (PasswordBox or TextBoxBase))
        {
            if (active is AnnotationEditorWindow image) image.Editor.HandleShortcut(Key.Z, modifiers);
            else if (active is VideoEditorWindow video) video.HandleShortcut(Key.Z, modifiers, focused);
        }
        return true;
    }
}
