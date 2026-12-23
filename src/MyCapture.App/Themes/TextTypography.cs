using System.Windows;
using System.Windows.Media.TextFormatting;

namespace MyCapture.App.Themes;

/// <summary>
/// WPF's default typography (the values a TextBlock starts with) for a line laid out by the text formatter,
/// apart from the figures. Literal text also turns off the ligatures and contextual alternates with which
/// Pretendard rewrites technical text (<see cref="Editing.LiteralShaping"/>).
/// </summary>
internal sealed class TextTypography(FontNumeralAlignment numerals, bool literal = false) : TextRunTypographyProperties
{
    public override bool StandardLigatures => !literal;
    public override bool ContextualLigatures => !literal;
    public override bool DiscretionaryLigatures => false;
    public override bool HistoricalLigatures => false;
    public override bool ContextualAlternates => !literal;
    public override bool HistoricalForms => false;
    public override bool Kerning => true;
    public override bool CapitalSpacing => false;
    public override bool CaseSensitiveForms => false;
    public override bool StylisticSet1 => false;
    public override bool StylisticSet2 => false;
    public override bool StylisticSet3 => false;
    public override bool StylisticSet4 => false;
    public override bool StylisticSet5 => false;
    public override bool StylisticSet6 => false;
    public override bool StylisticSet7 => false;
    public override bool StylisticSet8 => false;
    public override bool StylisticSet9 => false;
    public override bool StylisticSet10 => false;
    public override bool StylisticSet11 => false;
    public override bool StylisticSet12 => false;
    public override bool StylisticSet13 => false;
    public override bool StylisticSet14 => false;
    public override bool StylisticSet15 => false;
    public override bool StylisticSet16 => false;
    public override bool StylisticSet17 => false;
    public override bool StylisticSet18 => false;
    public override bool StylisticSet19 => false;
    public override bool StylisticSet20 => false;
    public override bool SlashedZero => false;
    public override bool MathematicalGreek => false;
    public override bool EastAsianExpertForms => false;
    public override FontVariants Variants => FontVariants.Normal;
    public override FontCapitals Capitals => FontCapitals.Normal;
    public override FontFraction Fraction => FontFraction.Normal;
    public override FontNumeralStyle NumeralStyle => FontNumeralStyle.Normal;
    public override FontNumeralAlignment NumeralAlignment => numerals;
    public override FontEastAsianWidths EastAsianWidths => FontEastAsianWidths.Normal;
    public override FontEastAsianLanguage EastAsianLanguage => FontEastAsianLanguage.Normal;
    public override int StandardSwashes => 0;
    public override int ContextualSwashes => 0;
    public override int StylisticAlternates => 0;
    public override int AnnotationAlternates => 0;
}
