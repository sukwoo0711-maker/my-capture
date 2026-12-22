using System.IO;
using System.Runtime.InteropServices;
using MyCapture.Core.Storage;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>The app's own files are deleted at once, never through a link and never from under someone using them.</summary>
public sealed class OwnedFileRemovalTests : IDisposable
{
    private const int SharingViolation = unchecked((int)0x80070020), AccessDenied = unchecked((int)0x80070005),
        DirectoryNotEmpty = unchecked((int)0x80070091);
    private readonly string _root = OwnedTestDirectory.Create("mc-owned-removal-");

    public void Dispose() => OwnedTestDirectory.Delete(_root);

    [Fact]
    public void FilesAndTreesGoWithTheirReadOnlyEntriesAndMissingFilesAreDone()
    {
        string file = Write("single.tmp"), tree = Path.Combine(_root, "tree");
        File.SetAttributes(file, FileAttributes.ReadOnly | FileAttributes.Hidden);
        Write("tree", "sub", "deeper", "kept.txt");
        File.SetAttributes(Write("tree", "sub", "read-only.txt"), FileAttributes.ReadOnly);

        OwnedFileRemoval.DeleteFile(file);
        OwnedFileRemoval.DeleteFile(file);
        OwnedFileRemoval.DeleteDirectory(tree, recursive: true);

        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
        Assert.Throws<DirectoryNotFoundException>(() => OwnedFileRemoval.DeleteDirectory(tree, recursive: true));
    }

    [Fact]
    public void AFileInUseStaysWithItsFoldersWhileEverythingElseGoes()
    {
        string held = Write("tree", "a", "held.bin");
        string[] others = [Write("tree", "a", "before.bin"), Write("tree", "z", "after.bin"), Write("tree", "after.bin")];
        using (File.Open(held, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(SharingViolation, Assert.Throws<IOException>(() => OwnedFileRemoval.DeleteFile(held)).HResult);
            Assert.Equal(SharingViolation, Assert.Throws<IOException>(
                () => OwnedFileRemoval.DeleteDirectory(Path.Combine(_root, "tree"), recursive: true)).HResult);
        }
        Assert.Equal("content of held.bin", File.ReadAllText(held));
        Assert.DoesNotContain(others, File.Exists);
        Assert.Equal([Path.Combine(_root, "tree"), Path.Combine(_root, "tree", "a"), held],
            Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AScannerThatSharesDeletingDoesNotKeepTheName()
    {
        string path = Write("scanned.json");
        using FileStream scanner = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        OwnedFileRemoval.DeleteFile(path);

        Assert.False(File.Exists(path));
        File.WriteAllText(path, "written again");
        using var reader = new StreamReader(scanner);
        Assert.Equal("content of scanned.json", reader.ReadToEnd());
        Assert.Equal("written again", File.ReadAllText(path));
    }

    [Fact]
    public void ANonemptyFolderNeedsRecursiveConsent()
    {
        string child = Write("folder", "child.txt"), folder = Path.GetDirectoryName(child)!;
        Assert.Equal(DirectoryNotEmpty, Assert.Throws<IOException>(() => OwnedFileRemoval.DeleteDirectory(folder)).HResult);
        Assert.True(File.Exists(child));
        OwnedFileRemoval.DeleteFile(child);
        OwnedFileRemoval.DeleteDirectory(folder);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void ALinkGoesWithoutWhatItPointsTo()
    {
        string target = OwnedTestDirectory.Create("mc-owned-removal-target-");
        string kept = Path.Combine(target, "kept.txt");
        File.WriteAllText(kept, "kept");
        string alone = Path.Combine(_root, "alone"), nested = Path.Combine(_root, "tree", "nested");
        Write("tree", "file.txt");
        UpdatePathsTests.CreateJunction(alone, target);
        UpdatePathsTests.CreateJunction(nested, target);

        OwnedFileRemoval.DeleteDirectory(alone, recursive: true);
        OwnedFileRemoval.DeleteDirectory(Path.Combine(_root, "tree"), recursive: true);

        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
        Assert.Equal("kept", File.ReadAllText(kept));
        OwnedTestDirectory.Delete(target);
    }

    [Fact]
    public void AFolderBehindAJunctionIsReachedThroughIt()
    {
        string real = Path.Combine(_root, "moved profile"), link = Path.Combine(_root, "profile");
        string file = Write("moved profile", "drafts", "draft.json");
        UpdatePathsTests.CreateJunction(link, real);

        OwnedFileRemoval.DeleteFile(Path.Combine(link, "drafts", "draft.json"));
        Assert.False(File.Exists(file));
        OwnedFileRemoval.DeleteDirectory(Path.Combine(link, "drafts"));
        Assert.Empty(Directory.EnumerateFileSystemEntries(real));
        OwnedFileRemoval.DeleteDirectory(link);
        Assert.True(Directory.Exists(real));
    }

    [Fact]
    public void PathsBeyondTheOldLimitAreDeletedToo()
    {
        string file = Write(new string('a', 90), new string('b', 90), new string('c', 90), "deep.tmp");
        Assert.True(file.Length > 320);
        OwnedFileRemoval.DeleteFile(file);
        Assert.False(File.Exists(file));
        OwnedFileRemoval.DeleteDirectory(Path.Combine(_root, new string('a', 90)), recursive: true);
        Assert.Empty(Directory.EnumerateFileSystemEntries(_root));
    }

    [Fact]
    public void AFileOrFolderThatTookThePathSinceIsKept()
    {
        var files = new RecoverableFileRemoval();
        string file = Write("staged.png"), folder = Path.GetDirectoryName(Write("batch", "one.png"))!;
        string fileBefore = files.GetIdentity(file), folderBefore = files.GetIdentity(folder);
        File.Move(file, file + ".moved");
        Directory.Move(folder, folder + ".moved");
        File.WriteAllText(file, "someone else's file");
        string other = Write("batch", "two.png");

        Assert.Throws<IOException>(() => OwnedFileRemoval.DeleteFile(file, fileBefore));
        Assert.Throws<IOException>(() => OwnedFileRemoval.DeleteDirectory(folder, recursive: true, folderBefore));
        Assert.Equal("someone else's file", File.ReadAllText(file));
        Assert.True(File.Exists(other));

        OwnedFileRemoval.DeleteFile(file + ".moved", fileBefore);
        OwnedFileRemoval.DeleteDirectory(folder + ".moved", recursive: true, folderBefore);
        Assert.False(File.Exists(file + ".moved") || Directory.Exists(folder + ".moved"));
    }

    [Fact]
    public void ARunningProgramIsNotDeletedFromUnderItself()
    {
        // The cleanup worker's folder is recognized as still in use by exactly this refusal.
        string image = Path.Combine(_root, "worker.dll");
        File.Copy(Path.Combine(Environment.SystemDirectory, "version.dll"), image);
        nint loaded = NativeLibrary.Load(image);
        try
        {
            Assert.Equal(AccessDenied, Assert.Throws<IOException>(() => OwnedFileRemoval.DeleteFile(image)).HResult);
            Assert.True(File.Exists(image));
        }
        finally { NativeLibrary.Free(loaded); }
        OwnedFileRemoval.DeleteFile(image);
        Assert.False(File.Exists(image));
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative.tmp")]
    [InlineData(@"C:\")]
    public void OnlyAFullPathBelowAVolumeIsAccepted(string path)
    {
        Assert.Throws<IOException>(() => OwnedFileRemoval.DeleteFile(path));
        Assert.Throws<IOException>(() => OwnedFileRemoval.DeleteDirectory(path, recursive: true));
    }

    /// <summary>
    /// The Recycle Bin is for what the user made; what the app made for itself is deleted. One Shell move
    /// takes tens of milliseconds, and the app's own copies would bury the captures the user deleted.
    /// </summary>
    [Fact]
    public void OnlyTheUsersOwnFilesGoToTheRecycleBin()
    {
        string? root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "MyCapture.slnx"))) root = Path.GetDirectoryName(root);
        Assert.NotNull(root);
        string source = Path.Combine(root, "src");
        string[] callers = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(file => File.ReadLines(file).Any(line => line.Contains("RecoverableFileRemoval()", StringComparison.Ordinal)
                || line.Contains("SendToRecycleBin", StringComparison.Ordinal)))
            .Select(file => Path.GetRelativePath(source, file).Replace('\\', '/'))
            .Order(StringComparer.Ordinal).ToArray();
        // Captures leaving the library go through WindowsRecycleBin instead; WindowsRecycleBinTests names its uses.
        Assert.Equal(
        [
            "MyCapture.App/Editing/StampStore.cs", // A registered stamp: the only copy once its picture is gone.
            "MyCapture.App/Gallery/HandedOutFile.cs", // A copy another program has since saved the user's work into.
            "MyCapture.App/Recording/VideoLibraryService.cs", // A recording that could not be finished or read.
            "MyCapture.Setup/FileRemoval.cs", // An installation folder that may hold files of the user's own.
        ], callers);
    }

    private string Write(params string[] parts)
    {
        string path = Path.Combine([_root, .. parts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "content of " + Path.GetFileName(path));
        return path;
    }
}
