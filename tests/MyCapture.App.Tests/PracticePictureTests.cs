using System.IO;
using MyCapture.Core.Localization;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class PracticePictureTests
{
    [Theory]
    [InlineData("ko")]
    [InlineData("en")]
    public void ShipsASharpPictureForEachLanguage(string language)
    {
        using IDisposable scope = UiText.UseLanguage(language);
        var picture = PracticePicture.Load();
        Assert.Equal((480, 280), (picture.PixelWidth, picture.PixelHeight));
        string folder = Path.Combine(Path.GetDirectoryName(typeof(PracticePicture).Assembly.Location)!, "Assets");
        Assert.Equal($"practice-picture.{language}.png", Path.GetFileName(PracticePicture.PathFor(folder, language)));
    }

    [Theory]
    [InlineData("ko", "en")]
    [InlineData("en", "ko")]
    [InlineData("fr", "ko")]
    public void UsesTheOtherLanguageWhenAFileIsMissing(string language, string present)
    {
        string folder = OwnedTestDirectory.Create("practice-picture");
        try
        {
            string only = Path.Combine(folder, $"practice-picture.{present}.png");
            File.WriteAllBytes(only, []);
            Assert.Equal(only, PracticePicture.PathFor(folder, language));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
