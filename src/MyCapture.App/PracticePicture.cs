using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using MyCapture.Core.Localization;

namespace MyCapture.App;

internal static class PracticePicture
{
    internal static BitmapSource Load()
    {
        string folder = Path.Combine(Path.GetDirectoryName(typeof(PracticePicture).Assembly.Location)!, "Assets");
        string path = PathFor(folder, UiText.Culture.TwoLetterISOLanguageName);
        using var stream = File.OpenRead(path);
        // BitmapImage detaches its decoder on load; a BitmapFrame can retain dispatcher-bound metadata
        // even when frozen, which prevents the pin history's background PNG encoder from using it.
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    /// <summary>The sheet in the app's language; the other one stands in for a missing file.</summary>
    internal static string PathFor(string folder, string language)
    {
        bool korean = language == "ko";
        string wanted = Path.Combine(folder, korean ? "practice-picture.ko.png" : "practice-picture.en.png");
        return File.Exists(wanted) ? wanted : Path.Combine(folder, korean ? "practice-picture.en.png" : "practice-picture.ko.png");
    }

    internal static uint Copy()
    {
        var data = new DataObject();
        data.SetImage(Load());
        ClipboardWriter.SetDataObject(data, true);
        return ClipboardWriter.GetVersion();
    }
}
