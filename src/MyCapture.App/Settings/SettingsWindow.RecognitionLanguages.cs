using System.Windows.Controls;
using MyCapture.App.Ocr;
using MyCapture.Core.Platform;
using MyCapture.Core.Settings;
using MyCapture.Ocr;

namespace MyCapture.App.Settings;

/// <summary>A language text is read in: the tag that is saved, and its name in the UI language.</summary>
internal sealed record RecognitionLanguage(string Tag, string Name)
{
    public override string ToString() => Name;
}

/// <summary>
/// The languages text is read in, picked by name from those this PC can read: the first has priority and
/// the second fills in what it misses, which is as many as a recognition uses. The setting stays a list of
/// tags in that order. A tag typed in an earlier version keeps its spelling, and those after the second stay.
/// </summary>
internal sealed partial class SettingsWindow
{
    private Func<IReadOnlyList<string>?>? _readableLanguages;
    private string _loadedLanguages = string.Empty;
    private bool _syncingLanguages;

    /// <summary>The tags of the languages this PC can read, as listed when the app started. Set by the app.</summary>
    internal Func<IReadOnlyList<string>?>? ReadableLanguages
    {
        get => _readableLanguages;
        set
        {
            _readableLanguages = value;
            RefreshRecognitionLanguages();
        }
    }

    private void RefreshRecognitionLanguages()
    {
        IReadOnlyList<string>? readable = ReadableLanguages?.Invoke();
        // The accurate model reads Korean and English without a Windows language.
        if (readable is not null && AppArchitecture.SupportsNeuralOcr
            && OcrQualityProfile.UseNeuralModel(OcrQualityNames.Parse(_draft.OcrQuality))) readable = [.. readable, "ko-KR", "en-US"];

        IReadOnlyList<string> chosen = OnePerLanguage(SettingsDraft.ParseLanguages(_draft.PreferredLanguages));
        // What was saved stays on offer, so that a choice can be taken back.
        RecognitionLanguage[] offered = OnePerLanguage([.. chosen, .. SettingsDraft.ParseLanguages(_loadedLanguages), .. readable ?? []])
            .Select(tag => new RecognitionLanguage(tag, LanguageLabel(tag, readable)))
            .OrderBy(language => language.Name, StringComparer.Create(UiText.Culture, ignoreCase: true)).ToArray();
        _syncingLanguages = true;
        try
        {
            Offer(RecognitionLanguageBox, offered, chosen.ElementAtOrDefault(0));
            Offer(SecondRecognitionLanguageBox, [new(string.Empty, UiText.Get("Settings_SecondLanguageNone")),
                .. offered.Where(language => language.Tag != chosen.ElementAtOrDefault(0))], chosen.ElementAtOrDefault(1) ?? string.Empty);
        }
        finally { _syncingLanguages = false; }
    }

    private static void Offer(ComboBox box, IReadOnlyList<RecognitionLanguage> languages, string? tag)
    {
        if (box.ItemsSource is not IReadOnlyList<RecognitionLanguage> shown || !shown.SequenceEqual(languages)) box.ItemsSource = languages;
        box.SelectedValue = tag;
    }

    private void OnRecognitionLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingLanguages || ((ComboBox)sender).SelectedItem is not RecognitionLanguage language) return;
        List<string> saved = SettingsDraft.ParseLanguages(_draft.PreferredLanguages);
        IReadOnlyList<string> before = OnePerLanguage(saved);
        string first = before.ElementAtOrDefault(0) ?? string.Empty, second = before.ElementAtOrDefault(1) ?? string.Empty;
        if (ReferenceEquals(sender, SecondRecognitionLanguageBox)) second = language.Tag;
        // Picking the second language as the first makes the two trade places.
        else (first, second) = (language.Tag, language.Tag == second ? first : second);
        // Without a second language, a third would take its place.
        IEnumerable<string> rest = second.Length == 0 ? [] : saved.Except([.. before.Take(2), first, second]);
        _draft.PreferredLanguages = string.Join(", ", new[] { first, second }.Concat(rest).Where(tag => tag.Length > 0));
    }

    /// <summary>The first tag of each language: en-GB after en-US is the same language to the recognizer.</summary>
    private static IReadOnlyList<string> OnePerLanguage(IReadOnlyList<string> tags) =>
        OcrPlanner.SelectLanguages(tags, tags, int.MaxValue);

    private static string LanguageLabel(string tag, IReadOnlyList<string>? readable)
    {
        string name = OcrResultWindow.LanguageName(tag) ?? tag;
        return readable is null || OcrPlanner.SelectLanguage([tag], readable) is not null
            ? name : UiText.Format("Settings_LanguageNotInstalled", name);
    }
}
