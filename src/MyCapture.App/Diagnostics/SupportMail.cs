using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using MyCapture.App.Store;

namespace MyCapture.App.Diagnostics;

/// <summary>Where the contact buttons led to: a new message, a copied address, or neither.</summary>
internal enum SupportMailResult { Opened, OpenedTrimmed, Copied, CopyFailed }

/// <summary>
/// Contact by mail, for people without a GitHub account. From Settings the new message carries only the
/// version in its subject. From the contact window it also carries what that window shows.
/// </summary>
internal static class SupportMail
{
    internal const string Address = "support@mimiloaf.com";

    // Mail programs and the shell cut or refuse much longer mailto links.
    internal const int MaximumUriLength = 2000;

    internal static string NewMessageUri() =>
        $"mailto:{Address}?subject=" + Uri.EscapeDataString(UiText.Format("Support_MailSubject",
            EngagementNotice.DisplayVersion(Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "0.0.0")));

    /// <summary>
    /// A new message with the contact window's text. Past the length limit the diagnostics and the error
    /// summary are shortened first and the typed text last.
    /// </summary>
    internal static string NewMessageUri(SupportSubmission submission, out bool trimmed)
    {
        string prefix = NewMessageUri() + "&body=";
        int room = MaximumUriLength - prefix.Length;
        string gap = Uri.EscapeDataString("\r\n\r\n");
        string message = SupportReport.EncodeWithin(Lines(submission.Message), room, out bool messageCut);
        string about = Lines(string.Join("\n\n", new[] { submission.Diagnostics, submission.ErrorSummary }
            .Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part.Trim())));
        string head = SupportReport.EncodeWithin(about, room - message.Length - (message.Length > 0 ? gap.Length : 0),
            out bool aboutCut);
        trimmed = messageCut || aboutCut;
        return prefix + (head.Length > 0 && message.Length > 0 ? head + gap + message : head + message);
    }

    // RFC 6068: a line break in a mailto body is CR LF.
    private static string Lines(string text) => text.Trim().ReplaceLineEndings("\r\n");

    /// <summary>Opens a new message, or copies the address when no mail app can take it.</summary>
    internal static SupportMailResult Open(bool hasClient, Func<string, bool> openUri, Action<string> copy,
        SupportSubmission? submission = null)
    {
        bool trimmed = false;
        if (hasClient && openUri(submission is null ? NewMessageUri() : NewMessageUri(submission, out trimmed)))
            return trimmed ? SupportMailResult.OpenedTrimmed : SupportMailResult.Opened;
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
        SupportMailResult.OpenedTrimmed => UiText.Get("Support_MailOpenedTrimmed"),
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
