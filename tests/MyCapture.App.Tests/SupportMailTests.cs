using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using MyCapture.App.Diagnostics;
using MyCapture.Core.Localization;
using Xunit;

namespace MyCapture.App.Tests;

public sealed class SupportMailTests
{
    [Fact]
    public void TheSettingsMessageCarriesOnlyTheVersionInItsSubject()
    {
        using var language = UiText.UseLanguage("en");
        var uri = new Uri(SupportMail.NewMessageUri());

        Assert.Equal("mailto", uri.Scheme);
        Assert.StartsWith("mailto:support@mimiloaf.com?subject=MyCapture%20", uri.OriginalString, StringComparison.Ordinal);
        Assert.EndsWith("%20support", uri.OriginalString, StringComparison.Ordinal);
        Assert.DoesNotContain("&", uri.OriginalString, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, true, "Opened")]
    [InlineData(false, true, "Copied")]
    [InlineData(true, false, "Copied")]
    public void WithoutAMailAppTheAddressIsCopied(bool hasClient, bool opens, string expected)
    {
        var opened = new List<string>();
        var copied = new List<string>();

        SupportMailResult result = SupportMail.Open(hasClient, uri => { opened.Add(uri); return opens; }, copied.Add);

        Assert.Equal(expected, result.ToString());
        Assert.Equal(hasClient ? 1 : 0, opened.Count);
        Assert.Equal(expected == "Copied" ? new[] { "support@mimiloaf.com" } : [], copied);
    }

    [Fact]
    public void OnlyASubjectAndABodyMayGoToOurAddress()
    {
        Action<string> previous = SupportDiagnostics.OpenUri;
        var opened = new List<string>();
        SupportDiagnostics.OpenUri = opened.Add;
        try
        {
            Assert.True(SupportDiagnostics.TryOpenUri("mailto:support@mimiloaf.com?subject=x"));
            Assert.True(SupportDiagnostics.TryOpenUri("mailto:support@mimiloaf.com?subject=x&body=y"));
            foreach (string refused in new[] { "&cc=a@example.com", "&bcc=a@example.com", "&attach=c", "&body=y&cc=z", "&body=y&body=z" })
                Assert.False(SupportDiagnostics.TryOpenUri("mailto:support@mimiloaf.com?subject=x" + refused), refused);
            Assert.False(SupportDiagnostics.TryOpenUri("mailto:someone@example.com?subject=x"));
            Assert.Equal(2, opened.Count);
        }
        finally { SupportDiagnostics.OpenUri = previous; }
    }

    [Fact]
    public void TheWindowMessageCarriesWhatItShowsAsTextOnly()
    {
        using var language = UiText.UseLanguage("en");

        string uri = SupportMail.NewMessageUri(
            new SupportSubmission("Version: 1\nWindows: 10", "first &cc=a@example.com\nsecond", "Error: X", null), out bool trimmed);

        Assert.False(trimmed);
        string[] parts = uri.Split('&');
        Assert.Equal(2, parts.Length);
        Assert.Equal("Version: 1\r\nWindows: 10\r\n\r\nError: X\r\n\r\nfirst &cc=a@example.com\r\nsecond",
            Uri.UnescapeDataString(parts[1]["body=".Length..]));
        Assert.Contains("%0D%0A", parts[1], StringComparison.Ordinal);
    }

    [Fact]
    public void ALongMessageShortensTheDiagnosticsFirstAndTheTypedTextLast()
    {
        using var language = UiText.UseLanguage("en");
        string diagnostics = new('d', 3000);

        string uri = SupportMail.NewMessageUri(new SupportSubmission(diagnostics, "typed text", string.Empty, null), out bool trimmed);

        Assert.True(trimmed);
        Assert.Equal(SupportMail.MaximumUriLength, uri.Length);
        Assert.EndsWith("d%0D%0A%0D%0Atyped%20text", uri, StringComparison.Ordinal);

        uri = SupportMail.NewMessageUri(new SupportSubmission(diagnostics, new string('가', 500), string.Empty, null), out trimmed);

        Assert.True(trimmed);
        Assert.InRange(uri.Length, SupportMail.MaximumUriLength - 9, SupportMail.MaximumUriLength);
        string body = Uri.UnescapeDataString(uri[(uri.IndexOf("&body=", StringComparison.Ordinal) + 6)..]);
        Assert.StartsWith("가가", body, StringComparison.Ordinal);
        Assert.All(body, character => Assert.Equal('가', character));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheContactWindowOffersMailBesideGitHub(bool hasClient) => StaTestHost.Run(() =>
    {
        using var language = UiText.UseLanguage("ko-KR");
        var actions = new Actions(hasClient);
        var window = new SupportWindow(actions, _ => new SupportDiagnosticSnapshot(
            "7.1.0", "build", false, "10.0.26100", 1, "ko-KR", "Glass"));
        try
        {
            var row = (Panel)window.MailButton.Parent;
            Assert.Equal(UiText.Get("Support_GitHub"), ((Button)row.Children[row.Children.IndexOf(window.MailButton) - 1]).Content);
            Assert.Equal("support@mimiloaf.com", window.MailButton.Content);
            Assert.Equal("메일 보내기: support@mimiloaf.com", AutomationProperties.GetName(window.MailButton));

            window.MessageBox.Text = "본문 시험";
            window.MailButton.RaiseEvent(new System.Windows.RoutedEventArgs(ButtonBase.ClickEvent));

            Assert.Equal(hasClient ? "메일 작성 창 열림" : "메일 주소 복사됨", window.StatusText);
            Assert.Equal(hasClient ? 1 : 0, actions.Opened.Count);
            Assert.Equal(hasClient ? Array.Empty<string>() : ["support@mimiloaf.com"], actions.Copied);
            if (hasClient) Assert.Contains("%EB%B3%B8%EB%AC%B8", actions.Opened[0], StringComparison.Ordinal);
        }
        finally { window.Close(); }
    });

    private sealed class Actions(bool hasClient) : ISupportActions
    {
        internal List<string> Opened { get; } = [];
        internal List<string> Copied { get; } = [];
        public bool HasMailClient => hasClient;
        public void CopyText(string text) => Copied.Add(text);
        public bool TryOpenUri(string uri) { Opened.Add(uri); return true; }
    }
}
