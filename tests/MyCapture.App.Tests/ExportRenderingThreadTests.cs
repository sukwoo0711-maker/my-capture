using System.Buffers.Binary;
using System.Collections;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.App.Pinning;
using MyCapture.App.Threading;
using MyCapture.Core.Annotations;
using MyCapture.Core.Primitives;
using MyCapture.Core.Queue;
using MyCapture.Core.Settings;
using MyCapture.Core.Storage;
using MyCapture.Platform.Capture;
using MyCapture.Platform.Imaging;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// WPF keeps drawing resources for every thread that has drawn until that thread's dispatcher shuts
/// down, which a thread pool thread never does. An export that resizes or styles its picture has to
/// draw on a thread of its own.
/// </summary>
public sealed class ExportRenderingThreadTests
{
    [Theory]
    [InlineData("editor")]
    [InlineData("pin")]
    [InlineData("export window")]
    [InlineData("folder")]
    [InlineData("zip")]
    public async Task AResizedExportLeavesNoDrawingResourcesOnTheThreadPool(string route)
    {
        string root = OwnedTestDirectory.Create("mc-export-thread-");
        try
        {
            var options = new ImageExportOptions { LongEdge = 800 };
            HashSet<Thread> before = PoolThreadsThatDrew();

            byte[] png = route switch
            {
                "editor" => await SaveFromEditorAsync(root, options),
                "pin" => await SaveFromPinAsync(root, options),
                "export window" => await PrepareInExportWindowAsync(options),
                _ => await ExportFromLibraryAsync(root, options, zip: route == "zip"),
            };

            // The picture was resized, so the export did draw.
            Assert.Equal(800, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)));
            Assert.Empty(PoolThreadsThatDrew().Except(before));
        }
        finally { OwnedTestDirectory.Delete(root); }
    }

    private static async Task<byte[]> SaveFromEditorAsync(string root, ImageExportOptions options)
    {
        AppPaths paths = AppPaths.CreateForRoot(root);
        AppSettings settings = NewInstallDefaults.Create();
        var queue = new CaptureQueue(paths, settings.Queue, NullLogger<CaptureQueue>.Instance);
        var persistence = new CapturePersistenceService(queue, paths, () => settings.Queue, NullLogger<CapturePersistenceService>.Instance);
        string target = Path.Combine(root, "editor.png");
        var commit = new CaptureCommitService(persistence, () => settings, () => paths,
            NullLogger<CaptureCommitService>.Instance, (_, _) => Task.FromResult(true))
        {
            ExportOptionsPrompt = _ => options,
            SaveAsPrompt = _ => target,
        };
        BitmapSource image = Picture();
        var region = new RectD(0, 0, image.PixelWidth, image.PixelHeight);
        var result = new AnnotationEditingResult(new FrozenFrame(image, region, null, 0), region, image,
            AnnotationDocument.CreateFor(image.PixelWidth, image.PixelHeight), EditorCommitAction.SaveAs,
            new Dictionary<string, BitmapSource>(), new Dictionary<string, string>());
        Assert.True(await commit.CommitAsync(null, result));
        return await File.ReadAllBytesAsync(target);
    }

    private static async Task<byte[]> SaveFromPinAsync(string root, ImageExportOptions options)
    {
        AppSettings settings = NewInstallDefaults.Create();
        settings.Export.LastImageExport = options;
        string target = Path.Combine(root, "pin.png");
        var service = new PinImageSaveService(() => settings, () => AppPaths.CreateForRoot(root),
            NullLogger<PinImageSaveService>.Instance) { SaveAsPrompt = (_, _) => target };
        Assert.Equal(PinSaveStatus.Saved, (await service.SaveAsAsync(Picture(), owner: null)).Status);
        return await File.ReadAllBytesAsync(target);
    }

    private static Task<byte[]> PrepareInExportWindowAsync(ImageExportOptions options) => StaThreadTask.RunAsync(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
        var dialog = new ImageReductionExportDialog(Picture(), "capture.png")
        {
            CreateStage = _ => new NoStage(),
            ScheduleRecalculation = (_, _) => new NoStage(),
        };
        try
        {
            dialog.OptionsForTest.Apply(options with { Format = ImageExportFormat.Png });
            var frame = new DispatcherFrame();
            Task preview = dialog.UpdatePreviewAsync();
            _ = preview.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            preview.GetAwaiter().GetResult();
            return dialog.PreparedExportBytesForTest!;
        }
        finally { dialog.Close(); }
    });

    private static async Task<byte[]> ExportFromLibraryAsync(string root, ImageExportOptions options, bool zip)
    {
        string stage = Directory.CreateDirectory(Path.Combine(root, "stage")).FullName;
        string output = Directory.CreateDirectory(Path.Combine(root, "output")).FullName;
        const string name = "capture.png";
        await File.WriteAllBytesAsync(Path.Combine(stage, name), ImageCodec.EncodePng(Picture()));
        var plan = new GalleryFolderExportPlan([new(new CaptureRecord { Title = "capture" }, 0, Path.Combine(stage, name), name)], [], [name]);
        var prepared = new GalleryFolderExportService.PreparedFolderExport(stage, plan, []);
        if (!zip)
        {
            IReadOnlyList<string> files = await GalleryFolderExportService.ExportDirectoryAsync(prepared, output, options: options);
            return await File.ReadAllBytesAsync(Assert.Single(files));
        }
        string archivePath = Path.Combine(output, "capture.zip");
        await GalleryFolderExportService.ExportZipAsync(prepared, archivePath, options: options);
        using ZipArchive archive = ZipFile.OpenRead(archivePath);
        using var bytes = new MemoryStream();
        await using (Stream content = Assert.Single(archive.Entries).Open()) await content.CopyToAsync(bytes);
        return bytes.ToArray();
    }

    /// <summary>The thread pool threads WPF holds drawing resources for.</summary>
    private static HashSet<Thread> PoolThreadsThatDrew()
    {
        FieldInfo? contexts = typeof(Visual).Assembly.GetType("System.Windows.Media.MediaSystem")
            ?.GetField("_mediaContexts", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(contexts);
        return ((IEnumerable)contexts.GetValue(null)!).Cast<DispatcherObject>().ToArray()
            .Select(context => context.Dispatcher.Thread).Where(thread => thread.IsAlive && thread.IsThreadPoolThread).ToHashSet();
    }

    private static BitmapSource Picture()
    {
        const int width = 1000, height = 500;
        BitmapSource image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, new byte[width * height * 4], width * 4);
        image.Freeze();
        return image;
    }

    private sealed class NoStage : IImageExportStage
    {
        public string FilePath => "capture.png";
        public void RetainForShell() { }
        public void Dispose() { }
    }
}
