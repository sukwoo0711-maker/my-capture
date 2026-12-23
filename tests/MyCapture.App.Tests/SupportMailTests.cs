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
    public void TheNewMessageCarriesOnlyTheVersionInItsSubject()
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
    public void OnlyASubjectedMessageToOurAddressMayBeOpened()
    {
        Action<string> previous = SupportDiagnostics.OpenUri;
        var opened = new List<string>();
        SupportDiagnostics.OpenUri = opened.Add;
        try
        {
            Assert.True(SupportDiagnostics.TryOpenUri("mailto:support@mimiloaf.com?subject=x"));
            Assert.False(SupportDiagnostics.TryOpenUri("mailto:support@mimiloaf.com?subject=x&body=secret"));
            Assert.False(SupportDiagnostics.TryOpenUri("mailto:someone@example.com?subject=x"));
            Assert.Single(opened);
        }
        finally { SupportDiagnostics.OpenUri = previous; }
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

            window.MailButton.RaiseEvent(new System.Windows.RoutedEventArgs(ButtonBase.ClickEvent));

            Assert.Equal(hasClient ? "메일 작성 창 열림" : "메일 주소 복사됨", window.StatusText);
            Assert.Equal(hasClient ? 1 : 0, actions.Opened.Count);
            Assert.Equal(hasClient ? 0 : 1, actions.Copied.Count);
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
