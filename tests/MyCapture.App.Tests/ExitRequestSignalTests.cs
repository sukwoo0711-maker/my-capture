using System.IO;
using System.Windows.Threading;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>What setup reads from the event: still set means "on its way", reset means "refused".</summary>
public sealed class ExitRequestSignalTests
{
    [Fact]
    public void TheAppAndSetupUseTheSameName()
    {
        string? root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "MyCapture.slnx"))) root = Path.GetDirectoryName(root);
        Assert.NotNull(root);
        Assert.Contains("public const string Name = @\"" + ExitRequestSignal.Name + "\";",
            File.ReadAllText(Path.Combine(root, "src", "MyCapture.Setup", "Payload.cs")), StringComparison.Ordinal);
    }

    [Fact]
    public void ARequestIsKeptUntilTheAppListensAndOnlyARefusalResetsIt() => StaTestHost.Run(() =>
    {
        string name = @"Local\MyCapture.ExitTest." + Guid.NewGuid().ToString("N");
        using var signal = new ExitRequestSignal(name);
        using EventWaitHandle setup = EventWaitHandle.OpenExisting(name);
        int asked = 0;
        var answer = new TaskCompletionSource<bool>();

        setup.Set();
        signal.Listen(Dispatcher.CurrentDispatcher, () => { asked++; return answer.Task; });
        WindowDetectOverlayTests.PumpUntil(() => asked == 1);
        WindowDetectOverlayTests.Pump();
        Assert.Equal(1, asked);
        Assert.True(setup.WaitOne(0));

        answer.SetResult(false);
        WindowDetectOverlayTests.PumpUntil(() => !setup.WaitOne(0));

        answer = new TaskCompletionSource<bool>();
        setup.Set();
        WindowDetectOverlayTests.PumpUntil(() => asked == 2);
        answer.SetResult(true);
        WindowDetectOverlayTests.Pump();
        Assert.True(setup.WaitOne(0));
    });

    [Fact]
    public void AnExitThatFailsIsReportedAndCountsAsRefused() => StaTestHost.Run(() =>
    {
        string name = @"Local\MyCapture.ExitTest." + Guid.NewGuid().ToString("N");
        using var signal = new ExitRequestSignal(name);
        using EventWaitHandle setup = EventWaitHandle.OpenExisting(name);
        var reported = new List<Exception>();
        Dispatcher.CurrentDispatcher.UnhandledException += (_, e) => { reported.Add(e.Exception); e.Handled = true; };
        var error = new InvalidOperationException("The import did not stop.");

        signal.Listen(Dispatcher.CurrentDispatcher, async () => { await Task.Yield(); throw error; });
        setup.Set();
        WindowDetectOverlayTests.PumpUntil(() => reported.Count == 1);

        Assert.Same(error, reported[0]);
        Assert.False(setup.WaitOne(0));
    });

    [Fact]
    public void ANewResidentIsNotClosedByTheRequestForThePreviousOne()
    {
        string name = @"Local\MyCapture.ExitTest." + Guid.NewGuid().ToString("N");
        using var setup = new EventWaitHandle(true, EventResetMode.ManualReset, name);
        using var signal = new ExitRequestSignal(name);
        Assert.False(setup.WaitOne(0));
    }
}
