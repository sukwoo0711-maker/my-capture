using System.IO;
using MyCapture.Core.Capture;

namespace MyCapture.Platform.Capture;

/// <summary>Reads the object model of an existing Office window; never creates or activates Office.</summary>
internal static class OfficeDocumentPath
{
    /// <summary>The document's file and, for Excel, the sheet and cells its window shows.</summary>
    internal static DocumentObservation Read(IntPtr window, string appId, string title, CancellationToken cancellation)
    {
        using var office = new OfficeObjects(cancellation);
        try
        {
            string className = appId switch { "excel" => ExcelDocumentPlace.SheetWindowClass, "winword" => "_WwG", _ => "paneClassDC" };
            if (office.OfContentWindow(window, className) is not { } native) return DocumentObservation.None;
            object document = appId switch
            {
                "excel" => ExcelDocumentPlace.Workbook(office, native),
                "winword" => office.Get(native, "Document"),
                _ => office.Get(native, "Presentation"),
            };
            return new(Of(office, document, title), appId == "excel" ? ExcelDocumentPlace.Read(office, native) : string.Empty);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        { return DocumentObservation.None; }
    }

    /// <summary>The file on this PC of an open Office document; empty when it has none.</summary>
    internal static string Of(OfficeObjects office, object document, string title)
    {
        // FullName of an unsaved Office document can be just "Book1". Path must be present.
        string directory = office.Get(document, "Path") as string ?? string.Empty;
        if (directory.Length == 0) return string.Empty;
        string name = office.Get(document, "FullName") as string ?? string.Empty;
        string path = CaptureSourceText.NormalizeLocalPath(name);
        // Microsoft 365 names a document in a OneDrive or SharePoint folder by its web address.
        return path.Length > 0 ? path : SyncedDocument.LocalPath(name, title, OneDriveFolders.Read(), File.Exists);
    }
}
