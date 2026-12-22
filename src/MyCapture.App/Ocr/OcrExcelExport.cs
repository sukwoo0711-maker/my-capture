using System.Diagnostics;
using System.Globalization;
using System.IO;
using MyCapture.Core.Storage;
using MyCapture.Ocr;

namespace MyCapture.App.Ocr;

internal static class OcrExcelExport
{
    internal static string Open(OcrTable table, Action<ProcessStartInfo>? launch = null, string? temporaryRoot = null)
    {
        string root = temporaryRoot is null ? ValidatedFilePaths.SystemTemporaryRoot()
            : ValidatedFilePaths.DirectoryRoot(temporaryRoot);
        string directory = ValidatedFilePaths.CreateDirectory(Path.Combine(root, "MyCapture", "Excel"));
        DateTime now = DateTime.UtcNow;
        RemoveExpired(directory, now.AddDays(-1));
        string name = "MyCapture-OCR-" + now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
            + "-" + Guid.NewGuid().ToString("N") + ".xlsx";
        string path = ValidatedFilePaths.FileWithinRoot(directory, name, ".xlsx");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            OcrTableExport.WriteWorkbook(stream, table);
        var start = new ProcessStartInfo(path) { UseShellExecute = true };
        if (launch is not null) launch(start);
        else Process.Start(start)?.Dispose();
        // The associated application can hold the file after this window closes.
        return path;
    }

    private static void RemoveExpired(string directory, DateTime cutoff)
    {
        const string prefix = "MyCapture-OCR-";
        try
        {
            foreach (string path in Directory.EnumerateFiles(directory, prefix + "*.xlsx"))
            {
                string name = Path.GetFileNameWithoutExtension(path);
                if (name.Length != prefix.Length + 15 + 1 + 32 || name[^33] != '-'
                    || !DateTime.TryParseExact(name.AsSpan(prefix.Length, 15), "yyyyMMdd-HHmmss",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    || !Guid.TryParseExact(name.AsSpan(name.Length - 32), "N", out _)) continue;
                try
                {
                    string file = ValidatedFilePaths.FileWithinRoot(directory, path, ".xlsx");
                    if (File.GetLastWriteTimeUtc(file) < cutoff) File.Delete(file);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // A workbook may still be open. Try it again on the next export.
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
