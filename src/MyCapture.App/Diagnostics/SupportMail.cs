using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using MyCapture.App.Store;

namespace MyCapture.App.Diagnostics;

/// <summary>Where the contact buttons led to: a new message, a copied address, or neither.</summary>
internal enum SupportMailResult { Opened, Copied, CopyFailed }

/// <summary>
/// Contact by mail, for people without a GitHub account. The new message carries only the version in its
/// subject; no diagnostics or typed text go into it.
/// </summary>
internal static class SupportMail
{
    internal const string Address = "support@mimiloaf.com";

    internal static string NewMessageUri() =>
        $"mailto:{Address}?subject=" + Uri.EscapeDataString(UiText.Format("Support_MailSubject",
            EngagementNotice.DisplayVersion(Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0")));

    /// <summary>Opens a new message, or copies the address when no mail app can take it.</summary>
    internal static SupportMailResult Open(bool hasClient, Func<string, bool> openUri, Action<string> copy)
    {
        if (hasClient && openUri(NewMessageUri())) return SupportMailResult.Opened;
        try
        {
            copy(Address);
            return SupportMailResult.Copied;
        }
        catch (Exception error) when (error is ExternalException or InvalidOperationException)
        {
            return SupportMailResult.CopyFailed;
        }
    }

    internal static string Describe(SupportMailResult result) => result switch
    {
        SupportMailResult.Opened => UiText.Get("Support_MailOpened"),
        SupportMailResult.Copied => UiText.Get("Support_MailCopied"),
        _ => UiText.Format("Support_MailCopyFailed", Address),
    };

    /// <summary>
    /// Whether Windows has an app for mailto links, Store apps included. Without one, starting the link
    /// does not fail; Windows only offers to search for an app.
    /// </summary>
    internal static bool ClientRegistered()
    {
        const int IsProtocol = 0x1000, FriendlyAppName = 4;
        uint length = 260;
        var name = new StringBuilder((int)length);
        return AssocQueryString(IsProtocol, FriendlyAppName, "mailto", "open", name, ref length) == 0 && name.Length > 0;
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, EntryPoint = "AssocQueryStringW")]
    private static extern int AssocQueryString(int flags, int str, string association, string extra,
        StringBuilder output, ref uint length);
}
