using System.IO;
using System.Security;
using Microsoft.Win32;
using MyCapture.Core.Capture;

namespace MyCapture.Platform.Capture;

/// <summary>
/// The cloud folders synced to this PC, from what the OneDrive client records for Office. Only read, and only
/// when Office named a document by its web address. The values are not documented, so anything unexpected
/// leaves the folder out and the capture keeps its application.
/// </summary>
internal static class OneDriveFolders
{
    private const string Providers = @"Software\SyncEngines\Providers\OneDrive";

    internal static IReadOnlyList<SyncedFolder> Read()
    {
        var folders = new List<SyncedFolder>();
        try
        {
            using RegistryKey? providers = Registry.CurrentUser.OpenSubKey(Providers);
            foreach (string name in providers?.GetSubKeyNames() ?? [])
            {
                using RegistryKey? provider = providers!.OpenSubKey(name);
                if (provider is not null && Create(value => provider.GetValue(value) as string) is { } folder) folders.Add(folder);
            }
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException) { }
        return folders;
    }

    internal static SyncedFolder? Create(Func<string, string?> value)
    {
        string address = value("UrlNamespace") ?? string.Empty;
        string folder = CaptureSourceText.NormalizeLocalPath(value("MountPoint"));
        if (address.Length == 0 || folder.Length == 0) return null;
        // Every account has a CID, but only a personal OneDrive's addresses contain it.
        bool personal = string.Equals(value("LibraryType"), "personal", StringComparison.OrdinalIgnoreCase);
        return new SyncedFolder(address, folder, personal ? value("CID") ?? string.Empty : string.Empty);
    }
}
