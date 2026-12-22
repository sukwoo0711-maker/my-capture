using System.Windows;
using MyCapture.Core.Localization;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using Xunit;

namespace MyCapture.App.Tests;

public sealed partial class SettingsThemePreviewTests
{
    [Fact]
    public Task TheLibraryOffersIndexingOnlyWhileTextIsKept() =>
        RunIsolated(nameof(TheLibraryOffersIndexingOnlyWhileTextIsKept), () =>
        {
            using var language = UiText.UseLanguage("ko-KR");
            Application application = CreateLibraryApplication();
            try
            {
                var settings = new AppSettings();
                EvidenceLibrary library = CreateEvidenceLibrary(3, "mc-stored-text-", settings);
                CaptureRecord unread = library.Records[0];
                (unread.OcrText, unread.OcrContentRevision) = (null, null);
                try
                {
                    library.Window.Show();
                    SettleLibrary(library.Window);
                    library.Window.RefreshFromQueue();
                    var banner = (FrameworkElement)library.Window.FindName("OcrCoverageBanner");
                    Assert.Equal(Visibility.Visible, banner.Visibility);

                    settings.Ocr.CacheResults = false;
                    library.Window.RefreshFromQueue();
                    Assert.Equal(Visibility.Collapsed, banner.Visibility);

                    settings.Ocr.CacheResults = true;
                    library.Window.RefreshFromQueue();
                    Assert.Equal(Visibility.Visible, banner.Visibility);
                }
                finally { library.Window.CloseForExit(); }
            }
            finally { application.Shutdown(); }
        });
}
