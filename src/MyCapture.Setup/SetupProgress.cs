using System;

namespace MyCapture.Setup;

public enum SetupStage
{
    VerifyingPackage, ExtractingFiles, ReplacingVersion, RegisteringStartMenu, FinalizingInstallation,
    RollingBack, VerifyingInstallation, StoppingApplication, PreparingRemoval, RemovingFiles, RemovingRegistration,
    WaitingForParent
}

public enum AppCloseChoice { Wait, ForceClose, Cancel }

public interface ISetupProgress
{
    void Stage(SetupStage stage);
    void Files(int done, int total);
    void Version(string version);
    /// <summary>MyCapture was asked to close and is still saving, asking about open work or not answering.</summary>
    AppCloseChoice AppStillRunning(TimeSpan waited);
}

public sealed class NullSetupProgress : ISetupProgress
{
    public static readonly NullSetupProgress Instance = new NullSetupProgress();
    private NullSetupProgress() { }
    public void Stage(SetupStage stage) { }
    public void Files(int done, int total) { }
    public void Version(string version) { }
    /// <summary>Nobody is there to decide, so work in the app is never thrown away; setup stops instead.</summary>
    public AppCloseChoice AppStillRunning(TimeSpan waited) => waited < TimeSpan.FromSeconds(60) ? AppCloseChoice.Wait : AppCloseChoice.Cancel;
}
