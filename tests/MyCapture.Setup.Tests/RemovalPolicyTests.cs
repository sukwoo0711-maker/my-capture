using System;
using System.IO;
using System.Linq;
using System.Runtime.Remoting.Messaging;
using System.Runtime.Remoting.Proxies;
using Xunit;

namespace MyCapture.Setup.Tests;

/// <summary>What the installer deletes, what it recycles, and what a file in use leaves behind.</summary>
public sealed class RemovalPolicyTests
{
    [Fact] public void InstallingUpdatingAndRemovingNeedNoRecycleBin()
    {
        using (var f = new Fixture())
        {
            // A PC whose drives have no Recycle Bin, or whose user or company turned it off.
            FileRemoval.Recycle = _ => throw new IOException("Windows cannot move this item to the Recycle Bin.");
            Assert.Equal(0, f.Run());
            Assert.False(PathSafety.MayHoldUserFiles(f.Install));
            Assert.Equal(0, f.Run());
            string notes = Within(f.Install, "notes.txt"); File.WriteAllText(notes, "user content");
            Assert.Equal(0, Update(f));
            Assert.Equal("user content", File.ReadAllText(notes));
            Assert.Empty(Leftovers(f));

            File.Delete(notes);
            Assert.True(FileRemoval.RemoveTarget(f.Install, message => throw new InvalidOperationException(message),
                recycle: PathSafety.MayHoldUserFiles(f.Install)));
            Assert.False(new DirectoryInfo(f.Install).Exists); Assert.Empty(Leftovers(f));
        }
    }
    [Fact] public void OnlyAnInstallationThatMayHoldAUserFileIsRecycled()
    {
        using (var f = new Fixture())
        {
            Assert.Equal(0, f.Run());
            var mine = new DirectoryInfo(Path.Combine(f.Install, "mine")); mine.Create();
            Assert.False(PathSafety.MayHoldUserFiles(f.Install)); // An empty folder holds nothing.
            string notes = Within(mine.FullName, "notes.txt"); File.WriteAllText(notes, "user content");
            Assert.True(PathSafety.MayHoldUserFiles(f.Install));

            // An update carries the file into the new version, so the previous one is deleted.
            Assert.Equal(0, Update(f)); Assert.Equal("user content", File.ReadAllText(notes));
            Assert.Empty(RecycledNotes(f)); Assert.Empty(Leftovers(f));
            // Running setup again starts afresh; what was there can be taken back.
            Assert.Equal(0, f.Run()); Assert.False(new FileInfo(notes).Exists);
            Assert.Equal(new[] { "user content" }, RecycledNotes(f)); Assert.Empty(Leftovers(f));

            mine.Create(); File.WriteAllText(notes, "second");
            Assert.True(FileRemoval.RemoveTarget(f.Install, message => throw new InvalidOperationException(message),
                recycle: PathSafety.MayHoldUserFiles(f.Install)));
            Assert.False(new DirectoryInfo(f.Install).Exists);
            Assert.Equal(new[] { "second", "user content" }, RecycledNotes(f).OrderBy(text => text, StringComparer.Ordinal));
        }
    }
    [Theory][InlineData("missing")][InlineData("unreadable")][InlineData("product-only")]
    public void WithoutAnInventoryEveryFileMayBeTheUsersOwn(string marker)
    {
        using (var f = new Fixture())
        {
            Assert.Equal(0, f.Run());
            string path = Within(f.Install, "install-manifest.json");
            if (marker == "missing") File.Delete(path);
            else File.WriteAllText(path, marker == "unreadable" ? "not json" : "{\"Product\":\"MyCapture\"}");
            Assert.True(PathSafety.MayHoldUserFiles(f.Install));
        }
    }
    [Fact] public void AFileInUseKeepsTheWholeInstallationForTheNextUninstall()
    {
        using (var f = new Fixture())
        {
            Assert.Equal(0, f.Run());
            int warnings = 0;
            using (InUse(f))
            {
                Assert.False(FileRemoval.RemoveTarget(f.Install, _ => warnings++, _ => { }));
                Assert.Equal(30, warnings);
                // Nothing is gone, so Apps and features can start the uninstaller again.
                Payload.VerifyInventory(f.Install, PackageManifest.Read(Path.Combine(f.Install, "install-manifest.json"), true));
                Uninstaller.Verify(f.Install);
            }
            Assert.True(FileRemoval.RemoveTarget(f.Install, _ => warnings++, _ => { }));
            Assert.Equal(30, warnings); Assert.False(new DirectoryInfo(f.Install).Exists); Assert.Empty(Leftovers(f));
        }
    }
    [Fact] public void ARollbackThatMeetsAFileInUseLeavesBothVersionsWhole()
    {
        using (var f = new Fixture())
        {
            Assert.Equal(0, f.Run());
            var options = Options.Parse(new[] { "/quiet", "--install-root", f.Install, "--no-shell-integration", "--test-fault", "AfterCommit",
                "--log", Path.Combine(f.Root, "rollback.log") }, f.Package);
            FileStream? inUse = null;
            var progress = new AtStage(SetupStage.RollingBack, () => inUse = InUse(f));
            Assert.Equal(17, Fixture.Sta(() => new Installer(options, f.Package, new SetupLog(options.Log, f.Package, true, false), progress.Proxy).Run()));
            Assert.NotNull(inUse);
            inUse!.Dispose();
            Assert.Contains("Rollback backup retained at ", Fixture.ReadShared(options.Log));
            var backup = Assert.Single(new DirectoryInfo(f.Root).GetDirectories(".MyCapture.backup.*"));
            // Neither version lost a file, and setup accepts the folder as its own the next time.
            foreach (string version in new[] { f.Install, backup.FullName })
                Payload.VerifyInventory(version, PackageManifest.Read(Path.Combine(version, "install-manifest.json"), true));
            Assert.Equal(0, f.Run());
        }
    }

    private static int Update(Fixture f)
    {
        string? previous = Environment.GetEnvironmentVariable("MYCAPTURE_UPDATE_SESSION");
        try { Environment.SetEnvironmentVariable("MYCAPTURE_UPDATE_SESSION", f.Session()); return f.Run(); }
        finally { Environment.SetEnvironmentVariable("MYCAPTURE_UPDATE_SESSION", previous); }
    }
    // The way a scanner or an Explorer preview holds a file.
    private static FileStream InUse(Fixture f) =>
        File.Open(Within(f.Install, @"Assets\tray-idle.ico"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
    private static string[] Leftovers(Fixture f) =>
        new DirectoryInfo(f.Root).GetFileSystemInfos(".mycapture*").Select(entry => entry.Name).Where(name => name != ".MyCapture.updates").ToArray();
    private static string[] RecycledNotes(Fixture f)
    {
        var bin = new DirectoryInfo(f.Recycled);
        return bin.Exists ? bin.GetFiles("notes.txt", SearchOption.AllDirectories).Select(file => Fixture.ReadShared(file.FullName)).ToArray() : new string[0];
    }
    private static string Within(string root, string relative)
    {
        string path = Path.GetFullPath(Path.Combine(root, relative));
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidOperationException("The fixture has no folder.");
        return path;
    }

    /// <summary>Acts when the installer reaches one stage, whatever else its progress reports.</summary>
    private sealed class AtStage : RealProxy
    {
        private readonly SetupStage stage;
        private readonly Action action;
        public AtStage(SetupStage stage, Action action) : base(typeof(ISetupProgress)) { this.stage = stage; this.action = action; }
        public ISetupProgress Proxy => (ISetupProgress)GetTransparentProxy();
        public override IMessage Invoke(IMessage message)
        {
            var call = (IMethodCallMessage)message;
            if (call.MethodName == nameof(ISetupProgress.Stage) && (SetupStage)call.Args[0] == stage) action();
            return new ReturnMessage(null, null, 0, call.LogicalCallContext, call);
        }
    }
}
