namespace MyCapture.Core.Capture;

/// <summary>A cloud folder that is also a folder on this PC.</summary>
/// <param name="Address">Where it is online, for example <c>https://contoso-my.sharepoint.com/personal/min/Documents</c>.</param>
/// <param name="LocalFolder">The folder it is synced to.</param>
/// <param name="AccountId">A personal OneDrive's account, which follows <paramref name="Address"/> in its documents' addresses.</param>
public sealed record SyncedFolder(string Address, string LocalFolder, string AccountId = "");

/// <summary>
/// Office can name a document in a synced folder by its web address although the file is on this PC. Finds
/// that file. The address is only read here and never stored: it names the user's account or organisation.
/// </summary>
public static class SyncedDocument
{
    /// <summary>
    /// The local file behind <paramref name="address"/>, or an empty string unless a synced folder holds it,
    /// it exists, and the window's title names it.
    /// </summary>
    public static string LocalPath(string? address, string? title, IEnumerable<SyncedFolder> folders, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(exists);
        if (Split(address) is not { } document) return string.Empty;
        // The closest folder first: one library can be synced as a whole and by one of its folders.
        foreach (SyncedFolder folder in folders.OrderByDescending(folder => folder.Address.Length))
        {
            if (Split(folder.Address) is not { } online || !online.Host.Equals(document.Host, StringComparison.OrdinalIgnoreCase)) continue;
            string[] library = online.Parts;
            if (!library.SequenceEqual(document.Parts.Take(library.Length), StringComparer.OrdinalIgnoreCase)) continue;
            string[] inside = document.Parts[library.Length..];
            // Someone else's personal OneDrive has the same address up to the account; it is not on this PC.
            if (folder.AccountId.Length > 0 && !(library.Length > 0 && IsAccount(library[^1], folder.AccountId)))
            {
                if (inside.Length == 0 || !IsAccount(inside[0], folder.AccountId)) continue;
                inside = inside[1..];
            }
            for (int start = 0; start < inside.Length; start++)
            {
                if (start > 0 && !IsSyncedAlone(folder.LocalFolder, inside[start - 1])) continue;
                string path = CaptureSourceText.NormalizeLocalPath(Path.Combine([folder.LocalFolder, .. inside[start..]]));
                if (path.Length > 0 && SourceDocument.TitleNames(title, path) && SourceDocument.FileExists(path, exists)) return path;
            }
        }
        return string.Empty;
    }

    /// <summary>
    /// A folder of a team library that is synced by itself keeps the library's address, and its local folder is
    /// called "Site - Folder". What comes before that folder in the address is not on this PC.
    /// </summary>
    private static bool IsSyncedAlone(string localFolder, string part)
    {
        string name = Path.GetFileName(localFolder);
        return name.Equals(part, StringComparison.OrdinalIgnoreCase) || name.EndsWith(" - " + part, StringComparison.OrdinalIgnoreCase);
    }

    // An account ID can be written with or without its leading zeros.
    private static bool IsAccount(string part, string account) =>
        part.TrimStart('0').Equals(account.TrimStart('0'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The host and the decoded path parts of a web address; null when a part could not be a file or folder name.</summary>
    private static (string Host, string[] Parts)? Split(string? address)
    {
        string text = address?.Trim() ?? string.Empty;
        int start = text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 8
            : text.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 7 : 0;
        if (start == 0) return null;
        // Not System.Uri: Office writes some addresses unescaped, and # and % are allowed in names.
        string[] parts = [.. text[start..].Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString)];
        return parts.Length > 0 && parts.Skip(1).All(IsName) ? (parts[0], parts[1..]) : null;
    }

    private static bool IsName(string part) =>
        part is not ("." or "..") && part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
}
