using System.Windows.Media;

namespace MyCapture.App.Themes;

/// <summary>
/// A drawing whose text looks as it does in the app's windows (<see cref="ThemeFonts"/>), for a picture that
/// is rendered to a bitmap.
/// </summary>
/// <remarks>
/// <see cref="TextOptions.TextHintingModeProperty"/> reaches the renderer only from a UIElement. The visual's
/// own property is what it sets there, and it applies to the visuals inside this one too.
/// </remarks>
internal sealed class ThemeTextVisual : DrawingVisual
{
    internal ThemeTextVisual()
    {
        TextOptions.SetTextFormattingMode(this, ThemeFonts.Formatting);
        TextOptions.SetTextRenderingMode(this, ThemeFonts.Rendering);
        VisualTextHintingMode = ThemeFonts.Hinting;
    }
}
