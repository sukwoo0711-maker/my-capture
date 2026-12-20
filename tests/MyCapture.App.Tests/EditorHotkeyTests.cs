using System.Windows.Controls;
using MyCapture.Core.Settings;
using Xunit;
using static MyCapture.App.Tests.EditorKeysTests;

namespace MyCapture.App.Tests;

public sealed class EditorHotkeyTests
{
    [Fact]
    public void EditableTextInAnActiveNonEditorWindowOwnsTheDefaultRedoChord() => StaTestHost.Run(() =>
    {
        var text = new TextBox();
        var owner = new System.Windows.Window
        {
            Content = text, ShowActivated = false, ShowInTaskbar = false,
            WindowStartupLocation = System.Windows.WindowStartupLocation.Manual, Left = -20000, Top = -20000
        };
        try
        {
            owner.Show();
            text.BeginChange();
            text.SelectedText = "typed";
            text.EndChange();
            Assert.True(text.CanUndo);
            text.Undo();
            Assert.True(text.CanRedo);
            Assert.False(EditorHotkey.TryRedo(CoreShortcuts.Capture, owner, text));
            Assert.False(EditorHotkey.TryRedo(CoreShortcuts.OpenLibrary, null, text));
            Assert.True(EditorHotkey.TryRedo(CoreShortcuts.OpenLibrary, owner, text));
            Assert.Equal("typed", text.Text);
            Assert.True(EditorHotkey.TryRedo(CoreShortcuts.OpenLibrary, owner, text));
            text.IsReadOnly = true;
            Assert.False(EditorHotkey.TryRedo(CoreShortcuts.OpenLibrary, owner, text));
        }
        finally { owner.Close(); }
    });

    [Fact]
    public void OnlyAnActiveEditorOwnsTheDefaultLibraryChord() => StaTestHost.Run(() =>
    {
        using var host = EditorWindowHost.Create();
        int calls = 0;
        Field<Dictionary<string, Action>>(host.Editor, "_shortcutActions")["Redo"] = () => calls++;
        Assert.False(EditorHotkey.TryRedo(CoreShortcuts.OpenLibrary, null, null));
        Assert.False(EditorHotkey.TryRedo(CoreShortcuts.Capture, host.Window, null));
        Assert.True(EditorHotkey.TryRedo(CoreShortcuts.OpenLibrary, host.Window, host.Editor));
        Assert.Equal(1, calls);
        Invoke(host.Editor, "PlaceTextBox", new MyCapture.Core.Primitives.PointD(40, 40));
        var text = Field<TextBox>(host.Editor, "_activeTextBox");
        text.BeginChange();
        text.SelectedText = "a";
        text.EndChange();
        Assert.True(text.CanUndo);
        text.Undo();
        Assert.True(text.CanRedo);
        Assert.True(EditorHotkey.TryRedo(CoreShortcuts.OpenLibrary, host.Window, text));
        Assert.Equal("a", text.Text);
        Assert.True(EditorHotkey.TryRedo(CoreShortcuts.OpenLibrary, host.Window, text));
        Assert.Equal(1, calls);
    });
}
