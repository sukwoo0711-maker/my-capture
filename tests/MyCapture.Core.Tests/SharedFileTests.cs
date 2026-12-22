using MyCapture.Core.Storage;
using Xunit;

namespace MyCapture.Core.Tests;

public sealed class SharedFileTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();
    private string At(string name) => Path.Combine(_workspace.Root, name);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ALinkIsASecondNameUntilOneOfThemIsReplaced(bool taken)
    {
        string first = At("original.png"), second = At("rendered.png");
        File.WriteAllText(first, "one");
        if (taken) File.WriteAllText(second, "an earlier picture");

        Assert.True(SharedFile.TryLink(first, second));
        Assert.True(SharedFile.IsSame(first, second));
        Assert.Equal("one", File.ReadAllText(second));
        Assert.True(SharedFile.TryLink(first, second)); // Already done.
        Assert.True(SharedFile.IsSame(first, second));

        AtomicFile.WriteExportBytes(first, "two"u8);
        Assert.False(SharedFile.IsSame(first, second));
        Assert.Equal(("two", "one"), (File.ReadAllText(first), File.ReadAllText(second)));

        Assert.True(SharedFile.TryLink(first, second));
        AtomicFile.WriteAllBytes(second, "three"u8); // This one keeps a backup, a second name of the first.
        Assert.Equal(("two", "three", "two"), (File.ReadAllText(first), File.ReadAllText(second), File.ReadAllText(second + ".bak")));
        Assert.Equal(["original.png", "rendered.png", "rendered.png.bak"],
            Directory.GetFiles(_workspace.Root).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DeletingOneNameLeavesTheOther()
    {
        string folder = At("capture");
        Directory.CreateDirectory(folder);
        string first = Path.Combine(folder, "original.png"), second = Path.Combine(folder, "rendered.png");
        File.WriteAllText(first, "one");
        Assert.True(SharedFile.TryLink(first, second));
        OwnedFileRemoval.DeleteFile(first);
        Assert.Equal("one", File.ReadAllText(second));

        // Both names are opened for deletion before the first of them goes.
        Assert.True(SharedFile.TryLink(second, first));
        OwnedFileRemoval.DeleteWholeDirectory(folder, last: "original.png");
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void ALinkThatCannotBeMadeLeavesTheNameAlone()
    {
        string first = At("original.png"), second = At("rendered.png");
        Assert.False(SharedFile.TryLink(first, second)); // Nothing to share yet.
        File.WriteAllText(second, "an earlier picture");
        Assert.False(SharedFile.TryLink(first, second));
        File.WriteAllText(first, "one");
        using (File.Open(second, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.False(SharedFile.TryLink(first, second));

        Assert.False(SharedFile.IsSame(first, second));
        Assert.Equal("an earlier picture", File.ReadAllText(second));
        Assert.Equal(["original.png", "rendered.png"], Directory.GetFiles(_workspace.Root).Select(Path.GetFileName).Order());
    }

    [Fact]
    public void CopiesAndMissingNamesAreNotTheSameFile()
    {
        string first = At("original.png");
        File.WriteAllText(first, "one");
        File.Copy(first, At("copy.png"));
        Assert.False(SharedFile.IsSame(first, At("copy.png")));
        Assert.False(SharedFile.IsSame(first, At("missing.png")));
        Assert.False(SharedFile.IsSame(At("missing.png"), At("missing.png")));
    }

    public void Dispose() => _workspace.Dispose();
}
