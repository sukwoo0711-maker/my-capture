using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MyCapture.App.Editing;
using MyCapture.App.Pinning;
using MyCapture.Core.Localization;
using MyCapture.Core.Pin;
using MyCapture.Core.Settings;
using MyCapture.Platform.Imaging;
using Xunit;

namespace MyCapture.App.Tests;

/// <summary>What Ctrl+C of a pin gives programs that take formatted text, and what F3 makes of it.</summary>
public sealed class PinFormattedCopyTests
{
    [Fact]
    public void AFormattedPinCopiesItsFormattingBesideItsTextAndPicture() => StaTestHost.Run(() =>
    {
        PinHtmlSample sample = PinHtmlSamples.GitHubDark;
        PinRichDocument document = PinHtmlReader.Read(sample.Html, sample.Text, PinHtmlSamples.IsInstalled)!;
        PinContent content = PinContent.FromRichText(ClipboardRichTextRenderer.Render(document, 1), sample.Text, document);

        IReadOnlyDictionary<string, object?> copy = Copy(content, "Ctrl+C");
        Assert.Equal(sample.Text, copy[DataFormats.UnicodeText]);
        PinHistoryTestSupport.EqualPixels(content.Image, ImageCodec.TryDecodePng(Assert.IsType<byte[]>(copy["PNG"]))!);
        Assert.IsAssignableFrom<BitmapSource>(copy[DataFormats.Bitmap]);
        string html = Assert.IsType<string>(copy[DataFormats.Html]);
        Assert.Equal(PinHtmlSamples.Describe(document), PinHtmlSamples.Describe(PinHtmlReader.Read(html, sample.Text, PinHtmlSamples.IsInstalled)!));

        PinContent again = PinAgain(copy);
        Assert.Equal(sample.Text, again.OriginalText);
        Assert.Equal(PinHtmlSamples.Describe(document), PinHtmlSamples.Describe(again.RichDocument!));
        PinHistoryTestSupport.EqualPixels(content.Image, again.Image);
    });

    [Theory]
    [InlineData("plain")]
    [InlineData("code")]
    [InlineData("markdown")]
    [InlineData("table")]
    [InlineData("picture")]
    public void OtherPinsCopyWhatTheyDid(string kind) => StaTestHost.Run(() =>
    {
        PinContent content = Content(kind);
        string[] expected = kind == "picture" ? ["PNG", DataFormats.Bitmap] : ["PNG", DataFormats.Bitmap, DataFormats.UnicodeText];
        IReadOnlyDictionary<string, object?> copy = Copy(content, "Ctrl+C");
        // The token of the copy names its source only inside this process.
        Assert.Equal(expected.Order(), copy.Keys.Where(static format => format != ClipboardProvenance.Format).Order());
        if (kind != "picture") Assert.Equal(content.OriginalText, copy[DataFormats.UnicodeText]);
    });

    [Fact]
    public void AShownTranslationIsCopiedWithItsFormatting() => StaTestHost.Run(() =>
    {
        var source = new PinRichDocument([new(PinRichBlockKind.Heading, [new("Open settings")]) { Level = 2 }]);
        PinRichDocument translated = PinRichTextMap.Of(source, "Open settings")!.Replace([new(0, 13, "설정 열기")])!;
        IReadOnlyDictionary<string, object?> copy = Copy(PinContent.FromRichText(ClipboardRichTextRenderer.Render(source, 1), "Open settings", source), "Ctrl+C",
            pin => pin.ApplyTranslation(PinContent.FromRichText(ClipboardRichTextRenderer.Render(translated, 1), "설정 열기", translated), needsReview: false));
        Assert.Equal("설정 열기", copy[DataFormats.UnicodeText]);
        Assert.Equal("h2: 설정 열기\n", PinHtmlSamples.Describe(PinAgain(copy).RichDocument!));
    });

    [Fact]
    public void ThePictureAloneIsCopiedWithoutTheFormatting() => StaTestHost.Run(() =>
    {
        PinHtmlSample sample = PinHtmlSamples.SlackMessage;
        PinRichDocument document = PinHtmlReader.Read(sample.Html, sample.Text, PinHtmlSamples.IsInstalled)!;
        IReadOnlyDictionary<string, object?> copy = Copy(
            PinContent.FromRichText(ClipboardRichTextRenderer.Render(document, 1), sample.Text, document), UiText.Get("Pin_CopyImageOnly"));
        Assert.False(copy.ContainsKey(DataFormats.Html));
        Assert.False(copy.ContainsKey(DataFormats.UnicodeText));
    });

    private static PinContent Content(string kind)
    {
        const string text = "여기까지 확인했습니다.\r\n내일 이어서 하겠습니다.", code = "var x = 1;", markdown = "## 할 일\n\n- 문서 정리";
        switch (kind)
        {
            case "plain":
                return PinContent.FromText(ClipboardTextRenderer.Render(text, false), text, false);
            case "code":
                var document = new PinCodeDocument(code, [], "#1E1E1E", "#DCDCDC");
                return PinContent.FromCode(ClipboardCodeRenderer.Render(document), code, document);
            case "markdown":
                return PinContent.FromMarkdown(ClipboardMarkdownRenderer.Render(markdown), markdown);
            case "table":
                PinHtmlSample sample = PinHtmlSamples.WebTable;
                ClipboardTextRenderer.TablePreview cells = ClipboardTextRenderer.ParseTablePreview(sample.Text);
                PinTableLook look = PinTableLook.Of(PinHtmlReader.Read(sample.Html, sample.Text, PinHtmlSamples.IsInstalled)!, cells.Rows, cells.Continued)!;
                return PinContent.FromText(ClipboardTextRenderer.Render(sample.Text, true, 1, look), sample.Text, true) with { TableLook = look };
            default:
                return PinContent.FromImage(ClipboardTextRenderer.Render(text, false));
        }
    }

    /// <summary>Copies from the pin's menu and returns the formats the clipboard received.</summary>
    private static IReadOnlyDictionary<string, object?> Copy(PinContent content, string item, Action<PinWindow>? prepare = null)
    {
        Assert.True(ClipboardWriter.IsTestOverrideInstalled);
        var manager = new PinManager(static () => new PinSettings(), saveService: null, NullLogger.Instance)
        {
            ShowPinForTest = static (_, _) => { },
            ActivatePinForTest = static _ => { },
        };
        try
        {
            PinWindow pin = manager.RestoreSessionPin(new PinManager.ClosedPin(content, content.LayoutWidthDip, content.LayoutHeightDip, 1, 1, null));
            prepare?.Invoke(pin);
            long before = RecordingClipboard.WriteCount;
            MenuItem command = Assert.Single(pin.ContextMenu!.Items.OfType<MenuItem>(), each => each.InputGestureText == item || Equals(each.Header, item));
            // As a click arrives, in a dispatcher turn: the pin reports the finished copy in a later one.
            Dispatcher.CurrentDispatcher.Invoke(() => command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent)));
            DateTime deadline = DateTime.UtcNow.AddSeconds(15);
            while (RecordingClipboard.WriteCount == before && DateTime.UtcNow < deadline)
            {
                Dispatcher.CurrentDispatcher.Invoke(static () => { }, DispatcherPriority.Background);
                Thread.Sleep(5);
            }
            Assert.Equal(before + 1, RecordingClipboard.WriteCount);
            return RecordingClipboard.LastWrite!.Formats;
        }
        finally { manager.CloseAllForExit(); }
    }

    /// <summary>F3 with this copy on the clipboard.</summary>
    private static PinContent PinAgain(IReadOnlyDictionary<string, object?> copy)
    {
        var data = new DataObject();
        foreach ((string format, object? value) in copy)
            if (value is not null) data.SetData(format, value is byte[] bytes ? new MemoryStream(bytes) : value);
        return PinHistoryTestSupport.Await(ClipboardImageReader.CompletePinAttemptAsync(
            ClipboardImageReader.CaptureFrom(data, clipboardSequence: 3, static () => null), ClipboardImageReader.TryDecodePngPayload,
            static (_, _) => throw new InvalidOperationException("The copy is formatted text."),
            static _ => Task.FromResult(ClipboardImageReader.CapturedAttempt.NoImage()))).Content!;
    }
}
