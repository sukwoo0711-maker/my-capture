using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Editing;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// The two-phase capture persistence and the annotation flattener.
/// </summary>
/// <remarks>
/// WPF imaging runs on a dedicated STA thread so these behave the same as under the UI
/// thread regardless of the runner's apartment state.
/// </remarks>
public sealed class CapturePersistenceTests
{
    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = WpfTestThread.Create(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException($"STA body threw: {failure}");
        }
    }

    private static string NewRoot()
    {
        string root = TestRecycleBin.CreateTempSubdirectory("mycapture-app-tests-").FullName;
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteRoot(string root)
    {
        try
        {
            if (Directory.Exists(root))
            {
                TestRecycleBin.DeleteDirectory(root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private static BitmapSource SolidBitmap(int width, int height, byte r, byte g, byte b)
    {
        var bitmap = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        byte[] pixels = new byte[width * height * 4];
        for (int i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = b;
            pixels[i + 1] = g;
            pixels[i + 2] = r;
            pixels[i + 3] = 0xFF;
        }

        bitmap.WritePixels(new System.Windows.Int32Rect(0, 0, width, height), pixels, width * 4, 0);
        bitmap.Freeze();
        return bitmap;
    }

    private static CaptureQueue NewQueue(AppPaths paths, QueueSettings? limits = null) =>
        new(paths, limits ?? new QueueSettings(), NullLogger<CaptureQueue>.Instance);

    private static CapturePersistenceService NewPersistence(CaptureQueue queue, AppPaths paths, QueueSettings settings) =>
        new(queue, paths, () => settings, NullLogger<CapturePersistenceService>.Instance);

    [Fact]
    public void PersistOriginal_WritesEveryFileAndIndexesTheRecord() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            AppPaths paths = AppPaths.CreateForRoot(root);
            var settings = new QueueSettings();
            CaptureQueue queue = NewQueue(paths, settings);
            CapturePersistenceService persistence = NewPersistence(queue, paths, settings);

            BitmapSource original = SolidBitmap(40, 30, 0x20, 0x40, 0x80);
            CaptureRecord record = persistence.PersistOriginal(original, 1.5, "메모장", "\\\\.\\DISPLAY1");

            string dir = queue.GetDirectory(record);
            Assert.True(File.Exists(Path.Combine(dir, CaptureFileNames.Original)), "original.png missing");
            Assert.True(File.Exists(Path.Combine(dir, CaptureFileNames.Rendered)), "rendered.png missing");
            Assert.True(File.Exists(Path.Combine(dir, CaptureFileNames.Layers)), "layers.json missing");
            Assert.True(File.Exists(Path.Combine(dir, CaptureFileNames.Thumbnail)), "thumb.jpg missing");
            Assert.True(File.Exists(Path.Combine(dir, CaptureFileNames.Meta)), "meta.json missing");
            Assert.True(File.Exists(paths.IndexFile), "index.json missing");

            Assert.Same(record, queue.Records[0]);
            Assert.Equal(40, record.Width);
            Assert.Equal(30, record.Height);
            Assert.Equal(1.5, record.DpiScale);
            Assert.False(record.HasAnnotations);
            Assert.True(record.TotalBytes > 0);

            // The index survives a reload.
            CaptureQueue reloaded = NewQueue(paths, settings);
            reloaded.Load();
            Assert.Single(reloaded.Records);
            Assert.Equal(record.Id, reloaded.Records[0].Id);
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Fact]
    public void SuccessfulOriginalAndEachCommitNotifyAutomaticIndexing() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            AppPaths paths = AppPaths.CreateForRoot(root);
            var settings = new QueueSettings();
            CaptureQueue queue = NewQueue(paths, settings);
            CapturePersistenceService persistence = NewPersistence(queue, paths, settings);
            var revisions = new List<long>();
            persistence.ImagePersisted += (_, record) =>
            {
                Assert.True(File.Exists(queue.GetFilePath(record, CaptureFileNames.Rendered)));
                Assert.True(File.Exists(paths.IndexFile));
                revisions.Add(record.ContentRevision);
            };
            BitmapSource image = SolidBitmap(24, 24, 20, 40, 80);
            CaptureRecord record = persistence.PersistOriginal(image, 1, "test", "display");
            Assert.Single(revisions);
            long originalRevision = record.ContentRevision;
            var document = new AnnotationDocument();
            persistence.Finalize(record, image, document, new Dictionary<string, BitmapSource>());
            Assert.Equal(new[] { originalRevision, originalRevision + 1 }, revisions);
            persistence.Finalize(record, image, document, new Dictionary<string, BitmapSource>());
            Assert.Equal(originalRevision + 2, revisions[2]);
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Fact]
    public void PersistOriginalAsync_CompletesOnlyAfterDurableFilesAndIndexAreReady() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            AppPaths paths = AppPaths.CreateForRoot(root);
            var settings = new QueueSettings();
            CaptureQueue queue = NewQueue(paths, settings);
            CapturePersistenceService persistence = NewPersistence(queue, paths, settings);

            BitmapSource original = SolidBitmap(41, 29, 0x12, 0x56, 0x9A);
            CaptureRecord record = persistence.PersistOriginalAsync(
                    original,
                    1.25,
                    "async source",
                    "\\\\.\\DISPLAY2")
                .GetAwaiter()
                .GetResult();

            string dir = queue.GetDirectory(record);
            Assert.True(File.Exists(Path.Combine(dir, CaptureFileNames.Original)), "original.png missing");
            Assert.True(File.Exists(Path.Combine(dir, CaptureFileNames.Rendered)), "rendered.png missing");
            Assert.True(File.Exists(Path.Combine(dir, CaptureFileNames.Layers)), "layers.json missing");
            Assert.True(File.Exists(Path.Combine(dir, CaptureFileNames.Thumbnail)), "thumb.jpg missing");
            Assert.True(File.Exists(Path.Combine(dir, CaptureFileNames.Meta)), "meta.json missing");
            Assert.True(File.Exists(paths.IndexFile), "index.json missing");
            Assert.All(
                new[]
                {
                    CaptureFileNames.Original,
                    CaptureFileNames.Rendered,
                    CaptureFileNames.Layers,
                    CaptureFileNames.Thumbnail,
                    CaptureFileNames.Meta,
                },
                name => Assert.True(new FileInfo(Path.Combine(dir, name)).Length > 0, $"{name} was empty"));

            Assert.Single(queue.Records);
            Assert.Equal(record.Id, queue.Records[0].Id);
            Assert.Equal(queue.TotalBytes, record.TotalBytes);

            CaptureQueue reloaded = NewQueue(paths, settings);
            reloaded.Load();
            CaptureRecord durable = Assert.Single(reloaded.Records);
            Assert.Equal(record.Id, durable.Id);
            Assert.Equal(41, durable.Width);
            Assert.Equal(29, durable.Height);
            Assert.Equal(record.TotalBytes, durable.TotalBytes);
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Fact]
    public void Finalize_FlattensRewritesLayersAndUpdatesByteCount() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            AppPaths paths = AppPaths.CreateForRoot(root);
            var settings = new QueueSettings();
            CaptureQueue queue = NewQueue(paths, settings);
            CapturePersistenceService persistence = NewPersistence(queue, paths, settings);

            BitmapSource original = SolidBitmap(64, 48, 0xFF, 0xFF, 0xFF);
            CaptureRecord record = persistence.PersistOriginal(original, 1.0, string.Empty, string.Empty);
            long originalBytes = record.TotalBytes;

            var document = AnnotationDocument.CreateFor(64, 48);
            document.Add(new RectangleAnnotation
            {
                Rect = new RectD(4, 4, 40, 30),
                Stroke = ColorRgba.FromRgb(0xEF, 0x44, 0x44),
                StrokeThickness = 3,
            });

            var store = AnnotationImageStore.FromDecoded(new Dictionary<string, BitmapSource>());
            var renderer = new AnnotationRenderer(store);
            BitmapSource flattened = AnnotationFlattener.Flatten(original, document, renderer);

            Assert.Equal(64, flattened.PixelWidth);
            Assert.Equal(48, flattened.PixelHeight);

            persistence.Finalize(record, flattened, document, new Dictionary<string, BitmapSource>());

            string dir = queue.GetDirectory(record);
            string layersJson = File.ReadAllText(Path.Combine(dir, CaptureFileNames.Layers));
            AnnotationDocument? reloadedDoc = AnnotationDocument.TryFromJson(layersJson);

            Assert.NotNull(reloadedDoc);
            Assert.Single(reloadedDoc!.Items);
            Assert.True(record.HasAnnotations);

            // Byte total was updated to reflect the finalised files, not left at the original.
            Assert.Equal(record.TotalBytes, queue.TotalBytes);
            Assert.NotEqual(originalBytes, record.TotalBytes);
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Fact]
    public void Finalize_CanonicalisesImageSidecarAndSurvivesSourceDeletion() => RunSta(() =>
    {
        string root = NewRoot();
        string sourcePath = TestRecycleBin.CreateFilePath("mycapture-src-", ".png");
        try
        {
            // Write a real PNG source, decode it into a store as if inserted, then delete it.
            BitmapSource asset = SolidBitmap(20, 20, 0x10, 0x90, 0x30);
            File.WriteAllBytes(sourcePath, MyCapture.Platform.Imaging.ImageCodec.EncodePng(asset));

            var store = new AnnotationImageStore();
            (BitmapSource Bitmap, string AssetFileName)? loaded = store.LoadFromFile(sourcePath);
            Assert.NotNull(loaded);
            string sessionAsset = loaded!.Value.AssetFileName;

            // The source file is gone before we persist — the in-memory bitmap must carry it.
            TestRecycleBin.DeleteFile(sourcePath);
            Assert.False(File.Exists(sourcePath));

            AppPaths paths = AppPaths.CreateForRoot(root);
            var settings = new QueueSettings();
            CaptureQueue queue = NewQueue(paths, settings);
            CapturePersistenceService persistence = NewPersistence(queue, paths, settings);

            BitmapSource original = SolidBitmap(64, 48, 0xFF, 0xFF, 0xFF);
            CaptureRecord record = persistence.PersistOriginal(original, 1.0, string.Empty, string.Empty);

            var document = AnnotationDocument.CreateFor(64, 48);
            document.Add(new ImageAnnotation
            {
                AssetFileName = sessionAsset,
                SourceWidth = 20,
                SourceHeight = 20,
                Rect = new RectD(8, 8, 20, 20),
            });

            IReadOnlyDictionary<string, BitmapSource> decoded = store.DecodedFor([sessionAsset]);
            var flatRenderer = new AnnotationRenderer(AnnotationImageStore.FromDecoded(decoded));
            BitmapSource flattened = AnnotationFlattener.Flatten(original, document, flatRenderer);

            persistence.Finalize(record, flattened, document, decoded);

            string dir = queue.GetDirectory(record);
            string canonical = Path.Combine(dir, $"{CaptureFileNames.AssetPrefix}01.png");

            // The sidecar was canonicalised to asset-01.png and the document now points at it.
            Assert.True(File.Exists(canonical), "asset-01.png sidecar missing");
            var image = Assert.IsType<ImageAnnotation>(document.Items[0]);
            Assert.Equal($"{CaptureFileNames.AssetPrefix}01.png", image.AssetFileName);
        }
        finally
        {
            if (File.Exists(sourcePath))
            {
                TestRecycleBin.DeleteFile(sourcePath);
            }

            DeleteRoot(root);
        }
    });

    [Fact]
    public void Flatten_ProducesBitmapMatchingBaseResolution() => RunSta(() =>
    {
        BitmapSource original = SolidBitmap(123, 77, 0x30, 0x30, 0x30);
        var document = AnnotationDocument.CreateFor(123, 77);
        var renderer = new AnnotationRenderer(AnnotationImageStore.FromDecoded(new Dictionary<string, BitmapSource>()));

        BitmapSource flattened = AnnotationFlattener.Flatten(original, document, renderer);

        Assert.Equal(123, flattened.PixelWidth);
        Assert.Equal(77, flattened.PixelHeight);
        Assert.True(flattened.IsFrozen);
    });
}

/// <summary>
/// The four editor commit actions, exercised through <see cref="CaptureCommitService"/>
/// with the Save As dialog stubbed out.
/// </summary>
public sealed class CaptureCommitServiceTests
{
    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = WpfTestThread.Create(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
        {
            throw new Xunit.Sdk.XunitException($"STA body threw: {failure}");
        }
    }

    private static string NewRoot()
    {
        string root = TestRecycleBin.CreateTempSubdirectory("mycapture-commit-tests-").FullName;
        Directory.CreateDirectory(root);
        return root;
    }

    private static void DeleteRoot(string root)
    {
        try
        {
            if (Directory.Exists(root))
            {
                TestRecycleBin.DeleteDirectory(root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    private static BitmapSource Solid(int w, int h)
    {
        var bmp = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgra32, null);
        byte[] px = new byte[w * h * 4];
        Array.Fill(px, (byte)0xC0);
        bmp.WritePixels(new System.Windows.Int32Rect(0, 0, w, h), px, w * 4, 0);
        bmp.Freeze();
        return bmp;
    }

    private static AnnotationEditingResult MakeResult(EditorCommitAction action)
    {
        BitmapSource selected = Solid(48, 32);
        var document = AnnotationDocument.CreateFor(48, 32);
        return MakeResult(action, document, new Dictionary<string, BitmapSource>(), selected);
    }

    private static AnnotationEditingResult MakeResult(
        EditorCommitAction action,
        AnnotationDocument document,
        IReadOnlyDictionary<string, BitmapSource> imageAssets,
        BitmapSource? selected = null)
    {
        selected ??= Solid(48, 32);
        var frame = new MyCapture.Platform.Capture.FrozenFrame(selected, new RectD(0, 0, 48, 32), null, 0);
        return new AnnotationEditingResult(
            frame,
            new RectD(0, 0, 48, 32),
            selected,
            document,
            action,
            imageAssets,
            new Dictionary<string, string>());
    }

    private static (CaptureCommitService Commit, CaptureQueue Queue, CaptureRecord Record, AppSettings Settings, AppPaths Paths)
        Build(string root, Func<BitmapSource, string?, Task<bool>>? copyImageAsync = null)
    {
        AppPaths paths = AppPaths.CreateForRoot(root);
        var settings = new AppSettings();
        var queue = new CaptureQueue(paths, settings.Queue, NullLogger<CaptureQueue>.Instance);
        var persistence = new CapturePersistenceService(
            queue, paths, () => settings.Queue, NullLogger<CapturePersistenceService>.Instance);
        var commit = new CaptureCommitService(
            persistence,
            () => settings,
            () => paths,
            NullLogger<CaptureCommitService>.Instance,
            copyImageAsync ?? ((_, _) => Task.FromResult(true)));

        BitmapSource original = Solid(48, 32);
        CaptureRecord record = persistence.PersistOriginal(original, 1.0, string.Empty, string.Empty);
        return (commit, queue, record, settings, paths);
    }

    private static (CaptureCommitService Commit, CaptureQueue Queue, AppSettings Settings, AppPaths Paths)
        BuildRecovery(string root, Func<BitmapSource, string?, Task<bool>>? copyImageAsync = null)
    {
        AppPaths paths = AppPaths.CreateForRoot(root);
        var settings = new AppSettings();
        var queue = new CaptureQueue(paths, settings.Queue, NullLogger<CaptureQueue>.Instance);
        var persistence = new CapturePersistenceService(
            queue, paths, () => settings.Queue, NullLogger<CapturePersistenceService>.Instance);
        var commit = new CaptureCommitService(
            persistence,
            () => settings,
            () => paths,
            NullLogger<CaptureCommitService>.Instance,
            copyImageAsync ?? ((_, _) => Task.FromResult(true)));
        return (commit, queue, settings, paths);
    }

    [Fact]
    public void Done_PersistsAndCloses_WithoutExport() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            var (commit, _, record, settings, _) = Build(root);
            bool close = commit.CommitAsync(record, MakeResult(EditorCommitAction.Done)).GetAwaiter().GetResult();

            Assert.True(close);
            // No quick-save file was written for a plain Done.
            Assert.False(Directory.Exists(settings.Export.QuickSaveDirectoryOverride is { Length: > 0 } d ? d : Path.Combine(root, "quicksave")));
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Fact]
    public void Done_ContentCommitInvalidatesCachedOcrInMemoryAndAcrossRestart() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            var (commit, queue, record, _, paths) = Build(root);
            record.OcrText = "text from the previous rendered generation";
            record.OcrLanguage = "en-US";
            queue.SaveRecordMetaOrThrow(record);
            queue.Save();

            bool close = commit.CommitAsync(
                record,
                MakeResult(EditorCommitAction.Done)).GetAwaiter().GetResult();

            Assert.True(close);
            Assert.Null(record.OcrText);
            Assert.Null(record.OcrLanguage);
            Assert.Null(record.OcrContentRevision);
            var reloaded = new CaptureQueue(
                paths,
                new QueueSettings(),
                NullLogger<CaptureQueue>.Instance);
            reloaded.Load();
            CaptureRecord durable = Assert.Single(reloaded.Records);
            Assert.Null(durable.OcrText);
            Assert.Null(durable.OcrLanguage);
            Assert.Null(durable.OcrContentRevision);
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Fact]
    public void QuickSave_WritesPngToConfiguredDirectoryAndCloses() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            var (commit, _, record, settings, _) = Build(root);
            string quickSaveDir = Path.Combine(root, "exports");
            settings.Export.QuickSaveDirectoryOverride = quickSaveDir;

            bool close = commit.CommitAsync(record, MakeResult(EditorCommitAction.QuickSave)).GetAwaiter().GetResult();

            Assert.True(close);
            Assert.True(Directory.Exists(quickSaveDir));
            string[] pngs = Directory.GetFiles(quickSaveDir, "*.png");
            Assert.Single(pngs);
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Fact]
    public void QuickSave_AnnouncesTheWrittenFileOnceEvenWhenTheCopyFails() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            var (commit, _, record, settings, _) = Build(root, (_, _) => Task.FromResult(false));
            string quickSaveDir = Path.Combine(root, "exports");
            settings.Export.QuickSaveDirectoryOverride = quickSaveDir;
            var announced = new List<string>();
            commit.QuickSaved += announced.Add;

            bool close = commit.CommitAsync(record, MakeResult(EditorCommitAction.QuickSave)).GetAwaiter().GetResult();

            // The copy failed, so the editor stays, but the file it wrote is real.
            Assert.False(close);
            Assert.Equal(Directory.GetFiles(quickSaveDir, "*.png"), announced);

            // Other actions write no quick-save file and announce nothing.
            commit.CommitAsync(record, MakeResult(EditorCommitAction.Done)).GetAwaiter().GetResult();
            Assert.Single(announced);
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Fact]
    public void QuickSave_FailureAnnouncesNothing() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            var (commit, _, record, settings, _) = Build(root);
            string pathBlockingDirectoryCreation = Path.Combine(root, "not-a-directory");
            File.WriteAllText(pathBlockingDirectoryCreation, "block directory creation");
            settings.Export.QuickSaveDirectoryOverride = Path.Combine(pathBlockingDirectoryCreation, "exports");
            var announced = new List<string>();
            commit.QuickSaved += announced.Add;

            bool close = commit.CommitAsync(record, MakeResult(EditorCommitAction.QuickSave)).GetAwaiter().GetResult();

            Assert.False(close);
            Assert.Empty(announced);
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Fact]
    public void QuickSave_ExportFailureKeepsEditorOpenAfterDurableQueueFinalize() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            var (commit, queue, record, settings, _) = Build(root);
            long previousRevision = record.ContentRevision;
            string pathBlockingDirectoryCreation = Path.Combine(root, "not-a-directory");
            File.WriteAllText(pathBlockingDirectoryCreation, "block directory creation");
            settings.Export.QuickSaveDirectoryOverride = Path.Combine(
                pathBlockingDirectoryCreation,
                "exports");
            settings.Export.CopyToClipboardOnQuickSave = false;

            bool close = commit.CommitAsync(
                record,
                MakeResult(EditorCommitAction.QuickSave)).GetAwaiter().GetResult();

            Assert.False(close);
            Assert.Equal(previousRevision + 1, record.ContentRevision);
            Assert.True(File.Exists(Path.Combine(
                queue.GetDirectory(record),
                CaptureFileNames.Rendered)));
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Fact]
    public void SaveAs_CancelledKeepsEditorOpenAndWritesNothing() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            var (commit, _, record, settings, _) = Build(root);
            string quickSaveDir = Path.Combine(root, "exports");
            settings.Export.QuickSaveDirectoryOverride = quickSaveDir;

            // Stub the dialog to "cancel".
            commit.SaveAsPrompt = _ => null;

            bool close = commit.CommitAsync(record, MakeResult(EditorCommitAction.SaveAs)).GetAwaiter().GetResult();

            Assert.False(close);
            Assert.False(Directory.Exists(quickSaveDir), "Cancelled Save As must not write anything");
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReducedExport_OnlySuccessfulExportCommitsLosslessQueueImage(bool accepted) => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            int copies = 0;
            var (commit, queue, record, _, _) = Build(root, (_, _) =>
            {
                copies++;
                return Task.FromResult(true);
            });
            long revision = record.ContentRevision;
            AnnotationEditingResult original = MakeResult(EditorCommitAction.SaveAs);
            var reduced = new AnnotationEditingResult(original.Frame, original.BitmapRegion,
                original.SelectedBitmap, original.Document, original.Action,
                original.ImageAssetBitmaps, original.ImageAssetSources, reduceExport: true);
            commit.SaveAsPrompt = _ => throw new InvalidOperationException("Default Save As must not run.");
            int prompts = 0;
            commit.ReducedExportPrompt = (bitmap, suggested) =>
            {
                prompts++;
                Assert.True(bitmap.IsFrozen);
                Assert.Equal(48, bitmap.PixelWidth);
                Assert.Equal(".png", Path.GetExtension(suggested));
                return accepted;
            };

            bool close = commit.CommitAsync(record, reduced).GetAwaiter().GetResult();

            Assert.Equal(accepted, close);
            Assert.Equal(1, prompts);
            Assert.Equal(accepted ? 1 : 0, copies);
            Assert.Equal(accepted ? revision + 1 : revision, record.ContentRevision);
            using var stream = File.OpenRead(queue.GetFilePath(record, CaptureFileNames.Rendered));
            BitmapDecoder decoded = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            Assert.IsType<PngBitmapDecoder>(decoded);
            Assert.Equal(48, decoded.Frames[0].PixelWidth);
            Assert.Equal(32, decoded.Frames[0].PixelHeight);
        }
        finally { DeleteRoot(root); }
    });

    [Fact]
    public void SaveAs_AcceptedSavesToChosenPathAndCloses() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            var (commit, _, record, _, _) = Build(root);
            string chosen = Path.Combine(root, "chosen.png");
            commit.SaveAsPrompt = _ => chosen;

            bool close = commit.CommitAsync(record, MakeResult(EditorCommitAction.SaveAs)).GetAwaiter().GetResult();

            Assert.True(close);
            Assert.True(File.Exists(chosen));
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Fact]
    public void SaveAs_NonPngPathIsRejectedAndKeepsEditorOpen() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            var (commit, _, record, _, _) = Build(root);
            string misleadingPath = Path.Combine(root, "chosen.jpg");
            commit.SaveAsPrompt = _ => misleadingPath;

            bool close = commit.CommitAsync(record, MakeResult(EditorCommitAction.SaveAs)).GetAwaiter().GetResult();

            Assert.False(close);
            Assert.False(File.Exists(misleadingPath));
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Fact]
    public void CapturedRegionCopy_IgnoresQuickSaveSettingAndLaterDoneAction() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            var copiedBitmaps = new List<BitmapSource>();
            int copyCalls = 0;
            var (commit, _, record, settings, _) = Build(root, (bitmap, _) =>
            {
                copyCalls++;
                copiedBitmaps.Add(bitmap);
                return Task.FromResult(true);
            });
            settings.Export.CopyToClipboardOnQuickSave = false;
            BitmapSource untouchedSelection = Solid(57, 41);

            CaptureCopyResult copied = commit.CopyCapturedRegionAsync(untouchedSelection).GetAwaiter().GetResult();
            bool closed = commit.CommitAsync(record, MakeResult(EditorCommitAction.Done)).GetAwaiter().GetResult();

            Assert.Equal(CaptureCopyResult.Copied, copied);
            Assert.True(closed);
            Assert.Equal(2, copyCalls);
            Assert.Same(untouchedSelection, copiedBitmaps[0]);
            Assert.NotSame(untouchedSelection, copiedBitmaps[1]);
            Assert.Equal(48, copiedBitmaps[1].PixelWidth);
            Assert.Equal(32, copiedBitmaps[1].PixelHeight);
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Fact]
    public void CapturedRegionCopy_FailureLeavesThePersistedCaptureIntact() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            var (commit, queue, record, settings, _) = Build(
                root,
                (_, _) => Task.FromResult(false));
            settings.Export.CopyToClipboardOnQuickSave = false;
            string directory = queue.GetDirectory(record);
            byte[] originalBefore = File.ReadAllBytes(Path.Combine(directory, CaptureFileNames.Original));
            byte[] renderedBefore = File.ReadAllBytes(Path.Combine(directory, CaptureFileNames.Rendered));

            CaptureCopyResult copied = commit.CopyCapturedRegionAsync(Solid(48, 32)).GetAwaiter().GetResult();

            Assert.Equal(CaptureCopyResult.Failed, copied);
            Assert.Same(record, queue.Find(record.Id));
            Assert.Equal(originalBefore, File.ReadAllBytes(Path.Combine(directory, CaptureFileNames.Original)));
            Assert.Equal(renderedBefore, File.ReadAllBytes(Path.Combine(directory, CaptureFileNames.Rendered)));
            Assert.Equal(0, record.ContentRevision);
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Fact]
    public void CapturedRegionCopy_ExpectedClipboardExceptionFailsSoftAfterPersistence() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            var (commit, queue, record, _, _) = Build(
                root,
                (_, _) => Task.FromException<bool>(new ExternalException("clipboard unavailable")));

            CaptureCopyResult copied = commit.CopyCapturedRegionAsync(Solid(48, 32)).GetAwaiter().GetResult();

            Assert.Equal(CaptureCopyResult.Failed, copied);
            Assert.Same(record, queue.Find(record.Id));
            Assert.True(File.Exists(queue.GetFilePath(record, CaptureFileNames.Original)));
            Assert.True(File.Exists(queue.GetFilePath(record, CaptureFileNames.Rendered)));
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Fact]
    public void CopyToClipboard_WaitsForCopyBeforeClosing() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            var copyStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var copyCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var (commit, _, record, _, _) = Build(root, (_, _) =>
            {
                copyStarted.TrySetResult(true);
                return copyCompletion.Task;
            });

            Task<bool> pending = commit.CommitAsync(record, MakeResult(EditorCommitAction.CopyToClipboard));

            Assert.True(copyStarted.Task.Wait(TimeSpan.FromSeconds(10)), "copy delegate was never reached");
            Assert.False(pending.IsCompleted);
            copyCompletion.SetResult(true);
            Assert.True(pending.GetAwaiter().GetResult());
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Fact]
    public void CopyToClipboard_CopiesTheEditedPixelsOnlyAndLeavesTheLibraryUntouched() => RunSta(() =>
    {
        // Copy is the editor's secondary action: the flattened edit reaches the clipboard, but
        // the library keeps its current version until Done or a file save, whether or not the
        // clipboard took the image. The result only reports the copy.
        string root = NewRoot();
        try
        {
            var copyResults = new Queue<bool>([false, true]);
            var copied = new List<BitmapSource>();
            var (commit, queue, record, _, _) = Build(root, (bitmap, _) =>
            {
                copied.Add(bitmap);
                return Task.FromResult(copyResults.Dequeue());
            });
            string directory = queue.GetDirectory(record);
            string layers = Path.Combine(directory, CaptureFileNames.Layers);
            bool hadLayers = File.Exists(layers);
            byte[] rendered = File.ReadAllBytes(Path.Combine(directory, CaptureFileNames.Rendered));
            long revision = record.ContentRevision;
            var document = AnnotationDocument.CreateFor(48, 32);
            document.Add(new RectangleAnnotation { Rect = new RectD(4, 4, 30, 20), Stroke = ColorRgba.FromRgb(255, 0, 0), StrokeThickness = 4 });
            AnnotationEditingResult copy = MakeResult(EditorCommitAction.CopyToClipboard, document, new Dictionary<string, BitmapSource>());

            Assert.False(commit.CommitAsync(record, copy).GetAwaiter().GetResult());
            Assert.True(commit.CommitAsync(record, copy).GetAwaiter().GetResult());

            Assert.Equal(2, copied.Count);
            Assert.NotEqual(Pixels(Solid(48, 32)), Pixels(copied[^1]));
            Assert.Equal(revision, record.ContentRevision);
            Assert.Equal(rendered, File.ReadAllBytes(Path.Combine(directory, CaptureFileNames.Rendered)));
            Assert.Equal(hadLayers, File.Exists(layers));
        }
        finally
        {
            DeleteRoot(root);
        }

        static byte[] Pixels(BitmapSource bitmap)
        {
            var converted = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
            byte[] pixels = new byte[converted.PixelWidth * converted.PixelHeight * 4];
            converted.CopyPixels(pixels, converted.PixelWidth * 4, 0);
            return pixels;
        }
    });

    [Fact]
    public void Done_RetryWithInsertedImageDoesNotMutateLiveDocumentAndPersistsSidecar() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            int copyAttempts = 0;
            var (commit, queue, record, _, _) = Build(
                root,
                (_, _) => Task.FromResult(Interlocked.Increment(ref copyAttempts) >= 2));

            const string sessionAssetName = "inserted-session-image.png";
            BitmapSource asset = Solid(13, 11);
            var document = AnnotationDocument.CreateFor(48, 32);
            var liveImage = new ImageAnnotation
            {
                AssetFileName = sessionAssetName,
                SourceWidth = asset.PixelWidth,
                SourceHeight = asset.PixelHeight,
                Rect = new RectD(5, 4, asset.PixelWidth, asset.PixelHeight),
            };
            Guid liveId = liveImage.Id;
            document.Add(liveImage);
            var assets = new Dictionary<string, BitmapSource>
            {
                [sessionAssetName] = asset,
            };
            // Done saves into the library and copies; a failed copy keeps the editor open, and the
            // retry must neither mutate the live document nor lose the inserted image sidecar.
            AnnotationEditingResult result = MakeResult(
                EditorCommitAction.Done,
                document,
                assets);

            bool firstClose = commit.CommitAsync(record, result).GetAwaiter().GetResult();

            Assert.False(firstClose);
            Assert.Equal(sessionAssetName, liveImage.AssetFileName);
            Assert.Equal(liveId, liveImage.Id);

            bool secondClose = commit.CommitAsync(record, result).GetAwaiter().GetResult();

            Assert.True(secondClose);
            Assert.Equal(2, copyAttempts);
            Assert.Equal(sessionAssetName, liveImage.AssetFileName);
            Assert.Equal(liveId, liveImage.Id);

            string captureDirectory = queue.GetDirectory(record);
            string canonicalAssetName = $"{CaptureFileNames.AssetPrefix}01.png";
            string canonicalAssetPath = Path.Combine(captureDirectory, canonicalAssetName);
            Assert.True(File.Exists(canonicalAssetPath), "canonical image sidecar missing after retry");
            Assert.True(new FileInfo(canonicalAssetPath).Length > 0, "canonical image sidecar was empty");

            string layersJson = File.ReadAllText(Path.Combine(captureDirectory, CaptureFileNames.Layers));
            AnnotationDocument persisted = Assert.IsType<AnnotationDocument>(
                AnnotationDocument.TryFromJson(layersJson));
            ImageAnnotation persistedImage = Assert.IsType<ImageAnnotation>(Assert.Single(persisted.Items));
            Assert.Equal(canonicalAssetName, persistedImage.AssetFileName);
            Assert.Equal(liveId, persistedImage.Id);
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Fact]
    public void RecoveryWithoutRecord_ExplicitExportsAndCopyRemainUsableWhileDoneStaysOpen() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            var copyResults = new Queue<bool>([true, true, true, false]);
            var (commit, queue, settings, _) = BuildRecovery(
                root,
                (_, _) => Task.FromResult(copyResults.Dequeue()));
            Assert.Empty(queue.Records);

            string saveAsPath = Path.Combine(root, "recovered-save-as.png");
            commit.SaveAsPrompt = _ => saveAsPath;
            Assert.True(commit.CommitAsync(null, MakeResult(EditorCommitAction.SaveAs)).GetAwaiter().GetResult());
            Assert.True(File.Exists(saveAsPath));

            string rejectedPath = Path.Combine(root, "rejected-save-as.jpg");
            commit.SaveAsPrompt = _ => rejectedPath;
            Assert.False(commit.CommitAsync(null, MakeResult(EditorCommitAction.SaveAs)).GetAwaiter().GetResult());
            Assert.False(File.Exists(rejectedPath));

            string quickSaveDirectory = Path.Combine(root, "recovered-quick-save");
            settings.Export.QuickSaveDirectoryOverride = quickSaveDirectory;
            settings.Export.CopyToClipboardOnQuickSave = false;
            Assert.True(commit.CommitAsync(null, MakeResult(EditorCommitAction.QuickSave)).GetAwaiter().GetResult());
            Assert.Single(Directory.GetFiles(quickSaveDirectory, "*.png"));

            string pathBlockingDirectoryCreation = Path.Combine(root, "not-a-directory");
            File.WriteAllText(pathBlockingDirectoryCreation, "block directory creation");
            settings.Export.QuickSaveDirectoryOverride = Path.Combine(pathBlockingDirectoryCreation, "exports");
            Assert.False(commit.CommitAsync(null, MakeResult(EditorCommitAction.QuickSave)).GetAwaiter().GetResult());

            Assert.True(commit.CommitAsync(null, MakeResult(EditorCommitAction.CopyToClipboard)).GetAwaiter().GetResult());
            Assert.False(commit.CommitAsync(null, MakeResult(EditorCommitAction.CopyToClipboard)).GetAwaiter().GetResult());
            Assert.False(commit.CommitAsync(null, MakeResult(EditorCommitAction.Done)).GetAwaiter().GetResult());
            Assert.Empty(copyResults);
            Assert.Empty(queue.Records);
        }
        finally
        {
            DeleteRoot(root);
        }
    });

    [Fact]
    public void GalleryOwnEditLease_DoesNotCountAsConcurrentWriter() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            var (commit, _, record, _, _) = Build(root);
            using CaptureEditSession session = commit.BeginEditSession(record);
            Assert.True(commit.IsRecordBusy(record.Id));
            Assert.False(commit.IsRecordBeingWritten(record.Id));
            Assert.Equal(record.ContentRevision, session.ExpectedContentRevision);
        }
        finally { DeleteRoot(root); }
    });

    [Fact]
    public void PendingPublicationFailure_RetriesSameIdentityWithoutDuplicateBytes() => RunSta(() =>
    {
        string root = NewRoot();
        try
        {
            AppPaths paths = AppPaths.CreateForRoot(root);
            var settings = new QueueSettings();
            var queue = new CaptureQueue(paths, settings, NullLogger<CaptureQueue>.Instance);
            var persistence = new CapturePersistenceService(queue, paths, () => settings,
                NullLogger<CapturePersistenceService>.Instance);
            BitmapSource image = Solid(48, 32);
            CaptureRecord draft = CapturePersistenceService.CreatePendingRecord(image, 1, "window", "monitor");
            Assert.Empty(queue.Records);
            Assert.False(Directory.Exists(queue.GetDirectory(draft)));
            persistence.BeforeRecordMetadataCommit = _ => throw new IOException("synthetic publication failure");
            Assert.Throws<IOException>(() => persistence.PersistPendingOriginalAsync(draft, image).GetAwaiter().GetResult());
            Assert.Single(queue.Records);
            persistence.BeforeRecordMetadataCommit = null;
            Assert.Same(draft, persistence.PersistPendingOriginalAsync(draft, image).GetAwaiter().GetResult());
            Assert.Single(queue.Records);
            Assert.Equal(draft.Id, queue.Records[0].Id);
            Assert.Equal(draft.TotalBytes, queue.TotalBytes);
            Assert.False(persistence.IsBusy(draft.Id));
        }
        finally { DeleteRoot(root); }
    });

    [Fact]
    public void FirstConfirmedCommit_AdvancesCreatedSessionBeforeClipboardRetry() => RunSta(() =>
    {
        string root = NewRoot();
        CaptureEditSession? session = null;
        try
        {
            AppPaths paths = AppPaths.CreateForRoot(root);
            var settings = new AppSettings();
            var queue = new CaptureQueue(paths, settings.Queue, NullLogger<CaptureQueue>.Instance);
            var persistence = new CapturePersistenceService(queue, paths, () => settings.Queue,
                NullLogger<CapturePersistenceService>.Instance);
            int copies = 0;
            var commit = new CaptureCommitService(persistence, () => settings, () => paths,
                NullLogger<CaptureCommitService>.Instance, (_, _) => Task.FromResult(++copies > 1));
            AnnotationEditingResult result = MakeResult(EditorCommitAction.Done);
            CaptureRecord draft = CapturePersistenceService.CreatePendingRecord(result.SelectedBitmap, 1, "", "");
            int creates = 0;
            async Task<(CaptureRecord, CaptureEditSession?)> Create()
            {
                creates++;
                await persistence.PersistPendingOriginalAsync(draft, result.SelectedBitmap);
                session = commit.BeginEditSession(draft);
                return (draft, session);
            }
            Assert.False(commit.CommitAsync(null, result, createRecordAsync: Create).GetAwaiter().GetResult());
            Assert.NotNull(session);
            Assert.Equal(draft.ContentRevision, session.ExpectedContentRevision);
            Assert.True(commit.CommitAsync(draft, result, session, Create).GetAwaiter().GetResult());
            Assert.Equal(1, creates);
            Assert.Single(queue.Records);
            Assert.Equal(draft.ContentRevision, session.ExpectedContentRevision);
        }
        finally { session?.Dispose(); DeleteRoot(root); }
    });

    [Fact]
    public void EditorOptions_SurviveCloneSettingsDraftAndSerializedRestart()
    {
        var settings = new AppSettings();
        settings.Annotation.LastTool = "Arrow";
        settings.Annotation.StrokeStyle = AnnotationStrokeStyle.Dotted;
        settings.Annotation.FillTransparency = 42;
        settings.Annotation.StrokeThickness = 7;
        var draft = new SettingsDraft(settings.DeepClone());
        AppSettings restored = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
            System.Text.Json.JsonSerializer.Serialize(draft.ToAppSettings()))!;
        Assert.Equal("Arrow", restored.Annotation.LastTool);
        Assert.Equal(AnnotationStrokeStyle.Dotted, restored.Annotation.StrokeStyle);
        Assert.Equal(42, restored.Annotation.FillTransparency);
        Assert.Equal(7, restored.Annotation.StrokeThickness);
    }
}
