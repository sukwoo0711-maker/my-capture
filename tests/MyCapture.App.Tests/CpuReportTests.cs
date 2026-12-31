using System.IO;
using System.Text;
using System.Windows.Threading;
using MyCapture.App.Diagnostics;
using MyCapture.Core.Localization;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class CpuReportTests
{
    private static long S(double seconds) => TimeSpan.FromSeconds(seconds).Ticks;

    private static string Format(CpuWindow window, CpuProcessRanking? ranking) =>
        CpuReport.Format(window, ranking, new(8L << 20, 10L << 20, 12, 245, 1L << 20, TimeSpan.Zero),
            new(12L << 20, 15L << 20, 14, 247, 4L << 20, TimeSpan.FromMilliseconds(12)), true, 2);

    [Fact]
    public void WeightsByActualTimeAndSeparatesPeaksActivityAndGaps()
    {
        var window = new CpuWindow(8, new(S(1), 0, S(1), S(2), S(12)));
        window.Add(S(1), new(S(3), S(.2), S(1.8), S(6), S(20)), AppActivity.Indexing, 42);
        window.Add(S(3), new(S(5), S(.3), S(2), S(14), S(36)), AppActivity.ScrollingCapture, 8);
        window.Add(S(5), new(S(5), S(.3), S(2), S(30), S(52)), null);
        window.Add(S(6), new(S(6), S(.4), S(2.1), S(34), S(60)), AppActivity.RecordingSession, 7);

        Assert.Equal(100d * 5 / 48, window.Average, 6);
        Assert.Equal(25, window.Peak);
        Assert.Equal(100d * 1.1 / 48, window.Ui!.Value, 6);
        Assert.Equal(100d / 3, window.Machine!.Value, 6);
        Assert.Equal((S(4), S(3), 3, 2), (window.HighTicks, window.LongestHighTicks, window.Elevated, window.Delayed));
        Assert.Equal((4, 3, 1, 1, 1, 1), (window.Samples, window.ActivitySamples, window.Indexing,
            window.IndexingElevated, window.Scrolling, window.Recording));
        Assert.Equal(42, window.MaxUiDelayMs);
    }

    [Theory]
    [InlineData("ko-KR", "최고", "미확인")]
    [InlineData("en-US", "peak", "unknown")]
    public void FirstLineIsReadableAndSingleMaximumIsOverTheWholeWindow(string culture, string peak, string unknown)
    {
        using var language = UiText.UseLanguage(culture);
        var window = new CpuWindow(8, new(0, 0, 0, 0, 0));
        for (int i = 1; i <= 30; i++)
            window.Add(S(i), new(S(2 + (i - 1) * 10d / 29), S(1), S(.04 * i), S(4 * i), S(8 * i)),
                i < 4 ? AppActivity.Indexing : AppActivity.None);
        var ranking = new CpuProcessRanking(42);
        ranking.Observe(1, 10, S(10), S(5), "FFMPEG.EXE");
        ranking.Observe(2, 20, S(1), 0, "ffmpeg.exe");
        ranking.EndSnapshot(30);
        ranking.Observe(1, 10, S(70), S(20), "FFMPEG.EXE");
        ranking.Observe(2, 20, S(44), 0, "ffmpeg.exe");
        string report = Format(window, ranking);
        string first = report.Split('\n')[0];
        Assert.StartsWith("REPORT : MC ", first, StringComparison.Ordinal);
        Assert.Contains($"5.0% {peak} 25.0%", first, StringComparison.Ordinal);
        Assert.Contains("PC 50.0%", first, StringComparison.Ordinal);
        Assert.Contains("UI 0.5%", first, StringComparison.Ordinal);
        Assert.Contains("3/30", first, StringComparison.Ordinal);
        Assert.Contains("PROCESS : 30", report, StringComparison.Ordinal);
        Assert.Contains($"Maximum Proc : ffmpeg.exe (25.0%, reason : {unknown})", report, StringComparison.Ordinal);
        Assert.DoesNotContain("idle wait", report, StringComparison.OrdinalIgnoreCase);
        Assert.InRange(first.Length, 20, 120);
    }

    [Fact]
    public void PidReuseShortLivedProcessesIdleAndPrivateNamesAreHandledSeparately()
    {
        using var language = UiText.UseLanguage("ko-KR");
        var ranking = new CpuProcessRanking(19);
        ranking.Observe(4, 20, S(10), 0, "python.exe");
        ranking.Observe(5, 40, S(20), 0, "ffmpeg.exe");
        ranking.EndSnapshot(3);
        ranking.Observe(4, 20, S(12), 0, "python.exe");
        ranking.Observe(4, 30, S(50), 0, "not-ffmpeg.exe");
        ranking.Observe(4, 30, S(52), 0, "not-ffmpeg.exe");
        ranking.Observe(5, 40, S(23), S(1), "ffmpeg.exe");
        ranking.Observe(0, 100, S(1000), 0, "Idle");
        ranking.Observe(19, 100, S(1000), 0, "mycapture.exe");
        ranking.EndSnapshot(2);
        Assert.Equal(S(3), ranking.TopTicks);
        Assert.Equal("ffmpeg.exe", ranking.TopLabel);
        ranking.Observe(7, DateTime.UtcNow.ToFileTimeUtc(), S(4), 0, "payroll-private.exe\r\nfake : value");
        Assert.Equal(S(4), ranking.TopTicks);
        Assert.Null(ranking.TopLabel);
        var window = new CpuWindow(4, default);
        window.Add(S(4), new(0, 0, null, null, null), null);
        string report = Format(window, ranking);
        Assert.Contains("기타 25.0%", report, StringComparison.Ordinal);
        Assert.DoesNotContain("private", report, StringComparison.Ordinal);
        Assert.DoesNotContain("fake", report, StringComparison.Ordinal);
        Assert.DoesNotContain("python", report, StringComparison.Ordinal);
        Assert.DoesNotContain("ffmpeg", report, StringComparison.Ordinal);
        Assert.DoesNotContain("PID", report, StringComparison.Ordinal);
    }

    [Fact]
    public void AProcessCanOvertakeTheLeaderAndUnavailableMachineTimeHasNoPercentage()
    {
        var ranking = new CpuProcessRanking(3);
        ranking.Observe(4, 10, S(15), S(1), "ffmpeg.exe");
        ranking.Observe(5, 20, S(4), S(1), "python.exe");
        ranking.EndSnapshot(3);
        ranking.Observe(4, 10, S(17), S(2), "ffmpeg.exe");
        ranking.Observe(5, 20, S(5), S(1), "python.exe");
        ranking.EndSnapshot(3);
        Assert.Equal("ffmpeg.exe", ranking.TopLabel);
        ranking.Observe(5, 20, S(8), S(2), "python.exe");
        Assert.Equal("python.exe", ranking.TopLabel);
        Assert.Equal(S(4), ranking.TopTicks);
        var groups = new CpuWindow(80, new(0, 0, 0, 0, 0));
        groups.Add(S(1), new(S(8), 0, 0, S(14), S(40)), AppActivity.None, 0);
        Assert.Null(groups.Machine);
        Assert.Equal(10, groups.Average);
        Assert.Equal(0, groups.MaxUiDelayMs);
    }

    [Fact]
    public void ExplainsOnlyMeasuredCpuSharesAndComparesParentBirthTimes()
    {
        using var language = UiText.UseLanguage("ko-KR");
        var window = new CpuWindow(4, new(0, 0, 0, null, null));
        window.Add(S(4), new(S(2), S(.1), S(1.8), null, null), AppActivity.Indexing);
        var ranking = new CpuProcessRanking(11);
        ranking.Observe(11, 50, 0, 0, "self");
        ranking.Observe(31, 30, 0, 0, "python.exe", 11);
        ranking.Observe(32, 52, 0, 0, "ffmpeg.exe", 11);
        ranking.EndSnapshot(3);
        Assert.Contains("reason : 앱 CPU 시간 중 UI 스레드 90.0%", Format(window, ranking), StringComparison.Ordinal);
        ranking.Observe(31, 30, S(3), 0, "python.exe", 11);
        Assert.False(ranking.TopIsChild);
        ranking.Observe(32, 52, S(4), S(3.5), "ffmpeg.exe", 11);
        Assert.True(ranking.TopIsChild);
        string report = Format(window, ranking);
        Assert.Contains("reason : CPU 시간 중 커널 87.5%", report, StringComparison.Ordinal);
        Assert.Contains("상위 프로세스가 MyCapture입니다", report, StringComparison.Ordinal);
        Assert.DoesNotContain("reason : OCR", report, StringComparison.Ordinal);
    }

    [Fact]
    public void DoesNotTurnMissingSamplesIntoZerosOrTreatActivityAsACause()
    {
        using var language = UiText.UseLanguage("ko-KR");
        var window = new CpuWindow(4, default);
        window.Add(S(1), new(S(2), S(.5), null, null, null), null);
        string missing = Format(window, null);
        Assert.Contains("평균 50.0%", missing, StringComparison.Ordinal);
        foreach (string field in new[] { "PC ", "UI ", "OCR 색인 ", "PROCESS : ", "Maximum Proc : " })
            Assert.Contains(field + "미확인", missing, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => window.Add(S(1), default, null));
        window.Add(S(2), new(S(3), S(.6), null, null, null), AppActivity.Indexing);
        var ranking = new CpuProcessRanking(19);
        ranking.EndSnapshot(1);
        string report = Format(window, ranking);
        Assert.Contains("Maximum Proc : MyCapture.exe (37.5%, reason : 미확인)", report, StringComparison.Ordinal);
        Assert.Contains("OCR 색인 1/1", report, StringComparison.Ordinal);
        Assert.Contains("상태 응답 누락 1회", report, StringComparison.Ordinal);
    }

    [Fact]
    public void RestrictedResourceCountersDoNotPreventCpuAndActivityReporting()
    {
        using var language = UiText.UseLanguage("ko-KR");
        using var unavailable = new System.Diagnostics.Process();
        CpuResources missing = CpuResources.Read(unavailable);
        Assert.Null(missing.WorkingSet);
        Assert.Null(missing.ThreadCount);
        Assert.Null(missing.Uptime);
        var available = new CpuResources(8L << 20, 9L << 20, 12, 210,
            missing.Allocated + (3L << 20), missing.GcPause + TimeSpan.FromMilliseconds(4));
        var window = new CpuWindow(4, default);
        var background = AppActivity.SavingCapture | AppActivity.ReadingSource | AppActivity.RecoveringEdits;
        Assert.Equal(background, CpuReportSampler.Observed & background);
        window.Add(S(1), new(S(2), 0, null, null, null), background);
        window.Add(S(2), new(S(4), 0, null, null, null), AppActivity.SavingCapture);
        string report = CpuReport.Format(window, null, missing, available, false, 0);
        Assert.Contains("평균 50.0%", report, StringComparison.Ordinal);
        Assert.Contains("PROCESS : 미확인", report, StringComparison.Ordinal);
        Assert.Contains("작업 집합 미확인 → 8.0 MiB", report, StringComparison.Ordinal);
        Assert.Contains("스레드 미확인 → 12", report, StringComparison.Ordinal);
        Assert.Contains("핸들 미확인 → 210", report, StringComparison.Ordinal);
        Assert.Contains(".NET 할당 3.0 MiB", report, StringComparison.Ordinal);
        Assert.Contains("캡처 저장 2/2 · 출처 확인 1/2 · 편집 복구 1/2", report, StringComparison.Ordinal);
        Assert.Contains("앱 실행 시간(초) 미확인", report, StringComparison.Ordinal);
    }

    [Fact]
    public void FileCanBeReadInNotepadWithoutReplacingAnyPreviousReport()
    {
        // The two synthetic files stay with the test output, never in the app's real report folder.
        string folder = Path.Combine(AppContext.BaseDirectory, "TestResults", "cpu-" + Guid.NewGuid().ToString("N"));
        string one = CpuReport.Save("첫 번째", folder);
        string two = CpuReport.Save("second", folder);
        Assert.NotEqual(one, two);
        Assert.Equal(folder, Path.GetDirectoryName(one));
        Assert.StartsWith("MyCapture-CPU-DUMP-", Path.GetFileName(one), StringComparison.Ordinal);
        Assert.EndsWith(".txt", one, StringComparison.Ordinal);
        Assert.True(File.ReadAllBytes(one).AsSpan().StartsWith(Encoding.UTF8.Preamble));
        Assert.Equal("첫 번째", File.ReadAllText(one));
        Assert.Equal("second", File.ReadAllText(two));
        Assert.ThrowsAny<IOException>(() => CpuReport.Save("private", two));
    }

    [Fact]
    public void WindowsSnapshotHasAtLeastTheExecutingProcess()
    {
        var meter = new CpuProcessMeter();
        meter.Sample();
        meter.Sample();
        Assert.NotNull(meter.Ranking);
        Assert.True(meter.Ranking.Count >= 1);
    }

    [Fact]
    public void CancellationWritesNothingAndNeverCallsTheDispatcher() => StaTestHost.Run(() =>
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        int reads = 0;
        Task<string> task = CpuReportSampler.SaveAsync(Dispatcher.CurrentDispatcher, () =>
        {
            reads++;
            return AppActivity.None;
        }, false, 0, cts.Token);
        Assert.True(task.IsCanceled);
        Assert.Equal(0, reads);
    });
}
