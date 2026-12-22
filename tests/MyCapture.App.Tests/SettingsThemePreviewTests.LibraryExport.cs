using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Windows;
using System.Windows.Threading;
using MyCapture.App.Gallery;
using MyCapture.App.Sources;
using MyCapture.App.Themes;
using MyCapture.Core.Localization;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Themes;
using Xunit;

namespace MyCapture.App.Tests;

public sealed partial class SettingsThemePreviewTests
{
    [Fact]
    public Task LibraryExports_NameTheFileAndTheReason_AndOpenWhereTheyWent() =>
        RunIsolated(nameof(LibraryExports_NameTheFileAndTheReason_AndOpenWhereTheyWent), () =>
        {
            var application = CreateLibraryMotionApplication();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            using var language = UiText.UseLanguage("ko-KR");
            ThemeService.Apply(AppTheme.GlassLight);
            EvidenceLibrary library = CreateEvidenceLibrary(3, "mc-library-export-");
            GalleryWindow window = library.Window;
            string output = Path.Combine(library.Paths.DataRoot, "out");
            Directory.CreateDirectory(output);
            var opened = new List<ProcessStartInfo>();
            window.SourceActions = new CaptureSourceActions(opened.Add);
            try
            {
                foreach (CaptureRecord record in library.Records)
                    File.Copy(library.Queue.GetFilePath(record, CaptureFileNames.Original),
                        library.Queue.GetFilePath(record, CaptureFileNames.Rendered));
                window.Show();
                SettleLibrary(window);
                var exporter = new GalleryFolderExportService(library.Queue);
                GalleryFolderExportPlan plan = exporter.BuildCapturePlan(library.Records, tree: true);

                bool Export(string destination, bool zip, bool replace = false) => PumpUiTask(window, async () =>
                {
                    await window.ExportAsync(plan, destination, new ImageExportOptions(), zip, replace);
                    return true;
                });

                // The result names the file, and its button shows it in its folder.
                string zipPath = Path.Combine(output, "captures.zip");
                Export(zipPath, zip: true);
                Assert.Equal("캡처 3개 내보내기 완료 · captures.zip", window.ActionStatusText);
                Assert.Equal("저장 위치 열기", window.StatusActionLabelForTest);
                PumpUiTask(window, async () => { await window.InvokeStatusActionForTest(); return true; });
                Assert.Contains("/select,\"" + zipPath + "\"", Assert.Single(opened).Arguments, StringComparison.Ordinal);

                // A name taken without being asked about is refused with that reason, and the file stays.
                byte[] first = File.ReadAllBytes(zipPath);
                Export(zipPath, zip: true);
                Assert.Equal(UiText.Get("Folder410.ExportFailed") + " " + UiText.Get("Folder410.ExportNameExists"), window.ActionStatusText);
                Assert.Equal(FeedbackKind.ActionRequired, window.ActionStatusKindForTest);
                Assert.Equal(first, File.ReadAllBytes(zipPath));

                // Approved, but open in another program: the reason is that, not a permission.
                using (File.Open(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read)) Export(zipPath, zip: true, replace: true);
                Assert.Equal(UiText.Get("Folder410.ExportFailed") + " " + UiText.Get("Folder410.ExportLocked"), window.ActionStatusText);
                Assert.Equal(first, File.ReadAllBytes(zipPath));

                // Approved and free: replaced by the complete archive.
                File.WriteAllText(zipPath, "an older file");
                Export(zipPath, zip: true, replace: true);
                using (ZipArchive archive = ZipFile.OpenRead(zipPath)) Assert.Equal(3, archive.Entries.Count(entry => entry.Name.Length > 0));

                // A folder export reports the same way and opens the folder itself.
                opened.Clear();
                Export(output, zip: false);
                Assert.Equal("캡처 3개 내보내기 완료", window.ActionStatusText);
                PumpUiTask(window, async () => { await window.InvokeStatusActionForTest(); return true; });
                Assert.Equal([output], Assert.Single(opened).ArgumentList);
            }
            finally
            {
                window.CloseForExit();
                application.Shutdown();
            }
        });
}
