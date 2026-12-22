using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using MyCapture.App.Gallery;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using Xunit;

namespace MyCapture.App.Tests;

public sealed partial class SettingsThemePreviewTests
{
    [Fact]
    public Task TheItemLimitNoticeAppearsOnceAndOpensItsSetting() =>
        RunIsolated(nameof(TheItemLimitNoticeAppearsOnceAndOpensItsSetting), () =>
        {
            Application application = CreateLibraryApplication();
            try
            {
                VerifyCapacityNotice("ko-KR", "최대 항목 수를 넘은 캡처 4개를 휴지통으로 이동했습니다", "설정 열기");
                VerifyCapacityNotice("en", "Moved 4 captures over the item limit to the Recycle Bin", "Open settings");
            }
            finally { application.Shutdown(); }
        });

    private static void VerifyCapacityNotice(string language, string notice, string action)
    {
        using var scope = UiText.UseLanguage(language);
        EvidenceLibrary library = CreateEvidenceLibrary(3, "mc-capacity-notice-");
        GalleryWindow window = library.Window;
        int opened = 0;
        window.OpenItemLimitSetting = () => opened++;
        window.OpenRetentionSettings = () => Assert.Fail("The item limit has its own setting.");
        try
        {
            // Moved while the library was closed: kept until the library is on screen.
            library.Recovery.NoteCapacityRemoval(4);
            window.RefreshFromQueue();
            window.Show();
            window.ShowGallery();
            SettleLibrary(window);
            var status = (TextBlock)window.FindName("LibraryActionStatus");
            Assert.Equal(notice, KoreanWordWrap.Strip(status.Text));
            Assert.Equal(action, window.StatusActionLabelForTest);
            Assert.Equal(UiText.Get("Capacity_NoticeActionName"), AutomationProperties.GetName((Button)window.FindName("LibraryStatusAction")));
            SaveEvidence(window, $"library-capacity-notice-{language}.png");
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
            Drain(window);
            Assert.True(status.ActualWidth > 0 && status.IsVisible);
            SaveEvidence(window, $"library-capacity-notice-{language}-narrow.png");
            PumpUiTask(window, async () => { await window.InvokeStatusActionForTest(); return true; });
            Assert.Equal(1, opened);

            // Once per installation, however many more go.
            library.Recovery.NoteCapacityRemoval(2);
            window.RefreshFromQueue();
            Assert.DoesNotContain("2", KoreanWordWrap.Strip(status.Text), StringComparison.Ordinal);
            Assert.Null(library.Recovery.TakeCapacityNotice());

            // The retention notice is separate and still has its own turn.
            window.OpenRetentionSettings = () => opened++;
            library.Recovery.NoteRetentionDeletion(5);
            window.RefreshFromQueue();
            Assert.Equal(UiText.Format("Retention_Notice", 5), KoreanWordWrap.Strip(status.Text));
        }
        finally { window.CloseForExit(); }
    }
}
