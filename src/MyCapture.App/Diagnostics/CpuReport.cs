using System.Globalization;
using System.IO;
using System.Text;
using MyCapture.Core.Platform;

namespace MyCapture.App.Diagnostics;

/// <summary>A stand-alone local text file. No link to the issue, mail, clipboard or support bundle flows.</summary>
internal static class CpuReport
{
    internal static string DefaultDirectory
    {
        get
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!Path.IsPathFullyQualified(root)) throw new IOException("Local app data unavailable.");
            return Path.Combine(root, "MyCapture", "Reports");
        }
    }

    internal static string Save(string text, string directory)
    {
        string folder = DiagnosticOutputPaths.Create(directory);
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        string file = DiagnosticOutputPaths.Child(folder, $"MyCapture-CPU-DUMP-{stamp}-{Guid.NewGuid().ToString("N")[..6]}.txt");
        using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(output, new UTF8Encoding(true));
        writer.Write(text);
        writer.Flush();
        output.Flush(flushToDisk: true);
        return file;
    }

    private static string Pct(double? value) => value switch
    {
        null => UiText.Get("Cpu_Unknown"),
        > 0 and < 0.05 => "<0.1%",
        _ => value.Value.ToString("0.0", CultureInfo.InvariantCulture) + "%",
    };

    internal static string Format(CpuWindow window, CpuProcessRanking? processes, CpuResources before,
        CpuResources after, bool shortcutsPaused, int pinCount)
    {
        string unknown = UiText.Get("Cpu_Unknown");
        string Count(int value) => window.ActivitySamples == 0 ? unknown : $"{value}/{window.ActivitySamples}";
        string Memory(long? bytes) => (bytes / 1048576d)?.ToString("0.0", CultureInfo.InvariantCulture) ?? unknown;
        string Number(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? unknown;
        string maximum = unknown, details = unknown;
        if (processes is not null && Math.Max(window.AppTicks, processes.TopTicks) > 0)
        {
            bool own = window.AppTicks >= processes.TopTicks;
            long cpu = own ? window.AppTicks : processes.TopTicks;
            long kernel = own ? window.KernelTicks : processes.TopKernelTicks;
            string name = own ? "MyCapture.exe" : processes.TopLabel ?? UiText.Get("Cpu_Other");
            string usage = Pct(window.Percent(cpu));
            maximum = $"{name} {usage}";
            // CPU counters establish where execution took place. Concurrent app activity alone
            // cannot establish a cause. Avoid inferring a wait state or a particular task.
            double? kernelShare = kernel >= 0 && kernel <= cpu ? 100d * kernel / cpu : null;
            string reason = unknown;
            bool showKernel = kernelShare.HasValue;
            if (cpu >= TimeSpan.TicksPerSecond)
            {
                if (own && window.UiShare >= 75)
                    reason = UiText.Format("Cpu_UiShare", Pct(window.UiShare));
                else if (kernelShare >= 75)
                {
                    reason = UiText.Format("Cpu_Kernel", Pct(kernelShare));
                    showKernel = false;
                }
            }
            details = $"{name} ({usage}, reason : {reason})";
            if (showKernel)
                details += " · " + UiText.Format("Cpu_Kernel", Pct(kernelShare));
            if (!own && processes.TopIsChild is { } child)
                details += " · " + UiText.Get(child ? "Cpu_Child" : "Cpu_Separate");
        }

        var text = new StringBuilder();
        text.Append("REPORT : ").AppendLine(UiText.Format("Cpu_Line", AppIdentity.Version, Pct(window.Average),
            Pct(window.Peak), Pct(window.Machine), maximum, Pct(window.Ui), Count(window.Indexing)));
        text.AppendLine();
        text.Append("PROCESS : ").AppendLine(processes?.Count.ToString(CultureInfo.InvariantCulture) ?? unknown);
        text.Append("Maximum Proc : ").AppendLine(details);
        text.AppendLine(UiText.Format("Cpu_Window", TimeSpan.FromTicks(window.ElapsedTicks).TotalSeconds,
            window.Samples, window.Processors, window.Delayed));
        text.AppendLine(UiText.Format("Cpu_Duration", window.Elevated, window.Samples,
            TimeSpan.FromTicks(window.HighTicks).TotalSeconds, TimeSpan.FromTicks(window.LongestHighTicks).TotalSeconds));
        text.AppendLine(UiText.Format("Cpu_App", Pct(window.Percent(window.KernelTicks)),
            window.MaxUiDelayMs?.ToString("0", CultureInfo.InvariantCulture) ?? unknown));
        text.AppendLine(UiText.Format("Cpu_Memory", Memory(before.WorkingSet), Memory(after.WorkingSet),
            Memory(before.PrivateBytes), Memory(after.PrivateBytes)));
        text.AppendLine(UiText.Format("Cpu_Resources", Number(before.ThreadCount), Number(after.ThreadCount),
            Number(before.Handles), Number(after.Handles),
            (after.Allocated - before.Allocated) / 1048576d, (after.GcPause - before.GcPause).TotalMilliseconds));
        text.AppendLine(UiText.Format("Cpu_Activity", Count(window.Indexing), Count(window.Recognition),
            Count(window.Scrolling), Count(window.Recording), Count(window.IndexingElevated)));
        text.AppendLine(UiText.Format("Cpu_Background", Count(window.Saving), Count(window.ReadingSource),
            Count(window.RecoveringEdits)));
        text.AppendLine(UiText.Format("Cpu_State", window.Samples - window.ActivitySamples,
            UiText.Get(shortcutsPaused ? "Cpu_Paused" : "Cpu_On"), pinCount));
        text.AppendLine(UiText.Format("Cpu_Environment", Environment.OSVersion.Version.Build,
            Environment.Is64BitProcess ? "x64" : "x86", before.Uptime is { } uptime
                ? Math.Max(0, Math.Floor(uptime.TotalSeconds)).ToString(CultureInfo.InvariantCulture) : unknown));
        text.AppendLine();
        text.AppendLine(UiText.Get("Cpu_Legend"));
        return text.ToString();
    }
}
