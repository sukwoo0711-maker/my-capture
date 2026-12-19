using System.Windows.Controls;
using MyCapture.Core.Settings;
using Xunit;
using static MyCapture.App.Tests.EditorKeysTests;

namespace MyCapture.App.Tests;

public sealed class EditorHotkeyTests
{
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
