using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using MyCapture.App.Editing;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;
using MyCapture.Core.Settings;
using Xunit;
using static MyCapture.App.Tests.EditorKeysTests;

namespace MyCapture.App.Tests;

/// <summary>The highlighter keeps a colour of its own, apart from the one the other tools share.</summary>
public sealed class HighlighterColorTests
{
    private static readonly ColorRgba Blue = ColorRgba.FromRgb(0x3B, 0x82, 0xF6);
    private static readonly ColorRgba Green = ColorRgba.FromRgb(0x34, 0xD3, 0x99);
    private static readonly ColorRgba Orange = ColorRgba.FromRgb(0xFB, 0xBF, 0x24);
    private static readonly ColorRgba Yellow = AnnotationDefaults.DefaultHighlighterColor;

    [Fact]
    public void EachToolShowsAndKeepsItsOwnColour() => StaTestHost.Run(() =>
    {
        using var preferences = new PreferencesScope(new AnnotationDefaults { StrokeColor = Blue });
        using (EditorWindowHost host = EditorWindowHost.Create())
        {
            AnnotationEditorControl editor = host.Editor;
            Invoke(editor, "SelectTool", EditorTool.Highlighter);
            Assert.Equal(Yellow, Chosen(editor));
            Invoke(editor, "SelectTool", EditorTool.Pen);
            Assert.Equal(Blue, Chosen(editor));

            // A colour chosen for one leaves the other's alone.
            Pick(editor, "34D399");
            Assert.Equal(Green, Chosen(editor));
            Invoke(editor, "SelectTool", EditorTool.Highlighter);
            Assert.Equal(Yellow, Chosen(editor));
            Pick(editor, "EF4444");
            Assert.Equal(ColorRgba.FromRgb(0xEF, 0x44, 0x44), Chosen(editor));
            Invoke(editor, "SelectTool", EditorTool.Rectangle);
            Assert.Equal(Green, Chosen(editor));
        }

        AnnotationDefaults saved = preferences.Read();
        Assert.Equal(Green, saved.StrokeColor);
        Assert.Equal(ColorRgba.FromRgb(0xEF, 0x44, 0x44), saved.HighlighterColor);

        // The next editor opens with both.
        using EditorWindowHost next = EditorWindowHost.Create();
        Invoke(next.Editor, "SelectTool", EditorTool.Highlighter);
        Assert.Equal(ColorRgba.FromRgb(0xEF, 0x44, 0x44), Chosen(next.Editor));
        Assert.Equal(Green, Controller(next.Editor).StrokeColor);
    });

    [Fact]
    public void TheSecondSwatchIsTheHighlightersYellowWhileAHighlighterIsEdited() => StaTestHost.Run(() =>
    {
        AnnotationDocument document = AnnotationDocument.CreateFor(640, 360);
        var stroke = new PenAnnotation { IsHighlighter = true, Points = [new PointD(40, 40), new PointD(200, 40)], StrokeThickness = 20, Look = AnnotationLook.Current };
        document.Add(stroke);
        document.Add(new RectangleAnnotation { Rect = new RectD(300, 60, 80, 60), StrokeThickness = 3 });
        using EditorWindowHost host = EditorWindowHost.Create(document: document);
        AnnotationEditorControl editor = host.Editor;
        AnnotationEditorController controller = Controller(editor);

        void Shows(ColorRgba colour, string step)
        {
            Button swatch = Swatch(editor, "FBBF24");
            Assert.True(colour.Equals(swatch.Tag), $"{step}: the swatch is {swatch.Tag}.");
            // What it says follows what it shows.
            Assert.Contains(Hex(colour), AutomationProperties.GetName(swatch), StringComparison.OrdinalIgnoreCase);
        }

        Invoke(editor, "SelectTool", EditorTool.Pen);
        Shows(Orange, "the pen");
        Invoke(editor, "SelectTool", EditorTool.Highlighter);
        Shows(Yellow, "the highlighter");
        Pick(editor, "3B82F6");
        Pick(editor, "FBBF24");
        Assert.Equal(Yellow, controller.HighlighterColor);

        Invoke(editor, "SelectTool", EditorTool.Select);
        Shows(Orange, "nothing selected");
        controller.SetSelected(stroke);
        Shows(Yellow, "a stroke selected");
        controller.SetSelected(document.Items[1]);
        Shows(Orange, "a rectangle selected");
    });

    [Fact]
    public void RecolouringAStrokeKeepsHowTranslucentItIsAndIsRememberedForTheHighlighter() => StaTestHost.Run(() =>
    {
        AnnotationDocument document = AnnotationDocument.CreateFor(640, 360);
        var stroke = new PenAnnotation
        {
            IsHighlighter = true, Stroke = Yellow.WithAlpha(80), Points = [new PointD(40, 40), new PointD(200, 40)], StrokeThickness = 20, Look = AnnotationLook.Current,
        };
        document.Add(stroke);
        using EditorWindowHost host = EditorWindowHost.Create(document: document);
        AnnotationEditorController controller = Controller(host.Editor);
        ColorRgba pen = controller.StrokeColor;
        Invoke(host.Editor, "SelectTool", EditorTool.Select);
        controller.SetSelected(stroke);
        // The stroke's colour is shown as a colour, without its opacity.
        Assert.Equal(Yellow, Chosen(host.Editor));

        Pick(host.Editor, "34D399");

        Assert.Equal(Green.WithAlpha(80), stroke.Stroke);
        Assert.Equal(Green, controller.HighlighterColor);
        Assert.Equal(pen, controller.StrokeColor);
        Assert.True(controller.PerformUndo());
        Assert.Equal(Yellow.WithAlpha(80), stroke.Stroke);
    });

    [Fact]
    public void AStrokeIsDrawnInTheHighlightersColour() => StaTestHost.Run(() =>
    {
        using EditorWindowHost host = EditorWindowHost.Create();
        AnnotationEditorController controller = Controller(host.Editor);
        controller.StrokeColor = Blue;
        Invoke(host.Editor, "SelectTool", EditorTool.Highlighter);
        controller.PointerDown(new PointD(60, 100));
        controller.PointerMove(new PointD(200, 100));
        controller.PointerUp(new PointD(260, 100));

        var stroke = Assert.IsType<PenAnnotation>(Assert.Single(controller.Document.Items));
        Assert.True(stroke is { IsHighlighter: true, HasCurrentLook: true });
        Assert.Equal(Yellow, stroke.Stroke.WithAlpha(255));
        Assert.Equal(AnnotationRenderer.HighlighterMaxAlpha, stroke.Stroke.A);
    });

    /// <summary>The colour of the ringed swatch.</summary>
    private static ColorRgba Chosen(AnnotationEditorControl editor)
    {
        editor.UpdateLayout();
        return (ColorRgba)Assert.Single(Swatches(editor), button =>
            ((Border)button.Content).ReadLocalValue(Border.BorderBrushProperty) is Expression).Tag;
    }

    private static IEnumerable<Button> Swatches(AnnotationEditorControl editor) =>
        Field<Panel>(editor, "_swatchPanel").Children.OfType<Button>().Where(button => button.Tag is ColorRgba);

    private static Button Swatch(AnnotationEditorControl editor, string id) =>
        Assert.Single(Swatches(editor), button => AutomationProperties.GetAutomationId(button) == "AnnotationColorSwatch" + id);

    private static void Pick(AnnotationEditorControl editor, string id) =>
        Swatch(editor, id).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private static string Hex(ColorRgba colour) => $"{colour.R:X2}{colour.G:X2}{colour.B:X2}";

    internal sealed class PreferencesScope : IDisposable
    {
        private readonly Func<AnnotationDefaults>? _read = AnnotationEditorPreferences.Read;
        private readonly Action<AnnotationDefaults>? _write = AnnotationEditorPreferences.Write;
        private string _json;

        internal PreferencesScope(AnnotationDefaults defaults)
        {
            _json = JsonSerializer.Serialize(defaults);
            AnnotationEditorPreferences.Read = Read;
            AnnotationEditorPreferences.Write = value => _json = JsonSerializer.Serialize(value);
        }

        internal AnnotationDefaults Read() => JsonSerializer.Deserialize<AnnotationDefaults>(_json)!;

        public void Dispose()
        {
            AnnotationEditorPreferences.Read = _read;
            AnnotationEditorPreferences.Write = _write;
        }
    }
}
