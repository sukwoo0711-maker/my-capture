using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MyCapture.App.Editing;
using MyCapture.App.Gallery;
using MyCapture.Tests;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>
/// A copy made for another program is deleted two days later. Once something has been saved into it, it holds
/// the user's work: it waits two days from that save and then goes to the Recycle Bin.
/// </summary>
public sealed class HandedOutFileTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Cutoff = Now.AddDays(-2);

    /// <summary>A cleanup under test never reaches the Recycle Bin of the person running it.</summary>
    [ModuleInitializer]
    internal static void RefuseTheRecycleBin() => HandedOutFile.RecycleForTest = Refuse;

    private static void Refuse(string path) => throw new IOException("Nothing may be recycled here: " + path);

    [Theory]
    [InlineData("in place")]
    [InlineData("moved over it")]
    [InlineData("replaced")]
    public void ACopySavedIntoIsRecycledTwoDaysAfterThatSave(string way) => WithFolder((root, recycled) =>
    {
        var exports = new GalleryDragExportService(root, () => Now);
        string untouched = exports.PrepareExport(Image()), edited = exports.PrepareExport(Image()), recent = exports.PrepareExport(Image());
        Assert.NotEmpty(File.ReadAllBytes(untouched)); // Reading a copy leaves it the app's.
        Save(edited, way);
        Save(recent, way);
        Age(untouched, 3);
        Age(edited, 3);
        Age(recent, 1);

        exports.CleanupExpiredBestEffort(Cutoff);

        Assert.Equal([recent], Directory.GetFiles(root));
        Assert.Equal([edited], recycled);
        Assert.Equal("work", File.ReadAllText(recent));
    });

    [Fact]
    public void ACopyWindowsCannotRecycleStays() => WithFolder((root, _) =>
    {
        var exports = new GalleryDragExportService(root, () => Now);
        string edited = exports.PrepareExport(Image());
        Save(edited, "in place");
        Age(edited, 3);
        HandedOutFile.RecycleForTest = Refuse;

        exports.CleanupExpiredBestEffort(Cutoff);

        Assert.Equal("work", File.ReadAllText(edited));
    });

    [Fact]
    public void AnOldBatchKeepsTheFileSavedIntoLately() => WithFolder((root, recycled) =>
    {
        string batch = Path.Combine(root, GalleryExportFiles.FolderBatchPrefix + Guid.NewGuid().ToString("N"));
        string inner = Path.Combine(batch, "Folder");
        Directory.CreateDirectory(inner);
        string untouched = Path.Combine(batch, "a.png"), recent = Path.Combine(batch, "b.png"), edited = Path.Combine(inner, "c.png");
        foreach (string file in new[] { untouched, recent, edited })
        {
            File.WriteAllText(file, "copy");
            HandedOutFile.MarkOwn(file);
            Age(file, 0); // A batch goes by its folder's age: a copy keeps no time of its own that matters.
        }
        Save(recent, "in place");
        Save(edited, "in place");
        Age(recent, 1);
        Age(edited, 3);
        Directory.SetLastWriteTimeUtc(batch, Now.UtcDateTime.AddDays(-3));

        GalleryExportFiles.CleanupFolderBatches(root, Cutoff);
        Assert.Equal([edited], recycled);
        Assert.Equal([recent], Directory.GetFiles(root, "*", SearchOption.AllDirectories));

        Age(recent, 3);
        Directory.SetLastWriteTimeUtc(batch, Now.UtcDateTime.AddDays(-3));
        GalleryExportFiles.CleanupFolderBatches(root, Cutoff);
        Assert.Equal([edited, recent], recycled);
        Assert.False(Directory.Exists(batch));
    });

    [Fact]
    public void GivingUpACopyLeavesOneThatWasSavedInto() => WithFolder((root, recycled) =>
    {
        var exports = new GalleryDragExportService(root, () => Now);
        string untouched = exports.PrepareExport(Image()), edited = exports.PrepareExport(Image());
        Save(edited, "in place");

        GalleryExportFiles.RemoveCopyBestEffort(untouched);
        GalleryExportFiles.RemoveCopyBestEffort(edited);

        Assert.Equal([edited], Directory.GetFiles(root));
        Assert.Empty(recycled);
    });

    [Fact]
    public void AReducedImageSavedIntoWaitsForTwoDaysAndIsRecycled() => WithFolder((_, recycled) =>
    {
        var result = new ImageExportResult([1, 2, 3], ".png", 3, 0, null, false);
        OwnedImageExportStage stage = OwnedImageExportStage.Create(result, Now.AddDays(-9));
        TestRecycleBin.TrackNewDirectory(() => new DirectoryInfo(Path.GetDirectoryName(stage.FilePath)!));
        Save(stage.FilePath, "in place");
        Age(stage.FilePath, 1);
        stage.RetainForShell();

        OwnedImageExportStage.CleanupRetained(Now);
        Assert.Equal("work", File.ReadAllText(stage.FilePath));

        OwnedImageExportStage.CleanupRetained(Now.AddDays(2));
        Assert.Equal([stage.FilePath], recycled);
        Assert.False(Directory.Exists(Path.GetDirectoryName(stage.FilePath)));
    });

    private static void Save(string path, string way)
    {
        if (way == "in place")
        {
            File.WriteAllText(path, "work");
            return;
        }
        string saved = path + ".tmp";
        File.WriteAllText(saved, "work");
        if (way == "replaced") File.Replace(saved, path, null);
        else File.Move(saved, path, overwrite: true);
    }

    private static void Age(string path, int days) => File.SetLastWriteTimeUtc(path, Now.UtcDateTime.AddDays(-days));

    private static BitmapSource Image()
    {
        var image = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, new byte[4 * 4 * 4], 4 * 4);
        image.Freeze();
        return image;
    }

    private static void WithFolder(Action<string, List<string>> body)
    {
        string root = OwnedTestDirectory.Create("MyCapture-handed-out-");
        var recycled = new List<string>();
        HandedOutFile.RecycleForTest = path =>
        {
            TestRecycleBin.DeleteFile(path);
            recycled.Add(path);
        };
        try { body(root, recycled); }
        finally
        {
            HandedOutFile.RecycleForTest = Refuse;
            OwnedTestDirectory.Delete(root);
        }
    }
}
