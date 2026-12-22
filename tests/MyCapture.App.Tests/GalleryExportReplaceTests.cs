using System.ComponentModel;
using System.IO;
using MyCapture.App.Gallery;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>An export replaces only the file the save dialog asked about, and only once the new one is complete.</summary>
public sealed class GalleryExportReplaceTests : IDisposable
{
    private readonly string _root = OwnedTestDirectory.Create("mc-export-replace-");

    public void Dispose() => OwnedTestDirectory.Delete(_root);

    [Fact]
    public void AnApprovedZipTakesTheOldFilesPlaceInOneStep()
    {
        string target = Existing("export.zip");
        GalleryExportFiles.WriteStreamNew(target, stream =>
        {
            stream.Write("new"u8);
            Assert.Equal("old", File.ReadAllText(target));
        }, replace: true);
        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal([target], Directory.GetFiles(_root));

        // Approval is for a file; a name that is free, or was taken since, follows the usual rule.
        string free = Path.Combine(_root, "free.zip");
        GalleryExportFiles.WriteStreamNew(free, stream => stream.Write("new"u8), replace: true);
        Assert.Equal("new", File.ReadAllText(free));
        IOException taken = Assert.Throws<IOException>(() => GalleryExportFiles.WriteStreamNew(target, stream => stream.Write("again"u8)));
        Assert.Equal(183, Code(taken));
        Assert.Equal("new", File.ReadAllText(target));
        string folder = Path.Combine(_root, "folder.zip");
        Directory.CreateDirectory(folder);
        Assert.Equal(183, Code(Assert.Throws<IOException>(() =>
            GalleryExportFiles.WriteStreamNew(folder, stream => stream.Write("new"u8), replace: true))));
    }

    [Fact]
    public void AZipThatDoesNotFinishLeavesTheOldFile()
    {
        string target = Existing("export.zip");
        using var cancellation = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => GalleryExportFiles.WriteStreamNew(target, stream =>
        {
            stream.Write("half"u8);
            cancellation.Cancel();
        }, cancellation.Token, replace: true));
        Assert.Throws<InvalidDataException>(() => GalleryExportFiles.WriteStreamNew(target,
            _ => throw new InvalidDataException(), replace: true));
        Assert.Equal("old", File.ReadAllText(target));
        Assert.Equal([target], Directory.GetFiles(_root));
    }

    [Fact]
    public void AnOpenFileIsReportedAsInUseAndKept()
    {
        string zip = Existing("export.zip"), pdf = Existing("export.pdf"), stage = Path.Combine(_root, "stage.partial");
        File.WriteAllText(stage, "new");
        using (File.Open(zip, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (File.Open(pdf, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(32, Code(Assert.Throws<IOException>(() =>
                GalleryExportFiles.WriteStreamNew(zip, stream => stream.Write("new"u8), replace: true))));
            Assert.Equal(32, Assert.Throws<IOException>(() => GalleryExportFiles.Publish(stage, pdf, replace: true)).HResult & 0xffff);
        }
        Assert.Equal("old", File.ReadAllText(zip));
        Assert.Equal("old", File.ReadAllText(pdf));

        // Not asked about: refused, and the finished file stays where it was.
        Assert.Throws<IOException>(() => GalleryExportFiles.Publish(stage, pdf, replace: false));
        Assert.Equal("old", File.ReadAllText(pdf));
        GalleryExportFiles.Publish(stage, pdf, replace: true);
        Assert.Equal("new", File.ReadAllText(pdf));
        Assert.False(File.Exists(stage));
    }

    private string Existing(string name)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllText(path, "old");
        return path;
    }

    private static int Code(IOException error) => Assert.IsType<Win32Exception>(error.InnerException).NativeErrorCode;
}
